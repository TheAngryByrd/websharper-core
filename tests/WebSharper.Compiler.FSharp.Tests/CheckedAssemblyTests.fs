module Compiler.CheckedAssemblyTests

open System
open System.IO
open System.Threading.Tasks
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open NUnit.Framework
open WebSharper.Core
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools
open WebSharper.Compiler.FSharp

module Metadata = WebSharper.Core.Metadata

type SourceProject(source: string) =
    let directory = Path.Combine(Path.GetTempPath(), "ws-checked-assembly-" + Guid.NewGuid().ToString("N"))
    let sourcePath = Path.Combine(directory, "Fixture.fs")
    let projectPath = Path.Combine(directory, "Fixture.fsproj")
    let assemblyName = "CheckedInputFixture"
    let checker = FSharpChecker.Create(keepAssemblyContents = true)

    do
        Directory.CreateDirectory(directory) |> ignore
        File.WriteAllText(sourcePath, source)

    let arguments =
        [|
            "--target:library"
            "--targetprofile:netcore"
            "--noframework"
            "--simpleresolution"
            "--out:" + Path.Combine(directory, assemblyName + ".dll")
            let runtimeAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") :?> string
            for path in runtimeAssemblies.Split(Path.PathSeparator) |> Array.distinct do
                "-r:" + path
            "-r:" + typeof<unit>.Assembly.Location
            "-r:" + typeof<WebSharper.JavaScriptAttribute>.Assembly.Location
            sourcePath
        |]

    member _.AssemblyName = assemblyName

    member _.SourcePath = sourcePath

    member _.Config =
        { WsConfig.Empty with
            ProjectFile = projectPath
            AssemblyFile = Path.Combine(directory, assemblyName + ".dll")
            CompilerArgs = Array.append [| "compiler" |] arguments
            JavaScriptScope = JSAssembly }

    member _.CheckedAssembly : ProjectReader.CheckedAssembly =
        let options = checker.GetProjectOptionsFromCommandLineArgs(projectPath, arguments)
        let results = checker.ParseAndCheckProject(options) |> Async.RunSynchronously
        let errors = results.Diagnostics |> Array.filter (fun error -> error.Severity = FSharpDiagnosticSeverity.Error)
        Assert.That(errors, Is.Empty, sprintf "The fixture must pass F# checking: %A" errors)
        { AssemblySignature = results.AssemblySignature
          AssemblyContents = results.AssemblyContents
          ReferencedAssemblies = results.ProjectContext.GetReferencedAssemblies() }

    member _.CompileNormally(config: WsConfig, useGraphs) =
        let compiler = WebSharperFSharpCompiler(checker)
        compiler.UseGraphs <- useGraphs
        match compiler.Compile(Task.FromResult(Some Metadata.Info.Empty), config.CompilerArgs, config, assemblyName) with
        | Some compilation -> compilation
        | None -> failwith "The normal compiler path rejected the checked fixture."

    member this.CompileChecked(config, useGraphs) =
        let compiler = WebSharperFSharpCompiler(checker)
        compiler.UseGraphs <- useGraphs
        compiler.CompileCheckedAssembly(Metadata.Info.Empty, assemblyName, this.CheckedAssembly, config)

    interface IDisposable with
        member _.Dispose() = Directory.Delete(directory, true)

let assertTranslated (compilation: Compilation) =
    Assert.That(compilation.Errors, Is.Empty, sprintf "WebSharper translation errors: %A" compilation.Errors)

let javaScript assemblyName (compilation: Compilation) =
    assertTranslated compilation
    let current = compilation.ToCurrentMetadata()
    JavaScriptPackager.packageAssembly JavaScript.JavaScript Metadata.Info.Empty current assemblyName false None JavaScriptPackager.EntryPointStyle.OptionalEntryPoint
    |> Array.map (fun (fileName, program) ->
        let transformed, _ = JavaScriptWriter.transformProgram JavaScript.JavaScript JavaScript.Readable program
        let text, _, _ = JavaScriptPackager.programToString JavaScript.Readable JavaScript.Writer.CodeWriter transformed false
        fileName, text)
    |> Array.sortBy fst

