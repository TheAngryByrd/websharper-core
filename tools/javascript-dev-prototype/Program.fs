module JavaScriptDevPrototype

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools
open WebSharper.Compiler.FSharp
open WebSharper.Compiler.FSharp.Compile
open WebSharper.Compiler.FSharp.ErrorPrinting

type CaptureLogger() =
    inherit LoggerBase()
    let messages = ResizeArray<string>()
    override _.Out message = messages.Add message
    override _.Error message = messages.Add message
    member _.Messages = messages.ToArray()
    member _.Clear() = messages.Clear()

type Diagnostic =
    {
        stage: string
        severity: string
        message: string
        file: string
        startLine: int
        startColumn: int
        endLine: int
        endColumn: int
    }

type PublishedFile =
    {
        path: string
        sha256: string
        bytes: int
        changed: bool
    }

type Overlay = { Path: string; Text: string }
type Request = { Id: string; Overlay: Overlay option }
[<RequireQualifiedAccess>]
type BundleMode = Monolithic | PerType | PerTypePacked

[<RequireQualifiedAccess>]
type RawBodyCacheMode = Disabled | UnchangedPrefix

type BundleOptions = { Project: string; ArgumentsJson: string; Mode: BundleMode }
type Options = { Project: string; ArgumentsJson: string; Output: string; Bundle: BundleOptions option; RawBodyCache: RawBodyCacheMode }

type OutputDescriptor =
    {
        mode: string
        root: string
        entryModulePath: string
        orderedEntryModules: string[]
        headerHtmlPath: string
        headerJavaScriptPath: string
        styleSheetPath: string
        resourceContractFingerprint: string
    }

type PackedOutputDescriptor =
    {
        version: int
        path: string
        sha256: string
        bytes: int
    }

type ProjectContext =
    {
        Config: WsConfig
        WarnSettings: WarnSettings
        AssemblyName: string
        Resolver: AssemblyResolver
        References: FrontEnd.Assembly list
        ReferenceMetadata: (string * WebSharper.Core.Metadata.Info) list
        Invalidate: Overlay option -> string[]
        SourceProfiles: unit -> Map<string, SourceAttributeGate.Profile>
        SourceSnapshots: unit -> RawBodyCache.SourceSnapshot list
        VerifySources: unit -> unit
        Check: unit -> FSharpCheckProjectResults
    }

type CompatibilityBaseline =
    {
        Signature: string
        SourceProfiles: Map<string, SourceAttributeGate.Profile>
    }

exception FullBuildRequired of string

type BundleSession =
    | MonolithicBundle of ProjectContext
    | PerTypeBundle of ProjectContext * PerTypeResources.Session

let pathComparer =
    if OperatingSystem.IsWindows() then StringComparer.OrdinalIgnoreCase
    else StringComparer.Ordinal

let canonicalPath (path: string) = Path.GetFullPath path

let requiredString (name: string) (element: JsonElement) =
    let value = element.GetProperty(name).GetString()
    if isNull value then invalidArg name $"'{name}' must be a string."
    value

let parseOptions (arguments: string[]) =
    let values = Dictionary<string, string>(StringComparer.Ordinal)
    if arguments.Length % 2 <> 0 then
        invalidArg "arguments" "Each command option requires a value."
    for index in 0 .. 2 .. arguments.Length - 1 do
        let name = arguments[index]
        if not ([| "--project"; "--arguments-json"; "--output"; "--bundle-project"; "--bundle-arguments-json"; "--output-mode"; "--raw-body-cache" |] |> Array.contains name) then
            invalidArg "arguments" $"Unknown option '{name}'."
        if not (values.TryAdd(name, arguments[index + 1])) then
            invalidArg "arguments" $"Duplicate option '{name}'."
    for name in [| "--project"; "--arguments-json"; "--output" |] do
        if not (values.ContainsKey name) then invalidArg "arguments" $"The required option '{name}' is missing."
    let mode =
        match values.TryGetValue "--output-mode" with
        | false, _ -> BundleMode.Monolithic
        | true, "monolithic" -> BundleMode.Monolithic
        | true, "per-type" -> BundleMode.PerType
        | true, "per-type-packed" -> BundleMode.PerTypePacked
        | _ -> invalidArg "--output-mode" "The output mode must be 'monolithic', 'per-type', or 'per-type-packed'."
    let rawBodyCache =
        match values.TryGetValue "--raw-body-cache" with
        | false, _ | true, "off" -> RawBodyCacheMode.Disabled
        | true, "unchanged-prefix" -> RawBodyCacheMode.UnchangedPrefix
        | _ -> invalidArg "--raw-body-cache" "The raw-body cache mode must be 'off' or 'unchanged-prefix'."
    let project = values["--project"]
    if not (Path.IsPathFullyQualified project) || not (File.Exists project) then
        invalidArg "--project" "The project must be an existing absolute path."
    let capture = canonicalPath values["--arguments-json"]
    if not (File.Exists capture) then invalidArg "--arguments-json" "The argument capture does not exist."
    let bundle =
        match values.TryGetValue "--bundle-project", values.TryGetValue "--bundle-arguments-json" with
        | (false, _), (false, _) when not (values.ContainsKey "--output-mode") -> None
        | (true, project), (true, capture) when Path.IsPathFullyQualified project && File.Exists project && File.Exists capture ->
            Some { Project = canonicalPath project; ArgumentsJson = canonicalPath capture; Mode = mode }
        | _ -> invalidArg "arguments" "Both bundle options must name existing files. The bundle project path must be absolute."
    {
        Project = canonicalPath project
        ArgumentsJson = capture
        Output = canonicalPath values["--output"]
        Bundle = bundle
        RawBodyCache = rawBodyCache
    }

let parseRequest (line: string) =
    use document = JsonDocument.Parse line
    let root = document.RootElement
    let id = requiredString "id" root
    if String.IsNullOrWhiteSpace id then invalidArg "id" "The request ID must not be empty."
    if requiredString "operation" root <> "compile" then
        invalidArg "operation" "The supported operation is 'compile'."
    let mutable overlay = Unchecked.defaultof<JsonElement>
    let input =
        if root.TryGetProperty("overlay", &overlay) && overlay.ValueKind <> JsonValueKind.Null then
            let path = requiredString "path" overlay
            if not (Path.IsPathFullyQualified path) then invalidArg "overlay.path" "The overlay path must be absolute."
            Some { Path = canonicalPath path; Text = requiredString "text" overlay }
        else None
    { Id = id; Overlay = input }

