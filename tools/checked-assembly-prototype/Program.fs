module CheckedAssemblyPrototype

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Reflection
open System.Security.Cryptography
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools
open WebSharper.Compiler.FSharp
open WebSharper.Compiler.FSharp.Compile
open WebSharper.Compiler.FSharp.ErrorPrinting

type Mode =
    | Standard
    | Checked

let parseMode () =
    match Environment.GetEnvironmentVariable "WEBSHARPER_CHECKED_ASSEMBLY" with
    | null | "" | "false" -> Standard
    | "true" -> Checked
    | value -> invalidArg "WEBSHARPER_CHECKED_ASSEMBLY" $"Expected true or false, received '{value}'."

let expandArguments (arguments: string[]) =
    match arguments with
    | [| response |] when response.StartsWith "@" -> File.ReadAllLines response[1..]
    | [| compiler; response |] when response.StartsWith "@" ->
        Array.append [| compiler |] (File.ReadAllLines response[1..])
    | _ -> arguments

let outputPaths (config: WsConfig) =
    [|
        config.AssemblyFile
        Path.ChangeExtension(config.AssemblyFile, ".pdb")
        for argument in config.CompilerArgs do
            for prefix in [| "--doc:"; "--refout:"; "--pdb:" |] do
                if argument.StartsWith(prefix, StringComparison.Ordinal) then
                    argument[prefix.Length..]
    |]
    |> Array.map Path.GetFullPath
    |> Array.distinct

let withPreservedOutputs config action =
    let paths = outputPaths config
    let saved = ResizeArray<string * string>()
    let mutable completed = false
    let mutable started = false
    try
        for path in paths do
            if File.Exists path then
                let backup = path + "." + Guid.NewGuid().ToString("N") + ".checked-backup"
                File.Move(path, backup)
                saved.Add(path, backup)
        started <- true
        let result = action()
        completed <- result = 0
        result
    finally
        if completed then
            for _, backup in saved do
                File.Delete backup
        else
            if started then
                for path in paths do
                    if File.Exists path then
                        File.Delete path
            for path, backup in saved do
                File.Move(backup, path)

let compile mode config warnSettings (logger: LoggerBase) =
    let assemblyName = Path.GetFileNameWithoutExtension config.AssemblyFile
    let activities = ConcurrentBag<string>()
    let earlyAssemblyLoads = ConcurrentBag<string>()
    let mutable callbackCount = 0
    let mutable inCallback = false
    use listener = new ActivityListener()
    listener.ShouldListenTo <- fun _ -> true
    listener.Sample <- fun _ -> ActivitySamplingResult.AllData
    listener.ActivityStarted <- fun activity -> activities.Add activity.OperationName
    ActivitySource.AddActivityListener listener
    let onAssemblyLoad =
        AssemblyLoadEventHandler(fun _ event ->
            if inCallback && event.LoadedAssembly.GetName().Name = assemblyName then
                earlyAssemblyLoads.Add event.LoadedAssembly.FullName)
    AppDomain.CurrentDomain.add_AssemblyLoad onAssemblyLoad
    let compileChecked (checker: FSharpChecker) arguments onChecked =
        checker.CompileWithCheckedAssembly(
            arguments,
            fun checkedAssembly ->
                if AppDomain.CurrentDomain.GetAssemblies() |> Array.exists (fun assembly -> assembly.GetName().Name = assemblyName) then
                    invalidOp $"The current assembly '{assemblyName}' was loaded before checked translation."
                callbackCount <- callbackCount + 1
                inCallback <- true
                try
                    let assemblyInput: ProjectReader.CheckedAssembly =
                        {
                            AssemblySignature = checkedAssembly.AssemblySignature
                            AssemblyContents = checkedAssembly.AssemblyContents
                            ReferencedAssemblies = checkedAssembly.ReferencedAssemblies
                        }
                    onChecked assemblyInput
                    if not earlyAssemblyLoads.IsEmpty then
                        invalidOp $"Checked translation loaded '{assemblyName}' before CLR emission."
                finally
                    inCallback <- false
        )
    let checkerFactory () = FSharpChecker.Create(keepAssemblyContents = true)
    let tryGetMetadata = FrontEnd.TryReadFromAssembly WebSharper.Core.Metadata.MetadataOptions.FullMetadata
    let stopwatch = Stopwatch.StartNew()
    let mutable exitCode = 1
    try
        exitCode <-
            match mode with
            | Standard -> StandAloneCompile config warnSettings logger checkerFactory tryGetMetadata
            | Checked ->
                withPreservedOutputs config (fun () ->
                    StandAloneCompileWithCheckedAssembly compileChecked config warnSettings logger checkerFactory tryGetMetadata)
        exitCode
    finally
        stopwatch.Stop()
        AppDomain.CurrentDomain.remove_AssemblyLoad onAssemblyLoad
        match Environment.GetEnvironmentVariable "WEBSHARPER_CHECKED_REPORT_DIRECTORY" with
        | null | "" -> ()
        | directory ->
            Directory.CreateDirectory directory |> ignore
            let compiler = typeof<FSharpChecker>.Assembly
            let report =
                {|
                    AssemblyName = assemblyName
                    Mode = string mode
                    ExitCode = exitCode
                    ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds
                    CallbackCount = callbackCount
                    ImplementationCheckCount =
                        activities
                        |> Seq.filter ((=) "CheckDeclarations.CheckOneImplFile")
                        |> Seq.length
                    EarlyAssemblyLoads = earlyAssemblyLoads.ToArray()
                    CompilerIdentity = compiler.FullName
                    CompilerPath = compiler.Location
                    CompilerSha256 = SHA256.HashData(File.ReadAllBytes compiler.Location) |> Convert.ToHexString
                |}
            let path = Path.Combine(directory, assemblyName + "-" + Guid.NewGuid().ToString("N") + ".json")
            File.WriteAllText(path, JsonSerializer.Serialize(report, JsonSerializerOptions(WriteIndented = true)))

[<EntryPoint>]
let main arguments =
    System.Runtime.GCSettings.LatencyMode <- System.Runtime.GCLatencyMode.Batch
    let logger = ConsoleLogger()
    try
        let mode = parseMode()
        match ParseOptions (expandArguments arguments) logger with
        | HelpOrCommand result -> result
        | ParsedOptions (config, warnSettings) ->
            compile mode { config with Standalone = true } warnSettings logger
    with
    | ArgumentError message ->
        PrintGlobalError logger message
        1
    | error ->
        PrintGlobalError logger (string error)
        1
