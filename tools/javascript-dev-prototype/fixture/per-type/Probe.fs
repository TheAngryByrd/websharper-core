module PerTypeProbe

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools
open WebSharper.Core.AST
open PerTypeResources

module M = WebSharper.Core.Metadata
module R = WebSharper.Core.Resources

[<assembly: WebSharper.WebResource("fixture.js", "application/javascript")>]
[<assembly: WebSharper.WebResource("fixture.css", "text/css")>]
do ()

type RequiredResource() =
    interface R.IResource with
        member _.Render context = fun writer ->
            (context.GetWebResourceRendering typeof<RequiredResource> "fixture.js").Emit(writer, R.Js)
            (context.GetWebResourceRendering typeof<RequiredResource> "fixture.css").Emit(writer, R.Css)
            R.RenderLink("https://example.invalid/required.js").Emit(writer, R.Js)
            R.RenderLink("https://example.invalid/required.css").Emit(writer, R.Css)
            (writer R.Meta).Write("<meta name=\"fixture\" content=\"required\" />")

type ChangedResource() =
    interface R.IResource with
        member _.Render _ = fun writer ->
            (writer R.Meta).Write("<meta name=\"fixture\" content=\"changed\" />")

let require condition message = if not condition then failwith message
let unwrap = function Ok value -> value | Error errors -> failwithf "%A" errors
let logger = EmptyLogger() :> LoggerBase
let assemblyName = "WebSharper.Editable"

let metadata resourceType =
    let graph = WebSharper.Core.DependencyGraph.Graph.New()
    let definition = TypeDefinition { Assembly = typeof<RequiredResource>.Assembly.GetName().Name; FullName = resourceType }
    graph.AddEdge(M.EntryPointNode, M.ResourceNode(definition, None))
    { M.Info.Empty with Dependencies = graph.GetData() }

let createRequest sourcePath message resourceType =
    let sourceCompilation = Compilation(M.Info.Empty)
    sourceCompilation.AssemblyName <- assemblyName
    let entryMetadata = metadata resourceType
    let entryCompilation = Compilation(entryMetadata)
    entryCompilation.AssemblyName <- "Entry"
    let expression = Verbatim(["globalThis.perTypeResult = import('../WebSharper.Editable/Message.js').then(m => { globalThis.perTypeMessage = m.message; globalThis.perTypeBase = m.scriptBase; })"], [], false)
    entryCompilation.EntryPoint <- Some(StatementSourcePos({ FileName = sourcePath; Start = 1, 0; End = 1, 8 }, ExprStatement expression))
    let resource: FrontEnd.GeneratedResources =
        {
            JSFiles = [| "Message.js", "import Runtime from '../WebSharper.Core.JavaScript/Runtime.js';\nexport const message = " + JsonSerializer.Serialize(message) + ";\nexport const scriptBase = Runtime.ScriptBasePath;" |]
            TSFiles = [| "Message.ts", "export const message: string = 'typed';" |]
            DTSFiles = [| "Message.d.ts", "export declare const message: string;" |]
            MapFiles = [| "Message.js.map", "{\"version\":3,\"sources\":[\"../Source/WebSharper.Editable/Page.fs\"],\"names\":[],\"mappings\":\"\"}" |]
            Sources = [| assemblyName + "/Page.fs", message |]
            Metadata = M.Info.Empty
            RuntimeMetadata = None
        }
    {
        Source =
            {
                Config = { WsConfig.Empty with ProjectType = None; SourceMap = true }
                Compilation = sourceCompilation
                Resources = resource
                WorkerScripts = ["../workers/fresh.worker.js", "globalThis.workerValue = 'fresh';"]
            }
        EntryPoint =
            {
                Config = { WsConfig.Empty with ProjectType = Some BundleOnly; ProjectFile = sourcePath; AssemblyFile = "Entry.dll"; SourceMap = true; ScriptBaseUrl = Some "/prototype/scripts/" }
                Compilation = entryCompilation
                CurrentMetadata = entryMetadata
            }
    }

