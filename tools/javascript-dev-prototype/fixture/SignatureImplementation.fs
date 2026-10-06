module SignatureImplementation

open System
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Text

type CheckResult = { name: string; passed: bool }
type Source = { Signature: string option; Implementation: string }

[<EntryPoint>]
let main arguments =
    if arguments.Length <> 1 then invalidArg "arguments" "Supply a new artifact directory."
    let outputDirectory = Path.GetFullPath arguments[0]
    if Directory.Exists outputDirectory then invalidArg "arguments" "The artifact directory must not exist."
    Directory.CreateDirectory outputDirectory |> ignore
    let implementationPath = Path.Combine(outputDirectory, "ContractFixture.fs")
    let signaturePath = Path.Combine(outputDirectory, "ContractFixture.fsi")
    let checker = FSharpChecker.Create(keepAssemblyContents = true)
    let baseOptions, _ =
        checker.GetProjectOptionsFromScript(Path.Combine(outputDirectory, "References.fsx"), SourceText.ofString "()", assumeDotNetFramework = false)
        |> Async.RunSynchronously
    let completed = ResizeArray<CheckResult>()
    let check source =
        File.WriteAllText(implementationPath, "module ContractFixture\n" + source.Implementation + "\n")
        let sourceFiles =
            match source.Signature with
            | Some signature ->
                File.WriteAllText(signaturePath, "module ContractFixture\n" + signature + "\n")
                [| signaturePath; implementationPath |]
            | None -> [| implementationPath |]
        checker.InvalidateAll()
        checker.ParseAndCheckProject { baseOptions with SourceFiles = sourceFiles; UseScriptResolutionRules = false }
        |> Async.RunSynchronously
    let fingerprint source =
        let results = check source
        let errors = results.Diagnostics |> Array.filter (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error)
        if errors.Length > 0 then failwithf "The fixture did not pass F# checking: %A" errors
        match SignatureGate.capture results with
        | Ok digest -> digest
        | Error message -> failwithf "The fixture signature was rejected: %s" message
    let compare name expectedEqual original modified =
        let originalFingerprint = fingerprint original
        let modifiedFingerprint = fingerprint modified
        if (originalFingerprint = modifiedFingerprint) <> expectedEqual then
            failwithf "%s: expected equal fingerprints = %b, received %s and %s." name expectedEqual originalFingerprint modifiedFingerprint
        completed.Add { name = name; passed = true }
    let signed signature implementation = { Signature = Some signature; Implementation = implementation }
    let unsigned implementation = { Signature = None; Implementation = implementation }
    let exposed = "val exposed: unit -> int"
    compare "fsi-body-literal" true
        (signed exposed "let exposed () = 1")
        (signed exposed "let exposed () = 2")
    compare "hidden-helper-added" false
        (signed exposed "let exposed () = 1")
        (signed exposed "let helper (x: int) = x\nlet exposed () = 1")
    compare "hidden-helper-removed" false
        (signed exposed "let helper (x: int) = x\nlet exposed () = 1")
        (signed exposed "let exposed () = 1")
    compare "hidden-helper-type" false
        (signed exposed "let helper (x: int) = x\nlet exposed () = 1")
        (signed exposed "let helper (x: string) = x\nlet exposed () = 1")
    compare "hidden-record-shape" false
        (signed exposed "type Hidden = { Value: int }\nlet exposed () = 1")
        (signed exposed "type Hidden = { Value: string }\nlet exposed () = 1")
    compare "hidden-union-shape" false
        (signed exposed "type Hidden = First of int | Second\nlet exposed () = 1")
        (signed exposed "type Hidden = First of string | Second\nlet exposed () = 1")
    compare "opaque-record-shape" false
        (signed ("type Hidden\n" + exposed) "type Hidden = { Value: int }\nlet exposed () = 1")
        (signed ("type Hidden\n" + exposed) "type Hidden = { Value: string }\nlet exposed () = 1")
    compare "opaque-union-shape" false
        (signed ("type Hidden\n" + exposed) "type Hidden = First of int | Second\nlet exposed () = 1")
        (signed ("type Hidden\n" + exposed) "type Hidden = First of string | Second\nlet exposed () = 1")
    compare "opaque-representation-change" false
        (signed ("type Hidden\n" + exposed) "type Hidden = { Value: int }\nlet exposed () = 1")
        (signed ("type Hidden\n" + exposed) "type Hidden = First of int | Second\nlet exposed () = 1")
    compare "public-signature-change" false
        (signed "val exposed: int -> int" "let exposed (value: int) = value")
        (signed "val exposed: string -> string" "let exposed (value: string) = value")
    let marker =
        "open System\n[<AttributeUsage(AttributeTargets.All)>]\n"
        + "type MarkerAttribute(value: string) =\n    inherit Attribute()\n    member _.Value = value\n"
    compare "implementation-member-attribute" false
        (signed exposed (marker + "[<Marker(\"A\")>]\nlet helper () = 1\nlet exposed () = 1"))
        (signed exposed (marker + "[<Marker(\"B\")>]\nlet helper () = 1\nlet exposed () = 1"))
    compare "implementation-parameter-attribute" false
        (signed exposed (marker + "type Hidden() = member _.Value([<Marker(\"A\")>] value: int) = value\nlet exposed () = 1"))
        (signed exposed (marker + "type Hidden() = member _.Value([<Marker(\"B\")>] value: int) = value\nlet exposed () = 1"))
    compare "implementation-return-attribute" false
        (signed exposed (marker + "type Hidden() =\n    [<return: Marker(\"A\")>]\n    member _.Value(value: int) = value\nlet exposed () = 1"))
        (signed exposed (marker + "type Hidden() =\n    [<return: Marker(\"B\")>]\n    member _.Value(value: int) = value\nlet exposed () = 1"))
    compare "no-fsi-parameter-attribute" false
        (unsigned (marker + "type Owned() = member _.Value([<Marker(\"A\")>] value: int) = value"))
        (unsigned (marker + "type Owned() = member _.Value([<Marker(\"B\")>] value: int) = value"))
    compare "no-fsi-return-attribute" false
        (unsigned (marker + "type Owned() =\n    [<return: Marker(\"A\")>]\n    member _.Value(value: int) = value"))
        (unsigned (marker + "type Owned() =\n    [<return: Marker(\"B\")>]\n    member _.Value(value: int) = value"))
    let genericSignature = "type Container<'T> =\n    new: unit -> Container<'T>\n    member Convert<'U>: 'T * 'U -> 'U"
    compare "generic-owner-and-member-body" true
        (signed genericSignature "type Container<'T>() = member _.Convert<'U>(first: 'T, second: 'U) : 'U = second")
        (signed genericSignature "type Container<'T>() = member _.Convert<'U>(first: 'T, second: 'U) : 'U = let unused = 2 in second")
    compare "generic-hidden-member-type" false
        (signed exposed "type Hidden<'T>() = member _.Value(value: 'T) = value\nlet exposed () = 1")
        (signed exposed "type Hidden<'T>() = member _.Value(value: 'T) = [value]\nlet exposed () = 1")
    compare "member-owner-change" false
        (signed exposed "type First() = member _.Value() = 1\ntype Second() = class end\nlet exposed () = 1")
        (signed exposed "type First() = class end\ntype Second() = member _.Value() = 1\nlet exposed () = 1")
    compare "hidden-alias-target-change" false
        (signed exposed "type Alias = int list\nlet exposed () = 1")
        (signed exposed "type Alias = string list\nlet exposed () = 1")
    compare "hidden-anonymous-body" true
        (signed exposed "let hidden () = {| Alpha = 1; Beta = \"one\" |}\nlet exposed () = 1")
        (signed exposed "let hidden () = {| Beta = \"two\"; Alpha = 2 |}\nlet exposed () = 1")
    compare "known-limit-abstract-parameter-attribute" true
        (unsigned (marker + "type Contract = abstract Value: [<Marker(\"A\")>] value: int -> int"))
        (unsigned (marker + "type Contract = abstract Value: [<Marker(\"B\")>] value: int -> int"))
    compare "abstract-return-attribute" false
        (unsigned (marker + "type Contract =\n    [<return: Marker(\"A\")>]\n    abstract Value: int -> int"))
        (unsigned (marker + "type Contract =\n    [<return: Marker(\"B\")>]\n    abstract Value: int -> int"))
    let recovery = signed exposed "let exposed () = 1"
    let baseline = fingerprint recovery
    let invalid = check (signed exposed "let exposed () = \"invalid\"")
    match SignatureGate.capture invalid with
    | Error message when message.Contains "must pass F# checking" ->
        completed.Add { name = "type-error-rejected"; passed = true }
    | result -> failwithf "Expected a checking error, received %A." result
    if fingerprint recovery <> baseline then failwith "The recovered signature differs from its baseline."
    completed.Add { name = "recovery-after-type-error"; passed = true }
    let incompleteChecker = FSharpChecker.Create(keepAssemblyContents = false)
    let incompleteResults =
        incompleteChecker.ParseAndCheckProject { baseOptions with SourceFiles = [| signaturePath; implementationPath |]; UseScriptResolutionRules = false }
        |> Async.RunSynchronously
    match SignatureGate.capture incompleteResults with
    | Error message when message.Contains "AssemblyContents" ->
        completed.Add { name = "missing-implementation-contents-rejected"; passed = true }
    | result -> failwithf "Expected missing implementation contents to be rejected, received %A." result
    File.WriteAllText(Path.Combine(outputDirectory, "signature-results.json"), JsonSerializer.Serialize(completed.ToArray()))
    0
