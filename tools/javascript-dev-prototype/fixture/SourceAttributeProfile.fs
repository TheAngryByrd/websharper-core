module SourceAttributeProfile

open System
open System.IO
open System.Text.Json
open FSharp.Compiler.CodeAnalysis
open SourceAttributeGate

type CheckResult = { name: string; passed: bool }

[<EntryPoint>]
let main arguments =
    if arguments.Length <> 1 then invalidArg "arguments" "Supply a new artifact directory."
    let outputDirectory = Path.GetFullPath arguments[0]
    if Directory.Exists outputDirectory then invalidArg "arguments" "The artifact directory must not exist."
    Directory.CreateDirectory outputDirectory |> ignore
    let completed = ResizeArray<CheckResult>()

    let checker = FSharpChecker.Create()
    let projectOptions =
        checker.GetProjectOptionsFromCommandLineArgs(
            Path.Combine(outputDirectory, "Fixture.fsproj"),
            [| "--target:library"; "--targetprofile:netcore"; "--define:NET10_0"; "Fixture.fs" |])
    let parsingOptions, _ = checker.GetParsingOptionsFromProjectOptions projectOptions
    let projectProfile source =
        match captureWithOptions parsingOptions.LangVersionText parsingOptions.StrictIndentation
                  (FSharp.Compiler.CompilerEnvironment.GetConditionalDefinesForEditing parsingOptions) "Fixture.fs" source with
        | Ok value -> value
        | Error message -> failwith message
    let profile defines fileName text =
        match capture defines fileName text with
        | Ok value -> value
        | Error message -> failwith message
    let attributeComparison name expectedEqual original modified =
        let first = profile [] "Fixture.fs" original
        let second = profile [] "Fixture.fs" modified
        if (first.AttributeFingerprint = second.AttributeFingerprint) <> expectedEqual then
            failwithf "%s: expected equal attribute fingerprints = %b." name expectedEqual
        completed.Add { name = name; passed = true }
    let restricted name defines source expected =
        let actual = (profile defines "Fixture.fs" source).HasRestrictedDeclarations
        if actual <> expected then failwithf "%s: expected restriction = %b, received %b." name expected actual
        completed.Add { name = name; passed = true }
    attributeComparison "body-literal" true "let text = \"one\"" "let text = \"two\""
    attributeComparison "body-delimiter-string" true "let text = \"[<Fake>]\"" "let text = \"[<Other>]\""
    attributeComparison "body-delimiter-comments" true "(* [<Fake>] *)\nlet value = 1" "// [<Other>]\nlet value = 1"
    attributeComparison "attribute-whitespace-comments" true "[<Marker(1)>]\nlet value = 1" "[< Marker (* note *) ( 1 ) >]\nlet value = 1"
    attributeComparison "attribute-multiline" true "[<Marker(1)>]\nlet value = 1" "[<\n    Marker(\n        1\n    )\n>]\nlet value = 1"
    attributeComparison "attribute-argument" false "[<Marker(\"A\")>]" "[<Marker(\"B\")>]"
    attributeComparison "attribute-added" false "let value = 1" "[<Marker>]\nlet value = 1"
    attributeComparison "attribute-removed" false "[<Marker>]\nlet value = 1" "let value = 1"
    attributeComparison "attribute-reordered" false "[<First; Second>]" "[<Second; First>]"
    attributeComparison "abstract-parameter-attribute" false "type C = abstract M: [<Marker(\"A\")>] value: int -> int" "type C = abstract M: [<Marker(\"B\")>] value: int -> int"
    attributeComparison "abstract-return-attribute" false "type C =\n    [<return: Marker(\"A\")>]\n    abstract M: int -> int" "type C =\n    [<return: Marker(\"B\")>]\n    abstract M: int -> int"
    attributeComparison "attribute-string-delimiters" false "[<Marker(\">] [<A\")>]" "[<Marker(\">] [<B\")>]"
    attributeComparison "attribute-nested-arrays" false "[<Marker([|[|1; 2|]; [|3|]|])>]" "[<Marker([|[|1; 2|]; [|4|]|])>]"
    attributeComparison "attribute-multiline-string" false "[<Marker(\"\"\"A\n>] [<\nB\"\"\")>]" "[<Marker(\"\"\"A\n>] [<\nC\"\"\")>]"
    attributeComparison "body-verbatim-string" true "let text = @\"[<abstract interface delegate>]\"" "let text = @\"[<other>]\""
    attributeComparison "body-interpolated-string" true "let text = $\"[<abstract {1} interface>]\"" "let text = $\"[<delegate {2} other>]\""
    attributeComparison "body-nested-interpolation" true "let text = $\"outer { $\"middle { $\"inner {1} [<Fake>]\" }\" }\"" "let text = $\"outer { $\"middle { $\"inner {2} [<Other>]\" }\" }\""
    attributeComparison "generic-list-close" true "let types = [typeof<int>]" "let types = [typeof<string>]"
    restricted "abstract-token" [] "type C = abstract M: int -> int" true
    restricted "interface-token" [] "type C() = interface System.IDisposable with member _.Dispose() = ()" true
    restricted "delegate-token" [] "type D = delegate of int -> int" true
    restricted "keywords-in-strings" [] "let text = \"abstract interface delegate\"" false
    restricted "keywords-in-comments" [] "(* abstract (* interface *) delegate *)\nlet value = 1" false
    restricted "keywords-in-interpolation-text" [] "let text = $\"abstract {1} interface delegate\"" false
    restricted "inactive-keyword" [] "#if ACTIVE\ntype C = abstract M: int -> int\n#endif\nlet value = 1" false
    restricted "active-keyword" ["ACTIVE"] "#if ACTIVE\ntype C = abstract M: int -> int\n#endif\nlet value = 1" true

    for name, condition, expected in
        [ "project-compiled-define", "COMPILED", true
          "project-editing-define", "EDITING", true
          "project-interactive-define-absent", "INTERACTIVE", false
          "project-target-define", "NET10_0", true ] do
        let source = $"#if {condition}\ntype C = abstract M: int -> int\n#endif\nlet value = 1"
        let actual = (projectProfile source).HasRestrictedDeclarations
        if actual <> expected then
            failwithf "%s: expected restriction = %b, received %b." name expected actual
        completed.Add { name = name; passed = true }

    for condition in [ "COMPILED"; "EDITING" ] do
        let first = projectProfile $"#if {condition}\n[<First>]\n#endif\nlet value = 1"
        let second = projectProfile $"#if {condition}\n[<Second>]\n#endif\nlet value = 1"
        if first.AttributeFingerprint = second.AttributeFingerprint then
            failwithf "Attributes under %s did not change the fingerprint." condition
        completed.Add { name = $"project-{condition.ToLowerInvariant()}-attributes"; passed = true }
    let manyComments = String.replicate 40 "(* " + "abstract interface delegate [<Fake>]" + String.replicate 40 " *)"
    restricted "deep-comments" [] (manyComments + "\nlet value = 1") false
    let firstConditional = profile [] "Fixture.fs" "#if ACTIVE\n[<First>]\n#endif\nlet value = 1"
    let secondConditional = profile [] "Fixture.fs" "#if ACTIVE\n[<Second>]\n#endif\nlet value = 1"
    if firstConditional.AttributeFingerprint <> secondConditional.AttributeFingerprint then failwith "Inactive attributes changed the fingerprint."
    completed.Add { name = "inactive-attributes"; passed = true }
    match capture [] "Fixture.fs" "[<Marker(\"unfinished\")" with
    | Error _ -> completed.Add { name = "unclosed-attribute-rejected"; passed = true }
    | Ok _ -> failwith "An unclosed attribute span was accepted."
    let pair signature implementation =
        Map [ "Fixture.fsi", profile [] "Fixture.fsi" signature; "Fixture.fs", profile [] "Fixture.fs" implementation ]
    let checkPair name expectedAllowed baseline current =
        let actualAllowed = comparePair baseline current |> Result.isOk
        if actualAllowed <> expectedAllowed then failwithf "%s: expected allowed = %b." name expectedAllowed
        completed.Add { name = name; passed = true }
    let signature = "type C = abstract M: int -> int"
    checkPair "restricted-pair-body-edit" false (pair signature "let value = 1") (pair signature "let value = 2")
    checkPair "restricted-pair-unchanged" true (pair signature "let value = 1") (pair signature "let value = 1")
    checkPair "restriction-removed" false (pair signature "let value = 1") (pair "val value: int" "let value = 1")
    checkPair "restriction-added" false (pair "val value: int" "let value = 1") (pair signature "let value = 1")
    checkPair "ordinary-pair-body-edit" true (pair "val value: int" "let value = 1") (pair "val value: int" "let value = 2")
    checkPair "attribute-relocation-in-restricted-pair" false
        (pair "type C = abstract M: [<Marker>] first: int * second: int -> int" "let value = 1")
        (pair "type C = abstract M: first: int * [<Marker>] second: int -> int" "let value = 1")
    checkPair "pair-member-removed" false (pair signature "let value = 1") (Map ["Fixture.fsi", profile [] "Fixture.fsi" signature])
    checkPair "empty-pair-rejected" false Map.empty Map.empty
    File.WriteAllText(Path.Combine(outputDirectory, "source-profile-results.json"), JsonSerializer.Serialize(completed.ToArray()))
    0