let createReference name (path: string) =
    use definition = Mono.Cecil.AssemblyDefinition.CreateAssembly(Mono.Cecil.AssemblyNameDefinition(name, Version(1, 0)), name, Mono.Cecil.ModuleKind.Dll)
    let add (name: string) (bytes: byte[]) = definition.MainModule.Resources.Add(Mono.Cecil.EmbeddedResource(name, Mono.Cecil.ManifestResourceAttributes.Public, bytes))
    add "Message.js" (Encoding.UTF8.GetBytes "export const message = 'STALE';")
    add "Message.ts" (Encoding.UTF8.GetBytes "export const message: string = 'TYPED';")
    add "Message.d.ts" (Encoding.UTF8.GetBytes "export declare const message: string;")
    add "Message.js.map" (Encoding.UTF8.GetBytes "{\"version\":3,\"sources\":[],\"names\":[],\"mappings\":\"\"}")
    add "Message.ts.map" (Encoding.UTF8.GetBytes "{\"version\":3,\"sources\":[],\"names\":[],\"mappings\":\"\"}")
    add ("../Source/" + name + "/Page.fs") (Encoding.UTF8.GetBytes "STALE SOURCE")
    add (if name = assemblyName then "../workers/fresh.worker.js" else "../workers/unchanged.worker.js") (Encoding.UTF8.GetBytes "STALE WORKER")
    add "static.js" (Encoding.UTF8.GetBytes "globalThis.staticResource = 'preserved';")
    add "static.ts" (Encoding.UTF8.GetBytes "globalThis.staticTypeScriptResource = 'preserved';")
    add "static.map" (Encoding.UTF8.GetBytes "globalThis.staticMapResource = 'preserved';")
    let bytes = [| 0uy; 255uy; 128uy; 13uy; 10uy |]
    add "payload.bin" bytes
    add "content.ts" bytes
    add "content.map" bytes
    let constructor = typeof<WebSharper.WebResourceAttribute>.GetConstructor([| typeof<string>; typeof<string> |])
    for resourceName, contentType in
        [
            "payload.bin", "application/octet-stream"
            "static.js", "application/javascript"
            "static.ts", "application/javascript"
            "static.map", "application/javascript"
            "content.ts", "application/octet-stream"
            "content.map", "application/octet-stream"
        ] do
        let attribute = Mono.Cecil.CustomAttribute(definition.MainModule.ImportReference constructor)
        attribute.ConstructorArguments.Add(Mono.Cecil.CustomAttributeArgument(definition.MainModule.TypeSystem.String, resourceName))
        attribute.ConstructorArguments.Add(Mono.Cecil.CustomAttributeArgument(definition.MainModule.TypeSystem.String, contentType))
        definition.CustomAttributes.Add attribute
    definition.Write path
    bytes

let writeOutput directory output =
    for relative, bytes in output.Files do
        let path = Path.Combine(directory, relative)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllBytes(path, bytes)
    File.WriteAllText(Path.Combine(directory, "entries.json"), JsonSerializer.Serialize output.OrderedEntryModules)

let text path output =
    output.Files |> Array.find (fst >> (=) path) |> snd |> Encoding.UTF8.GetString

