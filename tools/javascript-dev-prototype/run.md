# How to run the JavaScript development prototype

This procedure runs the persistent compiler and checks a generic fixture. It requires .NET 10 and previously built WebSharper compiler assemblies.

## Build the driver

From the repository root, build the driver:

```powershell
dotnet build tools/javascript-dev-prototype/JavaScriptDevPrototype.fsproj -c Release
```

The default compiler directory is `build/Release/FSharp/net10.0`. To use another directory, pass `-p:CompilerDirectory=<absolute directory>`.

If parent-directory MSBuild files affect this checkout, disable those imports for the build:

```powershell
$env:ImportDirectoryBuildProps = 'false'
$env:ImportDirectoryBuildTargets = 'false'
dotnet build tools/javascript-dev-prototype/JavaScriptDevPrototype.fsproj -c Release
```

## Check the fixture

Run the fixture check:

```powershell
pwsh -File tools/javascript-dev-prototype/smoke.ps1
```

The script creates an isolated artifact directory. It checks a baseline, an unchanged request, a changed literal, a compiler error, and recovery.

Node executes the generated JavaScript. The script checks generated hashes and confirms that the current CLR assembly stays absent.

To check source maps with disk edits, run:

```powershell
pwsh -File tools/javascript-dev-prototype/smoke.ps1 -SourceMap
```

To check the optional BundleOnly path, run:

```powershell
pwsh -File tools/javascript-dev-prototype/bundle-smoke.ps1
```

To check per-type modules with and without a signature file, run these commands in sequence:

```powershell
pwsh -File tools/javascript-dev-prototype/per-type-smoke.ps1
pwsh -File tools/javascript-dev-prototype/per-type-smoke.ps1 -WithSignature
```

These checks cover module execution, initialization order, source maps, resource-contract rejection, retries, and recovery. They do not test a browser host.

To check packed output with signatures and caching, run these commands in sequence:

```powershell
pwsh -File tools/javascript-dev-prototype/per-type-smoke.ps1 -Packed
pwsh -File tools/javascript-dev-prototype/per-type-smoke.ps1 -Packed -WithSignature
pwsh -File tools/javascript-dev-prototype/per-type-smoke.ps1 -Packed -RawBodyCache unchanged-prefix
pwsh -File tools/javascript-dev-prototype/per-type-smoke.ps1 -Packed -WithSignature -RawBodyCache unchanged-prefix
```

Each packed run checks 26 cases. The script verifies the pack independently, then extracts verified bytes into a separate test directory for Node checks.
It checks unchanged publication, physical tampering, publication failure, retries, and recovery. Cache-enabled runs require a positive cache hit after an edit.

To check the pack format, bounds, and publication transaction, build and run the focused probe:

```powershell
dotnet build tools/javascript-dev-prototype/fixture/packed/PackedOutputProbe.fsproj -c Release
dotnet tools/javascript-dev-prototype/fixture/packed/bin/Release/net10.0/PackedOutputProbe.dll
```

This probe checks 14 cases against the built driver. It does not require FSI.

To check the entry import restrictions, build and run the focused probe:

```powershell
dotnet build tools/javascript-dev-prototype/fixture/per-type-driver/StubPathProbe.fsproj -c Release
dotnet tools/javascript-dev-prototype/fixture/per-type-driver/bin/Release/net10.0/StubPathProbe.dll
```

This probe uses the built driver's FSharp.Core. It checks raw dollar and space paths, and rejects unsupported import characters before publication.

To check signature files and restricted source pairs, run:

```powershell
pwsh -File tools/javascript-dev-prototype/smoke.ps1 -WithSignature -WithRestrictedDeclarations
pwsh -File tools/javascript-dev-prototype/smoke.ps1 -WithSignature -SourceMap
```

## Start a project session