let fileStamp path =
    let file = FileInfo path
    if file.Exists then Some (file.Length, file.LastWriteTimeUtc.Ticks)
    else None

let globalError stage message =
    {
        stage = stage
        severity = "error"
        message = message
        file = ""
        startLine = 0
        startColumn = 0
        endLine = 0
        endColumn = 0
    }

let fsharpDiagnostic (settings: WarnSettings) (diagnostic: FSharpDiagnostic) =
    let number = diagnostic.ErrorNumber
    let isError = diagnostic.Severity = FSharpDiagnosticSeverity.Error || settings.WarnAsError.Contains number
    let isSuppressed =
        not isError &&
            (settings.NoWarn.Contains number || (settings.WarnLevel < 5 && Set.contains number (set [ 21; 22; 52; 45; 1178 ])))
    if isSuppressed then None
    else Some {
        stage = "fsharp"
        severity =
            if isError || (settings.AllWarnAsError && not (settings.DontWarnAsError.Contains number)) then "error"
            else string diagnostic.Severity |> fun value -> value.ToLowerInvariant()
        message = diagnostic.Message
        file = diagnostic.FileName
        startLine = diagnostic.StartLine
        startColumn = diagnostic.StartColumn
        endLine = diagnostic.EndLine
        endColumn = diagnostic.EndColumn
    }

let webSharperDiagnostic severity (position: WebSharper.Core.AST.SourcePos option) message =
    let diagnostic = { globalError "websharper" message with severity = severity }
    match position with
    | None -> diagnostic
    | Some position ->
        {
            diagnostic with
                file = position.FileName
                startLine = fst position.Start
                startColumn = snd position.Start
                endLine = fst position.End
                endColumn = snd position.End
        }

let hashBytes (bytes: byte[]) = SHA256.HashData bytes |> Convert.ToHexString

let generatedPath output (name: string) =
    if String.IsNullOrWhiteSpace name || Path.IsPathRooted name then
        invalidOp $"The generated path '{name}' is not relative."
    let normalized = name.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)
    let segments = normalized.Split Path.DirectorySeparatorChar
    if segments |> Array.exists (fun segment -> segment = ".." || segment = "." || segment = "") then
        invalidOp $"The generated path '{name}' is not safe."
    let path = canonicalPath (Path.Combine(output, normalized))
    let relative = Path.GetRelativePath(output, path)
    if Path.IsPathRooted relative || relative.StartsWith("..", StringComparison.Ordinal) then
        invalidOp $"The generated path '{name}' leaves the output directory."
    path

let resourcePath output assemblyName (name: string) =
    if String.IsNullOrWhiteSpace name || Path.IsPathRooted name then
        invalidOp $"The generated resource path '{name}' is not relative."
    let root = Path.Combine(output, "resources")
    let resourceBase = Path.Combine(root, assemblyName)
    let normalized = name.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)
    let path = canonicalPath (Path.Combine(resourceBase, normalized))
    let relative = Path.GetRelativePath(root, path)
    if Path.IsPathRooted relative || relative = ".." || relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal) then
        invalidOp $"The generated resource path '{name}' leaves the resources directory."
    Path.GetRelativePath(output, path).Replace('\\', '/')

let preparePublisher options =
    let manifestPath = Path.Combine(options.Output, ".javascript-dev-prototype.json")
    let owned = HashSet<string>(pathComparer)
    if Directory.Exists options.Output then
        if File.Exists manifestPath then
            use document = JsonDocument.Parse(File.ReadAllText manifestPath)
            if not (pathComparer.Equals(requiredString "project" document.RootElement, options.Project)) then
                invalidArg "--output" "The output directory belongs to a different project."
            for file in document.RootElement.GetProperty("files").EnumerateArray() do
                let name = file.GetString()
                generatedPath options.Output name |> ignore
                owned.Add name |> ignore
        elif Directory.EnumerateFileSystemEntries(options.Output) |> Seq.isEmpty |> not then
            invalidArg "--output" "The output directory must be empty or owned by this prototype."
    else
        Directory.CreateDirectory options.Output |> ignore
    fun (resources: (string * byte[])[]) ->
        let next = HashSet<string>(pathComparer)
        let nextPaths = HashSet<string>(pathComparer)
        let prepared =
            resources
            |> Array.map (fun (name, content) ->
                let path = generatedPath options.Output name
                if pathComparer.Equals(path, manifestPath) || not (next.Add name) || not (nextPaths.Add path) then
                    invalidOp $"The generated path '{name}' occurs more than once or is reserved."
                if File.Exists path && not (owned.Contains name) then
                    invalidOp $"The generated path '{name}' is not owned by this prototype."
                let sha = hashBytes content
                let changed = not (File.Exists path) || hashBytes (File.ReadAllBytes path) <> sha
                path, content, { path = name; sha256 = sha; bytes = content.Length; changed = changed })
        let removed = owned |> Seq.filter (next.Contains >> not) |> Seq.toArray
        let manifest =
            JsonSerializer.Serialize {| project = options.Project; files = next |> Seq.sort |> Seq.toArray |}
            |> Encoding.UTF8.GetBytes
        let changes =
            [|
                for path, content, report in prepared do
                    if report.changed then yield path, Some content
                for name in removed do yield generatedPath options.Output name, None
                if not (File.Exists manifestPath) || hashBytes (File.ReadAllBytes manifestPath) <> hashBytes manifest then
                    yield manifestPath, Some manifest
            |]
        let snapshots =
            changes
            |> Array.map (fun (path, _) -> path, if File.Exists path then Some (File.ReadAllBytes path) else None)
        let apply (path: string, content: byte[] option) =
            match content with
            | Some bytes ->
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                File.WriteAllBytes(path, bytes)
            | None when File.Exists path -> File.Delete path
            | None -> ()
        try
            for change in changes do apply change
        with error ->
            let rollbackErrors = ResizeArray<string>()
            for snapshot in snapshots |> Array.rev do
                try apply snapshot
                with rollbackError -> rollbackErrors.Add rollbackError.Message
            if rollbackErrors.Count > 0 then
                invalidOp (error.Message + " Publication rollback also failed: " + String.concat " | " rollbackErrors)
            reraise()
        owned.Clear()
        for name in next do owned.Add name |> ignore
        prepared |> Array.map (fun (_, _, report) -> report), removed

