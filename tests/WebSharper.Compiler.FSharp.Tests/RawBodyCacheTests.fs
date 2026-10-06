module Compiler.RawBodyCacheTests

open System
open System.IO
open System.Collections
open System.Collections.Generic
open Microsoft.FSharp.Reflection
open NUnit.Framework
open WebSharper.Core
open WebSharper.Core.AST
open WebSharper.Compiler
open WebSharper.Compiler.FSharp
open Compiler.CheckedAssemblyTests

module Cache = RawBodyCache

let private source name hash : Cache.SourceSnapshot =
    { FileName = Path.Combine(Path.GetTempPath(), "raw-body-" + name + ".fs")
      ContentHash = hash }

let private first = source "first" "first-v1"
let private second = source "second" "second-v1"

let private key : Cache.BodyKey =
    { DeclaringType = TypeDefinition { Assembly = "CacheFixture"; FullName = "Fixture" }
      Method = Method { MethodName = "value"; Parameters = []; ReturnType = VoidType; Generics = 0 } }

let private requireBody body =
    match body with
    | Some body -> body
    | None -> failwith "The accepted body was not replayed."

[<Test>]
let ``Replay binds fresh parameters and isolates nested identifiers`` () =
    let session = Cache.Session()
    let parameter = Id.New("parameter", mut = false)
    let local = Id.New("local", mut = false)
    let inner = Id.New("inner", mut = false)
    let body = Let(local, Var parameter, Function([inner], None, None, Return (Sequential [Var local; Var inner])))
    let baseline = session.BeginAttempt("context", [first], 0)
    Assert.That(baseline.Capture(first.FileName, key, [parameter], body), Is.True, "The closed body must be captured.")
    baseline.Commit()
    parameter.Name <- Some "changed-original-parameter"
    local.Name <- Some "changed-original-local"
    inner.Name <- Some "changed-original-inner"
    let freshParameter = Id.New("parameter", mut = false)
    let replay = session.BeginAttempt("context", [first], 1)
    let firstBody = replay.TryReplay(first.FileName, key, [freshParameter]) |> requireBody
    match firstBody with
    | Let(clonedLocal, Var usedParameter, Function([clonedInner], None, None, Return (Sequential [Var usedLocal; Var usedInner]))) ->
        Assert.That(Object.ReferenceEquals(usedParameter, freshParameter), Is.True, "The body must use the current parameter object.")
        Assert.That(Object.ReferenceEquals(clonedLocal, usedLocal), Is.True, "A local binder and use must share one cloned object.")
        Assert.That(Object.ReferenceEquals(clonedInner, usedInner), Is.True, "A lambda binder and use must share one cloned object.")
        Assert.That((clonedLocal = local), Is.False, "The replay must have a fresh local identity.")
        Assert.That((clonedInner = inner), Is.False, "The replay must have a fresh lambda identity.")
        Assert.That(clonedLocal.Name, Is.EqualTo(Some "local"), "Capture must detach the original mutable name.")
        clonedLocal.Name <- Some "changed-replay-local"
        clonedInner.Name <- Some "changed-replay-inner"
    | _ -> Assert.Fail("The replay changed the body structure.")
    replay.Commit()
    let next = session.BeginAttempt("context", [first], 1)
    let nextParameter = Id.New("parameter", mut = false)
    match next.TryReplay(first.FileName, key, [nextParameter]) |> requireBody with
    | Let(clonedLocal, Var usedParameter, Function([clonedInner], _, _, _)) ->
        Assert.That(clonedLocal.Name, Is.EqualTo(Some "local"), "A replay must not mutate the accepted snapshot.")
        Assert.That(clonedInner.Name, Is.EqualTo(Some "inner"), "Nested identifiers must be detached on every replay.")
        Assert.That(Object.ReferenceEquals(usedParameter, nextParameter), Is.True, "Each replay must rebind parameters.")
    | _ -> Assert.Fail("The second replay changed the body structure.")
    Assert.That(next.Statistics.Hits, Is.EqualTo(1), "The second generation must reuse its accepted snapshot.")
    next.Discard()

