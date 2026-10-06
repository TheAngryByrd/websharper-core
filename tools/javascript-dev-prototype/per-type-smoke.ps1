#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Driver = (Join-Path $PSScriptRoot 'bin/Release/net10.0/JavaScriptDevPrototype.dll'),
    [string] $Artifacts = (Join-Path ([IO.Path]::GetTempPath()) ('javascript-per-type-smoke-' + [Guid]::NewGuid().ToString('N'))),
    [switch] $WithSignature,
    [switch] $Packed,
    [ValidateSet('off', 'unchanged-prefix')]
    [string] $RawBodyCache = 'off'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-That([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Get-HashOrMissing([string] $Path) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
    return '<missing>'
}

function Get-OutputHashes {
    $hashes = @{}
    if (Test-Path -LiteralPath $outputDirectory) {
        foreach ($file in Get-ChildItem -LiteralPath $outputDirectory -File -Recurse) {
            $hashes[[IO.Path]::GetRelativePath($outputDirectory, $file.FullName)] = Get-HashOrMissing $file.FullName
        }
    }
    return $hashes
}

function Assert-SameHashes($Expected, $Actual, [string] $Case) {
    Assert-That ($Expected.Count -eq $Actual.Count) "$Case changed the published file set."
    foreach ($path in $Expected.Keys) {
        Assert-That ($Actual.ContainsKey($path) -and $Expected[$path] -eq $Actual[$path]) "$Case changed published output: $path"
    }
}

function Set-Source([string] $Path, [string] $Text) {
    if ((Get-Content -Raw -LiteralPath $Path) -ne $Text) { Set-Content -LiteralPath $Path -Value $Text -Encoding utf8 -NoNewline }
}

function Invoke-Capture([string] $Project, [string] $Capture, [bool] $Build, [string[]] $Extra = @()) {
    $target = if ($Build) { 'Build' } else { 'Compile' }
    $compile = $Build.ToString().ToLowerInvariant()
    Push-Location (Split-Path -Parent $Project)
    try {
        $result = & dotnet msbuild $Project -restore "-target:$target" -verbosity:quiet -nologo `
            -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false `
            -p:SkipCompilerExecution=true "-p:WebSharperRunCompiler=$compile" `
            "-p:FixtureWithSignature=$($WithSignature.IsPresent.ToString().ToLowerInvariant())" `
            -p:BuildProjectReferences=false -p:ProvideCommandLineArgs=true -getItem:FscCommandLineArgs `
            '-getProperty:WebSharperSourceMap,WebSharperProject,WebSharperConfigFile,TargetPath' `
            "-binaryLogger:$([IO.Path]::ChangeExtension($Capture, '.binlog'))" @Extra 2>&1
        Assert-That ($LASTEXITCODE -eq 0) "Fixture preparation failed. $($result -join [Environment]::NewLine)"
        $captureText = $result -join [Environment]::NewLine
        $captured = $captureText | ConvertFrom-Json -Depth 100
        Assert-That ($captured.Items.FscCommandLineArgs.Count -gt 0) 'The capture contains no F# compiler arguments.'
        Set-Content -LiteralPath $Capture -Value $captureText -Encoding utf8
        return $captured
    }
    finally { Pop-Location }
}

function Get-CurrentAssembly($Capture, [string] $Project) {
    $arguments = @($Capture.Items.FscCommandLineArgs.Identity | Where-Object { $_ -match '^(--out:|-o:)' })
    Assert-That ($arguments.Count -eq 1) 'The capture must contain one current-assembly output path.'
    return [IO.Path]::GetFullPath((($arguments[0] -replace '^(--out:|-o:)', '').Trim('"')), (Split-Path -Parent $Project))
}

function Assert-AssembliesUnchanged {
    foreach ($path in $assemblyHashes.Keys) {
        Assert-That ((Get-HashOrMissing $path) -eq $assemblyHashes[$path]) "The driver changed an assembly: $path"
    }
}

function Assert-Timings($Report) {
    $detailPrefixes = @('projectReader.', 'bundle.projectReader.', 'perType.')
    $details = @{}
    foreach ($prefix in $detailPrefixes) { $details[$prefix] = [Collections.Generic.List[object]]::new() }
    $aggregate = 0.0
    $detailTotal = 0.0
    foreach ($timing in $Report.timings.PSObject.Properties) {
        $milliseconds = [double] $timing.Value
        Assert-That ([double]::IsFinite($milliseconds) -and $milliseconds -ge 0.0) "A timing is negative or nonfinite: $($timing.Name)"
        $detailPrefix = $detailPrefixes | Where-Object { $timing.Name.StartsWith($_, [StringComparison]::Ordinal) } | Select-Object -First 1
        if ($null -ne $detailPrefix) {
            $details[$detailPrefix].Add($timing)
            $detailTotal += $milliseconds
        }
        elseif ($timing.Name -notin @('compile', 'total', 'publication') -and -not $timing.Name.EndsWith('invalidation', [StringComparison]::Ordinal)) {
            $aggregate += $milliseconds
        }
    }
    Assert-That ([Math]::Abs([double] $Report.timings.compile - $aggregate) -le 0.001) "The compile aggregate includes detail, publication, or invalidation durations: $($Report.id)"
    if ($Report.status -eq 'success') {
        foreach ($prefix in $detailPrefixes) {
            Assert-That ($details[$prefix].Count -gt 0) "A successful response has no $prefix detail timings."
        }
        foreach ($outer in @('projectReader', 'bundle.projectReader')) {
            foreach ($stage in @('declarations', 'argument-analysis', 'name-resolution')) {
                Assert-That ($null -ne $Report.timings.PSObject.Properties["$outer.$stage"]) "A ProjectReader detail timing is missing: $outer.$stage"
            }
            $fileStages = if ($outer -eq 'projectReader' -and $RawBodyCache -ne 'off') { @('grouping:', 'annotations:') } else { @('grouping:', 'annotations:', 'conversion:') }
            foreach ($stage in $fileStages) {
                Assert-That (@($details["$outer."] | Where-Object { $_.Name.StartsWith("$outer.$stage", [StringComparison]::Ordinal) }).Count -gt 0) "A ProjectReader file timing is missing: $outer.$stage"
            }
        }
        foreach ($outer in @('projectReader', 'bundle.projectReader', 'perType', 'perTypeDescriptor')) {
            Assert-That ($null -ne $Report.timings.PSObject.Properties[$outer]) "A top-level compile timing is missing: $outer"
        }
    }
    $timingChecks.Add([pscustomobject]@{ case = $Report.id; compile = $Report.timings.compile; recomputedCompile = $aggregate; excludedDetailMilliseconds = $detailTotal })
}

function New-DriverStartInfo([string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $fixtureDirectory
    $start.ArgumentList.Add($driverPath)
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    return $start
}

function Read-Report {
    $lineTask = $driverProcess.StandardOutput.ReadLineAsync()
    Assert-That ($lineTask.Wait(60000)) 'The driver did not return a JSON report within 60 seconds.'
    $line = $lineTask.Result
    Assert-That ($null -ne $line) 'The driver closed stdout before it returned a JSON report.'
    Add-Content -LiteralPath $reportsPath -Value $line -Encoding utf8
    return ($line | ConvertFrom-Json -Depth 100)
}

function Start-Driver([string] $Name, [string] $SourceCapture, [string] $EntryCapture) {
    $script:outputDirectory = Join-Path $artifactDirectory "$Name-output"
    $script:reportsPath = Join-Path $artifactDirectory "$Name-reports.jsonl"
    $script:driverProcess = [Diagnostics.Process]::new()
    $driverProcess.StartInfo = New-DriverStartInfo @('--project', $libraryProject, '--arguments-json', $SourceCapture, '--output', $outputDirectory, '--bundle-project', $appProject, '--bundle-arguments-json', $EntryCapture, '--output-mode', $outputMode, '--raw-body-cache', $RawBodyCache)
    Assert-That ($driverProcess.Start()) 'The driver process did not start.'
    $script:stderrTask = $driverProcess.StandardError.ReadToEndAsync()
    $ready = Read-Report
    Assert-That ($ready.event -eq 'ready') "Driver initialization failed: $($ready | ConvertTo-Json -Depth 10 -Compress)"
}

function Stop-Driver([bool] $RequireSuccess) {
    if ($null -eq $driverProcess) { return }
    try {
        if (-not $driverProcess.HasExited) {
            $driverProcess.StandardInput.Close()
            if (-not $driverProcess.WaitForExit(10000)) {
                $driverProcess.Kill($true)
                $driverProcess.WaitForExit()
                throw 'The driver did not exit after stdin closed.'
            }
        }
        if ($RequireSuccess) { Assert-That ($driverProcess.ExitCode -eq 0) "The driver exited with code $($driverProcess.ExitCode)." }
    }
    finally {
        Set-Content -LiteralPath ([IO.Path]::ChangeExtension($reportsPath, '.stderr.log')) -Value $stderrTask.GetAwaiter().GetResult() -Encoding utf8
        $driverProcess.Dispose()
        $script:driverProcess = $null
    }
}

function Invoke-Compile([string] $Id) {
    $driverProcess.StandardInput.WriteLine((@{ id = $Id; operation = 'compile' } | ConvertTo-Json -Compress))
    $driverProcess.StandardInput.Flush()
    $report = Read-Report
    Assert-That ($report.id -eq $Id) "Expected report '$Id', but received '$($report.id)'."
    Assert-AssembliesUnchanged
    Assert-Timings $report
    Assert-That ($report.rawBodyCache.mode -eq $RawBodyCache) 'The raw-body cache mode differs from the requested mode.'
    foreach ($counter in @('hits', 'misses', 'captured', 'rejected')) {
        Assert-That ($report.rawBodyCache.$counter -ge 0) "The raw-body cache counter is negative: $counter"
    }
    $cacheChecks.Add([pscustomobject]@{ case = $Id; stats = $report.rawBodyCache })
    $caseNames.Add($Id)
    return $report
}

function Assert-Contained([string] $Path) {
    $relative = [IO.Path]::GetRelativePath($outputDirectory, [IO.Path]::GetFullPath($Path))
    Assert-That (-not [IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar)) "An output path escapes the output directory: $Path"
}

function Expand-PackedOutput($Report) {
    Assert-That ($Report.status -eq 'success') "The packed compile failed: $($Report.id)"
    Assert-That ($null -ne $Report.PSObject.Properties['packedOutput']) 'The successful packed response has no physical descriptor.'
    $descriptor = $Report.packedOutput
    Assert-That ((@($descriptor.PSObject.Properties.Name | Sort-Object) -join ',') -eq 'bytes,path,sha256,version') 'The physical descriptor contains unexpected fields.'
    Assert-That ($descriptor.version -eq 1 -and $descriptor.path -eq 'bundle/modules.wsassets') 'The physical descriptor has an invalid version or path.'
    $packPath = Join-Path $script:outputDirectory $descriptor.path
    $packBytes = [IO.File]::ReadAllBytes($packPath)
    Assert-That ($packBytes.Length -eq $descriptor.bytes -and (Get-HashOrMissing $packPath) -eq $descriptor.sha256) 'The physical descriptor does not match the pack bytes.'
    $physicalFiles = @(Get-ChildItem -LiteralPath $script:outputDirectory -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($script:outputDirectory, $_.FullName).Replace('\', '/') } | Sort-Object)
    Assert-That (($physicalFiles -join ',') -eq '.javascript-dev-prototype.json,bundle/modules.wsassets') 'Packed mode published loose virtual files or unexpected physical files.'
    $outputDirectory = Join-Path $artifactDirectory ('virtual-' + [Guid]::NewGuid().ToString('N'))
    $stream = [IO.MemoryStream]::new($packBytes, $false)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        Assert-That ($stream.Length -ge 4) 'The pack has no header length.'
        $headerLength = $reader.ReadUInt32()
        Assert-That ($headerLength -le 64MB -and $headerLength -le $stream.Length - 4) 'The pack header length is invalid.'
        $header = [Text.UTF8Encoding]::new($false, $true).GetString($reader.ReadBytes([int] $headerLength)) | ConvertFrom-Json -Depth 20
        Assert-That ($header.version -eq 1 -and (@($header.PSObject.Properties.Name | Sort-Object) -join ',') -eq 'files,version') 'The pack header contains unexpected fields.'
        Assert-That ($header.files.Count -eq $Report.files.Count) 'The pack header and virtual response have different file counts.'
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $previous = $null
        for ($index = 0; $index -lt $header.files.Count; $index++) {
            $file = $header.files[$index]
            $reported = $Report.files[$index]
            Assert-That ((@($file.PSObject.Properties.Name | Sort-Object) -join ',') -eq 'bytes,path,sha256') 'A pack entry contains changed flags or unexpected fields.'
            Assert-That ($file.path.StartsWith('bundle/modules/', [StringComparison]::Ordinal) -and -not $file.path.Contains('\')) 'A packed path is outside the module tree.'
            Assert-That ($seen.Add($file.path)) 'The pack repeats a virtual path.'
            Assert-That ($null -eq $previous -or [StringComparer]::Ordinal.Compare($previous, $file.path) -lt 0) 'The pack paths are not ordinal-sorted.'
            $previous = $file.path
            Assert-That ($file.path -ceq $reported.path -and $file.sha256 -eq $reported.sha256 -and $file.bytes -eq $reported.bytes) 'A pack entry differs from the virtual response.'
            Assert-That ($file.bytes -ge 0 -and $file.bytes -le $stream.Length - $stream.Position) 'A packed file length exceeds the available bytes.'
            $content = $reader.ReadBytes([int] $file.bytes)
            Assert-That ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($content)) -eq $file.sha256) 'A packed file hash is incorrect.'
            $path = Join-Path $outputDirectory $file.path
            Assert-Contained $path
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path)) | Out-Null
            [IO.File]::WriteAllBytes($path, $content)
        }
        Assert-That ($stream.Position -eq $stream.Length) 'The pack contains unaccounted trailing bytes.'
    } finally { $reader.Dispose(); $stream.Dispose() }
    return $outputDirectory
}

function Assert-Descriptor($Report) {
    Assert-That ($Report.status -eq 'success') "The per-type compile failed: $($Report.id)"
    Assert-That ($null -ne $Report.PSObject.Properties['output']) 'The successful response has no output descriptor.'
    foreach ($file in $Report.files) {
        $path = Join-Path $outputDirectory $file.path
        Assert-Contained $path
        Assert-That ((Get-HashOrMissing $path) -eq $file.sha256) "The reported hash is incorrect: $($file.path)"
        Assert-That ((Get-Item -LiteralPath $path).Length -eq $file.bytes) "The reported byte count is incorrect: $($file.path)"
    }
    $graphFiles = @($Report.files | Where-Object path -eq 'bundle/modules/asset-graph.json')
    Assert-That ($graphFiles.Count -eq 1) 'The hashed file list must include asset-graph.json exactly once.'
    $graph = Get-Content -Raw -LiteralPath (Join-Path $outputDirectory $graphFiles[0].path) | ConvertFrom-Json -Depth 20
    $descriptor = $Report.output
    $expectedFields = @('mode', 'root', 'entryModulePath', 'orderedEntryModules', 'headerHtmlPath', 'headerJavaScriptPath', 'styleSheetPath', 'resourceContractFingerprint') | Sort-Object
    Assert-That ((@($descriptor.PSObject.Properties.Name | Sort-Object) -join ',') -eq ($expectedFields -join ',')) 'The output descriptor has unexpected fields.'
    Assert-That ((@($graph.PSObject.Properties.Name | Sort-Object) -join ',') -eq ($expectedFields -join ',')) 'The asset graph has unexpected fields.'
    foreach ($field in $expectedFields) {
        Assert-That (($descriptor.$field | ConvertTo-Json -Depth 10 -Compress) -eq ($graph.$field | ConvertTo-Json -Depth 10 -Compress)) "The asset graph differs from the response descriptor: $field"
    }
    Assert-That ($descriptor.mode -eq 'per-type') 'The descriptor mode is not per-type.'
    Assert-That ($descriptor.root -eq 'bundle/modules') 'The descriptor root is not bundle/modules.'
    Assert-That ($descriptor.entryModulePath -eq 'bundle/modules/entry.js') 'The stable entry module has the wrong path.'
    Assert-That ($descriptor.resourceContractFingerprint -cmatch '^[0-9a-f]{64}$') 'The resource contract fingerprint must be lowercase SHA-256.'
    $descriptorPaths = @($descriptor.entryModulePath, $descriptor.headerHtmlPath, $descriptor.headerJavaScriptPath, $descriptor.styleSheetPath) + @($descriptor.orderedEntryModules)
    foreach ($relative in $descriptorPaths) {
        Assert-That ($relative.StartsWith('bundle/modules/', [StringComparison]::Ordinal)) "A descriptor path is outside bundle/modules: $relative"
        $path = Join-Path $outputDirectory $relative
        Assert-Contained $path
        Assert-That (Test-Path -LiteralPath $path -PathType Leaf) "A descriptor path does not exist: $relative"
    }
    $headers = Get-Content -Raw -LiteralPath (Join-Path $outputDirectory $descriptor.headerHtmlPath)
    Assert-That ($headers.Contains('content="alpha"') -and -not $headers.Contains('content="beta"')) 'The accepted resource contract must contain only the alpha marker.'
}

function Assert-SourceMaps($Report, [string] $ExpectedMessage, [string] $ExpectedEntry) {
    $maps = @($Report.files | Where-Object { $_.path -match '/(PerTypeLibrary|PerTypeApp)/[^/]+\.map$' })
    Assert-That (@($maps | Where-Object path -like '*/PerTypeLibrary/*').Count -gt 0) 'The library source map is missing.'
    Assert-That (@($maps | Where-Object path -like '*/PerTypeApp/*').Count -gt 0) 'The entry source map is missing.'
    $clientSources = 0
    $entrySources = 0
    foreach ($mapFile in $maps) {
        $mapPath = Join-Path $outputDirectory $mapFile.path
        $map = Get-Content -Raw -LiteralPath $mapPath | ConvertFrom-Json -Depth 20
        $sourceRoot = if ($map.PSObject.Properties['sourceRoot']) { $map.sourceRoot } else { '' }
        foreach ($source in $map.sources) {
            $relative = if ([string]::IsNullOrEmpty($sourceRoot)) { $source } else { Join-Path $sourceRoot $source }
            $path = [IO.Path]::GetFullPath($relative, (Split-Path -Parent $mapPath))
            Assert-Contained $path
            Assert-That (Test-Path -LiteralPath $path -PathType Leaf) "A mapped source does not exist: $source"
            $text = Get-Content -Raw -LiteralPath $path
            switch ([IO.Path]::GetFileName($path)) {
                'Client.fs' {
                    Assert-That ($text.Contains('"' + $ExpectedMessage + '"')) 'The mapped library source has a stale literal.'
                    $clientSources++
                }
                'App.fs' {
                    Assert-That ($text.Contains('"' + $ExpectedEntry + '"')) 'The mapped entry source has a stale literal.'
                    $entrySources++
                }
                'Client.fsi' {
                    Assert-That $WithSignature.IsPresent 'A source map includes an inactive signature.'
                    Assert-That ($text -eq (Get-Content -Raw -LiteralPath $signaturePath)) 'The mapped signature text differs from the compiler input.'
                }
            }
        }
    }
    Assert-That ($clientSources -gt 0 -and $entrySources -gt 0) 'The fresh library and entry sources must both be mapped.'
    foreach ($file in @($Report.files | Where-Object { $_.path -match '/(PerTypeLibrary|PerTypeApp)/[^/]+\.js$' })) {
        $path = Join-Path $outputDirectory $file.path
        foreach ($reference in [regex]::Matches((Get-Content -Raw -LiteralPath $path), 'sourceMappingURL=([^\r\n]+)')) {
            $mapPath = [IO.Path]::GetFullPath($reference.Groups[1].Value.Trim(), (Split-Path -Parent $path))
            Assert-Contained $mapPath
            Assert-That (Test-Path -LiteralPath $mapPath -PathType Leaf) 'A JavaScript source-map link does not resolve.'
        }
    }
}

function Assert-Execution($Report, [string] $Message, [string] $Entry) {
    if ($Packed) {
        $outputDirectory = Expand-PackedOutput $Report
    } else {
        Assert-That ($null -eq $Report.PSObject.Properties['packedOutput']) 'Unpacked mode returned a packed descriptor.'
    }
    Assert-Descriptor $Report
    Assert-SourceMaps $Report $Message $Entry
    $result = & node --experimental-default-type=module (Join-Path $fixtureDirectory 'verify.mjs') $outputDirectory $Message ($Entry + '-resource') 2>&1
    Assert-That ($LASTEXITCODE -eq 0) "Per-type module execution failed. $($result -join [Environment]::NewLine)"
}

function Assert-Rejection($Report, [string] $ExpectedStatus, $PreviousHashes) {
    Assert-That ($Report.status -eq $ExpectedStatus) "Unexpected status for $($Report.id): $($Report.status)"
    Assert-That ($null -eq $Report.PSObject.Properties['output']) 'A rejected response contains an output descriptor.'
    Assert-That ($null -eq $Report.PSObject.Properties['packedOutput']) 'A rejected response contains a packed descriptor.'
    Assert-SameHashes $PreviousHashes (Get-OutputHashes) $Report.id
}

function Invoke-Malformed([string] $Id, [string[]] $Options) {
    $script:outputDirectory = Join-Path $artifactDirectory "$Id-output"
    $arguments = @('--project', $libraryProject, '--arguments-json', $libraryCapturePath, '--output', $outputDirectory) + $Options
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = New-DriverStartInfo $arguments
    try {
        Assert-That ($process.Start()) 'The malformed-opt-in process did not start.'
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Close()
        Assert-That ($process.WaitForExit(60000)) 'The malformed-opt-in process did not exit.'
        $text = $stdout.GetAwaiter().GetResult()
        Set-Content -LiteralPath (Join-Path $artifactDirectory "$Id.stdout.jsonl") -Value $text -Encoding utf8
        Set-Content -LiteralPath (Join-Path $artifactDirectory "$Id.stderr.log") -Value $stderr.GetAwaiter().GetResult() -Encoding utf8
        Assert-That ($process.ExitCode -ne 0) 'The malformed opt-in was accepted.'
        $responses = @($text -split '\r?\n' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_ | ConvertFrom-Json -Depth 20 })
        Assert-That (@($responses | Where-Object event -eq 'initializationFailed').Count -eq 1) 'Malformed opt-in did not report initializationFailed.'
        Assert-That ((Get-OutputHashes).Count -eq 0) 'Malformed opt-in published output.'
        Assert-AssembliesUnchanged
        $caseNames.Add($Id)
    }
    finally {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

$driverPath = (Resolve-Path -LiteralPath $Driver).Path
$artifactDirectory = [IO.Path]::GetFullPath($Artifacts)
Assert-That (-not (Test-Path -LiteralPath $artifactDirectory)) 'The artifact directory must not exist before the test.'
$fixtureDirectory = Join-Path $artifactDirectory 'fixture'
New-Item -ItemType Directory -Path $fixtureDirectory | Out-Null
$templateDirectory = Join-Path $PSScriptRoot 'fixture/per-type-driver'
foreach ($file in @('NuGet.Config', 'verify.mjs')) { Copy-Item -LiteralPath (Join-Path $templateDirectory $file) -Destination $fixtureDirectory }
foreach ($project in @('ResourceSupport', 'Library', 'App')) {
    $destination = Join-Path $fixtureDirectory $project
    New-Item -ItemType Directory -Path $destination | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $templateDirectory $project) -File) { Copy-Item -LiteralPath $file.FullName -Destination $destination }
}
$supportProject = Join-Path $fixtureDirectory 'ResourceSupport/ResourceSupport.fsproj'
$libraryProject = Join-Path $fixtureDirectory 'Library/PerTypeLibrary.fsproj'
$appProject = Join-Path $fixtureDirectory 'App/PerTypeApp.fsproj'
$supportCapturePath = Join-Path $artifactDirectory 'support-arguments.json'
$libraryCapturePath = Join-Path $artifactDirectory 'library-arguments.json'
$appCapturePath = Join-Path $artifactDirectory 'app-arguments.json'
$sourceEntryCapturePath = Join-Path $artifactDirectory 'source-entry-arguments.json'
$exportOnlyCapturePath = Join-Path $artifactDirectory 'export-only-arguments.json'
$supportCapture = Invoke-Capture $supportProject $supportCapturePath $true
$libraryCapture = Invoke-Capture $libraryProject $libraryCapturePath $true
$appCapture = Invoke-Capture $appProject $appCapturePath $false
$sourceEntryCapture = Invoke-Capture $libraryProject $sourceEntryCapturePath $false @('-p:FixtureSourceEntry=true', "-p:BaseIntermediateOutputPath=$(Join-Path $artifactDirectory 'source-entry-obj')/")
$exportOnlyCapture = Invoke-Capture $appProject $exportOnlyCapturePath $false @('-p:FixtureExportOnly=true', "-p:BaseIntermediateOutputPath=$(Join-Path $artifactDirectory 'export-only-obj')/")
$clientArguments = @($libraryCapture.Items.FscCommandLineArgs.Identity | Where-Object { -not $_.StartsWith('-') -and [IO.Path]::GetFileName($_) -in @('Client.fsi', 'Client.fs') } | ForEach-Object { [IO.Path]::GetFileName($_) })
Assert-That (($clientArguments -join ',') -eq $(if ($WithSignature) { 'Client.fsi,Client.fs' } else { 'Client.fs' })) 'The source signature is not in the requested compiler position.'
$assemblyHashes = @{}
foreach ($pair in @(@($supportCapture, $supportProject), @($libraryCapture, $libraryProject))) {
    foreach ($path in @((Get-CurrentAssembly $pair[0] $pair[1]), $pair[0].Properties.TargetPath)) {
        $hash = Get-HashOrMissing $path
        Assert-That ($hash -ne '<missing>') "The baseline assembly is missing: $path"
        $assemblyHashes[$path] = $hash
    }
}
foreach ($pair in @(@($appCapture, $appProject), @($sourceEntryCapture, $libraryProject), @($exportOnlyCapture, $appProject))) {
    $path = Get-CurrentAssembly $pair[0] $pair[1]
    Assert-That ((Get-HashOrMissing $path) -eq '<missing>') "Argument capture emitted an assembly: $path"
    $assemblyHashes[$path] = '<missing>'
}
$librarySourcePath = Join-Path $fixtureDirectory 'Library/Client.fs'
$signaturePath = Join-Path $fixtureDirectory 'Library/Client.fsi'
$appSourcePath = Join-Path $fixtureDirectory 'App/App.fs'
$librarySource = Get-Content -Raw -LiteralPath $librarySourcePath
$appSource = Get-Content -Raw -LiteralPath $appSourcePath
$caseNames = [Collections.Generic.List[string]]::new()
$timingChecks = [Collections.Generic.List[object]]::new()
$cacheChecks = [Collections.Generic.List[object]]::new()
$driverProcess = $null
$stderrTask = $null
$outputMode = if ($Packed) { 'per-type-packed' } else { 'per-type' }
$prefix = $outputMode + $(if ($WithSignature) { '.signature' } else { '' }) + $(if ($RawBodyCache -ne 'off') { '.cached' } else { '' })

