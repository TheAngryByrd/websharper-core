module PerTypeResources

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools

module M = WebSharper.Core.Metadata
type O = WebSharper.Core.JavaScript.Output

type DependencyOutputOptions =
    {
        SourceMap: bool
        TypeScript: bool
        TypeScriptDeclaration: bool
    }

module DependencyOutputOptions =
    let ofConfigurations (source: WsConfig) (entry: WsConfig) =
        {
            SourceMap = source.SourceMap || entry.SourceMap
            TypeScript = source.TypeScriptOutput || entry.TypeScriptOutput
            TypeScriptDeclaration = source.TypeScriptDeclaration || entry.TypeScriptDeclaration
        }

type ReferenceInputs =
    {
        Assemblies: FrontEnd.Assembly list
        Metadata: (string * M.Info) list
        EditableAssemblyName: string
        OutputOptions: DependencyOutputOptions
    }

type SourceInputs =
    {
        Config: WsConfig
        Compilation: Compilation
        Resources: FrontEnd.GeneratedResources
        WorkerScripts: (string * string) list
    }

type EntryPointInputs =
    {
        Config: WsConfig
        Compilation: Compilation
        CurrentMetadata: M.Info
    }

type Request =
    {
        Source: SourceInputs
        EntryPoint: EntryPointInputs
    }

type Output =
    {
        Files: (string * byte[])[]
        OrderedEntryModules: string list
        HeaderHtmlPath: string
        HeaderJavaScriptPath: string
        StyleSheetPath: string
        ResourceContractFingerprint: string
    }

type Error =
    | UnsupportedConfiguration of string
    | ResourceFailure of string
    | CompilationFailure of string

type private OutputPath = OutputPath of string

type Session =
    private
        {
            Inputs: ReferenceInputs
            Files: (OutputPath * byte[])[]
        }

exception private GenerationFailure of Error

let private fail message = raise (GenerationFailure(ResourceFailure message))
let private unsupported message = raise (GenerationFailure(UnsupportedConfiguration message))

let private relativePath (value: string) =
    if String.IsNullOrWhiteSpace value || value.Contains '\\' || value.Contains ':' || Path.IsPathRooted value then
        fail $"The resource path '{value}' is not an output-relative path."
    let parts = value.Split('/')
    if parts |> Array.exists (fun part -> String.IsNullOrWhiteSpace part || part = "." || part = ".." || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) then
        fail $"The resource path '{value}' contains an invalid segment."
    OutputPath value

let private scriptsRoot = "modules/Scripts/WebSharper"
let private contentRoot = "modules/Content/WebSharper"
let private pathValue (OutputPath value) = value
let private pathComparer =
    { new IEqualityComparer<OutputPath> with
        member _.Equals(OutputPath left, OutputPath right) = StringComparer.OrdinalIgnoreCase.Equals(left, right)
        member _.GetHashCode(OutputPath value) = StringComparer.OrdinalIgnoreCase.GetHashCode value }

let private scriptPath assemblyName (name: string) =
    relativePath assemblyName |> ignore
    if name.StartsWith("../workers/", StringComparison.Ordinal) then
        relativePath (scriptsRoot + "/workers/" + name.Substring("../workers/".Length))
    elif name.StartsWith(WebSharper.Constants.EmbeddedResources.EMBEDDED_SOURCES, StringComparison.Ordinal) then
        relativePath (scriptsRoot + "/Source/" + name.Substring(WebSharper.Constants.EmbeddedResources.EMBEDDED_SOURCES.Length))
    else
        relativePath (scriptsRoot + "/" + assemblyName + "/" + name)

let private contentPath assemblyName name =
    relativePath assemblyName |> ignore
    relativePath (contentRoot + "/" + assemblyName + "/" + name)

let private addFile (files: Dictionary<OutputPath, byte[]>) path (bytes: byte[]) =
    match files.TryGetValue path with
    | true, previous when previous = bytes -> ()
    | true, _ -> fail $"Two resources have different content at '{pathValue path}'."
    | false, _ -> files.Add(path, bytes)