[<Test>]
let ``Mutually recursive bindings remain closed after replay`` () =
    let session = Cache.Session()
    let left = Id.New("left", mut = false)
    let right = Id.New("right", mut = false)
    let body = LetRec([left, Var right; right, Value (Int 1)], Var left)
    let baseline = session.BeginAttempt("context", [first], 0)
    Assert.That(baseline.Capture(first.FileName, key, [], body), Is.True, "Recursive values must see all recursive binders.")
    baseline.Commit()
    let attempt = session.BeginAttempt("context", [first], 1)
    match attempt.TryReplay(first.FileName, key, []) |> requireBody with
    | LetRec([newLeft, Var usedRight; newRight, Value (Int 1)], Var usedLeft) ->
        Assert.That(Object.ReferenceEquals(newLeft, usedLeft), Is.True, "The recursive result must use the cloned binder.")
        Assert.That(Object.ReferenceEquals(newRight, usedRight), Is.True, "Forward recursive references must use the cloned binder.")
        Assert.That(newLeft = left || newRight = right, Is.False, "Neither binder can retain its original identity.")
    | _ -> Assert.Fail("Recursive binding structure changed.")
    attempt.Discard()

[<Test>]
let ``Unsupported shapes and metadata variants cannot enter the cache`` () =
    let local = Id.New("local", mut = false)
    let free = Id.New("free", mut = false)
    let typed = Id.New("typed", typ = TSType (TSType.Typeof free))
    let cases =
        [ "equal metadata variants", [], Let(local, Value (Int 1), Var(local.ToMutable()))
          "free variable", [], Var free
          "out of scope lambda variable", [], Sequential [Function([local], None, None, Return (Var local)); Var local]
          "global identifier", [], Var(Id.Global())
          "import identifier", [], Var(Id.Import())
          "source type identifier", [], Var(Id.SourceType())
          "negative parameter", [Id.Global()], Value (Int 1)
          "byte array literal", [], Value (ByteArray [| 1uy |])
          "uint16 array literal", [], Value (UInt16Array [| 1us |])
          "typed identifier", [typed], Var typed
          "imported address", [], GlobalAccess { Module = ImportedModule free; Address = [] }
          "inline hole", [], Hole 0
          "this expression", [], JSThis
          "this binding", [], Function([], Some local, None, Return (Var local))
          "unsupported binding", [], NewVar(local, Value (Int 1))
          "unsupported statement", [], StatementExpr(While(Value (Bool true), Empty), None) ]
    for name, parameters, body in cases do
        let session = Cache.Session()
        let attempt = session.BeginAttempt("context", [first], 0)
        Assert.That(attempt.Capture(first.FileName, key, parameters, body), Is.False, name)
        Assert.That(attempt.Statistics.Rejected, Is.EqualTo(1), name)
        attempt.Commit()
        let replay = session.BeginAttempt("context", [first], 1)
        Assert.That(replay.TryReplay(first.FileName, key, parameters).IsNone, Is.True, name + " must not survive commit.")
        replay.Discard()

[<Test>]
let ``Reuse stops at the first changed source even when the suffix is unchanged`` () =
    let session = Cache.Session()
    let baseline = session.BeginAttempt("context", [first; second], 0)
    Assert.That(baseline.Capture(first.FileName, key, [], Value (Int 1)), Is.True)
    Assert.That(baseline.Capture(second.FileName, key, [], Value (Int 2)), Is.True)
    baseline.Commit()
    let changed = { first with ContentHash = "first-v2" }
    let attempt = session.BeginAttempt("context", [changed; second], 2)
    Assert.That(attempt.TryReplay(first.FileName, key, []).IsNone, Is.True, "Changed source cannot be reused.")
    Assert.That(attempt.TryReplay(second.FileName, key, []).IsNone, Is.True, "An unchanged suffix cannot be reused.")
    attempt.Discard()
    let prefixOnly = session.BeginAttempt("context", [first; { second with ContentHash = "second-v2" }], 2)
    Assert.That(prefixOnly.TryReplay(first.FileName, key, []), Is.EqualTo(Some (Value (Int 1))), "The unchanged prefix can be reused.")
    Assert.That(prefixOnly.TryReplay(second.FileName, key, []).IsNone, Is.True, "The changed second file cannot be reused.")
    prefixOnly.Discard()

[<Test>]
let ``Context order and caller limits prevent reuse`` () =
    let session = Cache.Session()
    let baseline = session.BeginAttempt("context", [first; second], 0)
    Assert.That(baseline.Capture(first.FileName, key, [], Value (Int 1)), Is.True)
    baseline.Commit()
    for context, sources, prefix in [ "different", [first; second], 2; "context", [second; first], 2; "context", [first; second], 0 ] do
        let attempt = session.BeginAttempt(context, sources, prefix)
        Assert.That(attempt.TryReplay(first.FileName, key, []).IsNone, Is.True, "Eligibility must not exceed the fixed input and prefix boundary.")
        attempt.Discard()

