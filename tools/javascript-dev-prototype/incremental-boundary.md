# Incremental compilation boundary

This document explains a candidate boundary for partial JavaScript compilation. It is design evidence, not an implemented feature or a measured speed improvement.

The current prototype translates the complete project after F# checking. A partial compiler would reuse unchanged output and compile selected source files in a fresh `Compilation`.

## Existing constraints

The existing translation pipeline consumes mutable state. A completed `Compilation` is not a reusable input checkpoint.

| Constraint | Source evidence |
| --- | --- |
| Translation drains pending methods and also processes generated code, deserializers, macro closure, workers, and exports. | [`CompileFull`](../../src/compiler/WebSharper.Compiler/Translator.fs#L780) |
| Adding a compiled method removes its pending entry and rejects an existing compiled body. | [`AddCompiledMethod`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L1232) |
| Current metadata contains current dictionaries, including nested class dictionaries. It is not a deep immutable snapshot. | [`ToCurrentMetadata`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L503), [`ClassInfo`](../../src/compiler/WebSharper.Core/Metadata.fs#L177) |
| Argument analysis changes unresolved method bodies and argument optimizations. | [`ResolveAll`](../../src/compiler/WebSharper.Compiler.FSharp/ArgCurrying.fs#L302) |
| Reading a file registers more than classes. Effects include proxies, quoted arguments, custom types, entry points, and dependency edges. | [`ProjectReader`](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L951), [quoted arguments](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1024), [proxy registration](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1795) |
| Expression reading can register deserializers, quoted methods, web controls, and executable bundle exports. | [`CodeReader`](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L1519), [bundle exports](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L1560) |

Caching only the classes returned for each file would omit these effects. A general input cache needs detached input, complete registration effects, and fresh mutable records.

## Pre-translation input cache

A smaller candidate caches the input to argument analysis, not translated metadata. Each request still creates a fresh `Compilation` and translates the complete project.

This candidate could remove repeated F# expression conversion for unchanged files. It does not remove argument analysis, name resolution, WebSharper translation, or resource generation. No saving is measured.

All macros and generators would run again during translation. The metadata-read observer below is therefore not a prerequisite for this candidate. Conversion-time extension effects still need separate treatment.

The boundary is after file conversion and before [`ResolveAll`](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1878). The cached value must include registration effects, not only returned classes.

### Detached input and replay

| Input or effect | Required treatment |
| --- | --- |
| Unresolved classes, interfaces, custom types, and startup code | Store detached values. Replay registrations in the original file order. See [`ProjectReader`](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1796). |
| Argument-analysis registrations | Store member identity, unresolved-method identity, argument identifiers, and instance status. Replay against the same cloned method records registered with the class. See [`AddMember`](../../src/compiler/WebSharper.Compiler.FSharp/ArgCurrying.fs#L248). |
| Proxies, exports, graph edges, entry point, quoted arguments, and diagnostics | Preserve the ordered registration operations. Conditional registrations require the same input context. See [resource edges](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L285), [entry point](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L955), and [quoted arguments](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1024). |
| Deserializers, quoted methods, and web controls | Replay their complete arguments, including source positions and bundle scopes. See [`CodeReader`](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L1519). |
| Required-feature instances | Retain a construction description, not an executable object from an earlier request. The current reader constructs feature instances and registers `IBundleExports` objects. See [`CodeReader`](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L1560). The first probe excludes this path. |
| Type and attribute lookup callbacks | Recreate them from the current checked assembly. They close over FCS symbols and the current `SymbolReader`. See [callback setup](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1483) and [registration](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L1712). |

An operation log must preserve reads that affect conversion. For example, [`HasCustomTypeInfo`](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L441) controls registration, and [quoted-argument lookup](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L1599) controls expression scanning.

Replaying old writes alone cannot establish that those reads still have the same results. An unsupported context change must discard the cache entry.

### Copy boundary

[`NotResolvedMethod`](../../src/compiler/WebSharper.Compiler/CompilationTypes.fs#L58) has mutable `Kind`, `FuncArgs`, and `Body` fields. [`ResolveAll`](../../src/compiler/WebSharper.Compiler.FSharp/ArgCurrying.fs#L319) changes the latter two fields. Name resolution also changes method kind and body in [proxy handling](../../src/compiler/WebSharper.Compiler/Compilation.fs#L1577).

Each replay needs fresh method records. The class and argument-analysis registration must refer to the same fresh method record.

An AST is not completely immutable. [`Id.Name`](../../src/compiler/WebSharper.Core/ASTTypes.fs#L38) is mutable, and [`JavaScriptWriter`](../../src/compiler/WebSharper.Compiler/JavaScriptWriter.fs#L666) changes some names. A single identifier map must clone identifiers consistently across bodies, argument lists, entry points, and startup statements.

[`Refresher`](../../src/compiler/WebSharper.Compiler/CompilationHelpers.fs#L943) supplies that identifier mapping. `refreshAllIds` is not a complete input-cache copier because it deliberately skips inline expressions. Mutable arrays, dictionaries, and extension parameter objects also need copies or an explicit immutable contract.

### FCS identity and invalidation

Public FCS implementation-file wrappers do not provide stable reference identities. `AssemblyContents.ImplementationFiles` creates new wrappers on each access. `Declarations` reconstructs declaration wrappers on each access.

These behaviors are visible in FCS `43.12.204` source: [`Exprs.fs:1380-1435`](https://github.com/dotnet/dotnet/blob/e7aa4b537d95ae955b5c98c25fa9b9220e7eb71e/src/fsharp/src/Compiler/Symbols/Exprs.fs#L1380-L1435). `AssemblyContents` also creates a new wrapper in [`FSharpCheckerResults.fs:3837-3850`](https://github.com/dotnet/dotnet/blob/e7aa4b537d95ae955b5c98c25fa9b9220e7eb71e/src/fsharp/src/Compiler/Service/FSharpCheckerResults.fs#L3837-L3850).

FCS can retain downstream checking after an implementation edit behind an `.fsi` file. Its [incremental builder](https://github.com/dotnet/dotnet/blob/e7aa4b537d95ae955b5c98c25fa9b9220e7eb71e/src/fsharp/src/Compiler/Service/IncrementalBuild.fs#L1003-L1027) preserves downstream state in that case. This does not make the public wrappers stable cache keys.

The first probe needs explicit source-content keys and a fixed compilation context. A cache entry is ineligible after an options, reference, source-order, signature, attribute, proxy, or provider-input change. Source text alone does not establish unchanged typed input.

Materializing `Declarations` once per file within one request avoids repeated wrapper construction without cross-request invalidation. The current source includes this change. Its effect on time and peak memory requires measurement because it retains all materialized declaration lists through file processing.

### Literal replacement alternative

A typed-literal update is narrower than a general file-input cache, but it needs more precise correspondence. A normal constant becomes `Value(ReadLiteral value)` in [`CodeReader`](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L895).

Not every constant is an ordinary runtime value. Constants can select bundle scopes and file paths during [expression scanning](../../src/compiler/WebSharper.Compiler.FSharp/CodeReader.fs#L1437). Body conversion also performs [tail-call optimization](../../src/compiler/WebSharper.Compiler.FSharp/ProjectReader.fs#L832). Source positions can change when literal length changes.

The smaller first probe therefore converts the complete edited file again. It reuses detached inputs only for unchanged eligible files. It then repeats argument analysis and translation for all files.

A later literal updater would need exact typed-node correspondence, stable declaration structure, a complete source-position update, and proof that the changed constants do not control conversion effects. A string replacement in cached JavaScript does not meet these conditions.

### Smallest generic probe

The probe can use one `.fsi`-backed helper module, one page module, and one entry-point module. The first case uses static functions with scalar parameters and return values. It excludes startup fields, quotations, remoting, providers, proxies, reflected definitions, required features, and conversion diagnostics.

The baseline captures unresolved static classes and their argument-analysis registrations before `ResolveAll`. An eligible changed request converts its edited file, clones cached unchanged inputs, and runs the complete remaining pipeline.

The probe needs these checks before a reuse claim:

- Two replays of one baseline produce the same output as two fresh conversions.
- A page-label edit produces the same JavaScript, metadata, source maps, diagnostics, and dependency graph as fresh conversion.
- A helper-body edit behind its unchanged `.fsi` file updates an unchanged caller after full translation.
- Function-argument optimization still sees every cloned method and uses the current helper body.
- A failed request does not change the cached baseline. Recovery produces the fresh-conversion result.
- Signature, attribute, reference, file-order, and unsupported-effect changes select full conversion.
- Publication occurs only after all comparisons pass. Identifier comparisons permit consistent renaming, not missing or altered metadata.

Measurements must separate declaration materialization, file conversion, copying, replay, argument analysis, translation, and output generation. Record cache hits and peak memory. A smaller conversion duration does not establish a faster complete edit loop.

## Restricted partial candidate

The smallest candidate compiles one complete static-module file. Its first supported edit changes only scalar literals inside existing non-inline static methods.

The baseline would record exact ownership from source files to types. The candidate would remove all selected types from retained `Classes` and `Interfaces` before compilation.

Unchanged project types would become dependency metadata. Selected classes would be translated in full, not patched as JavaScript text.

Removing selected types is necessary. Existing same-key classes trigger [proxy merging](../../src/compiler/WebSharper.Compiler/Compilation.fs#L1622), and lookup can prefer [old compiled methods](../../src/compiler/WebSharper.Compiler/Compilation.fs#L949).

The candidate needs copies of mutable metadata containers and a separate graph. It must not change the retained baseline during an unsuccessful attempt.

The graph would retain incoming edges and clear outgoing edges for selected type and member nodes. Successful compilation would supply their replacement edges.

[Graph merging](../../src/compiler/WebSharper.Core/Graph.fs#L76) unions dependencies. It does not remove stale outgoing edges. [`GraphData`](../../src/compiler/WebSharper.Core/Metadata.fs#L314) has no source-file ownership field.

### Initial eligibility checks

These checks describe the proposed supported subset. They do not describe current driver behavior.

| Boundary | Required condition |
| --- | --- |
| Project inputs | Options, references, assembly attributes, source order, and compiler configuration are unchanged. |
| Typed input | Only scalar-literal nodes differ. Declarations, attributes, signatures, expression structure, call targets, types, and argument structure are unchanged. |
| File ownership | The complete set of selected types is known. No type enters or leaves that set. |
| Classes | Only static modules are eligible. Proxies, interfaces, inheritance, custom types, constructors, fields, static constructors, and implementations are excluded. |
| Methods | Inline methods, quotations, remoting, generators, and macro declarations are excluded. |
| Retained extensions | Retained output has no unknown macro or generator execution. An audited dependency contract can replace this exclusion. |
| Registration effects | No new generated types or methods, macro entries, quotations, workers, deserializers, web controls, bundle exports, or entry-point changes occur. |
| Output contract | Type addresses, member names and forms, signatures, generics, `Optimizations`, and exports exactly match the baseline. |
| Dependencies | Selected dependency sets match the baseline after replacement. No graph nodes or override relationships change. |
| Failure | An error or failed eligibility check discards the candidate. The full pipeline supplies the result. |

The result would contain explicit eligibility and a candidate output. Publication would occur only after all checks pass.

A successful candidate would replace complete selected class entries and their generated resources. Unchanged metadata, resources, and incoming dependency edges would remain intact.

### Why unchanged callers need these checks

Normal calls use the callee's resolved form and optimizations. Inline calls instead include the callee's expression in caller output.

See [ordinary calls](../../src/compiler/WebSharper.Compiler/Translator.fs#L1063) and [inline expansion](../../src/compiler/WebSharper.Compiler/Translator.fs#L1100).

Translation also infers purity from method bodies. An unchanged signature does not establish an unchanged caller contract. See [`CompileMethod`](../../src/compiler/WebSharper.Compiler/Translator.fs#L668).

The initial candidate therefore rejects changes to `Optimizations`, including inferred purity and function-argument behavior. Wider edits need caller invalidation and another translation pass.

## Why file-local macro checks are insufficient

An unchanged caller can run a macro that reads another type's method bodies. [`ICompilation.GetClassInfo`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L275) exposes those methods.

The macro receives compilation access during [`TranslateCall`](../../src/compiler/WebSharper.Compiler/Translator.fs#L1122). Such reads do not automatically become dependencies.

[`MacroDependencies`](../../src/compiler/WebSharper.Compiler/Translator.fs#L1149) adds dependencies only when the macro returns them explicitly. The existing graph cannot prove that retained macro output ignores an edited body.

Excluding macros only from the edited file is therefore insufficient. Unknown retained macros require full translation, or invalidation based on a complete dependency contract.

## Alternative: metadata-read observer

A metadata-read observer is a plausible next extension point for controlled macros. It would record which compilation output depends on each metadata value.

The observer is not implemented. It cannot make arbitrary .NET extension code safe to cache.

### First experiment: trace eligibility

A read-only trace is smaller than a partial compiler. It could identify metadata reads during a complete baseline compilation without changing compiler behavior.

The trace would record requester method or type, extension identity, queried type or key, and lookup success. It would also record unknown access paths.

| Trace location | Recorded event |
| --- | --- |
| [`CompileMethod`](../../src/compiler/WebSharper.Compiler/Translator.fs#L668) and adjacent constructor or implementation entry points | Start and end of the originating output scope. |
| [`TranslateCall`](../../src/compiler/WebSharper.Compiler/Translator.fs#L1113) and other extension dispatch | Extension identity under the current origin. |
| [`GetClassInfo`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L275), including its `Methods` view | A read of the complete queried type. This covers subsequent dictionary reads conservatively. |
| [Custom-type and interface queries](../../src/compiler/WebSharper.Compiler/Compilation.fs#L269) | A read of the queried type, including absence. |
| [Attribute queries](../../src/compiler/WebSharper.Compiler/Compilation.fs#L296) | A read of the owning type and requested member. |
| [`GetJavaScriptClasses`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L295), [`CloseMacros`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L451), and unsupported access | An unknown dependency in the first experiment. |

Reflection-dependent paths and concrete-compilation access would also be unknown. Arbitrary extension behavior cannot be classified from interface traces alone.

The first trace would reject retained extensions with unknown dependencies. Reuse would also require that retained macro reads exclude every type owned by the selected file.

An empty read set alone would not establish eligibility. The trace needs complete dispatch coverage and an explicit extension policy before absence becomes useful evidence.

### Origin and read records

The translator already selects a current method node in [`CompileMethod`](../../src/compiler/WebSharper.Compiler/Translator.fs#L670). An observer could use an explicit scoped origin around extension calls.

Each record would identify the originating method or type, extension identity, queried key, returned-value fingerprint, and whether the lookup succeeded.

Missing values are dependencies too. A later value can change an earlier negative lookup.

Nested extension calls need nested origins. Effects from macro closure need ownership by every contributing invocation, or a conservative project-wide origin.

[`CloseMacros`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L451) calls shared macro instances after ordinary translation. The last translated method is not a valid owner for these effects.

| Read surface | Conservative dependency |
| --- | --- |
| `GetClassInfo` | The complete queried class, including method bodies and optimizations. Record the dependency before returning nested dictionaries. |
| Interface and custom-type queries | The complete queried shape, including absence. |
| Attribute queries | The queried attribute set and absence. Include current checked-assembly attributes, not only serialized reference metadata. |
| Quotation and metadata-entry queries | The exact key, value, and absence. JSON metadata uses the same rule. |
| `GetTSTypeOf` | Every metadata value used by type translation, or a project-wide dependency. |
| `GetJavaScriptClasses` and unbounded reads | A project-wide dependency. Any relevant project change invalidates the originating output. |
| Reads without a known origin | A project-wide dependency, not an omitted record. |

These APIs are implemented in [`ICompilation`](../../src/compiler/WebSharper.Compiler/Compilation.fs#L268), including [metadata and JSON reads](../../src/compiler/WebSharper.Compiler/Compilation.fs#L362).

Tracking a complete class is coarser than intercepting each dictionary lookup. It covers later reads through a retained dictionary reference.

The baseline still needs protection from mutation through returned objects. An observer alone does not provide that protection.

### Invalidation and effects

Reverse read dependencies would identify retained output affected by a changed value. Recompilation would continue until output contracts and dependency records stop changing.

Global reads would invalidate all affected origins conservatively. An incomplete record would select full translation.

Read tracking also needs effect ownership. Generated code, metadata entries, imports, workers, diagnostics, and names must be replaceable without retaining stale effects.

The current [generated-code APIs](../../src/compiler/WebSharper.Compiler/Compilation.fs#L312) and [metadata writes](../../src/compiler/WebSharper.Compiler/Compilation.fs#L367) change shared state. Shared generated output needs multiple owners.

### Limits of the observer

Observing only `ICompilation` calls does not cover every supported extension path. A [generator constructor](../../src/compiler/WebSharper.Compiler/Compilation.fs#L474) can receive concrete `Compilation`.

Concrete-object access, reflection, file access, environment reads, and retained external state can bypass the observed metadata APIs. Such extensions need an explicit contract or full translation.

Macro instances, constructors, close callbacks, feature instances, and generators need coverage. Observing only `TranslateCall` would leave lifecycle gaps.

The first useful observer experiment would establish eligibility, not immediately enable caching. Its records would show which extensions require global invalidation or additional contracts.

## Evidence needed before implementation claims

The restricted candidate needs comparison with a complete translation of the same checked input. Comparisons must include JavaScript, metadata, source maps, and dependency information.

Focused cases must cover literal replacement, unchanged caller behavior, errors, recovery, graph replacement, retained metadata immutability, and each fallback condition.

Observer cases must include negative lookups, retained dictionaries, global enumeration, cross-file body reads, shared generated output, and macro closure.

No speed claim follows from this design. Measurements must include checking, translation, resources, bundling, and publication for an actual changed request.
