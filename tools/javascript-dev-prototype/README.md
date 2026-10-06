# JavaScript development prototype reference

This local prototype recompiles client JavaScript without emitting a CLR assembly. It retains F# checking state and reference metadata between requests.

[Launch instructions](run.md) include the generic fixture check.

## Command interface

```text
JavaScriptDevPrototype --project <absolute fsproj> --arguments-json <capture.json> --output <isolated directory> [--bundle-project <absolute fsproj> --bundle-arguments-json <capture.json> [--output-mode monolithic|per-type|per-type-packed]] [--raw-body-cache off|unchanged-prefix]
```

`--project`, `--arguments-json`, and `--output` are required. The output directory must be empty or contain this prototype's ownership manifest for the same project.

The two bundle options are optional and must occur together. The bundle project must use `BundleOnly` and reference the source project's baseline assembly.

The default output mode is `monolithic`. An explicit output mode requires both bundle options. Unknown, duplicate, and incomplete options fail during initialization.

The raw-body cache defaults to `off`. It does not require bundle options. See [raw-body cache](#raw-body-cache) for its limits and fallback behavior.

The argument capture contains `Items.FscCommandLineArgs[].Identity`. These items contain compiler arguments, not an executable name.

The capture also contains evaluated `Properties` values from the WebSharper MSBuild task:

| Property group | Properties |
| --- | --- |
| Project and configuration | `Configuration`, `WebSharperProject`, `WebSharperConfigFile` |
| Output paths | `WebProjectOutputDir`, `WebSharperBundleOutputDir`, `WebSharperHtmlDirectory`, `WebSharperJsOutput`, `WebSharperMinJsOutput` |
| Generated resources | `WebSharperSourceMap`, `WebSharperTypeScriptDeclaration`, `WebSharperTypeScriptOutput`, `WebSharperDownloadResources` |
| Compiler behavior | `WebSharperErrorsAsWarnings`, `WebSharperDeadCodeElimination`, `WebSharperAnalyzeClosures`, `WebSharperStandalone`, `WebSharperTimingLog` |

The driver reconstructs WebSharper arguments from these properties before `Compile.ParseOptions`. Missing properties use empty task defaults. Captures must include non-default properties.

The driver does not invoke MSBuild in its request loop. Captured output paths do not receive generated resources.

## Protocol

Standard input and standard output use one JSON object per line. Requests execute serially. End-of-file stops the process.

Initialization returns one `ready` event with `initializationMilliseconds` and `logs`. A failed initialization returns `initializationFailed` and exits with code 1.

```json
{"id":"baseline","operation":"compile"}
```

An optional overlay replaces one source file without a disk write:

```json
{"id":"edit","operation":"compile","overlay":{"path":"C:\\sample\\Client.fs","text":"module Client\nlet value = 2\n"}}
```

The path must be an absolute source path in the captured project. An omitted or null overlay restores disk source text.

Each request specifies its complete overlay state. An unchanged overlay remains active only when the next request repeats it.

Source maps read disk source text. Overlay requests fail when source maps are enabled. Disk edits support source maps.
Do not edit sources during a source-map request. The final source check detects persistent disk changes, but not a temporary change that is restored.

## Compile response

| Field | Meaning |
| --- | --- |
| `id` | Request identifier. Malformed requests without a readable identifier return an empty string. |
| `status` | `success`, `failed`, or `full-build-required`. |
| `timings` | Milliseconds for each executed stage. `compile` excludes invalidation, publication, and nested observations. `total` includes all elapsed request time. |
| `diagnostics` | F# or WebSharper severity, message, source path, and source range. |
| `files` | Complete generated manifest with paths, SHA-256 hashes, byte counts, and changed-content flags. Packed mode describes virtual files. |
| `removed` | Generated paths removed since the last accepted publication. Packed mode describes virtual paths. |
| `changedSources` | Paths invalidated in the retained checker. |
| `configuration` | Effective source-map, TypeScript, declaration, and project-type settings. |
| `compatibility` | `baseline-signature-only`. This is not server compatibility verification. |
| `logs` | Compiler log messages captured during this request. |
| `output` | Per-type asset descriptor. This field exists only after successful per-type or packed publication. |
| `packedOutput` | Version, path, SHA-256, and byte count of the physical pack. Only successful packed responses contain this field. |
| `rawBodyCache` | Requested and effective cache modes, fallback reason, and per-attempt body counters. |

Stage names include `invalidation`, `fsharp`, `projectReader`, `translation`, `metadata`, `resources`, `serialization`, and `publication`.

Packed output adds `packing`. Cache input preparation uses `rawBodyCache.inputs` when caching is requested.

The `signature` stage checks API and type shapes. Worker generation uses `workers`. BundleOnly stages have a `bundle.` prefix.

`projectReader.*` and `bundle.projectReader.*` contain nested observations for declarations, per-file grouping, annotations, conversion, argument analysis, and name resolution.
Their parent stages already include these durations. The `compile` total excludes these observations to prevent duplicate counting.

`projectReader.raw-body.*` aggregates initial body conversion time for each file. `static-no-observed-effects` identifies ordinary static JavaScript methods without recorded conversion effects. Other bodies use `effects-or-other`. These categories do not establish cache eligibility. Body caching requires the explicit `--raw-body-cache unchanged-prefix` option and additional safety checks.

Per-type output uses the `perType` parent stage and `perType.*` nested observations. The separate `perTypeDescriptor` stage prepares the descriptor and entry module.
The `compile` total includes both parent stages, but excludes `perType.*` observations.

F# diagnostic columns use FCS coordinates. WebSharper diagnostic columns use WebSharper coordinates.

## Generated files

The driver serializes all generated resources, including JavaScript, declarations, source maps, sources, and metadata. It publishes only files whose content changed.

Per-assembly files use `resources/<assembly>/`. Source files use `resources/Source/<assembly>/`. Relative map paths retain the normal compiler layout.

Resource paths can traverse from an assembly directory to its sibling `Source` directory. Canonical paths must remain inside the isolated `resources` directory.

Optional BundleOnly output uses `bundle/`. It includes readable and minified JavaScript, maps, sources, and dependency resources emitted by the bundler.

The BundleOnly pipeline writes private staging files first. Publication starts only after both compilations succeed.

The `.javascript-dev-prototype.json` manifest records the project and owned paths. Publication rejects absolute paths, traversal paths, duplicate paths, and unowned destination files.

Compilation errors leave the previous generated files unchanged. Publication saves previous file contents and attempts rollback after an I/O failure.

A failed rollback produces an explicit error. Publication is not atomic across files. The output directory is not a live application directory.

## Per-type output

`--output-mode per-type` replaces monolithic bundle generation with individual ES modules. It does not change callers that omit the option.

The source project must be a library with dead-code elimination disabled and no entry point. The BundleOnly project must have an entry point.
Export-only projects are not supported. The source and entry projects must have different assembly names. Unsupported configurations fail without monolithic fallback.

All generated paths are below `bundle/modules/`. Unpacked mode publishes separate files. Packed mode stores these files inside one pack. Neither mode publishes a second `resources/` tree.
The output includes dependency resources, fresh source modules, source maps, mapped sources, workers, and entry resources.

Dependency extraction always retains generated JavaScript. It includes TypeScript, declarations, maps, and embedded sources only when the source or entry configuration requests them. TypeScript maps require both maps and TypeScript. Attributed static resources and dependency workers remain available regardless of their filename extensions.

`bundle/modules/entry.js` is the stable entry module. It imports runtime initialization first, then the entry point through two ordered static imports.
It does not execute the generated header JavaScript.

Entry import paths cannot contain `#`, `%`, `!`, or `?`. Node and bundler resolvers interpret these import paths differently. Unsupported paths fail before publication.

The response's `output` object equals `bundle/modules/asset-graph.json`. The `files` list includes the descriptor's SHA-256 hash.

| Descriptor field | Meaning |
| --- | --- |
| `mode` | `per-type`. |
| `root` | `bundle/modules`. |
| `entryModulePath` | `bundle/modules/entry.js`. |
| `orderedEntryModules` | Runtime initialization, then the generated `$EntryPoint.js` or `$EntryPoint.jsx` module. |
| `headerHtmlPath` | Generated header HTML path. |
| `headerJavaScriptPath` | Generated header JavaScript path. |
| `styleSheetPath` | Generated stylesheet path. |
| `resourceContractFingerprint` | Lowercase SHA-256 of the resource contract, descriptor paths, and entry order. |

All descriptor paths are relative to the output directory. Each path identifies a separate published file or a virtual file inside the pack.

The first successful publication establishes the resource contract. A changed contract returns `full-build-required` before publication.
Failed and rejected requests retain previous files and accepted baselines. Their responses omit `output` and `packedOutput`.

The host must supply the required header HTML, header JavaScript, and CSS at the correct time. Module generation does not prove host resource delivery.
Generated header JavaScript can use `document.write`. It is not safe to execute it automatically from a deferred module bundle.

## Packed output

`--output-mode per-type-packed` uses the same per-type generation and restrictions. It publishes `bundle/modules.wsassets` instead of separate module files.
The output directory contains that pack and the ownership manifest. The pack includes the complete virtual file tree, including requested maps, sources, static resources, and workers.

The response retains the complete virtual `files` and `removed` manifests. The `output` descriptor retains `mode: "per-type"` and virtual paths.
The physical descriptor has this shape:

```json
{"version":1,"path":"bundle/modules.wsassets","sha256":"<SHA-256>","bytes":123}
```

This object appears in `packedOutput`. Existing output modes omit it.

The binary format contains three consecutive sections:

| Section | Format |
| --- | --- |
| Header length | Four-byte unsigned integer in little-endian order. This length counts only the JSON header bytes. |
| Header | UTF-8 JSON with `version: 1` and a `files` array. |
| Payload | Exact file bytes concatenated in header order. No separators or trailing bytes. |

Each header entry contains `path`, `sha256`, and `bytes`. Entries use ordinal path order and uppercase hexadecimal SHA-256 hashes.
The header excludes `changed`. Thus, identical virtual contents produce identical pack bytes.

| Limit | Default |
| --- | --- |
| Virtual files | 100,000 |
| UTF-8 path length | 4,096 bytes |
| JSON header | 64 MiB |
| Complete pack | 1 GiB |

Virtual paths must remain below `bundle/modules/`. The pack rejects unsafe paths, invalid Unicode, case-insensitive collisions, and file/ancestor collisions.

Publication uses the existing transaction and ownership checks. An unchanged pack retains its bytes and write time. A changed or damaged physical pack is replaced.
Accepted virtual hashes advance only after physical publication succeeds. A failed publication retains the previous virtual baseline and attempts physical rollback.
Final source verification occurs after packing and before publication. These checks do not make publication crash-safe or suitable for a live application directory.

Consumers must verify the physical descriptor, header limits, virtual manifest, individual hashes, and exact payload length before use.
The pack is a transport format, not a JavaScript module. A consumer must supply its virtual files to the module resolver.
Packed output does not provide browser hosting or automatic header resource delivery.

## Raw-body cache

`--raw-body-cache unchanged-prefix` enables an optional cache for initial F# body conversion. The default `off` mode uses full conversion.
The cache applies only to the source project. BundleOnly conversion remains fresh in every output mode.

Reuse is limited to eligible bodies in the unchanged source prefix. Translation, metadata creation, resource generation, and compatibility checks still run.
Failed attempts do not advance the accepted cache or source baseline. Successful publication accepts the candidate cache.

Provider markers, failed reference inspection, or unverified effective F# references disable caching for the session. Compilation then uses full conversion.
The response records the requested mode separately from the effective mode:

| Field | Meaning |
| --- | --- |
| `requestedMode` | CLI value: `off` or `unchanged-prefix`. |
| `mode` | Effective mode: `off` or `unchanged-prefix`. |
| `disabledReason` | Fallback reason as a string, or JSON `null` when no fallback applies. |
| `hits` | Successful cached body replays in this attempt. |
| `misses` | Unsuccessful body replay lookups in this attempt. |
| `captured` | Bodies accepted into the candidate cache in this attempt. |
| `rejected` | Explicit or capture-validation body rejections in this attempt. |

Counters describe bodies, not files. They are not cumulative. Requests without a cache attempt report zero counters.
A requested cache mode does not establish reuse or a timing improvement. Check `mode`, `disabledReason`, and `hits` before interpreting a measurement.

## Retained state

The driver retains each project's checker, project options, resolver, reference assemblies, and reference metadata. Each request creates new `Compilation` values.

Packed publication retains accepted virtual path/hash metadata, not generated pack buffers. The optional body cache retains accepted entries only for the current process.

The request pipeline is serial: F# checking, `ProjectReader`, `CompileFull`, metadata creation, resource creation, then publication.

Changed sources trigger `NotifyFileChanged` before `ParseAndCheckProject`. The FCS document-source and assembly-content interfaces are experimental.

Changes to the project, argument capture, configuration files, or reference file stamps require a process restart. Imported MSBuild inputs require a new capture.

## Compatibility gate

The first successful request establishes declaration and source-profile baselines for each project. The gate checks public signatures and retained implementation declarations, including hidden types and members.

Signature files are supported when FCS retains their implementation declarations. The gate rejects unsupported declaration shapes instead of publishing them.

Each request captures project-member source text. FCS checks that same snapshot. The source preflight compares the snapshot with the last successful publication.

The source preflight rejects changed attribute tokens. It also rejects any edit to a source pair that contains an abstract, interface, or delegate declaration.
This restriction uses both the accepted and current source text. It applies to the edited file and its project-member `.fsi` or `.fs` pair.
Strings, comments, and inactive conditional branches do not trigger the declaration restriction. Rejected requests do not advance either baseline.

Start a bundle session from a successful normal build. The first baseline does not prove that existing CLR assemblies match the source.

The gate permits method-body changes without proving their server behavior. The prototype does not update server code, loaded resources, macros, or RPC runtime metadata.

The caller must restrict body-only changes to an approved list of client-only source files. The caller must reject server-body edits before a compile request.

FCS method-backed signature symbols omit some parameter attributes. The source-pair restriction excludes edits to declarations that lack a corresponding implementation binding.

The declaration fingerprint does not check method bodies, closure layouts, or generated local CLR types. It does not establish general CLR compatibility.

This driver does not prove that a method-body edit is client-only. A stable signature does not make a changed RPC method body safe.

After `full-build-required`, previous output remains available. Restore the baseline source or run a full build and start a new session.

## Limits

- This is a client-development prototype, not release validation.
- It does not emit or modify the current CLR assembly.
- It does not verify RPC contracts or update server runtime metadata.
- Current-project macros, generators, and resource classes that require runtime reflection are outside the supported path.
- The source project cannot use WIG, Proxy, or BundleOnly. An optional second project can use BundleOnly.
- Worker generation retains the normal compiler's source-map limitation.
- `extra.files` processing and application serving are not implemented.
- A successful library compilation does not prove that a complete website can run.
- Each changed request translates the complete WebSharper project. The optional cache reuses only eligible initial body conversions. Timing claims require measurements on the target project.