let metadataBytes (compilation: Compilation) =
    use stream = new MemoryStream()
    Metadata.IO.Encode stream (compilation.ToCurrentMetadata())
    stream.ToArray()

let methodNames (compilation: Compilation) =
    compilation.ToCurrentMetadata().Classes.Values
    |> Seq.collect (fun (_, _, classInfo) ->
        match classInfo with
        | Some classInfo -> classInfo.Methods.Keys |> Seq.map (fun method -> method.Value.MethodName)
        | None -> Seq.empty)
    |> Seq.sort
    |> Seq.toArray

let source = """module Fixture
let answer () = 42
let message () = "checked input"
"""

[<Test>]
let ``Checked input preserves translated JavaScript and metadata`` () =
    use project = new SourceProject(source)
    let normal = project.CompileNormally(project.Config, true)
    let checkedInput = project.CompileChecked(project.Config, true)
    let expected = javaScript project.AssemblyName normal
    let actual = javaScript project.AssemblyName checkedInput
    Assert.That(actual, Is.EqualTo(expected), "Both compiler paths must emit the same JavaScript files.")
    Assert.That(actual |> Array.map snd |> String.concat "\n", Does.Contain("return 42"), "The fixture must emit its function body.")
    Assert.That(methodNames checkedInput, Is.EqualTo([| "answer"; "message" |]), "The translated metadata must include both fixture methods.")
    Assert.That(metadataBytes checkedInput, Is.EqualTo(metadataBytes normal), "Both compiler paths must produce the same serialized metadata.")

[<Test>]
let ``Checked input surfaces WebSharper translation errors`` () =
    use project = new SourceProject("module Fixture\nlet read () = System.Environment.GetEnvironmentVariable(\"CHECKED_INPUT\")\n")
    let normal = project.CompileNormally(project.Config, true)
    let checkedInput = project.CompileChecked(project.Config, true)
    let messages (compilation: Compilation) = compilation.Errors |> List.map (fun (position, error) -> position, string error)
    Assert.That(checkedInput.Errors, Is.Not.Empty, "F#-valid code with no JavaScript implementation must produce translation errors.")
    Assert.That(messages checkedInput, Is.EqualTo(messages normal), "Both paths must report the same translation errors and locations.")
    Assert.That(messages checkedInput |> List.map snd |> String.concat "\n", Does.Contain("Environment"), "The error must identify the unsupported call.")

[<TestCase(false, 2)>]
[<TestCase(true, 1)>]
let ``Checked input honors duplicate translation error setting`` singleError (expectedCount: int) =
    let source =
        [ "module Fixture"
          "let first () = System.Environment.GetEnvironmentVariable(\"CHECKED_INPUT\")"
          "let second () = System.Environment.GetEnvironmentVariable(\"CHECKED_INPUT\")" ]
        |> String.concat "\n"
    use project = new SourceProject(source)
    let config = { project.Config with SingleNoJSErrors = singleError }
    let normal = project.CompileNormally(config, true)
    let checkedInput = project.CompileChecked(config, true)
    Assert.That(checkedInput.Errors.Length, Is.EqualTo(expectedCount), "SingleNoJSErrors must control duplicate errors for the same unsupported call.")
    Assert.That(checkedInput.Errors |> List.map snd, Is.EqualTo(normal.Errors |> List.map snd), "Both paths must apply the same error setting.")

[<TestCase(false)>]
[<TestCase(true)>]
let ``Checked input honors JavaScript assembly scope`` translateAssembly =
    use project = new SourceProject(source)
    let config = { project.Config with JavaScriptScope = if translateAssembly then JSAssembly else JSDefault }
    let normal = project.CompileNormally(config, true)
    let checkedInput = project.CompileChecked(config, true)
    assertTranslated checkedInput
    let expectedMethods = if translateAssembly then [| "answer"; "message" |] else [||]
    Assert.That(methodNames checkedInput, Is.EqualTo(expectedMethods), "JavaScriptScope must control whether unannotated functions are translated.")
    Assert.That(javaScript project.AssemblyName checkedInput, Is.EqualTo(javaScript project.AssemblyName normal), "Both paths must apply the same scope setting.")

