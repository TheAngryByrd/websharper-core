# Checked-assembly prototype reference

This optional driver tests reuse of checked F# input during ordinary CLR and JavaScript compilation. It is separate from the [persistent JavaScript development driver](../javascript-dev-prototype/README.md).

## Required compiler dependency

This driver requires a modified `FSharp.Compiler.Service` assembly that exposes `FSharpChecker.CompileWithCheckedAssembly`. The callback must provide `AssemblySignature`, `AssemblyContents`, and `ReferencedAssemblies` before CLR emission.

That FCS modification is not included in this repository. The standard FCS package cannot build this driver. The driver project is not part of the normal compiler solution.

The [project file](CheckedAssemblyPrototype.fsproj) requires `CheckedFcsAssembly` to identify that assembly. `CompilerDirectory` identifies compatible WebSharper compiler assemblies and defaults to `build/Release/FSharp/net10.0`.

The persistent JavaScript development driver does not require this custom FCS callback. Its [launch instructions](../javascript-dev-prototype/run.md) describe the separate development path.

## Modes and inputs

The [driver](Program.fs) accepts WebSharper compiler arguments, including a response file. `WEBSHARPER_CHECKED_ASSEMBLY` selects the mode:

| Value | Mode |
| --- | --- |
| Missing, empty, or `false` | Existing standalone compiler path |
| `true` | Checked-assembly callback path |

The compiler seam uses the existing path for unsupported project types or different CLR and JavaScript arguments. It does not overlap separate F# compilation and checking operations.

`WEBSHARPER_CHECKED_REPORT_DIRECTORY` optionally selects a report directory. Reports include elapsed time, callback counts, compiler identity, and observed implementation checks. Reports can contain local paths and project names.

This is an experimental integration seam, not a shipped FCS API or a compilation-speed guarantee.