let verifyDependencyOutputSelections (resolver: AssemblyResolver) inputs (request: Request) =
    let disableOptionalOutputs (config: WsConfig) =
        { config with SourceMap = false; TypeScriptOutput = false; TypeScriptDeclaration = false }
    let source = disableOptionalOutputs request.Source.Config
    let entry = disableOptionalOutputs request.EntryPoint.Config
    let disabled = { SourceMap = false; TypeScript = false; TypeScriptDeclaration = false }
    let profiles =
        [
            "UnrequestedDependencyOutputsAbsent", source, entry, disabled
            "SourceOnlyTypeScriptRetained", { source with TypeScriptOutput = true }, entry,
                { disabled with TypeScript = true }
            "EntryOnlyTypeScriptRetained", source, { entry with TypeScriptOutput = true },
                { disabled with TypeScript = true }
            "SourceOnlyDeclarationsRetained", { source with TypeScriptDeclaration = true }, entry,
                { disabled with TypeScriptDeclaration = true }
            "EntryOnlyDeclarationsRetained", source, { entry with TypeScriptDeclaration = true },
                { disabled with TypeScriptDeclaration = true }
            "SourceOnlyMapsAndSourcesRetained", { source with SourceMap = true }, entry,
                { disabled with SourceMap = true }
            "EntryOnlyMapsAndSourcesRetained", source, { entry with SourceMap = true },
                { disabled with SourceMap = true }
            "SplitMapAndTypeScriptFlagsRetainTypeScriptMaps", { source with SourceMap = true }, { entry with TypeScriptOutput = true },
                { disabled with SourceMap = true; TypeScript = true }
            "AllRequestedDependencyOutputsRetained", { source with TypeScriptOutput = true }, { entry with SourceMap = true; TypeScriptDeclaration = true },
                { SourceMap = true; TypeScript = true; TypeScriptDeclaration = true }
            "MatchingRequestsRemainEnabled",
                { source with SourceMap = true; TypeScriptOutput = true; TypeScriptDeclaration = true },
                { entry with SourceMap = true; TypeScriptOutput = true; TypeScriptDeclaration = true },
                { SourceMap = true; TypeScript = true; TypeScriptDeclaration = true }
        ]
    for name, sourceConfig, entryConfig, expected in profiles do
        let options = DependencyOutputOptions.ofConfigurations sourceConfig entryConfig
        require (options = expected) (name + ": dependency options do not combine source and entry requests.")
        let session = createSession { inputs with OutputOptions = options } |> unwrap
        let configuredRequest =
            {
                request with
                    Source = { request.Source with Config = sourceConfig }
                    EntryPoint = { request.EntryPoint with Config = entryConfig }
            }
        let output = resolver.Wrap(fun () -> PerTypeResources.generate logger (fun _ _ -> ()) session configuredRequest |> unwrap)
        let paths = output.Files |> Array.map fst |> Set.ofArray
        let expect path present =
            require (Set.contains path paths = present) (name + ": unexpected dependency output selection for " + path)
        let scriptRoot = "modules/Scripts/WebSharper/WebSharper.Immutable/"
        expect (scriptRoot + "Message.js") true
        expect (scriptRoot + "Message.ts") expected.TypeScript
        expect (scriptRoot + "Message.d.ts") expected.TypeScriptDeclaration
        expect (scriptRoot + "Message.js.map") expected.SourceMap
        expect (scriptRoot + "Message.ts.map") (expected.SourceMap && expected.TypeScript)
        expect "modules/Scripts/WebSharper/Source/WebSharper.Immutable/Page.fs" expected.SourceMap
        require ((text (scriptRoot + "Message.js") output).Contains("sourceMappingURL=Message.js.map") = expected.SourceMap)
            (name + ": the JavaScript map link does not match the selected maps.")
        if expected.TypeScript then
            require ((text (scriptRoot + "Message.ts") output).Contains("sourceMappingURL=Message.ts.map") = expected.SourceMap)
                (name + ": the TypeScript map link does not match the selected maps.")
        for referenceName in [assemblyName; "WebSharper.Immutable"] do
            for fileName, expectedText in
                [
                    "static.ts", "globalThis.staticTypeScriptResource = 'preserved';"
                    "static.map", "globalThis.staticMapResource = 'preserved';"
                ] do
                require (text ("modules/Scripts/WebSharper/" + referenceName + "/" + fileName) output = expectedText)
                    (name + ": an attributed script was removed or changed: " + fileName)
            for fileName in ["content.ts"; "content.map"] do
                let path = "modules/Content/WebSharper/" + referenceName + "/" + fileName
                let bytes = output.Files |> Array.find (fst >> (=) path) |> snd
                require (bytes = [| 0uy; 255uy; 128uy; 13uy; 10uy |])
                    (name + ": attributed content was removed or changed: " + fileName)
        require (text "modules/Scripts/WebSharper/workers/unchanged.worker.js" output = "STALE WORKER")
            (name + ": the dependency worker was removed or changed.")
        require (text "modules/Scripts/WebSharper/workers/fresh.worker.js" output = "globalThis.workerValue = 'fresh';")
            (name + ": the editable worker was removed or replaced with stale content.")
    profiles |> List.map (fun (name, _, _, _) -> name) |> List.toArray

let runNode directory expected =
    let start = ProcessStartInfo("node")
    start.ArgumentList.Add "--experimental-default-type=module"
    start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "verify.mjs"))
    start.ArgumentList.Add directory
    start.ArgumentList.Add expected
    start.UseShellExecute <- false
    start.CreateNoWindow <- true
    start.RedirectStandardError <- true
    use child = Process.Start start
    let errors = child.StandardError.ReadToEnd()
    child.WaitForExit()
    require (child.ExitCode = 0) ("Node execution failed: " + errors)