[<Test>]
let ``Checked input honors current assembly export`` () =
    use project = new SourceProject(source)
    let config =
        { project.Config with
            JavaScriptScope = JSDefault
            JavaScriptExport = [| JsExport.ExportCurrentAssembly |] }
    let normal = project.CompileNormally(config, true)
    let checkedInput = project.CompileChecked(config, true)
    assertTranslated checkedInput
    Assert.That(methodNames checkedInput, Is.EqualTo([| "answer"; "message" |]), "Exporting the assembly must translate its unannotated functions.")
    Assert.That(checkedInput.JavaScriptExports, Does.Contain(JsExport.ExportCurrentAssembly), "The compilation must retain the assembly export.")
    Assert.That(javaScript project.AssemblyName checkedInput, Is.EqualTo(javaScript project.AssemblyName normal), "Both paths must honor the same export setting.")

[<TestCase(false)>]
[<TestCase(true)>]
let ``Checked input honors dependency graph setting`` useGraphs =
    use project = new SourceProject(source)
    let normal = project.CompileNormally(project.Config, useGraphs)
    let checkedInput = project.CompileChecked(project.Config, useGraphs)
    assertTranslated checkedInput
    let nodes = checkedInput.ToCurrentMetadata().Dependencies.Nodes
    Assert.That(checkedInput.HasGraph, Is.EqualTo(useGraphs), "The compilation must use the selected graph setting.")
    if useGraphs then
        Assert.That(nodes, Is.Not.Empty, "Graph-enabled translation must record dependencies.")
    else
        Assert.That(nodes, Is.Empty, "Graph-disabled translation must omit dependencies.")
    Assert.That(nodes, Is.EqualTo(normal.ToCurrentMetadata().Dependencies.Nodes), "Both paths must produce the same dependency nodes.")

let convertWithObserver (project: SourceProject) checkedAssembly observer =
    ProjectReader.transformCheckedAssemblyWithObserver (EmptyLogger())
        (Compilation(Metadata.Info.Empty, true, SingleNoJSErrors = project.Config.SingleNoJSErrors))
        project.AssemblyName project.Config checkedAssembly observer

let translateConverted compilation =
    Translator.DotNetToJavaScript.CompileFull compilation
    compilation.VerifyRPCs()
    compilation

[<Test>]
let ``Conversion observer preserves output and reports ordered nonnegative stage timings`` () =
    use project = new SourceProject(source)
    let checkedAssembly = project.CheckedAssembly
    let timings = ResizeArray<string * TimeSpan>()
    let withoutObserver = convertWithObserver project checkedAssembly None |> translateConverted
    let withObserver =
        convertWithObserver project checkedAssembly (Some (fun stage elapsed -> timings.Add(stage, elapsed)))
        |> translateConverted
    let expectedJavaScript = javaScript project.AssemblyName withoutObserver
    let actualJavaScript = javaScript project.AssemblyName withObserver
    Assert.That(actualJavaScript, Is.EqualTo(expectedJavaScript), "The observer must not change generated JavaScript.")
    Assert.That(actualJavaScript |> Array.map snd |> String.concat "\n", Does.Contain("return 42"), "The observed conversion must retain the fixture body.")
    Assert.That(metadataBytes withObserver, Is.EqualTo(metadataBytes withoutObserver), "The observer must not change serialized metadata or dependencies.")
    Assert.That(withObserver.Errors, Is.EqualTo(withoutObserver.Errors), "The observer must not change conversion errors.")
    Assert.That(withObserver.Warnings, Is.EqualTo(withoutObserver.Warnings), "The observer must not change conversion warnings.")
    let expectedStages =
        [| "declarations"
           "grouping:" + project.SourcePath
           "annotations:" + project.SourcePath
           "conversion:" + project.SourcePath
           "raw-body.static-no-observed-effects:" + project.SourcePath
           "argument-analysis"
           "name-resolution" |]
    Assert.That(timings |> Seq.map fst |> Seq.toArray, Is.EqualTo(expectedStages), "Each successful stage must report once in conversion order.")
    for stage, elapsed in timings do
        Assert.That(elapsed, Is.GreaterThanOrEqualTo(TimeSpan.Zero), sprintf "The elapsed time for '%s' must be nonnegative." stage)