let preparePackedPublisher (publish: (string * byte[])[] -> PublishedFile[] * string[]) =
    let mutable acceptedHashes = Map.empty<string, string>
    fun pack ->
        let manifest = PackedOutput.files pack
        let nextHashes = manifest |> List.map (fun file -> file.path, file.sha256) |> Map.ofList
        let files =
            manifest
            |> List.map (fun file ->
                { path = file.path
                  sha256 = file.sha256
                  bytes = file.bytes
                  changed = Map.tryFind file.path acceptedHashes <> Some file.sha256 })
            |> List.toArray
        let removed =
            acceptedHashes
            |> Map.keys
            |> Seq.filter (fun path -> not (Map.containsKey path nextHashes))
            |> Seq.toArray
            |> Array.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
        let physical, _ = publish [| "bundle/modules.wsassets", PackedOutput.content pack |]
        let published = Array.exactlyOne physical
        let descriptor =
            { version = 1; path = published.path; sha256 = published.sha256; bytes = published.bytes }
        acceptedHashes <- nextHashes
        files, removed, descriptor

let loadProject (project: string) (argumentsJson: string) bundleOnly (logger: CaptureLogger) =
    let projectDirectory = Path.GetDirectoryName project
    Directory.SetCurrentDirectory projectDirectory
    use argumentsDocument = JsonDocument.Parse(File.ReadAllText argumentsJson)
    let capturedArguments =
        argumentsDocument.RootElement.GetProperty("Items").GetProperty("FscCommandLineArgs").EnumerateArray()
        |> Seq.map (requiredString "Identity")
        |> Seq.toArray
    let mutable capturedProperties = Unchecked.defaultof<JsonElement>
    let hasProperties = argumentsDocument.RootElement.TryGetProperty("Properties", &capturedProperties)
    let property (name: string) =
        let mutable value = Unchecked.defaultof<JsonElement>
        if hasProperties && capturedProperties.TryGetProperty(name, &value) then value.GetString()
        else ""
    let isTrue name =
        match Boolean.TryParse(property name) with
        | true, value -> value
        | _ -> false
    let webSharperArguments =
        [|
            for name, prefix in [|
                "WebSharperProject", "--ws:"
                "Configuration", "--configuration:"
                "WebProjectOutputDir", "--wsoutput:"
                "WebSharperBundleOutputDir", "--wsoutput:"
                "WebSharperHtmlDirectory", "--wsoutput:"
            |] do
                let value = property name
                if not (String.IsNullOrEmpty value) then yield prefix + value
            yield "--project:" + project
            match Boolean.TryParse(property "WebSharperDeadCodeElimination") with
            | true, value -> yield if value then "--dce+" else "--dce-"
            | _ -> ()
            if isTrue "WebSharperDownloadResources" then yield "--dlres"
            for name, prefix in [|
                "WebSharperAnalyzeClosures", "--closures:"
                "WebSharperJsOutput", "--jsoutput:"
                "WebSharperMinJsOutput", "--minjsoutput:"
                "WebSharperTimingLog", "--wstimings:"
            |] do
                let value = property name
                if not (String.IsNullOrEmpty value) then yield prefix + value
            for name, argument in [|
                "WebSharperSourceMap", "--jsmap"
                "WebSharperTypeScriptDeclaration", "--dts"
                "WebSharperTypeScriptOutput", "--ts"
                "WebSharperErrorsAsWarnings", "--wswarnonly"
                "WebSharperStandalone", "--standalone"
            |] do
                if isTrue name then yield argument
            let configFile = property "WebSharperConfigFile"
            if not (String.IsNullOrEmpty configFile) then yield "--wsconfig:" + configFile
        |]
    let compilerArguments = Array.append capturedArguments webSharperArguments
    let config, warnSettings =
        match ParseOptions compilerArguments logger with
        | ParsedOptions (config, warnSettings) -> config, warnSettings
        | HelpOrCommand _ -> invalidOp "The argument capture did not contain a compiler configuration."
    if bundleOnly then
        if config.ProjectType <> Some BundleOnly then invalidOp "The bundle project must use BundleOnly."
    else
        match config.ProjectType with
        | Some (WIG | BundleOnly | Proxy) -> invalidOp "The source project must not use WIG, BundleOnly, or Proxy."
        | _ -> ()
    if isNull config.AssemblyFile then invalidOp "The argument capture has no assembly output path."
    let config = { config with AssemblyFile = canonicalPath config.AssemblyFile; References = config.References |> Array.map canonicalPath }
    let assemblyName = Path.GetFileNameWithoutExtension config.AssemblyFile
    let effectiveArguments =
        let arguments = config.CompilerArgs
        let arguments =
            if arguments.Length > 0 && arguments[0] = "fsc.exe" then arguments[1..]
            else arguments
        if config.UseJavaScriptSymbol = Some true && not (Array.contains "--define:JAVASCRIPT" arguments) then
            Array.append arguments [| "--define:JAVASCRIPT" |]
        else arguments
    let mutable sourceTexts = Dictionary<string, string>(pathComparer)
    let documentSource =
        DocumentSource.Custom(fun path -> async {
            let path = Path.GetFullPath(path, projectDirectory)
            match sourceTexts.TryGetValue path with
            | true, text -> return Some (SourceText.ofString text)
            | _ ->
                return raise (FullBuildRequired $"The compiler requested source '{path}' outside the captured project. Run a full build and restart the prototype.")
        })
    let checker = FSharpChecker.Create(keepAssemblyContents = true, documentSource = documentSource)
    let projectOptions = checker.GetProjectOptionsFromCommandLineArgs(project, effectiveArguments)
    let parsingOptions, _ = checker.GetParsingOptionsFromProjectOptions projectOptions
    let conditionalDefines = FSharp.Compiler.CompilerEnvironment.GetConditionalDefinesForEditing parsingOptions
    let sources = Dictionary<string, string>(pathComparer)
    let sourceStamps = Dictionary<string, (int64 * int64) option>(pathComparer)
    for source in parsingOptions.SourceFiles do
        let path = canonicalPath source
        sources.Add(path, source)
        sourceStamps.Add(path, fileStamp path)
    let profileCache = Dictionary<string, string * SourceAttributeGate.Profile>(pathComparer)
    let mutable sourceProfiles = Map.empty
    let captureSources overlay =
        let texts = Dictionary<string, string>(pathComparer)
        let profiles = ResizeArray<string * SourceAttributeGate.Profile>()
        for KeyValue(path, _) in sources do
            let text =
                match overlay with
                | Some replacement when pathComparer.Equals(path, replacement.Path) -> replacement.Text
                | _ -> File.ReadAllText path
            let profile =
                match profileCache.TryGetValue path with
                | true, (previous, profile) when previous = text -> profile
                | _ ->
                    match SourceAttributeGate.captureWithOptions parsingOptions.LangVersionText parsingOptions.StrictIndentation
                              conditionalDefines path text with
                    | Ok profile ->
                        profileCache[path] <- text, profile
                        profile
                    | Error message -> raise (FullBuildRequired message)
            texts.Add(path, text)
            profiles.Add(path, profile)
        texts, Map.ofSeq profiles
    let initialTexts, initialProfiles = captureSources None
    sourceTexts <- initialTexts
    sourceProfiles <- initialProfiles
    let immutableInputs =
        Array.concat [|
            [|
                project
                argumentsJson
                Path.Combine(projectDirectory, "wsconfig.json")
                Path.Combine(projectDirectory, "wsconfig." + Path.GetFileNameWithoutExtension project + ".json")
            |]
            compilerArguments
            |> Array.choose (fun argument ->
                if argument.StartsWith("--wsconfig:", StringComparison.Ordinal) then Some (canonicalPath argument[11..])
                else None)
            config.References |> Array.map canonicalPath
        |]
        |> Array.distinct
        |> Array.map (fun path -> path, fileStamp path)
    let resolver = createAssemblyResolver config false
    let loader = FrontEnd.Loader.Create resolver logger.Error
    let references = [ for reference in config.References -> loader.LoadFile(reference, false) ]
    let referenceMetadata =
        references
        |> List.choose (fun reference ->
            match FrontEnd.TryReadFromAssembly WebSharper.Core.Metadata.MetadataOptions.FullMetadata reference with
            | None -> None
            | Some (Ok metadata) -> Some (reference.Name, metadata)
            | Some (Error message) -> invalidOp message)
    let mutable previousOverlay = None
    let invalidate overlay =
        Directory.SetCurrentDirectory projectDirectory
        for path, stamp in immutableInputs do
            if fileStamp path <> stamp then
                raise (FullBuildRequired $"The compiler input '{path}' changed. Run a full build and restart the prototype.")
        match overlay with
        | Some overlay when not (sources.ContainsKey overlay.Path) ->
            invalidArg "overlay.path" "The overlay must replace a source file in the source project."
        | Some _ when config.SourceMap ->
            invalidOp "Source maps require disk source text. Use a disk edit or restart with source maps disabled."
        | _ -> ()
        let changed = HashSet<string>(pathComparer)
        let nextTexts, nextProfiles = captureSources overlay
        for KeyValue(path, _) in sources do
            let stamp = fileStamp path
            if stamp <> sourceStamps[path] || sourceTexts[path] <> nextTexts[path] then
                sourceStamps[path] <- stamp
                changed.Add path |> ignore
        sourceTexts <- nextTexts
        sourceProfiles <- nextProfiles
        previousOverlay <- overlay
        let changedSources = changed |> Seq.sort |> Seq.toArray
        for path in changedSources do
            checker.NotifyFileChanged(sources[path], projectOptions) |> Async.RunSynchronously
        changedSources
    {
        Config = config
        WarnSettings = warnSettings
        AssemblyName = assemblyName
        Resolver = resolver
        References = references
        ReferenceMetadata = referenceMetadata
        Invalidate = invalidate
        SourceProfiles = fun () -> sourceProfiles
        SourceSnapshots = fun () ->
            parsingOptions.SourceFiles
            |> Array.map (fun source ->
                let path = canonicalPath source
                ({ FileName = path
                   ContentHash = sourceTexts[path] |> Encoding.UTF8.GetBytes |> hashBytes } : RawBodyCache.SourceSnapshot))
            |> Array.toList
        VerifySources = fun () ->
            for path, stamp in immutableInputs do
                if fileStamp path <> stamp then
                    raise (FullBuildRequired $"The compiler input '{path}' changed during compilation. Run a full build and restart the prototype.")
            for KeyValue(path, text) in sourceTexts do
                match previousOverlay with
                | Some overlay when pathComparer.Equals(path, overlay.Path) -> ()
                | _ when not (File.Exists path) || File.ReadAllText path <> text ->
                    invalidOp $"The source file '{path}' changed during compilation. Retry the request."
                | _ -> ()
        Check = fun () ->
            Directory.SetCurrentDirectory projectDirectory
            checker.ParseAndCheckProject projectOptions |> Async.RunSynchronously
    }