Capture `FscCommandLineArgs` and the evaluated properties listed in the [protocol reference](README.md#command-interface).

Before a bundle session, complete a normal build. Restrict body-only changes to an approved list of client-only source files.

Reject server-body changes before a compile request. The compatibility gate does not establish server-body safety.

Disable WebSharper compilation during capture with `WebSharperRunCompiler=false`. Preserve the effective `WebSharperConfigFile` value if MSBuild normally assigns it during compilation.

Start the driver with absolute paths:

```powershell
dotnet tools/javascript-dev-prototype/bin/Release/net10.0/JavaScriptDevPrototype.dll `
  --project C:/sample/Client.fsproj `
  --arguments-json C:/scratch/client-arguments.json `
  --output C:/scratch/client-resources
```

After the `ready` event, send one JSON line:

```json
{"id":"baseline","operation":"compile"}
```

Edit a source file, then send another request:

```json
{"id":"changed","operation":"compile"}
```

Compare `files` and `timings` in the responses. Confirm `configuration.sourceMap` before comparing timings with a normal build.

Use a process with redirected standard input to keep the driver active between requests. Close standard input to stop it.

## Add BundleOnly output

Capture the BundleOnly project's arguments and evaluated WebSharper properties. Pass both bundle options when starting the driver:

```powershell
dotnet tools/javascript-dev-prototype/bin/Release/net10.0/JavaScriptDevPrototype.dll `
  --project C:/sample/Client.fsproj `
  --arguments-json C:/scratch/client-arguments.json `
  --output C:/scratch/client-resources `
  --bundle-project C:/sample/EntryPoint/EntryPoint.fsproj `
  --bundle-arguments-json C:/scratch/entrypoint-arguments.json
```

Bundle output appears under `bundle/`. A failed compilation or compatibility check retains the previous output.

## Add per-type output

Check the [per-type restrictions](README.md#per-type-output) before starting the session.

Add `--output-mode per-type` to the command with both bundle options:

```powershell
dotnet tools/javascript-dev-prototype/bin/Release/net10.0/JavaScriptDevPrototype.dll `
  --project C:/sample/Client.fsproj `
  --arguments-json C:/scratch/client-arguments.json `
  --output C:/scratch/client-resources `
  --bundle-project C:/sample/EntryPoint/EntryPoint.fsproj `
  --bundle-arguments-json C:/scratch/entrypoint-arguments.json `
  --output-mode per-type
```

After a successful request, compare `output` with the hashed `bundle/modules/asset-graph.json` file.
Use `output.entryModulePath` as the module entry. Preserve the complete `bundle/modules/` tree.

Verify that the host supplies the descriptor's header HTML, header JavaScript, and CSS. Do not execute header JavaScript from a deferred module bundle.

If the resource contract changes, restore the accepted source or complete a normal build and start a new session.

## Add packed output

Use a consumer that supports the [packed format](README.md#packed-output).
Replace `--output-mode per-type` with `--output-mode per-type-packed` in the command above.

After a successful request, verify `packedOutput` against the physical `bundle/modules.wsassets` file.
Verify the header, every file hash, and the complete virtual manifest against `files` before use.
Supply the verified virtual files to the consumer's module resolver. Do not use the pack itself as a JavaScript entry module.

Use `output.entryModulePath` within the virtual file tree. Keep all virtual resources required by the descriptor and module imports.
Preserve the same host checks for header HTML, header JavaScript, and CSS.

## Enable the raw-body cache

Add `--raw-body-cache unchanged-prefix` to a source-only, BundleOnly, per-type, or packed session command.
The option caches only eligible source-project body conversions. BundleOnly conversion remains fresh.

After each request, inspect `rawBodyCache.mode`, `rawBodyCache.disabledReason`, and the body counters.
If the effective mode is `off`, report full conversion and the fallback reason. Do not report cache savings.
See the [cache reference](README.md#raw-body-cache) for eligibility boundaries and counter meanings.

Omit the option or use `--raw-body-cache off` to retain full conversion.