[<Test>]
let ``Conversion observer preserves unsupported call diagnostics`` () =
    use project = new SourceProject("module Fixture\nlet read () = System.Environment.GetEnvironmentVariable(\"OBSERVED_INPUT\")\n")
    let checkedAssembly = project.CheckedAssembly
    let stages = ResizeArray<string>()
    let withoutObserver = convertWithObserver project checkedAssembly None |> translateConverted
    let withObserver =
        convertWithObserver project checkedAssembly (Some (fun stage _ -> stages.Add(stage)))
        |> translateConverted
    let messages (compilation: Compilation) = compilation.Errors |> List.map (fun (position, error) -> position, string error)
    Assert.That(withObserver.Errors, Is.Not.Empty, "The observed path must retain errors for unsupported calls.")
    Assert.That(messages withObserver, Is.EqualTo(messages withoutObserver), "The observer must preserve error messages and source locations.")
    Assert.That(messages withObserver |> List.map snd |> String.concat "\n", Does.Contain("Environment"), "The error must identify the unsupported call.")
    Assert.That(withObserver.Warnings, Is.EqualTo(withoutObserver.Warnings), "The observer must preserve warnings on the error path.")
    Assert.That(stages, Does.Contain("name-resolution"), "Conversion timing must complete before JavaScript translation reports the unsupported call.")

[<Test>]
let ``Conversion failure is not replaced by an observer failure`` () =
    use project = new SourceProject(source)
    let checkedAssembly = { project.CheckedAssembly with AssemblyContents = Unchecked.defaultof<_> }
    let mutable observationCount = 0
    let observer _ _ =
        observationCount <- observationCount + 1
        raise (InvalidOperationException("The observer must not run for a failed stage."))
    let expected =
        Assert.Throws<NullReferenceException>(TestDelegate(fun () ->
            convertWithObserver project checkedAssembly None |> ignore))
    let actual =
        Assert.Throws<NullReferenceException>(TestDelegate(fun () ->
            convertWithObserver project checkedAssembly (Some observer) |> ignore))
    Assert.That(actual.Message, Is.EqualTo(expected.Message), "The failed declaration stage must preserve its original exception.")
    Assert.That(observationCount, Is.Zero, "A failed stage must not report a successful duration or invoke the observer.")

let implementationMember name (checkedAssembly: ProjectReader.CheckedAssembly) =
    let rec find declarations =
        declarations |> List.tryPick (function
            | FSharpImplementationFileDeclaration.Entity (_, members) -> find members
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue (memberInfo, arguments, body) when memberInfo.CompiledName = name ->
                Some (memberInfo, arguments, body)
            | _ -> None)
    checkedAssembly.AssemblyContents.ImplementationFiles
    |> List.tryPick (fun file -> find file.Declarations)
    |> Option.defaultWith (fun () -> failwithf "Fixture member '%s' was not found." name)