[<Test>]
let ``Discard preserves the last accepted generation and commit replaces it`` () =
    let session = Cache.Session()
    let baseline = session.BeginAttempt("context", [first], 0)
    Assert.That(baseline.Capture(first.FileName, key, [], Value (Int 1)), Is.True)
    baseline.Commit()
    let changed = { first with ContentHash = "first-v2" }
    let failed = session.BeginAttempt("context", [changed], 0)
    Assert.That(failed.Capture(changed.FileName, key, [], Value (Int 2)), Is.True)
    failed.Discard()
    let recovered = session.BeginAttempt("context", [first], 1)
    Assert.That(recovered.TryReplay(first.FileName, key, []), Is.EqualTo(Some (Value (Int 1))), "Discard must not replace the accepted snapshot.")
    recovered.Discard()
    let accepted = session.BeginAttempt("context", [changed], 0)
    Assert.That(accepted.Capture(changed.FileName, key, [], Value (Int 2)), Is.True)
    accepted.Commit()
    let replay = session.BeginAttempt("context", [changed], 1)
    Assert.That(replay.TryReplay(changed.FileName, key, []), Is.EqualTo(Some (Value (Int 2))), "Commit must install the new generation.")
    replay.Discard()

[<Test>]
let ``Attempts reject invalid lifecycle and parameter changes`` () =
    let session = Cache.Session()
    Assert.Throws<ArgumentException>(fun () -> session.BeginAttempt("", [first], 0) |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> session.BeginAttempt("context", [first; first], 0) |> ignore) |> ignore
    Assert.Throws<ArgumentException>(fun () -> session.BeginAttempt("context", [first], 2) |> ignore) |> ignore
    let parameter = Id.New("parameter", mut = false)
    let baseline = session.BeginAttempt("context", [first], 0)
    Assert.Throws<InvalidOperationException>(fun () -> session.BeginAttempt("context", [first], 0) |> ignore) |> ignore
    Assert.That(baseline.Capture(first.FileName, key, [parameter], Var parameter), Is.True)
    baseline.Commit()
    Assert.Throws<InvalidOperationException>(fun () -> baseline.Commit()) |> ignore
    let attempt = session.BeginAttempt("context", [first], 1)
    Assert.That(attempt.TryReplay(first.FileName, key, []).IsNone, Is.True, "Different parameter counts must select conversion.")
    Assert.That(attempt.TryReplay(first.FileName, key, [Id.New("parameter", mut = true)]).IsNone, Is.True, "Different parameter metadata must select conversion.")
    attempt.Discard()
    Assert.Throws<InvalidOperationException>(fun () -> attempt.Capture(first.FileName, key, [], Undefined) |> ignore) |> ignore

let private renderWithMaps assemblyName (compilation: Compilation) =
    let current = compilation.ToCurrentMetadata()
    JavaScriptPackager.packageAssembly JavaScript.JavaScript Metadata.Info.Empty current assemblyName false None JavaScriptPackager.EntryPointStyle.OptionalEntryPoint
    |> Array.map (fun (fileName, program) ->
        let transformed, _ = JavaScriptWriter.transformProgram JavaScript.JavaScript JavaScript.Readable program
        let text, sourceMap, _ = JavaScriptPackager.programToString JavaScript.Readable (fun () -> JavaScript.Writer.CodeWriter(sourceMap = true)) transformed false
        fileName, text, sourceMap)
    |> Array.sortBy (fun (name, _, _) -> name)