let mergeMetadata metadata =
    if List.isEmpty metadata then WebSharper.Core.Metadata.Info.Empty
    else WebSharper.Core.Metadata.Info.UnionWithoutDependencies metadata

let resourceMode (context: ProjectContext) metadata =
    let config = context.Config
    let merged = mergeMetadata metadata
    let isSitelet =
        match config.ProjectType with
        | Some Html -> true
        | Some Website | _ when Option.isSome config.OutputDir -> true
        | _ -> false
    if isSitelet then
        if config.ProjectType = Some Html || config.PreBundle then
            FrontEnd.CreateResourcesMode.ProdSitelet(config.RuntimeMetadata, metadata, context.References)
        else FrontEnd.CreateResourcesMode.DebugSitelet(merged, config.RuntimeMetadata, metadata)
    elif config.ProjectType = None then FrontEnd.CreateResourcesMode.Library merged
    else FrontEnd.CreateResourcesMode.Other merged

let hasCompilationErrors (context: ProjectContext) (compilation: Compilation) =
    not (List.isEmpty compilation.Errors) ||
        (not (context.WarnSettings.CheckNoWarn 9002) && context.WarnSettings.CheckWarnAsError 9002 && not (List.isEmpty compilation.Warnings))

let collectCompilationDiagnostics (context: ProjectContext) (compilation: Compilation) =
    [|
        for position, error in compilation.Errors do
            yield webSharperDiagnostic "error" position (string error)
        if not (context.WarnSettings.CheckNoWarn 9002) then
            for position, warning in compilation.Warnings do
                let severity = if context.WarnSettings.CheckWarnAsError 9002 then "error" else "warning"
                yield webSharperDiagnostic severity position (string warning)
    |]

