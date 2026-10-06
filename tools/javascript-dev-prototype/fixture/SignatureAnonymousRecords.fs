module SignatureAnonymousRecords

open System
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text

type CheckResult = { name: string; passed: bool }

[<EntryPoint>]
let main arguments =
    if arguments.Length <> 1 then
        invalidArg "arguments" "Supply a new artifact directory."
    let outputDirectory = Path.GetFullPath arguments[0]
    if Directory.Exists outputDirectory then
        invalidArg "arguments" "The artifact directory must not exist."
    Directory.CreateDirectory outputDirectory |> ignore
    let sourcePath = Path.Combine(outputDirectory, "AnonymousRecordFixture.fsx")
    let checker = FSharpChecker.Create(keepAssemblyContents = true)
    let completed = ResizeArray<CheckResult>()
    let capture (source: string) =
        let source = "module AnonymousRecordFixture\n" + source + "\n"
        File.WriteAllText(sourcePath, source)
        checker.InvalidateAll()
        let options, _ =
            checker.GetProjectOptionsFromScript(sourcePath, SourceText.ofString source, assumeDotNetFramework = false)
            |> Async.RunSynchronously
        let results = checker.ParseAndCheckProject options |> Async.RunSynchronously
        let errors = results.Diagnostics |> Array.filter (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error)
        if errors.Length > 0 then failwithf "The fixture did not pass F# checking: %A" errors
        SignatureGate.capture results
    let fingerprint source =
        match capture source with
        | Ok digest -> digest
        | Error message -> failwithf "The fixture signature was rejected: %s" message
    let compare name expectedEqual original modified =
        let originalFingerprint = fingerprint original
        let modifiedFingerprint = fingerprint modified
        if (originalFingerprint = modifiedFingerprint) <> expectedEqual then
            failwithf "%s: expected equal fingerprints = %b, received %s and %s." name expectedEqual originalFingerprint modifiedFingerprint
        completed.Add { name = name; passed = true }
    compare "reordered-reference-fields" true
        "let value () = {| Alpha = 1; Beta = \"one\" |}"
        "let value () = {| Beta = \"one\"; Alpha = 1 |}"
    compare "reordered-struct-fields" true
        "let value () = struct {| Alpha = 1; Beta = \"one\" |}"
        "let value () = struct {| Beta = \"one\"; Alpha = 1 |}"
    compare "reference-body-literal" true
        "let value () = {| Alpha = 1; Beta = \"one\" |}"
        "let value () = {| Alpha = 2; Beta = \"two\" |}"
    compare "struct-body-literal" true
        "let value () = struct {| Alpha = 1; Beta = \"one\" |}"
        "let value () = struct {| Alpha = 2; Beta = \"two\" |}"
    compare "field-name-change" false
        "let value () = {| Alpha = 1; Beta = \"one\" |}"
        "let value () = {| Alpha = 1; Gamma = \"one\" |}"
    compare "compiled-name-collision" false
        "let value () = {| A = 1; BC = 2 |}"
        "let value () = {| AB = 1; C = 2 |}"
    compare "field-type-change" false
        "let value () = {| Alpha = 1; Beta = \"one\" |}"
        "let value () = {| Alpha = 1L; Beta = \"one\" |}"
    compare "field-type-pairing-change" false
        "let value () = {| Alpha = 1; Beta = \"one\" |}"
        "let value () = {| Beta = 1; Alpha = \"one\" |}"
    compare "struct-shape-change" false
        "let value () = {| Alpha = 1; Beta = \"one\" |}"
        "let value () = struct {| Alpha = 1; Beta = \"one\" |}"
    compare "nested-field-type-change" false
        "let value () = {| Inner = {| Number = 1 |} |}"
        "let value () = {| Inner = {| Number = 1L |} |}"
    compare "generic-field-binding-change" false
        "let value (first: 'T) (second: 'U) = {| Alpha = first; Beta = second |}"
        "let value (first: 'T) (second: 'U) = {| Alpha = second; Beta = first |}"
    compare "parameter-field-order" true
        "let value (input: {| Alpha: int; Beta: string |}) = input.Alpha"
        "let value (input: {| Beta: string; Alpha: int |}) = input.Alpha"
    compare "parameter-field-type" false
        "let value (input: {| Alpha: int; Beta: string |}) = input.Beta"
        "let value (input: {| Alpha: int64; Beta: string |}) = input.Beta"
    match capture "[<Measure>] type distance\nlet value () = 1<distance>" with
    | Error message when message.Contains "Measure types" && message.Contains "Measure declarations" ->
        let messages = message.Split '\n'
        if messages.Length <> (messages |> Array.distinct |> Array.length) then
            failwith "The capture failure report contains duplicate messages."
        completed.Add { name = "unsupported-shapes-remain-rejected"; passed = true }
    | result -> failwithf "Expected all unsupported measure shapes, received %A." result
    File.WriteAllText(Path.Combine(outputDirectory, "signature-results.json"), JsonSerializer.Serialize(completed.ToArray()))
    0