let private textBytes (text: string) = Encoding.UTF8.GetBytes text

let private withMap (maps: Set<string>) (name: string) (text: string) =
    if maps.Contains(name + ".map") && not (text.Contains("//# sourceMappingURL=", StringComparison.Ordinal)) then
        text + "\n//# sourceMappingURL=" + Path.GetFileName(name) + ".map"
    else text

let private protect action =
    try Ok (action()) with
    | GenerationFailure error -> Error [error]
    | error -> Error [ResourceFailure error.Message]

let createSession inputs =
    protect (fun () ->
        relativePath inputs.EditableAssemblyName |> ignore
        if inputs.Metadata |> List.filter (fun (name, _) -> name = inputs.EditableAssemblyName) |> List.length <> 1 then
            unsupported "The references must contain exactly one metadata entry for the editable assembly."
        if inputs.Assemblies |> List.map _.Name |> Set.ofList |> Set.count <> inputs.Assemblies.Length then
            unsupported "Reference assembly names must be unique."
        if inputs.Metadata |> List.map fst |> Set.ofList |> Set.count <> inputs.Metadata.Length then
            unsupported "Reference metadata names must be unique."
        let scriptOutputs =
            [
                O.JavaScript
                if inputs.OutputOptions.TypeScript then O.TypeScript
                if inputs.OutputOptions.TypeScriptDeclaration then O.TypeScriptDeclaration
            ]
        let mapOutputs =
            [
                if inputs.OutputOptions.SourceMap then
                    O.JavaScript
                    if inputs.OutputOptions.TypeScript then O.TypeScript
            ]
        let files = Dictionary<OutputPath, byte[]>(pathComparer)
        for assembly in inputs.Assemblies do
            let editable = assembly.Name = inputs.EditableAssemblyName
            let staticScripts = assembly.GetResScripts() |> Seq.toArray
            for resource in staticScripts do
                if not (editable && resource.FileName.StartsWith("../workers/", StringComparison.Ordinal)) then
                    addFile files (scriptPath assembly.Name resource.FileName) (resource.GetContentData())
            for resource in assembly.GetContents() do
                addFile files (contentPath assembly.Name resource.FileName) (resource.GetContentData())
            if not editable then
                let mapFiles =
                    [| for output in mapOutputs do yield! assembly.GetMapFiles output |]
                    |> Array.filter (fun resource -> resource.FileName.EndsWith(".map", StringComparison.Ordinal))
                let maps = mapFiles |> Seq.map _.FileName |> Set.ofSeq
                let staticNames = staticScripts |> Seq.map _.FileName |> Set.ofSeq
                for output in scriptOutputs do
                    for resource in assembly.GetScripts output do
                        if not (staticNames.Contains resource.FileName) && resource.IsScript then
                            let text = withMap maps resource.FileName resource.Content
                            addFile files (scriptPath assembly.Name resource.FileName) (textBytes text)
                for resource in mapFiles do
                    addFile files (scriptPath assembly.Name resource.FileName) (resource.GetContentData())
                if inputs.OutputOptions.SourceMap then
                    for resource in assembly.GetSources() do
                        if resource.EmbeddedFileName.StartsWith(WebSharper.Constants.EmbeddedResources.EMBEDDED_SOURCES, StringComparison.Ordinal) then
                            addFile files (scriptPath assembly.Name resource.EmbeddedFileName) (resource.GetContentData())
        { Inputs = inputs; Files = files |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toArray })

let private mergeMetadata metadata =
    if List.isEmpty metadata then M.Info.Empty else M.Info.UnionWithoutDependencies metadata

let private writeProgram statements =
    let program, jsx =
        JavaScriptPackager.transformProgramWithJSX O.JavaScript WebSharper.Core.JavaScript.Readable statements
    let text, _, _ =
        JavaScriptPackager.programToString WebSharper.Core.JavaScript.Readable WebSharper.Core.JavaScript.Writer.CodeWriter program jsx
    text