let private assertMetadataEquivalent expected actual =
    let forward = Dictionary<Id, Id>()
    let reverse = Dictionary<Id, Id>()
    let rec equal (path: string) (expected: obj) (actual: obj) =
        if isNull expected || isNull actual then
            Assert.That(actual, Is.EqualTo(expected), path)
        else
            let typ = expected.GetType()
            Assert.That(actual.GetType(), Is.EqualTo(typ), path + " type")
            match expected, actual with
            | (:? Id as left), (:? Id as right) ->
                if compare left (Id.Global()) <= 0 || compare right (Id.Global()) <= 0 then
                    Assert.That(right, Is.EqualTo(left), path + " reserved identity")
                else
                    match forward.TryGetValue left with
                    | true, mapped -> Assert.That(right, Is.EqualTo(mapped), path + " repeated identity")
                    | false, _ ->
                        Assert.That(reverse.ContainsKey right, Is.False, path + " distinct identities must not collapse")
                        forward.Add(left, right)
                        reverse.Add(right, left)
                equal (path + ".Name") (box left.Name) (box right.Name)
                equal (path + ".Mutable") (box left.IsMutable) (box right.IsMutable)
                equal (path + ".StrongName") (box left.HasStrongName) (box right.HasStrongName)
                equal (path + ".Optional") (box left.IsOptional) (box right.IsOptional)
                equal (path + ".Rest") (box left.IsRest) (box right.IsRest)
                equal (path + ".Type") (box left.VarType) (box right.VarType)
            | (:? IDictionary as left), (:? IDictionary as right) ->
                Assert.That(right.Count, Is.EqualTo(left.Count), path + " dictionary count")
                for entry in left do
                    let entry = entry :?> DictionaryEntry
                    Assert.That(right.Contains entry.Key, Is.True, path + " dictionary key")
                    equal (path + "[" + string entry.Key + "]") entry.Value right[entry.Key]
            | _ when FSharpType.IsRecord typ ->
                let fields = FSharpType.GetRecordFields typ
                let left = FSharpValue.GetRecordFields expected
                let right = FSharpValue.GetRecordFields actual
                Array.iteri (fun index (field: Reflection.PropertyInfo) -> equal (path + "." + field.Name) left[index] right[index]) fields
            | _ when FSharpType.IsUnion typ ->
                let leftCase, left = FSharpValue.GetUnionFields(expected, typ)
                let rightCase, right = FSharpValue.GetUnionFields(actual, typ)
                Assert.That(rightCase.Tag, Is.EqualTo(leftCase.Tag), path + " union case")
                Array.iteri (fun index value -> equal (path + "." + leftCase.Name + string index) value right[index]) left
            | _ when FSharpType.IsTuple typ ->
                let left = FSharpValue.GetTupleFields expected
                let right = FSharpValue.GetTupleFields actual
                Array.iteri (fun index value -> equal (path + ".Item" + string index) value right[index]) left
            | (:? IEnumerable as left), (:? IEnumerable as right) when typ <> typeof<string> ->
                let left = left |> Seq.cast<obj> |> Seq.toArray
                let right = right |> Seq.cast<obj> |> Seq.toArray
                Assert.That(right.Length, Is.EqualTo(left.Length), path + " collection length")
                Array.iteri (fun index value -> equal (path + "[" + string index + "]") value right[index]) left
            | _ when typ.IsGenericType && typ.GetGenericTypeDefinition() = typedefof<KeyValuePair<_, _>> ->
                for property in ["Key"; "Value"] do
                    let info = typ.GetProperty property
                    equal (path + "." + property) (info.GetValue expected) (info.GetValue actual)
            | _ -> Assert.That(actual, Is.EqualTo(expected), path)
    equal "metadata" (box expected) (box actual)

[<Test>]
let ``Two cached compilations preserve JavaScript maps metadata dependencies and diagnostics`` () =
    use project = new SourceProject("module Fixture\nlet echo (value: int) = value\nlet nested (value: int) = (fun (other: int) -> value) value\n")
    let checkedAssembly = project.CheckedAssembly
    let compiler = WebSharperFSharpCompiler(FSharp.Compiler.CodeAnalysis.FSharpChecker.Create())
    compiler.UseGraphs <- true
    let compileFresh() = compiler.CompileCheckedAssembly(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config)
    let fresh = compileFresh()
    assertTranslated fresh
    let expectedOutput = renderWithMaps project.AssemblyName fresh
    Assert.That(expectedOutput |> Array.exists (fun (_, _, map) -> map.IsSome), Is.True, "The fixture must emit a source map.")
    let expectedMetadata = fresh.ToCurrentMetadata()
    let expectedDependencies = fresh.ToCurrentMetadata().Dependencies
    let secondFresh = compileFresh()
    Assert.That(renderWithMaps project.AssemblyName secondFresh, Is.EqualTo(expectedOutput), "Fresh compilations must provide a stable output control.")
    assertMetadataEquivalent expectedMetadata (secondFresh.ToCurrentMetadata())
    let session = Cache.Session()
    let snapshots: Cache.SourceSnapshot list = [{ FileName = project.SourcePath; ContentHash = "fixture-v1" }]
    let baseline = session.BeginAttempt("fixture-context", snapshots, 0)
    let initial = compiler.CompileCheckedAssemblyWithCache(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config, baseline)
    assertTranslated initial
    Assert.That(baseline.Statistics.Captured, Is.GreaterThan(0), "The fixture must populate the raw-body cache.")
    Assert.That(renderWithMaps project.AssemblyName initial, Is.EqualTo(expectedOutput), "Snapshot capture must not change output.")
    baseline.Commit()
    for iteration in 1..2 do
        let attempt = session.BeginAttempt("fixture-context", snapshots, 1)
        let replay = compiler.CompileCheckedAssemblyWithCache(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config, attempt)
        assertTranslated replay
        Assert.That(attempt.Statistics.Hits, Is.GreaterThan(0), sprintf "Replay %d must actually use cached bodies." iteration)
        Assert.That(renderWithMaps project.AssemblyName replay, Is.EqualTo(expectedOutput), "JavaScript and source maps must match fresh conversion.")
        assertMetadataEquivalent expectedMetadata (replay.ToCurrentMetadata())
        Assert.That(replay.ToCurrentMetadata().Dependencies, Is.EqualTo(expectedDependencies), "Dependency graph contents must match fresh conversion.")
        Assert.That(replay.Errors, Is.EqualTo(fresh.Errors), "Errors must match fresh conversion.")
        Assert.That(replay.Warnings, Is.EqualTo(fresh.Warnings), "Warnings must match fresh conversion.")
        attempt.Commit()

