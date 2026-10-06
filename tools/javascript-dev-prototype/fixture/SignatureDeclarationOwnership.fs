module SignatureDeclarationOwnership

open System
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text

type CheckResult = { name: string; passed: bool }

[<EntryPoint>]
let main arguments =
    if arguments.Length <> 1 then invalidArg "arguments" "Supply a new artifact directory."
    let outputDirectory = Path.GetFullPath arguments[0]
    if Directory.Exists outputDirectory then invalidArg "arguments" "The artifact directory must not exist."
    Directory.CreateDirectory outputDirectory |> ignore
    let sourcePath = Path.Combine(outputDirectory, "DeclarationFixture.fsx")
    let checker = FSharpChecker.Create(keepAssemblyContents = true)
    let completed = ResizeArray<CheckResult>()
    let capture (source: string) =
        let source = "module DeclarationFixture\n" + source + "\n"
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
    compare "external-clr-builder-alias" true
        "type Alias = System.Text.StringBuilder\nlet value () = 1"
        "type Alias = System.Text.StringBuilder\nlet value () = 2"
    compare "external-clr-task-alias" true
        "type Alias = System.Threading.Tasks.Task<int>\nlet value () = 1"
        "type Alias = System.Threading.Tasks.Task<int>\nlet value () = 2"
    compare "external-fsharp-list-alias" true
        "type Alias = int list\nlet value () = 1"
        "type Alias = int list\nlet value () = 2"
    compare "external-fsharp-event-alias" true
        "type Alias = Event<int>\nlet value () = 1"
        "type Alias = Event<int>\nlet value () = 2"
    compare "external-clr-event-alias" true
        "type Alias = System.ComponentModel.BackgroundWorker\nlet value () = 1"
        "type Alias = System.ComponentModel.BackgroundWorker\nlet value () = 2"
    compare "alias-target-change" false
        "type Alias = int list"
        "type Alias = string list"
    compare "generic-alias-target-change" false
        "type Alias<'T> = 'T list"
        "type Alias<'T> = 'T array"
    compare "alias-own-name-change" false
        "type Alias = int list"
        "type Renamed = int list"
    compare "owned-record-alias-target-change" false
        "type Owned = { Value: int }\ntype Alias = Owned"
        "type Owned = { Value: string }\ntype Alias = Owned"
    compare "owned-class-alias-body-edit" true
        "type Owned() = member _.Value() = 1\ntype Alias = Owned"
        "type Owned() = member _.Value() = 2\ntype Alias = Owned"
    compare "owned-class-alias-target-change" false
        "type Owned() = member _.Value() = 1\ntype Alias = Owned"
        "type Owned() = member _.Value() = \"one\"\ntype Alias = Owned"
    compare "constructor-parameter-change" false
        "type Owned(value: int) = member _.Value = value"
        "type Owned(value: string) = member _.Value = value"
    compare "property-body-edit" true
        "type Owned() = member _.Value = 1"
        "type Owned() = member _.Value = 2"
    compare "auto-property-body-edit" true
        "type Owned() = member val Value = 1 with get, set"
        "type Owned() = member val Value = 2 with get, set"
    compare "auto-property-type-change" false
        "type Owned() = member val Value = 1 with get, set"
        "type Owned() = member val Value = \"one\" with get, set"
    let interfaceSource initial =
        "type Contract = abstract Value: int with get, set\n"
        + "type Owned() =\n    let mutable value = " + initial + "\n"
        + "    interface Contract with\n        member _.Value with get() = value and set next = value <- next"
    compare "interface-property-body-edit" true (interfaceSource "1") (interfaceSource "2")
    let eventSource initial =
        "type Owned() =\n    let changed = Event<int>()\n    let value = " + initial + "\n"
        + "    [<CLIEvent>]\n    member _.Changed = changed.Publish\n    member _.Value = value"
    compare "owned-event-body-edit" true (eventSource "1") (eventSource "2")
    compare "owned-extension-body-edit" true
        "type System.String with member _.FixtureValue() = 1"
        "type System.String with member _.FixtureValue() = 2"
    match capture "[<Measure>] type distance\nlet value () = 1<distance>" with
    | Error message when message.Contains "entity:DeclarationFixture.distance [FSharpEntity.IsMeasure]" ->
        completed.Add { name = "declaration-failure-context"; passed = true }
    | result -> failwithf "Expected a named declaration failure, received %A." result
    match SignatureGate.capture Unchecked.defaultof<FSharpCheckProjectResults> with
    | Error message when message.Contains "assembly [FSharpCheckProjectResults.HasCriticalErrors]: NullReferenceException" ->
        completed.Add { name = "accessor-failure-context"; passed = true }
    | result -> failwithf "Expected a named accessor failure, received %A." result
    File.WriteAllText(Path.Combine(outputDirectory, "signature-results.json"), JsonSerializer.Serialize(completed.ToArray()))
    0
