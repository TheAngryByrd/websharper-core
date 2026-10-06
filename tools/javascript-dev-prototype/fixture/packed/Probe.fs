module PackedOutputProbe

open System
open System.Buffers.Binary
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open JavaScriptDevPrototype

let require condition message = if not condition then failwith message
let unwrap = function Ok value -> value | Error message -> failwith message
let create resources = PackedOutput.create PackedOutput.defaultLimits resources |> unwrap
let expectError label result =
    match result with
    | Error _ -> ()
    | Ok _ -> failwith (label + ": the invalid pack was accepted.")
let hash (bytes: byte[]) = SHA256.HashData bytes |> Convert.ToHexString

[<EntryPoint>]
let main _ =
    let directory = Path.Combine(Path.GetTempPath(), "javascript-packed-probe-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory directory |> ignore
    let cases = ResizeArray<string>()
    let run name action = action(); cases.Add name
    let resources = [| "bundle/modules/z.bin", [| 0uy; 255uy; 128uy |]; "bundle/modules/a.js", Encoding.UTF8.GetBytes "export const x = 1;" |]
    let pack = create resources
    let bytes = PackedOutput.content pack
    let headerLength = int (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)))
    run "HeaderAndPayloadMatchVirtualFiles" (fun () ->
        use header = JsonDocument.Parse(ReadOnlyMemory<byte>(bytes, 4, headerLength))
        require (header.RootElement.GetProperty("version").GetInt32() = 1) "The pack version is incorrect."
        require (header.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq = set ["version"; "files"]) "The pack header contains unexpected fields."
        let entries = header.RootElement.GetProperty("files").EnumerateArray() |> Seq.toArray
        require (entries |> Array.map (fun entry -> entry.GetProperty("path").GetString()) = [| "bundle/modules/a.js"; "bundle/modules/z.bin" |]) "The pack paths are not ordinal-sorted."
        let mutable offset = 4 + headerLength
        for entry in entries do
            require (entry.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq = set ["path"; "sha256"; "bytes"]) "A pack entry contains changed flags or unexpected fields."
            let path = entry.GetProperty("path").GetString()
            let length = entry.GetProperty("bytes").GetInt32()
            let expected = resources |> Array.find (fst >> (=) path) |> snd
            let payload = bytes[offset .. offset + length - 1]
            require (payload = expected && hash payload = entry.GetProperty("sha256").GetString()) ("The pack payload differs from its manifest: " + path)
            offset <- offset + length
        require (offset = bytes.Length) "The pack contains unaccounted trailing bytes.")
    run "InputOrderDoesNotChangePack" (fun () ->
        require (PackedOutput.content (create (Array.rev resources)) = bytes) "Input order changed the pack.")
    run "PackOwnsInputAndReturnedBytes" (fun () ->
        let input = [| 7uy; 8uy |]
        let owned = create [| "bundle/modules/owned.bin", input |]
        let expected = PackedOutput.content owned
        input[0] <- 99uy
        let exposed = PackedOutput.content owned
        exposed[0] <- 255uy
        require (PackedOutput.content owned = expected) "A caller changed the pack through an aliased byte array.")
    run "EmptyFileAndEmptyPackAreRepresentable" (fun () ->
        let emptyFile = create [| "bundle/modules/empty.js", [||] |]
        require ((PackedOutput.files emptyFile).Head.bytes = 0) "The empty file length is incorrect."
        require (PackedOutput.files (create [||]) |> List.isEmpty) "The empty pack has file entries.")
    run "RejectUnsafePaths" (fun () ->
        for path in [""; "/absolute"; "C:/absolute"; "bundle/modulesx/a.js"; "bundle/modules/../a.js"; "bundle/modules/./a.js"; "bundle/modules//a.js"; "bundle/modules/a\\b.js"; "bundle/modules/name./a.js"; "bundle/modules/name /a.js"; "bundle/modules/CON.js"; "bundle/modules/a:stream"; "bundle/modules/a\u0000b"; "bundle/modules/" + String([| char 0xD800 |])] do
            expectError path (PackedOutput.create PackedOutput.defaultLimits [| path, [||] |]))
    run "RejectDuplicateCaseAndAncestorCollisions" (fun () ->
        for paths in [["bundle/modules/a.js"; "bundle/modules/a.js"]; ["bundle/modules/a.js"; "bundle/modules/A.js"]; ["bundle/modules/a.js"; "bundle/modules/a.js/child.js"]] do
            expectError "collision" (PackedOutput.create PackedOutput.defaultLimits (paths |> List.map (fun path -> path, [||]) |> List.toArray)))
    run "RejectNullInputs" (fun () ->
        expectError "collection" (PackedOutput.create PackedOutput.defaultLimits null)
        expectError "content" (PackedOutput.create PackedOutput.defaultLimits [| "bundle/modules/null.js", null |]))
    run "EnforceFilePathHeaderAndPackBounds" (fun () ->
        let limits = PackedOutput.defaultLimits
        PackedOutput.create { limits with MaximumFiles = resources.Length; MaximumHeaderBytes = headerLength; MaximumPackBytes = bytes.Length } resources |> unwrap |> ignore
        for bounded in [{ limits with MaximumFiles = resources.Length - 1 }; { limits with MaximumHeaderBytes = headerLength - 1 }; { limits with MaximumPackBytes = bytes.Length - 1 }] do
            expectError "size limit" (PackedOutput.create bounded resources)
        let path = "bundle/modules/λ.js"
        let pathLength = Encoding.UTF8.GetByteCount path
        PackedOutput.create { limits with MaximumPathBytes = pathLength } [| path, [||] |] |> unwrap |> ignore
        expectError "UTF-8 path limit" (PackedOutput.create { limits with MaximumPathBytes = pathLength - 1 } [| path, [||] |])
        expectError "invalid limits" (PackedOutput.create { limits with MaximumPackBytes = -1 } resources))
    let options = { Project = Path.Combine(directory, "Fixture.fsproj"); ArgumentsJson = "unused"; Output = Path.Combine(directory, "output"); Bundle = None; RawBodyCache = RawBodyCacheMode.Disabled }
    let publish = preparePackedPublisher (preparePublisher options)
    let physicalPath = Path.Combine(options.Output, "bundle/modules.wsassets")
    let manifestPath = Path.Combine(options.Output, ".javascript-dev-prototype.json")
    let firstFiles, firstRemoved, firstDescriptor = publish pack
    run "PublishOnePhysicalFileWithVirtualManifest" (fun () ->
        require (firstFiles.Length = 2 && (firstFiles |> Array.forall _.changed) && firstRemoved.Length = 0) "The initial virtual manifest is incorrect."
        require (firstDescriptor.path = "bundle/modules.wsassets" && firstDescriptor.version = 1 && firstDescriptor.sha256 = hash bytes && firstDescriptor.bytes = bytes.Length) "The physical descriptor is incorrect."
        require (File.ReadAllBytes physicalPath = bytes) "The physical pack differs from the codec output."
        use manifest = JsonDocument.Parse(File.ReadAllBytes manifestPath)
        require (manifest.RootElement.GetProperty("files").EnumerateArray() |> Seq.map _.GetString() |> Seq.toList = ["bundle/modules.wsassets"]) "The publisher owned virtual files instead of one pack."
        require (not (Directory.Exists(Path.Combine(options.Output, "bundle/modules")))) "The packed publisher created a virtual output tree.")
    run "NoOpRetainsPackBytesAndWriteTimes" (fun () ->
        let marker = DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        File.SetLastWriteTimeUtc(physicalPath, marker)
        File.SetLastWriteTimeUtc(manifestPath, marker)
        let files, removed, descriptor = publish (create (Array.rev resources))
        require (files |> Array.forall (fun file -> not file.changed)) "An unchanged virtual file was marked changed."
        require (removed.Length = 0 && descriptor = firstDescriptor) "An unchanged request changed the manifest or descriptor."
        require (File.GetLastWriteTimeUtc physicalPath = marker && File.GetLastWriteTimeUtc manifestPath = marker) "An unchanged request rewrote physical files.")
    run "TamperedPhysicalPackIsRepaired" (fun () ->
        File.WriteAllBytes(physicalPath, [| 0uy |])
        let files, _, descriptor = publish pack
        require (File.ReadAllBytes physicalPath = bytes && descriptor = firstDescriptor) "The tampered pack was not repaired."
        require (files |> Array.forall (fun file -> not file.changed)) "Physical tampering changed accepted virtual hashes.")
    let nextPack = create [| "bundle/modules/a.js", Encoding.UTF8.GetBytes "export const x = 2;"; "bundle/modules/new.js", [||] |]
    run "PublicationFailureRollsBackAndRetainsVirtualBaseline" (fun () ->
        let ownership = File.ReadAllBytes manifestPath
        File.Delete manifestPath
        Directory.CreateDirectory manifestPath |> ignore
        let failed =
            try publish nextPack |> ignore; false
            with :? IOException | :? UnauthorizedAccessException -> true
        require failed "The blocked ownership manifest did not fail publication."
        require (File.ReadAllBytes physicalPath = bytes) "The failed publication did not restore the prior pack."
        Directory.Delete manifestPath
        File.WriteAllBytes(manifestPath, ownership)
        let recovered, removed, descriptor = publish pack
        require (recovered |> Array.forall (fun file -> not file.changed)) "A failed publication advanced accepted virtual hashes."
        require (removed.Length = 0 && descriptor = firstDescriptor) "Recovery did not retain the accepted virtual baseline.")
    run "SuccessfulPublicationAdvancesVirtualHashesAndRemovals" (fun () ->
        let files, removed, _ = publish nextPack
        require (files |> Array.forall _.changed) "Successful replacement did not report changed virtual files."
        require (removed = [| "bundle/modules/z.bin" |]) "Virtual removal paths are incorrect."
        let unchanged, deleted, _ = publish nextPack
        require (unchanged |> Array.forall (fun file -> not file.changed)) "The successful virtual hashes were not retained."
        require (deleted.Length = 0) "An unchanged pack repeated removals.")
    run "UnownedPhysicalFileIsPreserved" (fun () ->
        let otherOptions = { options with Output = Path.Combine(directory, "unowned") }
        let otherPublish = preparePackedPublisher (preparePublisher otherOptions)
        let target = Path.Combine(otherOptions.Output, "bundle/modules.wsassets")
        Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
        let unowned = Encoding.UTF8.GetBytes "unowned"
        File.WriteAllBytes(target, unowned)
        let rejected = try otherPublish pack |> ignore; false with :? InvalidOperationException -> true
        require rejected "An unowned physical file was overwritten."
        require (File.ReadAllBytes target = unowned) "The unowned file changed after rejection."
        File.Delete target
        let recovered, _, _ = otherPublish pack
        require (recovered |> Array.forall _.changed) "An unowned-file rejection advanced accepted virtual hashes.")
    File.WriteAllText(Path.Combine(directory, "summary.json"), JsonSerializer.Serialize {| status = "passed"; cases = cases.ToArray(); artifacts = directory |})
    0