let private completeEntrySources assemblyName (compilation: Compilation) (resources: FrontEnd.GeneratedResources) =
    let sources = Dictionary<string, string>(StringComparer.Ordinal)
    for name, content in resources.Sources do sources.Add(name, content)
    let entryFiles = HashSet<string>(StringComparer.Ordinal)
    let visitor =
        { new WebSharper.Core.AST.Visitor() with
            override this.VisitExprSourcePos(position, expression) =
                entryFiles.Add position.FileName |> ignore
                this.VisitExpression expression
            override this.VisitStatementSourcePos(position, statement) =
                entryFiles.Add position.FileName |> ignore
                this.VisitStatement statement }
    compilation.EntryPoint |> Option.iter visitor.VisitStatement
    for _, content in resources.MapFiles do
        use document = JsonDocument.Parse content
        for source in document.RootElement.GetProperty("sources").EnumerateArray() do
            let name = source.GetString()
            if not (sources.ContainsKey name) then
                let candidates =
                    entryFiles
                    |> Seq.filter (fun path -> assemblyName + "/" + Path.GetFileName path = name && File.Exists path)
                    |> Seq.toArray
                match candidates with
                | [| path |] -> sources.Add(name, File.ReadAllText path)
                | _ -> fail $"The entry source map refers to unavailable or ambiguous source '{name}'."
    { resources with Sources = sources |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toArray }

