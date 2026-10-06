module SourceSnapshotProbe

open System
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Symbols
open JavaScriptDevPrototype

type CheckResult = { name: string; passed: bool }

let require condition message =
    if not condition then failwith message

let containsPath directory path =
    let relative = Path.GetRelativePath(directory, path)
    not (Path.IsPathRooted relative)
    && relative <> ".."
    && not (relative.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal))

let checkedStrings (results: FSharpCheckProjectResults) =
    let errors = results.Diagnostics |> Array.filter (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error)
    require (not results.HasCriticalErrors && Array.isEmpty errors)
        (sprintf "The fixture did not pass F# checking: %A" errors)
    let rec expressionStrings (expression: FSharpExpr) = seq {
        match expression with
        | FSharpExprPatterns.Const ((:? string as value), _) -> yield value
        | _ -> ()
        for child in expression.ImmediateSubExpressions do
            yield! expressionStrings child
    }
    let rec declarationStrings declarations = seq {
        for declaration in declarations do
            match declaration with
            | FSharpImplementationFileDeclaration.Entity (_, children) ->
                yield! declarationStrings children
            | FSharpImplementationFileDeclaration.MemberOrFunctionOrValue (_, _, expression)
            | FSharpImplementationFileDeclaration.InitAction expression ->
                yield! expressionStrings expression
    }
    results.AssemblyContents.ImplementationFiles
    |> Seq.collect (fun file -> declarationStrings file.Declarations)
    |> Set.ofSeq

let assertCheckedLiteral (context: ProjectContext) expected rejected =
    let strings = context.Check() |> checkedStrings
    require (Set.contains expected strings)
        (sprintf "The checked implementation does not contain '%s'. Observed strings: %A" expected strings)
    for value in rejected do
        require (not (Set.contains value strings))
            (sprintf "The checked implementation contains stale or uncaptured text '%s'." value)