[<EntryPoint>]
let main _ =
    let directory = Path.Combine(Path.GetTempPath(), "websharper-per-type-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory directory |> ignore
    let sourcePath = Path.Combine(directory, "Entry.fs")
    File.WriteAllText(sourcePath, "fresh entry source")
    let referencePath = Path.Combine(directory, assemblyName + ".dll")
    let payload = createReference assemblyName referencePath
    let immutablePath = Path.Combine(directory, "WebSharper.Immutable.dll")
    createReference "WebSharper.Immutable" immutablePath |> ignore
    let resolver = AssemblyResolver.Create().SearchDirectories([AppContext.BaseDirectory; directory])
    let loader = Loader.Create resolver failwith
    let references = [ loader.LoadFile(referencePath, false); loader.LoadFile(immutablePath, false); loader.LoadFile(typeof<RequiredResource>.Assembly.Location, false); loader.LoadFile(typeof<WebSharper.WebResourceAttribute>.Assembly.Location, false) ]
    let inputs =
        {
            Assemblies = references
            Metadata = [assemblyName, M.Info.Empty]
            EditableAssemblyName = assemblyName
            OutputOptions = { SourceMap = true; TypeScript = true; TypeScriptDeclaration = true }
        }
    let session = createSession inputs |> unwrap
    let generate request = resolver.Wrap(fun () -> PerTypeResources.generate logger (fun _ _ -> ()) session request |> unwrap)
    let baselineRequest = createRequest sourcePath "baseline" typeof<RequiredResource>.FullName
    let selectionCases = verifyDependencyOutputSelections resolver inputs baselineRequest
    let baseline = generate baselineRequest
    let changed = generate (createRequest sourcePath "changed" typeof<RequiredResource>.FullName)
    let verifyOutput label output =
        let outputDirectory = Path.Combine(directory, label)
        writeOutput outputDirectory output
        runNode outputDirectory label
    verifyOutput "baseline" baseline
    verifyOutput "changed" changed
    require (baseline.ResourceContractFingerprint = changed.ResourceContractFingerprint) "Changed module text changed the resource contract."
    require (text "modules/Scripts/WebSharper/Source/WebSharper.Editable/Page.fs" changed = "changed") "A stale embedded source replaced the fresh source."
    require (text "modules/Scripts/WebSharper/WebSharper.Editable/Message.js" changed |> fun value -> value.Contains "sourceMappingURL=Message.js.map") "The fresh script has no map link."
    require (text "modules/Scripts/WebSharper/WebSharper.Editable/Message.js.map" changed |> fun value -> value.Contains "../Source/WebSharper.Editable/Page.fs") "The fresh map has the wrong source path."
    require (text "modules/Scripts/WebSharper/workers/fresh.worker.js" changed = "globalThis.workerValue = 'fresh';") "A stale embedded worker replaced the fresh worker."
    let actualPayload = changed.Files |> Array.find (fst >> (=) "modules/Content/WebSharper/WebSharper.Editable/payload.bin") |> snd
    require (actualPayload = payload) "The binary resource bytes changed."
    require (changed.Files |> Array.exists (fst >> (=) "modules/Scripts/WebSharper/Entry/index.js")) "The exports module is missing."
    require (text "modules/Scripts/WebSharper/WebSharper.Editable/static.js" changed |> fun value -> value.Contains "preserved") "The editable assembly lost its static script."
    require (text "modules/Scripts/WebSharper/WebSharper.Immutable/Message.js" changed |> fun value -> value.Contains "STALE" && value.Contains "sourceMappingURL=Message.js.map") "An immutable script or map link is missing."
    require (text "modules/Scripts/WebSharper/Source/WebSharper.Immutable/Page.fs" changed = "STALE SOURCE") "The immutable source is missing."
    require (text "modules/Scripts/WebSharper/workers/unchanged.worker.js" changed = "STALE WORKER") "The immutable worker is missing."
    let entrySources = changed.Files |> Array.filter (fun (name, _) -> name.StartsWith "modules/Scripts/WebSharper/Source/Entry/")
    require (entrySources.Length = 1 && Encoding.UTF8.GetString(snd entrySources[0]) = "fresh entry source") "The entry source map has stale or missing source text."
    let mutableBytes = changed.Files |> Array.find (fst >> (=) "modules/Scripts/WebSharper/WebSharper.Immutable/Message.js") |> snd
    mutableBytes[0] <- 0uy
    let regenerated = generate (createRequest sourcePath "changed" typeof<RequiredResource>.FullName)
    require (text "modules/Scripts/WebSharper/WebSharper.Immutable/Message.js" regenerated |> fun value -> value.StartsWith "export") "Returned bytes changed the session cache."
    let normalDirectory = Path.Combine(directory, "normal")
    let normalReferences = references |> List.filter (fun reference -> reference.Name <> assemblyName && reference.Name <> "WebSharper.Immutable")
    resolver.Wrap(fun () -> Bundling.Bundle { baselineRequest.EntryPoint.Config with OutputDir = Some normalDirectory } logger [M.Info.Empty] baselineRequest.EntryPoint.CurrentMetadata baselineRequest.EntryPoint.Compilation [] normalReferences [])
    for relative, extension in [baseline.HeaderHtmlPath, ".head.html"; baseline.HeaderJavaScriptPath, ".head.js"; baseline.StyleSheetPath, ".css"] do
        require (text relative baseline = File.ReadAllText(Path.Combine(normalDirectory, "Entry" + extension))) ("Resource rendering differs from the normal bundle: " + extension)
    require (text baseline.HeaderHtmlPath baseline |> fun value -> value.Contains "https://example.invalid/required.js" && value.Contains "https://example.invalid/required.css" && value.Contains "fixture") "Required HTML headers are missing."
    require (text baseline.StyleSheetPath baseline |> fun value -> value.Contains "rgb(1, 2, 3)") "Required embedded CSS is missing."
    require (text "modules/Scripts/WebSharper/WebSharper.PerTypeProbe/fixture.js" baseline |> fun value -> value.Contains "required-script") "Required embedded JavaScript is missing."
    let changedContract = generate (createRequest sourcePath "changed" typeof<ChangedResource>.FullName)
    require (changedContract.ResourceContractFingerprint <> baseline.ResourceContractFingerprint) "Changed resource headers did not change the contract."
    for invalid in ["../escape.js"; "/absolute.js"; "C:/absolute.js"; "../workers/../../escape.js"; "bad\\name.js"; "name./child.js"] do
        let request = { baselineRequest with Source = { baselineRequest.Source with Resources = { baselineRequest.Source.Resources with JSFiles = [| invalid, "bad" |] } } }
        match resolver.Wrap(fun () -> PerTypeResources.generate logger (fun _ _ -> ()) session request) with
        | Error [ResourceFailure _] -> ()
        | result -> failwithf "Invalid path '%s' was not rejected: %A" invalid result
    let duplicate = { baselineRequest with Source = { baselineRequest.Source with Resources = { baselineRequest.Source.Resources with JSFiles = [| "same.js", "one"; "SAME.js", "two" |] } } }
    match resolver.Wrap(fun () -> PerTypeResources.generate logger (fun _ _ -> ()) session duplicate) with
    | Error [ResourceFailure _] -> ()
    | result -> failwithf "Case-insensitive duplicate paths were not rejected: %A" result
    baselineRequest.Source.Compilation.EntryPoint <- Some Empty
    match resolver.Wrap(fun () -> PerTypeResources.generate logger (fun _ _ -> ()) session baselineRequest) with
    | Error [UnsupportedConfiguration _] -> ()
    | result -> failwithf "The source library entry point was not rejected: %A" result
    let exportOnly = createRequest sourcePath "baseline" typeof<RequiredResource>.FullName
    exportOnly.EntryPoint.Compilation.EntryPoint <- None
    exportOnly.EntryPoint.Compilation.AddJavaScriptExport(ExportByName "Exported")
    match resolver.Wrap(fun () -> PerTypeResources.generate logger (fun _ _ -> ()) session exportOnly) with
    | Error [UnsupportedConfiguration _] -> ()
    | result -> failwithf "The export-only entry project was not rejected: %A" result
    let cases =
        Array.append selectionCases
            [| "ChangedModuleExecutes"; "BootstrapPrecedesEntry"; "FreshSourceAndMap"; "FreshEntrySourceMap"; "NoStaleLibraryOverwrite"; "FreshWorkerPlacement"; "BinaryResourceBytes"; "SeparateExportsModule"; "PreserveEditableStaticScript"; "ImmutableScriptsMapsSourcesWorkers"; "SessionCacheIsImmutable"; "NormalHeaderCssScriptFidelity"; "ChangedResourceContract"; "RejectInvalidPaths"; "RejectCaseInsensitiveCollision"; "RejectSourceLibraryEntryPoint"; "RejectExportOnlyEntryPoint" |]
    File.WriteAllText(Path.Combine(directory, "result.json"), JsonSerializer.Serialize {| status = "passed"; cases = cases |})
    0