[<Test>]
let ``Raw body observations preserve output and separate observed effects`` () =
    use project = new SourceProject("module Fixture\nlet record () = {| Value = 42 |}\nlet ordinary () = 43\n")
    let checkedAssembly = project.CheckedAssembly
    let timings = ResizeArray<string * TimeSpan>()
    let withoutObserver = convertWithObserver project checkedAssembly None |> translateConverted
    let withObserver =
        convertWithObserver project checkedAssembly (Some (fun stage elapsed -> timings.Add(stage, elapsed)))
        |> translateConverted
    Assert.That(javaScript project.AssemblyName withObserver, Is.EqualTo(javaScript project.AssemblyName withoutObserver), "Raw body observation must preserve emitted JavaScript.")
    Assert.That(metadataBytes withObserver, Is.EqualTo(metadataBytes withoutObserver), "Raw body observation must preserve serialized metadata.")
    Assert.That(withObserver.Errors, Is.EqualTo(withoutObserver.Errors), "Raw body observation must preserve errors.")
    Assert.That(withObserver.Warnings, Is.EqualTo(withoutObserver.Warnings), "Raw body observation must preserve warnings.")
    let rawBodyTimings = timings |> Seq.filter (fun (stage, _) -> stage.StartsWith("raw-body.")) |> Seq.toArray
    let expectedStages =
        [| "raw-body.static-no-observed-effects:" + project.SourcePath
           "raw-body.effects-or-other:" + project.SourcePath |]
    Assert.That(rawBodyTimings |> Array.map fst, Is.EqualTo(expectedStages), "The ordinary and anonymous-record bodies must occupy separate per-file categories.")
    for stage, elapsed in rawBodyTimings do
        Assert.That(elapsed, Is.GreaterThanOrEqualTo(TimeSpan.Zero), sprintf "The elapsed time for '%s' must be nonnegative." stage)

[<Test>]
let ``Raw body observations retain conversion diagnostics`` () =
    use project = new SourceProject("module Fixture\n#nowarn \"42\"\nlet inlineIL (value: float) = (# \"ckfinite\" value : float #)\nlet ordinary () = 43\n")
    let checkedAssembly = project.CheckedAssembly
    let _, _, body = implementationMember "inlineIL" checkedAssembly
    match body with
    | FSharpExprPatterns.ILAsm (instructions, _, _) ->
        Assert.That(instructions, Does.Contain("ckfinite"), "The checked fixture must retain the unsupported inline IL instruction.")
    | _ -> Assert.Fail(sprintf "The checked fixture must contain inline IL, but its body was %A." body)
    let stages = ResizeArray<string>()
    let withoutObserver = convertWithObserver project checkedAssembly None
    let withObserver = convertWithObserver project checkedAssembly (Some (fun stage _ -> stages.Add(stage)))
    let messages (compilation: Compilation) = compilation.Errors |> List.map (fun (position, error) -> position, string error)
    Assert.That(withObserver.Errors, Is.Not.Empty, "Unsupported inline IL must retain its conversion diagnostic.")
    Assert.That(messages withObserver, Is.EqualTo(messages withoutObserver), "Raw body observation must preserve diagnostic text and locations.")
    Assert.That(messages withObserver |> List.map snd |> String.concat "\n", Does.Contain("Unrecognized ILAsm"), "The diagnostic must identify the unsupported expression.")
    Assert.That(stages, Does.Contain("raw-body.effects-or-other:" + project.SourcePath), "A body with a conversion diagnostic must report an observed effect.")
    Assert.That(stages, Does.Contain("raw-body.static-no-observed-effects:" + project.SourcePath), "The next ordinary body must have a fresh effect scope.")

[<Test>]
let ``Raw body observation classifies module initialization as other`` () =
    use project = new SourceProject("module Fixture\nlet initial = 42\n")
    let stages = ResizeArray<string>()
    let compilation = convertWithObserver project project.CheckedAssembly (Some (fun stage _ -> stages.Add(stage)))
    Assert.That(compilation.Errors, Is.Empty, "The constant module initializer must convert without errors.")
    let rawStages = stages |> Seq.filter (fun stage -> stage.StartsWith("raw-body.")) |> Seq.toArray
    Assert.That(rawStages, Is.EqualTo([| "raw-body.effects-or-other:" + project.SourcePath |]), "Module initialization must not be classified as an ordinary static method.")