[<EntryPoint>]
let main arguments =
    if arguments.Length <> 3 then
        invalidArg "arguments" "Supply an isolated fixture project, argument capture, and new JSON report path."
    let project = Path.GetFullPath arguments[0]
    let capture = Path.GetFullPath arguments[1]
    let reportPath = Path.GetFullPath arguments[2]
    let projectDirectory = Path.GetDirectoryName project
    let repositoryDirectory = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", ".."))
    require (File.Exists project && File.Exists capture) "The fixture project and argument capture must exist."
    require (not (containsPath repositoryDirectory project)) "Use a fixture copy outside the probe's source repository."
    require (not (File.Exists reportPath || Directory.Exists reportPath)) "The JSON report path must not exist."
    let sourcePath = Path.Combine(projectDirectory, "Client.fs")
    require (File.Exists sourcePath) "The isolated fixture must contain Client.fs."
    require ((File.GetAttributes sourcePath &&& FileAttributes.ReparsePoint) = enum<FileAttributes> 0)
        "Client.fs must be a regular artifact file."
    let originalBytes = File.ReadAllBytes sourcePath
    let originalText = File.ReadAllText sourcePath
    let originalTimestamp = File.GetLastWriteTimeUtc sourcePath
    let originalDirectory = Directory.GetCurrentDirectory()
    let baseline = "baseline-message"
    let guarded = "snapshot-guarded"
    let lateEdit = "snapshot-mutated"
    let sameLengthEdit = "snapshot-updated"
    let baselineLiteral = "\"" + baseline + "\""
    let firstOccurrence = originalText.IndexOf(baselineLiteral, StringComparison.Ordinal)
    require (firstOccurrence >= 0
             && originalText.IndexOf(baselineLiteral, firstOccurrence + baselineLiteral.Length, StringComparison.Ordinal) < 0)
        "Client.fs must contain exactly one quoted baseline-message literal."
    let replaceLiteral replacement = originalText.Replace(baselineLiteral, "\"" + replacement + "\"")
    let guardedText = replaceLiteral guarded
    let lateText = replaceLiteral lateEdit
    let sameLengthText = replaceLiteral sameLengthEdit
    let completed = ResizeArray<CheckResult>()
    let failures = ResizeArray<string>()
    let logger = CaptureLogger()
    let record name action =
        action()
        completed.Add { name = name; passed = true }
    let restore () =
        File.WriteAllBytes(sourcePath, originalBytes)
        File.SetLastWriteTimeUtc(sourcePath, originalTimestamp)
    try
        try
            let context = loadProject project capture false logger
            require (context.SourceProfiles().ContainsKey sourcePath) "The capture does not include the artifact Client.fs."
            let initialProfile = (context.SourceProfiles()).[sourcePath]
            record "baseline-implementation-is-checked" (fun () ->
                assertCheckedLiteral context baseline [ guarded; lateEdit; sameLengthEdit ])
            File.WriteAllText(sourcePath, guardedText)
            let snapshotTimestamp = File.GetLastWriteTimeUtc sourcePath
            let changed = context.Invalidate None
            let guardedProfile = (context.SourceProfiles()).[sourcePath]
            record "invalidation-captures-guarded-source" (fun () ->
                require (changed |> Array.exists (fun path -> pathComparer.Equals(path, sourcePath)))
                    "Invalidate did not report the guarded source edit."
                require (guardedProfile.SourceFingerprint <> initialProfile.SourceFingerprint)
                    "Invalidate retained the baseline source profile after the guarded edit."
                require (guardedProfile.AttributeFingerprint = initialProfile.AttributeFingerprint)
                    "The fixture literal edit unexpectedly changed its source attributes.")
            File.WriteAllText(sourcePath, lateText)
            record "checking-uses-snapshot-after-disk-change" (fun () ->
                require ((context.SourceProfiles()).[sourcePath] = guardedProfile)
                    "A disk write changed the source profile without invalidation."
                assertCheckedLiteral context guarded [ baseline; lateEdit; sameLengthEdit ])
            record "verification-rejects-changed-disk-source" (fun () ->
                let rejection =
                    try
                        context.VerifySources()
                        None
                    with :? InvalidOperationException as error -> Some error.Message
                match rejection with
                | Some message ->
                    require (message.Contains(sourcePath, StringComparison.Ordinal)
                             && message.Contains("changed during compilation", StringComparison.Ordinal))
                        (sprintf "VerifySources rejected the edit for an unexpected reason: %s" message)
                | None -> failwith "VerifySources accepted disk text that differs from the checked snapshot.")
            File.WriteAllText(sourcePath, guardedText)
            File.SetLastWriteTimeUtc(sourcePath, snapshotTimestamp)
            record "restored-snapshot-passes-verification" (fun () ->
                context.VerifySources()
                assertCheckedLiteral context guarded [ baseline; lateEdit; sameLengthEdit ])
            let guardedLength = FileInfo(sourcePath).Length
            let guardedTimestamp = File.GetLastWriteTimeUtc sourcePath
            File.WriteAllText(sourcePath, sameLengthText)
            File.SetLastWriteTimeUtc(sourcePath, guardedTimestamp)
            record "same-length-edit-preserves-file-stamp" (fun () ->
                require (FileInfo(sourcePath).Length = guardedLength)
                    "The fixture edit did not preserve the file length."
                require (File.GetLastWriteTimeUtc sourcePath = guardedTimestamp && guardedTimestamp = snapshotTimestamp)
                    "The fixture edit did not preserve the file timestamp.")
            let changed = context.Invalidate None
            record "invalidation-detects-same-length-restored-timestamp-edit" (fun () ->
                require (changed |> Array.exists (fun path -> pathComparer.Equals(path, sourcePath)))
                    "Invalidate missed an edit with unchanged length and timestamp."
                require ((context.SourceProfiles()).[sourcePath].SourceFingerprint <> guardedProfile.SourceFingerprint)
                    "Invalidate retained the previous source profile for an edit with unchanged length and timestamp.")
            record "checking-uses-same-length-restored-timestamp-edit" (fun () ->
                assertCheckedLiteral context sameLengthEdit [ baseline; guarded; lateEdit ]
                context.VerifySources())
            restore()
            let changed = context.Invalidate None
            record "restored-original-source-recovers" (fun () ->
                require (changed |> Array.exists (fun path -> pathComparer.Equals(path, sourcePath)))
                    "Invalidate did not report the restored original source."
                assertCheckedLiteral context baseline [ guarded; lateEdit; sameLengthEdit ]
                context.VerifySources()
                require ((context.SourceProfiles()).[sourcePath] = initialProfile)
                    "Restoration did not recover the original source profile.")
        with error ->
            failures.Add(error.ToString())
    finally
        try restore() with error -> failures.Add("Source restoration failed: " + error.ToString())
        Directory.SetCurrentDirectory originalDirectory
    let sourceRestored =
        try File.ReadAllBytes sourcePath = originalBytes && File.GetLastWriteTimeUtc sourcePath = originalTimestamp
        with error ->
            failures.Add("Source restoration verification failed: " + error.ToString())
            false
    if not sourceRestored then failures.Add "The probe did not restore the original source bytes and timestamp."
    let report =
        {|
            status = if failures.Count = 0 then "passed" else "failed"
            checks = completed.ToArray()
            sourceRestored = sourceRestored
            failures = failures.ToArray()
            logs = logger.Messages
        |}
    Directory.CreateDirectory(Path.GetDirectoryName reportPath) |> ignore
    use stream = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
    JsonSerializer.Serialize(stream, report, JsonSerializerOptions(WriteIndented = true))
    if failures.Count = 0 then 0 else 1
