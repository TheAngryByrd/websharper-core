#r "../bin/Release/net10.0/JavaScriptDevPrototype.dll"

open System
open System.IO
open JavaScriptDevPrototype

let outputRoot = Path.Combine(Path.GetTempPath(), "javascript-containment-fixture")

let expectInvalidOperation name action =
    let rejected =
        try
            action () |> ignore
            false
        with :? InvalidOperationException -> true
    if not rejected then failwithf "%s: the path was accepted." name

let resourcePathRejectsTraversal () =
    expectInvalidOperation "resourcePathRejectsTraversal" (fun () ->
        resourcePath outputRoot "A" "../../escape.txt")

let resourcePathRejectsAbsoluteName () =
    expectInvalidOperation "resourcePathRejectsAbsoluteName" (fun () ->
        resourcePath outputRoot "A" (Path.Combine(outputRoot, "absolute.txt")))

let generatedPathRejectsTraversal () =
    expectInvalidOperation "generatedPathRejectsTraversal" (fun () ->
        generatedPath outputRoot "../escape.txt")

let generatedPathRejectsAbsoluteName () =
    expectInvalidOperation "generatedPathRejectsAbsoluteName" (fun () ->
        generatedPath outputRoot (Path.Combine(outputRoot, "absolute.txt")))

let resourcePathKeepsSharedSourceInsideResources () =
    let actual = resourcePath outputRoot "A" "../Source/A/Client.fs"
    let expected = Path.GetFullPath(Path.Combine(outputRoot, "resources", "Source", "A", "Client.fs"))
    let resolved = Path.GetFullPath(actual, outputRoot)
    if actual <> "resources/Source/A/Client.fs" || resolved <> expected then
        failwithf "resourcePathKeepsSharedSourceInsideResources: expected %s, received %s." expected resolved

resourcePathRejectsTraversal ()
resourcePathRejectsAbsoluteName ()
generatedPathRejectsTraversal ()
generatedPathRejectsAbsoluteName ()
resourcePathKeepsSharedSourceInsideResources ()
