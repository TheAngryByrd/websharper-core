module Compiler.BundleResourceOverlayTests

open System
open System.IO
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open NUnit.Framework
open WebSharper.Core.AST
open WebSharper.Compiler
open WebSharper.Compiler.CommandTools

module Metadata = WebSharper.Core.Metadata

type private BundleFixture() =
    let directory = Path.Combine(Path.GetTempPath(), "ws-bundle-overlay-" + Guid.NewGuid().ToString("N"))
    let checker = FSharpChecker.Create()
    let logger = EmptyLogger() :> LoggerBase
    let loaderErrors = ResizeArray<string>()
    let loader = Loader.Create (AssemblyResolver.Create()) loaderErrors.Add

    do Directory.CreateDirectory(directory) |> ignore

    member _.CreateReference(name: string, sourceText: string, workerText: string) =
        let sourcePath = Path.Combine(directory, name + ".fs")
        let sourceResource = Path.Combine(directory, name + ".source.txt")
        let workerResource = Path.Combine(directory, name + ".worker.txt")
        let assemblyPath = Path.Combine(directory, name + ".dll")
        File.WriteAllText(sourcePath, "module Reference\nlet value = 1\n")
        File.WriteAllText(sourceResource, sourceText)
        File.WriteAllText(workerResource, workerText)
        let arguments =
            [|
                "fsc.exe"
                "--target:library"
                "--targetprofile:netcore"
                "--noframework"
                "--simpleresolution"
                "--out:" + assemblyPath
                let runtimeAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") :?> string
                for path in runtimeAssemblies.Split(Path.PathSeparator) |> Array.distinct do
                    "-r:" + path
                "-r:" + typeof<unit>.Assembly.Location
                $"--resource:{sourceResource},../Source/{name}/Page.fs"
                $"--resource:{workerResource},../workers/{name}.worker.js"
                sourcePath
            |]
        let diagnostics, _ = checker.Compile(arguments) |> Async.RunSynchronously
        let errors = diagnostics |> Array.filter (fun diagnostic -> diagnostic.Severity = FSharpDiagnosticSeverity.Error)
        Assert.That(errors, Is.Empty, sprintf "The reference fixture must compile: %A" errors)
        Assert.That(File.Exists assemblyPath, Is.True, "The reference fixture must produce its assembly.")
        let assembly = loader.LoadFile(assemblyPath, false)
        Assert.That(loaderErrors, Is.Empty, sprintf "The reference fixture must load: %A" loaderErrors)
        assembly

    member _.Run(name, sources, references, extraBundles, overlays) =
        let outputDirectory = Path.Combine(directory, name)
        let config =
            { WsConfig.Empty with
                ProjectFile = Path.Combine(directory, "Entry.fsproj")
                AssemblyFile = Path.Combine(directory, "Entry.dll")
                ProjectType = Some BundleOnly
                OutputDir = Some outputDirectory
                SourceMap = not (List.isEmpty sources)
                DeadCodeElimination = Some false }
        let referenceMetadata = { Metadata.Info.Empty with ExtraBundles = Set.ofList extraBundles }
        let compilation = Compilation(referenceMetadata)
        compilation.AssemblyName <- "Entry"
        let statements =
            sources
            |> List.map (fun sourceName ->
                let position = { FileName = sourceName; Start = 1, 0; End = 1, 10 }
                StatementSourcePos(position, Throw(Value(Literal.String sourceName))))
        compilation.EntryPoint <- Some(Block statements)
        match overlays with
        | None -> Bundling.Bundle config logger [referenceMetadata] Metadata.Info.Empty compilation [] references []
        | Some overlays -> Bundling.BundleWithResourceOverlays overlays config logger [referenceMetadata] Metadata.Info.Empty compilation [] references []
        Assert.That(compilation.Errors, Is.Empty, sprintf "The fixture must bundle without errors: %A" compilation.Errors)
        outputDirectory

    interface IDisposable with
        member _.Dispose() = Directory.Delete(directory, true)

let private referenceName = "WebSharper.BundleReference"
let private sourceName = referenceName + "/Page.fs"
let private workerFileName = "../workers/" + referenceName + ".worker.js"
let private worker: Metadata.ExtraBundle = { AssemblyName = referenceName; BundleName = "worker" }

let private snapshot directory =
    Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
    |> Array.map (fun path -> Path.GetRelativePath(directory, path), Convert.ToBase64String(File.ReadAllBytes path))
    |> Array.sortBy fst