Invoke-Malformed "$prefix.missing-both-bundle-options" @('--output-mode', $outputMode)
Invoke-Malformed "$prefix.missing-bundle-capture" @('--output-mode', $outputMode, '--bundle-project', $appProject)
Invoke-Malformed "$prefix.missing-bundle-project" @('--output-mode', $outputMode, '--bundle-arguments-json', $appCapturePath)
Invoke-Malformed "$prefix.invalid-output-mode" @('--output-mode', 'invalid', '--bundle-project', $appProject, '--bundle-arguments-json', $appCapturePath)
$bundleOptions = @('--output-mode', $outputMode, '--bundle-project', $appProject, '--bundle-arguments-json', $appCapturePath)
Invoke-Malformed "$prefix.invalid-cache-mode" ($bundleOptions + @('--raw-body-cache', 'invalid'))
Invoke-Malformed "$prefix.duplicate-cache-option" ($bundleOptions + @('--raw-body-cache', 'off', '--raw-body-cache', 'unchanged-prefix'))
Invoke-Malformed "$prefix.incomplete-cache-option" ($bundleOptions + @('--raw-body-cache'))

try {
    Start-Driver 'main' $libraryCapturePath $appCapturePath
    $baseline = Invoke-Compile "$prefix.baseline"
    Assert-Execution $baseline 'baseline-message' 'entry-baseline'
    $baselineHashes = Get-OutputHashes
    $baselineFingerprint = $baseline.output.resourceContractFingerprint
    if ($Packed) {
        $physicalPack = Join-Path $outputDirectory 'bundle/modules.wsassets'
        $writeTime = (Get-Item -LiteralPath $physicalPack).LastWriteTimeUtc
        $unchanged = Invoke-Compile "$prefix.packed-no-op"
        Assert-Execution $unchanged 'baseline-message' 'entry-baseline'
        Assert-That (@($unchanged.files | Where-Object changed).Count -eq 0 -and $unchanged.removed.Count -eq 0) 'An unchanged request changed the virtual manifest.'
        Assert-That ($unchanged.packedOutput.sha256 -eq $baseline.packedOutput.sha256 -and (Get-Item -LiteralPath $physicalPack).LastWriteTimeUtc -eq $writeTime) 'An unchanged request rewrote the pack.'
        [IO.File]::WriteAllBytes($physicalPack, [byte[]] @(0))
        $repaired = Invoke-Compile "$prefix.packed-tamper-repair"
        Assert-Execution $repaired 'baseline-message' 'entry-baseline'
        Assert-SameHashes $baselineHashes (Get-OutputHashes) $repaired.id
        Assert-That (@($repaired.files | Where-Object changed).Count -eq 0) 'Physical tampering changed accepted virtual hashes.'
        $ownershipPath = Join-Path $outputDirectory '.javascript-dev-prototype.json'
        $ownershipBytes = [IO.File]::ReadAllBytes($ownershipPath)
        Set-Source $librarySourcePath ($librarySource.Replace('"baseline-message"', '"publication-message"'))
        [IO.File]::Delete($ownershipPath)
        [IO.Directory]::CreateDirectory($ownershipPath) | Out-Null
        try {
            $failedPublication = Invoke-Compile "$prefix.packed-publication-failure"
            Assert-That ($failedPublication.status -eq 'failed') 'The blocked ownership manifest did not fail publication.'
            Assert-That ($null -eq $failedPublication.PSObject.Properties['output'] -and $null -eq $failedPublication.PSObject.Properties['packedOutput']) 'Failed publication returned a new output descriptor.'
            Assert-That ((Get-HashOrMissing $physicalPack) -eq $baseline.packedOutput.sha256) 'Failed publication did not restore the prior physical pack.'
        } finally {
            [IO.Directory]::Delete($ownershipPath)
            [IO.File]::WriteAllBytes($ownershipPath, $ownershipBytes)
        }
        Assert-SameHashes $baselineHashes (Get-OutputHashes) $failedPublication.id
        $publicationRetry = Invoke-Compile "$prefix.packed-publication-retry"
        Assert-Execution $publicationRetry 'publication-message' 'entry-baseline'
        Assert-That (@($publicationRetry.files | Where-Object changed).Count -gt 0) 'Failed publication advanced accepted virtual hashes.'
        Set-Source $librarySourcePath $librarySource
        $publicationRecovery = Invoke-Compile "$prefix.packed-publication-recovery"
        Assert-Execution $publicationRecovery 'baseline-message' 'entry-baseline'
        Assert-SameHashes $baselineHashes (Get-OutputHashes) $publicationRecovery.id
    }

    Set-Source $librarySourcePath ($librarySource.Replace('"baseline-message"', '"changed-message"'))
    $libraryChanged = Invoke-Compile "$prefix.library-literal"
    Assert-Execution $libraryChanged 'changed-message' 'entry-baseline'
    if ($RawBodyCache -eq 'unchanged-prefix') {
        Assert-That ($libraryChanged.rawBodyCache.hits -gt 0) 'The stable source prefix produced no raw-body cache hit.'
    }
    Assert-That ($libraryChanged.output.resourceContractFingerprint -eq $baselineFingerprint) 'A library literal edit changed the resource contract.'

    Set-Source $appSourcePath ($appSource.Replace('"entry-baseline"', '"entry-changed"'))
    $entryChanged = Invoke-Compile "$prefix.entry-literal"
    Assert-Execution $entryChanged 'changed-message' 'entry-changed'
    Assert-That ($entryChanged.output.resourceContractFingerprint -eq $baselineFingerprint) 'An entry literal edit changed the resource contract.'
    $beforeError = Get-OutputHashes

    Set-Source $librarySourcePath ($librarySource.Replace('"baseline-message"', '42'))
    foreach ($case in @('fsharp-error', 'fsharp-error-identical-retry')) {
        $failed = Invoke-Compile "$prefix.$case"
        Assert-Rejection $failed 'failed' $beforeError
        Assert-That (@($failed.diagnostics | Where-Object { $_.stage -eq 'fsharp' -and $_.severity -eq 'error' -and $_.message.Contains("'string'") -and $_.message.Contains("'int'") }).Count -eq 1) 'The request did not report the expected F# type mismatch.'
    }
    Set-Source $librarySourcePath $librarySource
    Set-Source $appSourcePath $appSource
    $errorRecovery = Invoke-Compile "$prefix.fsharp-error-recovery"
    Assert-Execution $errorRecovery 'baseline-message' 'entry-baseline'
    Assert-SameHashes $baselineHashes (Get-OutputHashes) $errorRecovery.id

    $beforeSignature = Get-OutputHashes
    Set-Source $appSourcePath ($appSource.Replace('let identity (value: int)', 'let identity (value: string)'))
    foreach ($case in @('signature-change', 'signature-identical-retry')) {
        $rejected = Invoke-Compile "$prefix.$case"
        Assert-Rejection $rejected 'full-build-required' $beforeSignature
    }
    Set-Source $appSourcePath $appSource
    $signatureRecovery = Invoke-Compile "$prefix.signature-recovery"
    Assert-Execution $signatureRecovery 'baseline-message' 'entry-baseline'
    Assert-SameHashes $baselineHashes (Get-OutputHashes) $signatureRecovery.id

    $beforeResource = Get-OutputHashes
    $resourceChanged = $appSource.Replace('Alpha.Value()', 'Beta.Value()')
    Assert-That ($resourceChanged -ne $appSource) 'The resource-contract case did not change its call target.'
    Set-Source $appSourcePath $resourceChanged
    foreach ($case in @('resource-contract-change', 'resource-contract-identical-retry')) {
        $rejected = Invoke-Compile "$prefix.$case"
        Assert-Rejection $rejected 'full-build-required' $beforeResource
        Assert-That (@($rejected.diagnostics | Where-Object { $_.stage -eq 'compatibility' -and $_.message -match '(?i)resource.*contract|contract.*resource' }).Count -gt 0) 'The body-only resource change did not reach the resource-contract guard.'
    }
    Set-Source $appSourcePath $appSource
    $resourceRecovery = Invoke-Compile "$prefix.resource-contract-recovery"
    Assert-Execution $resourceRecovery 'baseline-message' 'entry-baseline'
    Assert-SameHashes $baselineHashes (Get-OutputHashes) $resourceRecovery.id
    Stop-Driver $true

    foreach ($unsupported in @(
        @{ name = 'source-library-entry'; source = $sourceEntryCapturePath; entry = $appCapturePath; message = 'source library' },
        @{ name = 'export-only'; source = $libraryCapturePath; entry = $exportOnlyCapturePath; message = 'Export-only' }
    )) {
        Start-Driver $unsupported.name $unsupported.source $unsupported.entry
        $failed = Invoke-Compile "$prefix.$($unsupported.name)"
        Assert-Rejection $failed 'failed' @{}
        Assert-That (@($failed.diagnostics | Where-Object { $_.stage -eq 'perType' -and $_.message.Contains($unsupported.message) }).Count -gt 0) "The unsupported configuration did not report its perType diagnostic: $($unsupported.name)"
        Stop-Driver $true
    }
    Assert-AssembliesUnchanged
    $summary = [pscustomobject]@{ status = 'passed'; cases = $caseNames.ToArray(); count = $caseNames.Count; artifacts = $artifactDirectory; driverSha256 = Get-HashOrMissing $driverPath; withSignature = $WithSignature.IsPresent; packed = $Packed.IsPresent; rawBodyCache = $RawBodyCache; timingChecks = $timingChecks.ToArray(); cacheChecks = $cacheChecks.ToArray() }
    Set-Content -LiteralPath (Join-Path $artifactDirectory 'summary.json') -Value ($summary | ConvertTo-Json -Depth 10) -Encoding utf8
    $summary
}
finally {
    if ($null -ne $driverProcess) { Stop-Driver $false }
}