let generate (logger: LoggerBase) observeStage session request =
    protect (fun () ->
        let timed name action =
            let timer = Stopwatch.StartNew()
            try action() finally observeStage name timer.Elapsed
        let source = request.Source
        let entry = request.EntryPoint
        if source.Compilation.AssemblyName <> session.Inputs.EditableAssemblyName then
            unsupported "The editable assembly does not match the session."
        if source.Config.ProjectType.IsSome || source.Config.DeadCodeElimination = Some true then
            unsupported "Per-type output requires a library source project with dead-code elimination disabled."
        if source.Compilation.EntryPoint.IsSome then
            unsupported "Per-type output does not support an entry point in the source library."
        if entry.Config.ProjectType <> Some BundleOnly then
            unsupported "Per-type output requires a BundleOnly entry project."
        if entry.Compilation.EntryPoint.IsNone then
            unsupported "Per-type output requires an entry point. Export-only projects require the normal bundle path."
        if source.Compilation.AssemblyName = entry.Compilation.AssemblyName then
            unsupported "The source and entry projects must have different assembly names."
        let referenceMetadata =
            session.Inputs.Metadata
            |> List.map (fun (name, metadata) -> if name = session.Inputs.EditableAssemblyName then source.Resources.Metadata else metadata)
        let entryResources =
            timed "entry.resources" (fun () ->
                FrontEnd.CreateResources
                    {
                        Logger = logger
                        Compilation = Some entry.Compilation
                        CurrentMetadata = entry.CurrentMetadata
                        SourceMap = entry.Config.SourceMap
                        TypeScriptDeclaration = entry.Config.TypeScriptDeclaration
                        TypeScript = entry.Config.TypeScriptOutput
                        DeadCodeElimination = false
                        AnalyzeClosures = entry.Config.AnalyzeClosures
                        Mode = FrontEnd.CreateResourcesMode.Library (mergeMetadata referenceMetadata)
                    }
                    (FrontEnd.CreateResourcesFor.AssemblyName entry.Compilation.AssemblyName)
                |> completeEntrySources entry.Compilation.AssemblyName entry.Compilation)
        let overlay: Bundling.ResourceOverlay =
            { Sources = source.Resources.Sources; ExtraBundleScripts = Map.ofList source.WorkerScripts }
        let overlays = Map.ofList [session.Inputs.EditableAssemblyName, overlay]
        let entryWorkers =
            timed "entry.workers" (fun () ->
                Bundling.AddExtraBundlesWithResourceOverlays overlays entry.Config logger referenceMetadata entryResources.Metadata
                    session.Inputs.Assemblies entry.Compilation (Choice1Of2 entry.Compilation.AssemblyName)
                |> List.map (fun (name, content) -> name, content.Text))
        let bootstrap =
            timed "headers" (fun () ->
                Bundling.CreateResourceBootstrapWithResourceOverlays overlays entry.Config logger referenceMetadata entryResources.Metadata
                    entry.Compilation session.Inputs.Assemblies)
        let files = Dictionary<OutputPath, byte[]>(pathComparer)
        timed "files" (fun () ->
            for path, bytes in session.Files do addFile files path (Array.copy bytes)
            let addGenerated assemblyName (resources: FrontEnd.GeneratedResources) workers =
                let maps = resources.MapFiles |> Array.map fst |> Set.ofArray
                for name, content in resources.AllTextFiles do
                    let content = withMap maps name content
                    addFile files (scriptPath assemblyName name) (textBytes content)
                for name, content in workers do
                    addFile files (scriptPath assemblyName name) (textBytes content)
            addGenerated source.Compilation.AssemblyName source.Resources source.WorkerScripts
            addGenerated entry.Compilation.AssemblyName entryResources entryWorkers
            let exports = JavaScriptPackager.packageLibraryBundle entryResources.Metadata entry.Compilation.JavaScriptExports O.JavaScript
            addFile files (scriptPath entry.Compilation.AssemblyName "index.js") (textBytes (writeProgram exports)))
        let prefix = scriptsRoot + "/" + entry.Compilation.AssemblyName
        let headerPath = relativePath (prefix + ".head.html")
        let headScriptPath = relativePath (prefix + ".head.js")
        let stylePath = relativePath (prefix + ".css")
        let bootstrapPath = relativePath (prefix + ".init.js")
        let contentText = Option.map (fun (content: Content) -> content.Text) >> Option.defaultValue ""
        let html = contentText bootstrap.HeadHtml
        let headJavaScript = contentText bootstrap.HeadJs
        let css = contentText bootstrap.Css
        let initialization = bootstrap.Js.Text
        addFile files headerPath (textBytes html)
        addFile files headScriptPath (textBytes headJavaScript)
        addFile files stylePath (textBytes css)
        addFile files bootstrapPath (textBytes initialization)
        for assemblyName, scripts in bootstrap.Imports.Value do
            for name in scripts do
                let path = scriptPath assemblyName name
                if not (files.ContainsKey path) then
                    fail $"The required script '{pathValue path}' is not available."
        let compilationErrors = source.Compilation.Errors @ entry.Compilation.Errors
        if not (List.isEmpty compilationErrors) then
            raise (GenerationFailure(CompilationFailure (compilationErrors |> List.map (snd >> string) |> String.concat "\n")))
        let entries =
            [
                yield pathValue bootstrapPath
                for fileName, _ in entryResources.JSFiles do
                    if fileName = "$EntryPoint.js" || fileName = "$EntryPoint.jsx" then
                        yield scriptPath entry.Compilation.AssemblyName fileName |> pathValue
            ]
        if entries.Length <> 2 then
            unsupported "The entry project did not produce exactly one entry module."
        use fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        for text in [html; headJavaScript; css; initialization] do
            let bytes = textBytes text
            fingerprint.AppendData(BitConverter.GetBytes bytes.Length)
            fingerprint.AppendData bytes
        {
            Files = files |> Seq.map (fun pair -> pathValue pair.Key, pair.Value) |> Seq.sortBy fst |> Seq.toArray
            OrderedEntryModules = entries
            HeaderHtmlPath = pathValue headerPath
            HeaderJavaScriptPath = pathValue headScriptPath
            StyleSheetPath = pathValue stylePath
            ResourceContractFingerprint = Convert.ToHexString(fingerprint.GetHashAndReset())
        })