let validateBundlePaths staging (references: FrontEnd.Assembly list) (overlays: Map<string, Bundling.ResourceOverlay>) =
    let validate baseDirectory name =
        if String.IsNullOrWhiteSpace name || Path.IsPathRooted name then invalidOp $"The bundle resource path '{name}' is not relative."
        let path = Path.GetFullPath(Path.Combine(baseDirectory, name.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)))
        let relative = Path.GetRelativePath(staging, path)
        generatedPath staging relative |> ignore
    for reference in references do
        let baseDirectory = Path.Combine(staging, reference.Name)
        for resource in Seq.append (reference.GetResScripts()) (reference.GetContents()) do
            validate baseDirectory resource.FileName
        if not (overlays.ContainsKey reference.Name) then
            for source in reference.GetSources() do
                let name = source.EmbeddedFileName.Replace(WebSharper.Constants.EmbeddedResources.EMBEDDED_SOURCES, "")
                validate (Path.Combine(staging, "Source")) name
    for KeyValue(assemblyName, overlay) in overlays do
        for name, _ in overlay.Sources do validate (Path.Combine(staging, "Source")) name
        for KeyValue(name, _) in overlay.ExtraBundleScripts do validate (Path.Combine(staging, assemblyName)) name

exception CompilationStopped

let compareSourceProfiles baseline current =
    let pairKey (path: string) =
        let path = if path.EndsWith(".fsi", StringComparison.OrdinalIgnoreCase) then path[..path.Length - 2] else path
        if OperatingSystem.IsWindows() then path.ToUpperInvariant() else path
    let groups profiles =
        profiles
        |> Map.toSeq
        |> Seq.groupBy (fst >> pairKey)
        |> Seq.map (fun (key, members) -> key, Map.ofSeq members)
        |> Map.ofSeq
    let baselineGroups = groups baseline
    let currentGroups = groups current
    if (baselineGroups |> Map.keys |> Set.ofSeq) <> (currentGroups |> Map.keys |> Set.ofSeq) then
        raise (FullBuildRequired "The project source membership changed. Run a full build and restart the prototype.")
    for KeyValue(key, members) in currentGroups do
        match SourceAttributeGate.comparePair baselineGroups[key] members with
        | Ok () -> ()
        | Error message -> raise (FullBuildRequired $"{key}: {message}")

let bundleContext = function
    | MonolithicBundle context | PerTypeBundle (context, _) -> context

let perTypeErrorMessage = function
    | PerTypeResources.UnsupportedConfiguration message
    | PerTypeResources.ResourceFailure message
    | PerTypeResources.CompilationFailure message -> message

let preparePerTypeOutput outputDirectory (output: PerTypeResources.Output) =
    let root = "bundle/modules"
    let entryModulePath = root + "/entry.js"
    let descriptorPath = root + "/asset-graph.json"
    let prefixedPath (name: string) =
        if not (name.StartsWith("modules/", StringComparison.Ordinal)) || name.Contains '\\' then
            invalidOp $"The per-type path '{name}' is not below modules/."
        let path = "bundle/" + name
        generatedPath outputDirectory path |> ignore
        path
    let files = output.Files |> Array.map (fun (name, bytes) -> prefixedPath name, bytes)
    let names = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    for name, _ in files do
        if not (names.Add name) then invalidOp $"The per-type path '{name}' occurs more than once."
    let orderedEntries = output.OrderedEntryModules |> List.map prefixedPath |> List.toArray
    let headerHtmlPath = prefixedPath output.HeaderHtmlPath
    let headerJavaScriptPath = prefixedPath output.HeaderJavaScriptPath
    let styleSheetPath = prefixedPath output.StyleSheetPath
    let referencedPaths = Array.append orderedEntries [| headerHtmlPath; headerJavaScriptPath; styleSheetPath |]
    let references = HashSet<string>(StringComparer.OrdinalIgnoreCase)
    for name in referencedPaths do
        if not (names.Contains name) then invalidOp $"The per-type descriptor refers to missing file '{name}'."
        if not (references.Add name) then invalidOp $"The per-type descriptor repeats path '{name}'."
    if orderedEntries.Length <> 2
       || not (orderedEntries[0].EndsWith(".init.js", StringComparison.Ordinal))
       || not ([| "$EntryPoint.js"; "$EntryPoint.jsx" |] |> Array.contains (Path.GetFileName orderedEntries[1])) then
        invalidOp "The per-type entry modules must contain runtime initialization followed by one entry point."
    for name in [| entryModulePath; descriptorPath |] do
        generatedPath outputDirectory name |> ignore
        if not (names.Add name) then invalidOp $"The per-type output already contains reserved file '{name}'."
    let fingerprint =
        {| root = root
           entryModulePath = entryModulePath
           orderedEntryModules = orderedEntries
           headerHtmlPath = headerHtmlPath
           headerJavaScriptPath = headerJavaScriptPath
           styleSheetPath = styleSheetPath
           moduleResourceContractFingerprint = output.ResourceContractFingerprint |}
        |> JsonSerializer.SerializeToUtf8Bytes
        |> hashBytes
        |> fun value -> value.ToLowerInvariant()
    let descriptor =
        {
            mode = "per-type"
            root = root
            entryModulePath = entryModulePath
            orderedEntryModules = orderedEntries
            headerHtmlPath = headerHtmlPath
            headerJavaScriptPath = headerJavaScriptPath
            styleSheetPath = styleSheetPath
            resourceContractFingerprint = fingerprint
        }
    let entryDirectory = generatedPath outputDirectory root
    let imports =
        orderedEntries
        |> Array.map (fun name ->
            let relative = Path.GetRelativePath(entryDirectory, generatedPath outputDirectory name).Replace('\\', '/')
            if relative.IndexOfAny [| '#'; '%'; '!'; '?' |] >= 0 then
                invalidOp $"The entry module path '{name}' contains an unsupported import character. Use an assembly name without '#', '%%', '!', or '?'."
            "import " + JsonSerializer.Serialize("./" + relative) + ";")
        |> String.concat "\n"
    Array.concat [| files; [| entryModulePath, Encoding.UTF8.GetBytes(imports + "\n"); descriptorPath, JsonSerializer.SerializeToUtf8Bytes descriptor |] |], descriptor