[<Test>]
let ``Body effect observer reports existing custom type lookups`` () =
    use project = new SourceProject("module Fixture\nlet record () = {| Value = 42 |}\n")
    let memberInfo, _, _ = implementationMember "record" project.CheckedAssembly
    let compilation = Compilation(Metadata.Info.Empty, false)
    let reader = CodeReader.SymbolReader(compilation)
    let registeredType = reader.ReadType Map.empty memberInfo.ReturnParameter.Type
    Assert.That(compilation.HasCustomTypeInfo registeredType.TypeDefinition, Is.True, "The anonymous record must already be registered before observation.")
    let effects = ResizeArray<CodeReader.BodyConversionEffect>()
    let observedType =
        reader.ObserveBodyEffects(effects.Add, fun () -> reader.ReadType Map.empty memberInfo.ReturnParameter.Type)
    Assert.That(observedType, Is.EqualTo(registeredType), "Observation must not change the resolved type.")
    Assert.That(effects.ToArray(), Is.EqualTo([| CodeReader.BodyConversionEffect.CustomTypeLookup |]), "A lookup of an existing custom type must still be observed.")

[<TestCase(false)>]
[<TestCase(true)>]
let ``Body effect observation restores enclosing and inactive scopes`` failNested =
    use project = new SourceProject("module Fixture\nlet record () = {| Value = 42 |}\n")
    let memberInfo, _, _ = implementationMember "record" project.CheckedAssembly
    let reader = CodeReader.SymbolReader(Compilation(Metadata.Info.Empty, false))
    let readType () = reader.ReadType Map.empty memberInfo.ReturnParameter.Type |> ignore
    let outerEffects = ResizeArray<CodeReader.BodyConversionEffect>()
    let innerEffects = ResizeArray<CodeReader.BodyConversionEffect>()
    let expectedError = InvalidOperationException("Nested observation failure.")
    let nested () =
        readType()
        if failNested then raise expectedError
    reader.ObserveBodyEffects(outerEffects.Add, fun () ->
        readType()
        if failNested then
            let actualError = Assert.Throws<InvalidOperationException>(TestDelegate(fun () -> reader.ObserveBodyEffects(innerEffects.Add, nested)))
            Assert.That(actualError, Is.SameAs(expectedError), "Restoring the observer must preserve the original exception.")
        else
            reader.ObserveBodyEffects(innerEffects.Add, nested)
        readType())
    readType()
    Assert.That(outerEffects.ToArray(), Is.EqualTo([| CodeReader.BodyConversionEffect.CustomTypeLookup; CodeReader.BodyConversionEffect.CustomTypeLookup |]), "The enclosing scope must resume after the nested scope and stop when it returns.")
    Assert.That(innerEffects.ToArray(), Is.EqualTo([| CodeReader.BodyConversionEffect.CustomTypeLookup |]), "The nested observer must see only its own lookup.")

[<Test>]
let ``Body effect observer reports repeated variable lookup misses`` () =
    use project = new SourceProject("module Fixture\nlet identity (value: int) = value\n")
    let _, arguments, _ = implementationMember "identity" project.CheckedAssembly
    let argument = arguments |> List.concat |> List.exactlyOne
    let compilation = Compilation(Metadata.Info.Empty, false)
    let reader = CodeReader.SymbolReader(compilation)
    let environment = CodeReader.Environment.New([], false, [], compilation, reader, System.Collections.Generic.Dictionary())
    let effects = ResizeArray<CodeReader.BodyConversionEffect>()
    let first = reader.ObserveBodyEffects(effects.Add, fun () -> environment.LookupVar argument)
    let second = reader.ObserveBodyEffects(effects.Add, fun () -> environment.LookupVar argument)
    Assert.That(second, Is.EqualTo(first), "Observation must preserve reuse of the discovered free variable.")
    Assert.That(environment.FreeVars.Count, Is.EqualTo(1), "The second lookup must reuse the existing free-variable registration.")
    Assert.That(effects.ToArray(), Is.EqualTo([| CodeReader.BodyConversionEffect.VariableLookupMiss; CodeReader.BodyConversionEffect.VariableLookupMiss |]), "Every scope lookup miss must be observed, even when the free variable already exists.")
