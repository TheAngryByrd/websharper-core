module SignatureGeneratedNames

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open FSharp.Compiler.Text

type Token = { path: string; value: string }
type Member = {
    owner: string
    logicalName: string
    displayName: string
    compiledName: string
    compilerGenerated: bool
    moduleValueOrMember: bool
    memberValue: bool
    file: string
    startLine: int
    startColumn: int
    endLine: int
    endColumn: int
}
type Snapshot = { digest: string; tokens: Token[]; members: Member[] }

[<EntryPoint>]
let main arguments =
    if arguments.Length <> 1 then
        invalidArg "arguments" "Supply a new artifact directory."
    let outputDirectory = Path.GetFullPath arguments[0]
    if File.Exists outputDirectory || Directory.Exists outputDirectory then
        invalidArg "arguments" "The artifact directory must not exist."
    Directory.CreateDirectory outputDirectory |> ignore
    let firstPath = Path.Combine(outputDirectory, "First.fs")
    let secondPath = Path.Combine(outputDirectory, "Second.fs")
    let sources = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    let firstSource =
        "module First\nlet label () = \"one\"\n" +
        "[<CompiledName(\"ExportedOne\")>]\nlet exported () = 42\n" +
        "let publicValue () = 1\n"
    sources.Add(firstPath, firstSource)
    let secondSource =
        "module Second\nmodule Reader =\n    module private Menu =\n" +
        "        let pair () = First.label(), false\n" +
        "        let first, second = pair ()\n" +
        "        let third, fourth = pair ()\n" +
        "        let kept, _ = id (\"fixed\", 1)\n"
    sources.Add(secondPath, secondSource)
    let documentSource = DocumentSource.Custom(fun path -> async {
        match sources.TryGetValue(Path.GetFullPath path) with
        | true, source -> return Some(SourceText.ofString source)
        | _ -> return None
    })
    let checker = FSharpChecker.Create(keepAssemblyContents = true, documentSource = documentSource)
    let baseOptions, _ =
        checker.GetProjectOptionsFromScript(
            Path.Combine(outputDirectory, "References.fsx"), SourceText.ofString "()", assumeDotNetFramework = false)
        |> Async.RunSynchronously
    let options = { baseOptions with SourceFiles = [| firstPath; secondPath |]; UseScriptResolutionRules = false }
    let rec members declarations = seq {
        for declaration in declarations do
            match declaration with
            | FSharpImplementationFileDeclaration.Entity (_, children) -> yield! members children
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue (value, _, _) ->
                let range = value.DeclarationLocation
                yield {
                    owner = value.DeclaringEntity |> Option.map _.FullName |> Option.defaultValue ""
                    logicalName = value.LogicalName
                    displayName = value.DisplayName
                    compiledName = value.CompiledName
                    compilerGenerated = value.IsCompilerGenerated
                    moduleValueOrMember = value.IsModuleValueOrMember
                    memberValue = value.IsMember
                    file = range.FileName
                    startLine = range.StartLine
                    startColumn = range.StartColumn
                    endLine = range.EndLine
                    endColumn = range.EndColumn
                }
            | FSharpImplementationFileDeclaration.InitAction _ -> ()
    }
    let capture () =
        let results = checker.ParseAndCheckProject options |> Async.RunSynchronously
        let errors = results.Diagnostics |> Array.filter (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error)
        if results.HasCriticalErrors || errors.Length > 0 then
            failwithf "The fixture did not pass F# checking: %A" errors
        let tokens = ResizeArray<Token>()
        let digest =
            match SignatureGate.captureWithTrace (fun path value -> tokens.Add { path = path; value = value }) results with
            | Ok digest -> digest
            | Error message -> failwith message
        {
            digest = digest
            tokens = tokens.ToArray()
            members = results.AssemblyContents.ImplementationFiles |> Seq.collect (fun file -> members file.Declarations) |> Seq.toArray
        }
    let baseline = capture ()
    let repeated = capture ()
    sources[firstPath] <- sources[firstPath].Replace("\"one\"", "\"two\"", StringComparison.Ordinal)
    checker.NotifyFileChanged(firstPath, options) |> Async.RunSynchronously
    let changed = capture ()
    let repeatedChanged = capture ()
    sources[firstPath] <- firstSource.Replace("ExportedOne", "ExportedTwo", StringComparison.Ordinal)
    checker.NotifyFileChanged(firstPath, options) |> Async.RunSynchronously
    let renamedPublic = capture ()
    sources[firstPath] <- firstSource.Replace("let publicValue () = 1", "let publicValue () = \"one\"", StringComparison.Ordinal)
    checker.NotifyFileChanged(firstPath, options) |> Async.RunSynchronously
    let changedPublicType = capture ()
    sources[firstPath] <- firstSource
    sources[secondPath] <- secondSource.Replace("(\"fixed\", 1)", "(\"fixed\", \"one\")", StringComparison.Ordinal)
    checker.NotifyFileChanged(firstPath, options) |> Async.RunSynchronously
    checker.NotifyFileChanged(secondPath, options) |> Async.RunSynchronously
    let changedGeneratedType = capture ()
    let write name value = File.WriteAllText(Path.Combine(outputDirectory, name), JsonSerializer.Serialize(value, JsonSerializerOptions(WriteIndented = true)))
    write "baseline.json" baseline
    write "repeated.json" repeated
    write "changed.json" changed
    write "changed-repeated.json" repeatedChanged
    write "renamed-public.json" renamedPublic
    write "changed-public-type.json" changedPublicType
    write "changed-generated-type.json" changedGeneratedType
    let differences =
        Array.zip baseline.tokens changed.tokens
        |> Array.indexed
        |> Array.choose (fun (index, (first, second)) ->
            if first.value = second.value then None
            else Some {| index = index; baseline = first; changed = second |})
    write "differences.json" differences
    let publicTokens snapshot = snapshot.tokens |> Array.filter (fun token -> token.path.StartsWith("assembly/public-signature/", StringComparison.Ordinal))
    let controls = [|
        {| name = "unchanged-baseline-stable"; passed = baseline = repeated |}
        {| name = "unchanged-edit-stable"; passed = changed = repeatedChanged |}
        {| name = "incremental-body-literal-accepted"; passed = baseline.digest = changed.digest |}
        {| name = "user-compiled-name-rejected"; passed = baseline.digest <> renamedPublic.digest && publicTokens baseline <> publicTokens renamedPublic |}
        {| name = "public-type-change-rejected"; passed = baseline.digest <> changedPublicType.digest && publicTokens baseline <> publicTokens changedPublicType |}
        {| name = "generated-type-change-rejected-with-unchanged-public-signature"; passed = baseline.digest <> changedGeneratedType.digest && publicTokens baseline = publicTokens changedGeneratedType |}
    |]
    write "checks.json" controls
    write "summary.json" {|
        baseline = baseline.digest
        repeated = repeated.digest
        changed = changed.digest
        repeatedChanged = repeatedChanged.digest
        baselineTokenCount = baseline.tokens.Length
        changedTokenCount = changed.tokens.Length
        valueDifferenceCount = differences.Length
    |}
    let failures = controls |> Array.filter (fun check -> not check.passed) |> Array.map _.name
    if failures.Length > 0 then
        failwithf "The generated-name checks failed: %s. Body-edit token differences: %d." (String.Join(", ", failures)) differences.Length
    0