let createCompiler options (logger: CaptureLogger) =
    let source = loadProject options.Project options.ArgumentsJson false logger
    let bundle =
        options.Bundle
        |> Option.map (fun target ->
            let context = loadProject target.Project target.ArgumentsJson true logger
            let matches = context.ReferenceMetadata |> List.filter (fun (name, _) -> name = source.AssemblyName)
            if matches.Length <> 1 then
                invalidOp "The BundleOnly project must reference exactly one metadata assembly for the source project."
            match target.Mode with
            | BundleMode.Monolithic -> MonolithicBundle context
            | BundleMode.PerType
            | BundleMode.PerTypePacked ->
                match PerTypeResources.createSession
                          { Assemblies = context.References
                            Metadata = context.ReferenceMetadata
                            EditableAssemblyName = source.AssemblyName
                            OutputOptions = PerTypeResources.DependencyOutputOptions.ofConfigurations source.Config context.Config } with
                | Ok session -> PerTypeBundle (context, session)
                | Error errors -> invalidOp (errors |> List.map perTypeErrorMessage |> String.concat "\n"))
    let publish = preparePublisher options
    let publishPacked =
        match options.Bundle with
        | Some target when target.Mode = BundleMode.PerTypePacked -> Some (preparePackedPublisher publish)
        | _ -> None
    let baselines = Dictionary<string, CompatibilityBaseline>(pathComparer)
    let rawBodyCache =
        match options.RawBodyCache with
        | RawBodyCacheMode.Disabled -> None
        | RawBodyCacheMode.UnchangedPrefix -> Some (RawBodyCache.Session())
    let cacheContext = Guid.NewGuid().ToString("N")
    let mutable acceptedCacheSources: RawBodyCache.SourceSnapshot array = [||]
    let mutable cacheDisabledReason: string option = None
    let cacheReferencePaths = lazy (
        try
            let paths = HashSet<string>(pathComparer)
            let mutable provider = None
            for referencePath in source.Config.References do
                use assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly referencePath
                let hasProvider =
                    assembly.CustomAttributes
                    |> Seq.exists (fun attribute ->
                        attribute.AttributeType.FullName = "Microsoft.FSharp.Core.CompilerServices.TypeProviderAssemblyAttribute")
                if hasProvider then provider <- Some referencePath
                paths.Add(canonicalPath referencePath) |> ignore
            match provider with
            | Some path -> Error $"The reference '{path}' contains a type-provider assembly marker."
            | None -> Ok paths
        with error -> Error $"Reference inspection failed: {error.Message}")
    let checkCacheReferences (checkedProject: FSharpCheckProjectResults) =
        match cacheReferencePaths.Value with
        | Error reason -> Some reason
        | Ok paths ->
            checkedProject.ProjectContext.GetReferencedAssemblies()
            |> Seq.tryPick (fun assembly ->
                match assembly.FileName with
                | Some path when File.Exists path && paths.Contains(canonicalPath path) -> None
                | Some path -> Some $"The effective F# reference '{path}' is outside the verified reference set."
                | None -> Some $"The effective F# reference '{assembly.SimpleName}' has no verifiable file path.")
    let mutable resourceContractBaseline = None
    let stagingRoot = Path.Combine(options.Output, ".bundle-staging")
    fun request ->
        let total = Stopwatch.StartNew()
        let timings = Dictionary<string, float>()
        let detailTimingKeys = HashSet<string>(StringComparer.Ordinal)
        let diagnostics = ResizeArray<Diagnostic>()
        let mutable files = [||]
        let mutable removed = [||]
        let mutable status = "failed"
        let mutable publishedDescriptor = None
        let mutable publishedPackedDescriptor = None
        let mutable currentStage = "input"
        let changedSources = ResizeArray<string>()
        let compilations = ResizeArray<ProjectContext * Compilation>()
        let signatures = ResizeArray<string * CompatibilityBaseline>()
        let mutable staging = None
        let mutable cacheAttempt: RawBodyCache.Attempt option = None
        let mutable cacheSources: RawBodyCache.SourceSnapshot array = [||]
        logger.Clear()
        let timed name action =
            currentStage <- name
            let timer = Stopwatch.StartNew()
            try action()
            finally timings[name] <- timer.Elapsed.TotalMilliseconds
        let observeDetail prefix name (elapsed: TimeSpan) =
            let key = prefix + name
            detailTimingKeys.Add key |> ignore
            let previous = match timings.TryGetValue key with true, value -> value | _ -> 0.
            timings[key] <- previous + elapsed.TotalMilliseconds
        let checkAndTranslate (context: ProjectContext) prefix overlay referenceMetadata (cache: RawBodyCache.Session option) =
            changedSources.AddRange(timed (prefix + "invalidation") (fun () -> context.Invalidate overlay))
            let sourceProfiles = context.SourceProfiles()
            timed (prefix + "sourceCompatibility") (fun () ->
                match baselines.TryGetValue context.Config.ProjectFile with
                | true, baseline -> compareSourceProfiles baseline.SourceProfiles sourceProfiles
                | _ -> ())
            let checkedProject = timed (prefix + "fsharp") context.Check
            let fsharpDiagnostics =
                checkedProject.Diagnostics
                |> Array.choose (fsharpDiagnostic context.WarnSettings)
                |> Array.map (fun diagnostic -> { diagnostic with stage = prefix + "fsharp" })
            diagnostics.AddRange fsharpDiagnostics
            if checkedProject.HasCriticalErrors || fsharpDiagnostics |> Array.exists (fun diagnostic -> diagnostic.severity = "error") then
                if not (fsharpDiagnostics |> Array.exists (fun diagnostic -> diagnostic.severity = "error")) then
                    diagnostics.Add(globalError (prefix + "fsharp") "F# checking failed without an error diagnostic.")
                raise CompilationStopped
            let signature =
                timed (prefix + "signature") (fun () ->
                    match SignatureGate.capture checkedProject with
                    | Ok fingerprint -> fingerprint
                    | Error message -> raise (FullBuildRequired message))
            match baselines.TryGetValue context.Config.ProjectFile with
            | true, baseline when baseline.Signature <> signature ->
                raise (FullBuildRequired $"The API, type, or RPC shape changed in '{context.AssemblyName}'. Run a full build and restart the prototype.")
            | _ -> signatures.Add(context.Config.ProjectFile, { Signature = signature; SourceProfiles = sourceProfiles })
            let attempt =
                cache |> Option.bind (fun session ->
                    timed "rawBodyCache.inputs" (fun () ->
                        if Option.isNone cacheDisabledReason then
                            cacheDisabledReason <- checkCacheReferences checkedProject
                        match cacheDisabledReason with
                        | Some _ -> None
                        | None ->
                            cacheSources <- context.SourceSnapshots() |> List.toArray
                            let mutable unchangedPrefix = 0
                            while unchangedPrefix < cacheSources.Length
                                  && unchangedPrefix < acceptedCacheSources.Length
                                  && cacheSources[unchangedPrefix] = acceptedCacheSources[unchangedPrefix] do
                                unchangedPrefix <- unchangedPrefix + 1
                            let attempt = session.BeginAttempt(cacheContext, Array.toList cacheSources, unchangedPrefix)
                            cacheAttempt <- Some attempt
                            Some attempt))
            context.Resolver.Wrap(fun () ->
                let checkedAssembly: ProjectReader.CheckedAssembly =
                    {
                        AssemblySignature = checkedProject.AssemblySignature
                        AssemblyContents = checkedProject.AssemblyContents
                        ReferencedAssemblies = checkedProject.ProjectContext.GetReferencedAssemblies()
                    }
                let compilation =
                    timed (prefix + "projectReader") (fun () ->
                        let compilation = Compilation(mergeMetadata referenceMetadata, true, SingleNoJSErrors = context.Config.SingleNoJSErrors)
                        let observer = Some (observeDetail (prefix + "projectReader."))
                        match attempt with
                        | Some attempt ->
                            ProjectReader.transformCheckedAssemblyWithCache logger compilation
                                context.AssemblyName context.Config checkedAssembly observer attempt
                        | None ->
                            ProjectReader.transformCheckedAssemblyWithObserver logger compilation
                                context.AssemblyName context.Config checkedAssembly observer)
                compilations.Add(context, compilation)
                timed (prefix + "translation") (fun () -> WebSharper.Compiler.Translator.DotNetToJavaScript.CompileFull compilation)
                if hasCompilationErrors context compilation then raise CompilationStopped
                compilation)
        try
            let referenceMetadata = source.ReferenceMetadata |> List.map snd
            let compilation = checkAndTranslate source "" request.Overlay referenceMetadata rawBodyCache
            let metadata = timed "metadata" (fun () -> compilation.ToCurrentMetadata())
            let resources =
                source.Resolver.Wrap(fun () ->
                    timed "resources" (fun () ->
                        FrontEnd.CreateResources
                            {
                                Logger = logger
                                Compilation = Some compilation
                                CurrentMetadata = metadata
                                SourceMap = source.Config.SourceMap
                                TypeScriptDeclaration = source.Config.TypeScriptDeclaration
                                TypeScript = source.Config.TypeScriptOutput
                                DeadCodeElimination = defaultArg source.Config.DeadCodeElimination (source.Config.ProjectType = Some Bundle)
                                AnalyzeClosures = source.Config.AnalyzeClosures
                                Mode = resourceMode source referenceMetadata
                            }
                            (FrontEnd.CreateResourcesFor.AssemblyName source.AssemblyName)))
            let workers =
                source.Resolver.Wrap(fun () ->
                    timed "workers" (fun () ->
                        Bundling.AddExtraBundlesWithResourceOverlays Map.empty source.Config logger referenceMetadata metadata
                            source.References compilation (Choice1Of2 source.AssemblyName)
                        |> List.map (fun (name, content) -> name, content.Text)))
            if hasCompilationErrors source compilation then raise CompilationStopped
            let binaryResources =
                match bundle with
                | Some (PerTypeBundle _) -> [||]
                | _ ->
                    timed "serialization" (fun () ->
                        [|
                            for name, bytes in FrontEnd.ConvertResourcesToBinary resources do
                                yield resourcePath options.Output source.AssemblyName name, bytes
                            for name, content in workers do
                                yield resourcePath options.Output source.AssemblyName name, Encoding.UTF8.GetBytes content
                        |])
            let bundleFiles, descriptor =
                match bundle with
                | None -> [||], None
                | Some target ->
                    let context = bundleContext target
                    let freshMetadata =
                        context.ReferenceMetadata
                        |> List.map (fun (name, metadata) -> if name = source.AssemblyName then resources.Metadata else metadata)
                    let entryCompilation = checkAndTranslate context "bundle." None freshMetadata None
                    match target with
                    | PerTypeBundle (_, session) ->
                        let entryMetadata = timed "bundle.metadata" (fun () -> entryCompilation.ToCurrentMetadata())
                        let generated =
                            context.Resolver.Wrap(fun () ->
                                timed "perType" (fun () ->
                                    PerTypeResources.generate logger (observeDetail "perType.") session
                                        { Source =
                                            { Config = source.Config
                                              Compilation = compilation
                                              Resources = resources
                                              WorkerScripts = workers }
                                          EntryPoint =
                                            { Config = context.Config
                                              Compilation = entryCompilation
                                              CurrentMetadata = entryMetadata } }))
                        let output =
                            match generated with
                            | Ok output -> output
                            | Error errors ->
                                for error in errors do diagnostics.Add(globalError "perType" (perTypeErrorMessage error))
                                raise CompilationStopped
                        if hasCompilationErrors source compilation || hasCompilationErrors context entryCompilation then
                            raise CompilationStopped
                        let prepared, candidateDescriptor =
                            timed "perTypeDescriptor" (fun () -> preparePerTypeOutput options.Output output)
                        match resourceContractBaseline with
                        | Some accepted when accepted <> candidateDescriptor.resourceContractFingerprint ->
                            raise (FullBuildRequired "The per-type resource contract changed. Run a full build and restart the prototype.")
                        | _ -> ()
                        prepared, Some candidateDescriptor
                    | MonolithicBundle _ ->
                        let entryMetadata, entrySources =
                            timed "bundle.metadata" (fun () ->
                                FrontEnd.TransformMetaSources context.AssemblyName (entryCompilation.ToCurrentMetadata()) context.Config.SourceMap)
                        let resourceOverlay: Bundling.ResourceOverlay =
                            { Sources = resources.Sources; ExtraBundleScripts = Map.ofList workers }
                        let overlays = Map.ofList [ source.AssemblyName, resourceOverlay ]
                        let entryWorkers =
                            context.Resolver.Wrap(fun () ->
                                timed "bundle.workers" (fun () ->
                                    Bundling.AddExtraBundlesWithResourceOverlays overlays context.Config logger freshMetadata entryMetadata
                                        context.References entryCompilation (Choice1Of2 context.AssemblyName)))
                        let stageDirectory = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"))
                        Directory.CreateDirectory stageDirectory |> ignore
                        staging <- Some stageDirectory
                        let stagedConfig = { context.Config with OutputDir = Some stageDirectory; JSOutputPath = None; MinJSOutputPath = None }
                        validateBundlePaths stageDirectory context.References overlays
                        context.Resolver.Wrap(fun () ->
                            timed "bundle.resources" (fun () ->
                                Bundling.BundleWithResourceOverlays overlays stagedConfig logger freshMetadata entryMetadata entryCompilation
                                    entrySources context.References entryWorkers))
                        if hasCompilationErrors context entryCompilation then raise CompilationStopped
                        let prepared =
                            timed "bundle.serialization" (fun () ->
                                Directory.GetFiles(stageDirectory, "*", SearchOption.AllDirectories)
                                |> Array.map (fun path ->
                                    let name = Path.GetRelativePath(stageDirectory, path)
                                    generatedPath stageDirectory name |> ignore
                                    "bundle/" + name.Replace('\\', '/'), File.ReadAllBytes path))
                        prepared, None
            let packed =
                publishPacked
                |> Option.map (fun publisher ->
                    let pack =
                        timed "packing" (fun () ->
                            match PackedOutput.create PackedOutput.defaultLimits bundleFiles with
                            | Ok pack -> pack
                            | Error message -> invalidOp message)
                    publisher, pack)
            timed "sourceVerification" (fun () ->
                source.VerifySources()
                bundle |> Option.iter (bundleContext >> fun context -> context.VerifySources()))
            let published, deleted, packedDescriptor =
                timed "publication" (fun () ->
                    match packed with
                    | Some (publisher, pack) ->
                        let files, removed, descriptor = publisher pack
                        files, removed, Some descriptor
                    | None ->
                        let files, removed = publish (Array.append binaryResources bundleFiles)
                        files, removed, None)
            files <- published
            removed <- deleted
            for path, signature in signatures do baselines[path] <- signature
            resourceContractBaseline <- descriptor |> Option.map _.resourceContractFingerprint
            publishedDescriptor <- descriptor
            publishedPackedDescriptor <- packedDescriptor
            cacheAttempt |> Option.iter (fun attempt ->
                attempt.Commit()
                acceptedCacheSources <- cacheSources)
            status <- "success"
        with
        | CompilationStopped -> ()
        | FullBuildRequired message ->
            status <- "full-build-required"
            diagnostics.Add(globalError "compatibility" message)
        | error -> diagnostics.Add(globalError currentStage error.Message)
        if status <> "success" then
            cacheAttempt |> Option.iter (fun attempt -> attempt.Discard())
        for context, compilation in compilations do
            diagnostics.AddRange(collectCompilationDiagnostics context compilation)
        match staging with
        | Some directory ->
            try
                for path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories) do File.Delete path
                for path in Directory.GetDirectories(directory, "*", SearchOption.AllDirectories) |> Array.sortByDescending String.length do
                    Directory.Delete path
                Directory.Delete directory
                if Directory.Exists stagingRoot && Directory.EnumerateFileSystemEntries(stagingRoot) |> Seq.isEmpty then
                    Directory.Delete stagingRoot
            with error -> diagnostics.Add({ globalError "cleanup" error.Message with severity = "warning" })
        | None -> ()
        timings["compile"] <-
            timings
            |> Seq.filter (fun pair -> pair.Key <> "publication" && not (pair.Key.EndsWith "invalidation") && not (detailTimingKeys.Contains pair.Key))
            |> Seq.sumBy (fun pair -> pair.Value)
        timings["total"] <- total.Elapsed.TotalMilliseconds
        let cacheStatistics = cacheAttempt |> Option.map _.Statistics
        let report = {|
            id = request.Id
            status = status
            timings = timings
            diagnostics = diagnostics.ToArray()
            files = files
            removed = removed
            changedSources = changedSources.ToArray()
            logs = logger.Messages
            rawBodyCache =
                {| mode = if Option.isSome rawBodyCache && Option.isNone cacheDisabledReason then "unchanged-prefix" else "off"
                   requestedMode = if Option.isSome rawBodyCache then "unchanged-prefix" else "off"
                   disabledReason = Option.toObj cacheDisabledReason
                   hits = cacheStatistics |> Option.map _.Hits |> Option.defaultValue 0
                   misses = cacheStatistics |> Option.map _.Misses |> Option.defaultValue 0
                   captured = cacheStatistics |> Option.map _.Captured |> Option.defaultValue 0
                   rejected = cacheStatistics |> Option.map _.Rejected |> Option.defaultValue 0 |}
            assemblyName = source.AssemblyName
            compatibility = "baseline-signature-only"
            configuration = {|
                sourceMap = source.Config.SourceMap
                typeScript = source.Config.TypeScriptOutput
                typeScriptDeclaration = source.Config.TypeScriptDeclaration
                projectType = source.Config.ProjectType |> Option.map string |> Option.defaultValue "Library"
                bundle = Option.isSome bundle
            |}
        |}
        match publishedDescriptor, publishedPackedDescriptor with
        | Some descriptor, Some packedDescriptor -> box {| report with output = descriptor; packedOutput = packedDescriptor |}
        | Some descriptor, None -> box {| report with output = descriptor |}
        | None, _ -> box report

[<EntryPoint>]
let main arguments =
    let output = Console.Out
    Console.SetOut Console.Error
    let write value =
        output.WriteLine(JsonSerializer.Serialize value)
        output.Flush()
    let logger = CaptureLogger()
    try
        let initialization = Stopwatch.StartNew()
        let options = parseOptions arguments
        let compile = createCompiler options logger
        write {| ``event`` = "ready"; initializationMilliseconds = initialization.Elapsed.TotalMilliseconds; logs = logger.Messages |}
        let mutable running = true
        while running do
            match Console.ReadLine() with
            | null -> running <- false
            | line ->
                try
                    let request = parseRequest line
                    compile request |> write
                with error ->
                    let id =
                        try
                            use document = JsonDocument.Parse line
                            requiredString "id" document.RootElement
                        with _ -> ""
                    write {| id = id; status = "failed"; diagnostics = [| globalError "protocol" error.Message |] |}
        0
    with error ->
        write {| ``event`` = "initializationFailed"; diagnostics = [| globalError "initialization" error.Message |]; logs = logger.Messages |}
        1