[<Test>]
let ``Empty resource overlay preserves existing bundle output`` () =
    use fixture = new BundleFixture()
    let reference = fixture.CreateReference(referenceName, "original source", "original worker")
    let original = fixture.Run("original", [sourceName], [reference], [worker], None)
    let explicitEmpty = fixture.Run("empty", [sourceName], [reference], [worker], Some Map.empty)
    Assert.That(snapshot explicitEmpty, Is.EqualTo(snapshot original), "An empty overlay must preserve every generated file byte.")
    Assert.That(File.ReadAllText(Path.Combine(original, "Source", sourceName)), Is.EqualTo("original source"), "The existing path must use the embedded source.")
    Assert.That(File.ReadAllText(Path.Combine(original, "workers", referenceName + ".worker.js")), Is.EqualTo("original worker"), "The existing path must use the embedded worker.")

[<Test>]
let ``Fresh overlay source replaces embedded source for maps`` () =
    use fixture = new BundleFixture()
    let reference = fixture.CreateReference(referenceName, "old source", "original worker")
    let overlay: Bundling.ResourceOverlay =
        { Sources = [| sourceName, "fresh source" |]; ExtraBundleScripts = Map.empty }
    let output = fixture.Run("fresh", [sourceName], [reference], [], Some(Map.ofList [referenceName, overlay]))
    Assert.That(File.ReadAllText(Path.Combine(output, "Source", sourceName)), Is.EqualTo("fresh source"), "The source map companion must contain fresh source, not the baseline assembly source.")
    Assert.That(File.ReadAllText(Path.Combine(output, "Entry.js.map")), Does.Contain(sourceName), "The generated source map must refer to the replaced source.")
    let baseline = fixture.Run("baseline", [sourceName], [reference], [], None)
    Assert.That(File.ReadAllText(Path.Combine(baseline, "Source", sourceName)), Is.EqualTo("old source"), "The overlay must not mutate the baseline assembly.")

[<TestCase(".js")>]
[<TestCase(".jsx")>]
let ``Overlay worker replaces matching script and retains untouched assembly`` extension =
    use fixture = new BundleFixture()
    let reference = fixture.CreateReference(referenceName, "old source", "old worker")
    let untouchedName = "WebSharper.UntouchedReference"
    let untouched = fixture.CreateReference(untouchedName, "untouched source", "untouched worker")
    let untouchedWorker: Metadata.ExtraBundle = { AssemblyName = untouchedName; BundleName = "worker" }
    let overrideName = "../workers/" + referenceName + ".worker" + extension
    let overlay: Bundling.ResourceOverlay =
        { Sources = [||]; ExtraBundleScripts = Map.ofList [overrideName, "fresh worker"] }
    let output = fixture.Run("workers", [], [reference; untouched], [worker; untouchedWorker], Some(Map.ofList [referenceName, overlay]))
    Assert.That(File.ReadAllText(Path.Combine(output, "workers", referenceName + ".worker.js")), Is.EqualTo("fresh worker"), "A matching overlay script must replace the embedded worker.")
    Assert.That(File.ReadAllText(Path.Combine(output, "workers", untouchedName + ".worker.js")), Is.EqualTo("untouched worker"), "An assembly without an overlay must retain its embedded worker.")

[<Test>]
let ``Missing overlay worker retains baseline script`` () =
    use fixture = new BundleFixture()
    let reference = fixture.CreateReference(referenceName, "old source", "original worker")
    let overlay: Bundling.ResourceOverlay =
        { Sources = [| sourceName, "fresh source" |]; ExtraBundleScripts = Map.empty }
    let output = fixture.Run("fallback", [sourceName], [reference], [worker], Some(Map.ofList [referenceName, overlay]))
    Assert.That(File.ReadAllText(Path.Combine(output, "Source", sourceName)), Is.EqualTo("fresh source"), "The overlay must still replace source while retaining the embedded worker.")
    Assert.That(File.ReadAllText(Path.Combine(output, "workers", referenceName + ".worker.js")), Is.EqualTo("original worker"), "A source-only overlay must retain the embedded worker.")

[<Test>]
let ``Overlay source and worker do not require a baseline assembly`` () =
    use fixture = new BundleFixture()
    let overlay: Bundling.ResourceOverlay =
        { Sources = [| sourceName, "assemblyless source" |]; ExtraBundleScripts = Map.ofList [workerFileName, "assemblyless worker"] }
    let output = fixture.Run("assemblyless", [sourceName], [], [worker], Some(Map.ofList [referenceName, overlay]))
    Assert.That(File.ReadAllText(Path.Combine(output, "Source", sourceName)), Is.EqualTo("assemblyless source"), "Fresh source must be available without an emitted assembly.")
    Assert.That(File.ReadAllText(Path.Combine(output, "workers", referenceName + ".worker.js")), Is.EqualTo("assemblyless worker"), "Fresh worker content must be available without an emitted assembly.")