[<Test>]
let ``Custom type effects select fresh conversion on every attempt`` () =
    use project = new SourceProject("module Fixture\nlet make (value: int) = {| Value = value |}\n")
    let checkedAssembly = project.CheckedAssembly
    let compiler = WebSharperFSharpCompiler(FSharp.Compiler.CodeAnalysis.FSharpChecker.Create())
    let fresh = compiler.CompileCheckedAssembly(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config)
    assertTranslated fresh
    let expected = renderWithMaps project.AssemblyName fresh
    let session = Cache.Session()
    let sources: Cache.SourceSnapshot list = [{ FileName = project.SourcePath; ContentHash = "effects-v1" }]
    for iteration in 0..1 do
        let attempt = session.BeginAttempt("effects-context", sources, iteration)
        let result = compiler.CompileCheckedAssemblyWithCache(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config, attempt)
        assertTranslated result
        Assert.That(attempt.Statistics.Rejected, Is.GreaterThan(0), "Anonymous record registration must reject raw-body capture.")
        Assert.That(attempt.Statistics.Captured, Is.Zero, "An observed registration cannot enter the cache.")
        Assert.That(attempt.Statistics.Hits, Is.Zero, "The second attempt must still perform conversion.")
        Assert.That(renderWithMaps project.AssemblyName result, Is.EqualTo(expected), "Fallback must preserve output and maps.")
        assertMetadataEquivalent (fresh.ToCurrentMetadata()) (result.ToCurrentMetadata())
        attempt.Commit()

[<Test>]
let ``Downstream translation errors preserve diagnostics and can be discarded`` () =
    use project = new SourceProject("module Fixture\nlet read () = System.Environment.GetEnvironmentVariable(\"CACHE_FIXTURE\")\n")
    let checkedAssembly = project.CheckedAssembly
    let compiler = WebSharperFSharpCompiler(FSharp.Compiler.CodeAnalysis.FSharpChecker.Create())
    let fresh = compiler.CompileCheckedAssembly(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config)
    Assert.That(fresh.Errors, Is.Not.Empty, "The fixture must reach a translation failure.")
    let session = Cache.Session()
    let sources: Cache.SourceSnapshot list = [{ FileName = project.SourcePath; ContentHash = "failure-v1" }]
    let failed = session.BeginAttempt("failure-context", sources, 0)
    let result = compiler.CompileCheckedAssemblyWithCache(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config, failed)
    Assert.That(result.Errors, Is.EqualTo(fresh.Errors), "Cached conversion must retain downstream errors and positions.")
    Assert.That(result.Warnings, Is.EqualTo(fresh.Warnings), "Cached conversion must retain warnings.")
    failed.Discard()
    let next = session.BeginAttempt("failure-context", sources, 1)
    compiler.CompileCheckedAssemblyWithCache(Metadata.Info.Empty, project.AssemblyName, checkedAssembly, project.Config, next) |> ignore
    Assert.That(next.Statistics.Hits, Is.Zero, "A discarded compilation cannot supply a cache baseline.")
    next.Discard()
