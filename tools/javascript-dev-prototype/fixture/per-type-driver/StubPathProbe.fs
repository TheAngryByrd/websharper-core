module StubPathProbe

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open JavaScriptDevPrototype

let require condition message =
    if not condition then failwith message

let artifactDirectory = Path.Combine(Path.GetTempPath(), "javascript-stub-paths-" + Guid.NewGuid().ToString("N"))
Directory.CreateDirectory artifactDirectory |> ignore

let runNode entryPath =
    let start = ProcessStartInfo("node")
    start.ArgumentList.Add "--experimental-default-type=module"
    start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "stub-paths.mjs"))
    start.ArgumentList.Add entryPath
    start.UseShellExecute <- false
    start.CreateNoWindow <- true
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    use child = Process.Start start
    let stdout = child.StandardOutput.ReadToEndAsync()
    let stderr = child.StandardError.ReadToEndAsync()
    if not (child.WaitForExit 30000) then
        child.Kill true
        child.WaitForExit()
        failwith "The stub verification process did not exit within 30 seconds."
    child.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult()

let writeFiles (directory: string) (files: (string * byte[])[]) =
    for name, bytes in files do
        let path = Path.Combine(directory, name)
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllBytes(path, bytes)

let createOutput (initPath: string) (entryPath: string) : PerTypeResources.Output =
    let headers = ["modules/header.html"; "modules/header.js"; "modules/style.css"]
    {
        Files =
            [|
                initPath, Encoding.UTF8.GetBytes "globalThis.stubPathEvents = ['init'];"
                entryPath, Encoding.UTF8.GetBytes "globalThis.stubPathEvents.push('entry');"
                for path in headers do path, Array.empty<byte>
            |]
        OrderedEntryModules = [initPath; entryPath]
        HeaderHtmlPath = headers[0]
        HeaderJavaScriptPath = headers[1]
        StyleSheetPath = headers[2]
        ResourceContractFingerprint = String.replicate 64 "a"
    }

let runAllowed name assemblyPath =
    let caseDirectory = Path.Combine(artifactDirectory, name)
    let outputDirectory = Path.Combine(caseDirectory, "output")
    let initPath = "modules/Scripts/WebSharper/" + assemblyPath + "/.init.js"
    let entryPath = "modules/Scripts/WebSharper/" + assemblyPath + "/$EntryPoint.js"
    let files, descriptor = preparePerTypeOutput outputDirectory (createOutput initPath entryPath)
    let descriptorJson = JsonSerializer.Serialize(descriptor, JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase))
    use document = JsonDocument.Parse descriptorJson
    let root = document.RootElement
    let stubPath = root.GetProperty("entryModulePath").GetString()
    let ordered = root.GetProperty("orderedEntryModules").EnumerateArray() |> Seq.map _.GetString() |> Seq.toList
    require (ordered = ["bundle/" + initPath; "bundle/" + entryPath]) (name + ": descriptor paths must remain raw filesystem paths.")
    let stub = files |> Array.find (fst >> (=) stubPath) |> snd |> Encoding.UTF8.GetString
    let expectedStub =
        ordered
        |> List.map (fun path ->
            let relative = Path.GetRelativePath(Path.GetDirectoryName stubPath, path).Replace('\\', '/')
            "import " + JsonSerializer.Serialize("./" + relative) + ";")
        |> String.concat "\n"
    require (stub.TrimEnd() = expectedStub) (name + ": the generated stub must preserve raw import paths.")
    require (not (stub.Contains "%24")) (name + ": the generated stub encoded the dollar character.")
    writeFiles outputDirectory files
    let exitCode, stdout, stderr = runNode (Path.Combine(outputDirectory, stubPath))
    File.WriteAllText(Path.Combine(caseDirectory, "stdout.log"), stdout)
    File.WriteAllText(Path.Combine(caseDirectory, "stderr.log"), stderr)
    require (exitCode = 0) (name + ": raw allowed imports failed. " + stderr)
    {| case = name; outcome = "executed"; descriptorPaths = ordered |}

let runRejected name character slot =
    let outputDirectory = Path.Combine(artifactDirectory, name, "output")
    let assembly = "Assembly" + string character + "Path"
    let initPath = "modules/Scripts/WebSharper/" + (if slot = 0 then assembly else "Allowed") + "/.init.js"
    let entryPath = "modules/Scripts/WebSharper/" + (if slot = 1 then assembly else "Allowed") + "/$EntryPoint.js"
    let rejected =
        try
            preparePerTypeOutput outputDirectory (createOutput initPath entryPath) |> ignore
            false
        with :? InvalidOperationException as error ->
            require (error.Message.Contains "unsupported import character") (name + ": unexpected rejection: " + error.Message)
            true
    require rejected (name + ": the reserved import character was accepted.")
    require (
        not (Directory.Exists outputDirectory)
        || Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories) |> Seq.isEmpty
    ) (name + ": rejected imports published files.")
    {| case = name; outcome = "rejected"; descriptorPaths = [] |}

[<EntryPoint>]
let main _ =
    let results = [|
        runAllowed "RawDollarPathExecutes" "Assembly$"
        runAllowed "RawSpaceAndDollarPathExecutes" "Assembly Space $"
        for label, character in ["Hash", '#'; "Percent", '%'; "Exclamation", '!'; "Question", '?'] do
            runRejected ("Reject" + label + "InInitializationPath") character 0
            runRejected ("Reject" + label + "InEntryPath") character 1
    |]
    File.WriteAllText(Path.Combine(artifactDirectory, "summary.json"), JsonSerializer.Serialize {| status = "passed"; cases = results; artifacts = artifactDirectory |})
    0
