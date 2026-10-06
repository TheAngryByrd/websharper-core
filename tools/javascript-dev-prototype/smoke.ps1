#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Driver = (Join-Path $PSScriptRoot 'bin/Release/net10.0/JavaScriptDevPrototype.dll'),
    [string] $Artifacts = (Join-Path ([IO.Path]::GetTempPath()) ('javascript-dev-smoke-' + [Guid]::NewGuid().ToString('N'))),
    [switch] $SourceMap,
    [switch] $WithSignature,
    [switch] $WithRestrictedDeclarations
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-That([bool] $Condition, [string] $Message) {
    if (-not $Condition) {
        throw $Message
    }
}

function Get-HashOrMissing([string] $Path) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    }
    return '<missing>'
}

function Get-OutputHashes {
    $hashes = @{}
    foreach ($file in Get-ChildItem -LiteralPath $outputDirectory -File -Recurse) {
        $hashes[[IO.Path]::GetRelativePath($outputDirectory, $file.FullName)] =
            (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    return $hashes
}

function Assert-SameHashes($Expected, $Actual, [string] $Message) {
    Assert-That ($Expected.Count -eq $Actual.Count) "$Message File counts differ."
    foreach ($path in $Expected.Keys) {
        Assert-That ($Actual.ContainsKey($path) -and $Actual[$path] -eq $Expected[$path]) "$Message File: $path"
    }
}

function Get-SuccessComparisonHashes($Hashes) {
    if (-not $WithRestrictedDeclarations) { return $Hashes }
    $result = @{}
    foreach ($path in $Hashes.Keys) {
        if ([IO.Path]::GetFileName($path) -ne 'WebSharper.meta') {
            $result[$path] = $Hashes[$path]
        }
    }
    return $result
}

function Record-MetadataDifferences($Report) {
    if (-not $WithRestrictedDeclarations) { return }
    $currentMetadata = @{}
    foreach ($file in @($Report.files | Where-Object { [IO.Path]::GetFileName($_.path) -eq 'WebSharper.meta' })) {
        $currentMetadata[$file.path] = $file
    }
    Assert-That ($currentMetadata.Count -gt 0) 'The restricted fixture produced no compiler metadata.'
    if ($publishedMetadata.Count -gt 0) {
        Assert-That ($currentMetadata.Count -eq $publishedMetadata.Count) 'The successful compile changed the metadata file set.'
        foreach ($path in $publishedMetadata.Keys) {
            Assert-That ($currentMetadata.ContainsKey($path)) "The successful compile removed compiler metadata: $path"
            $before = $publishedMetadata[$path]
            $after = $currentMetadata[$path]
            if ($before.sha256 -ne $after.sha256 -or $before.bytes -ne $after.bytes) {
                $metadataDifferences.Add([pscustomobject]@{
                    case = $Report.id
                    path = $path
                    beforeSha256 = $before.sha256
                    afterSha256 = $after.sha256
                    beforeBytes = $before.bytes
                    afterBytes = $after.bytes
                })
            }
        }
    }
    $script:publishedMetadata = $currentMetadata
}

function Read-Report {
    $lineTask = $driverProcess.StandardOutput.ReadLineAsync()
    if (-not $lineTask.Wait(60000)) {
        throw 'The driver did not return a JSON report within 60 seconds.'
    }
    $line = $lineTask.Result
    Assert-That ($null -ne $line) 'The driver closed stdout before it returned a JSON report.'
    Add-Content -LiteralPath $reportsPath -Value $line -Encoding utf8
    return ($line | ConvertFrom-Json -Depth 100)
}

function Invoke-Compile([string] $Id, [string] $Text = $null, [string] $Path = $sourcePath) {
    $request = @{ id = $Id; operation = 'compile' }
    if ($SourceMap) {
        $diskText = if ([string]::IsNullOrEmpty($Text)) { $sourceTexts[$Path] } else { $Text }
        if ((Get-Content -Raw -LiteralPath $Path) -ne $diskText) {
            Set-Content -LiteralPath $Path -Value $diskText -Encoding utf8 -NoNewline
        }
    }
    elseif ($null -ne $Text -and $Text.Length -gt 0) {
        $request.overlay = @{ path = $Path; text = $Text }
    }
    $driverProcess.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 5 -Compress))
    $driverProcess.StandardInput.Flush()
    $report = Read-Report
    Assert-That ($report.id -eq $Id) "Expected report '$Id', but received '$($report.id)'."
    Assert-That ($null -eq $report.PSObject.Properties['output']) 'Default output must not include a per-type descriptor.'
    $caseNames.Add($Id)
    return $report
}

function Assert-RestrictedRejection($Report, $ExpectedHashes) {
    Assert-That ($Report.status -eq 'full-build-required') "The restricted source change was not rejected: $($Report.id)"
    Assert-SameHashes $ExpectedHashes (Get-OutputHashes) "The restricted source change published output: $($Report.id)"
}

function Assert-JavaScript($Report, [string] $Expected) {
    $moduleFiles = @($Report.files | Where-Object { [IO.Path]::GetFileName($_.path) -eq 'JavaScriptFixture.Greeting.js' })
    Assert-That ($moduleFiles.Count -eq 1) 'The response must contain one Greeting JavaScript module.'
    $modulePath = Join-Path $outputDirectory $moduleFiles[0].path
    $result = & node --experimental-default-type=module (Join-Path $fixtureDirectory 'verify.mjs') $modulePath $Expected 2>&1
    Assert-That ($LASTEXITCODE -eq 0) "JavaScript execution failed. $($result -join [Environment]::NewLine)"
}

function Assert-Contained([string] $Path) {
    $relative = [IO.Path]::GetRelativePath($outputDirectory, [IO.Path]::GetFullPath($Path))
    Assert-That (-not [IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar)) "An output path escapes the output directory: $Path"
}

function Assert-ReportedFiles($Report) {
    foreach ($file in $Report.files) {
        $path = Join-Path $outputDirectory $file.path
        Assert-Contained $path
        Assert-That (Test-Path -LiteralPath $path -PathType Leaf) "The reported output file does not exist: $($file.path)"
        Assert-That ((Get-HashOrMissing $path) -eq $file.sha256) "The reported hash is incorrect: $($file.path)"
        Assert-That ((Get-Item -LiteralPath $path).Length -eq $file.bytes) "The reported byte count is incorrect: $($file.path)"
    }
    Record-MetadataDifferences $Report
}

function Assert-SourceMaps($Report, [string] $Expected) {
    if (-not $SourceMap) { return }
    Assert-That $Report.configuration.sourceMap 'The effective SourceMap setting must be true.'
    $maps = @($Report.files | Where-Object { $_.path -like '*.map' })
    Assert-That ($maps.Count -gt 0) 'The SourceMap compile produced no map files.'
    $clientSources = 0
    foreach ($mapFile in $maps) {
        $mapPath = Join-Path $outputDirectory $mapFile.path
        $map = Get-Content -Raw -LiteralPath $mapPath | ConvertFrom-Json -Depth 30
        $mapDirectory = Split-Path -Parent $mapPath
        $sourceRoot = if ($map.PSObject.Properties['sourceRoot']) { $map.sourceRoot } else { '' }
        foreach ($mapSource in $map.sources) {
            $sourceRelativePath = if ([string]::IsNullOrEmpty($sourceRoot)) { $mapSource } else { Join-Path $sourceRoot $mapSource }
            $mappedPath = [IO.Path]::GetFullPath($sourceRelativePath, $mapDirectory)
            Assert-Contained $mappedPath
            Assert-That (Test-Path -LiteralPath $mappedPath -PathType Leaf) "A source-map path does not resolve: $mapSource"
            if ([IO.Path]::GetFileName($mappedPath) -eq 'Client.fs') {
                $mappedText = Get-Content -Raw -LiteralPath $mappedPath
                Assert-That ($mappedText.Contains('"' + $Expected + '"')) 'The published source does not contain the compiled literal.'
                $clientSources++
            }
        }
    }
    Assert-That ($clientSources -gt 0) 'No source map refers to Client.fs.'
    foreach ($jsFile in @($Report.files | Where-Object { $_.path -like '*.js' })) {
        $jsPath = Join-Path $outputDirectory $jsFile.path
        $jsText = Get-Content -Raw -LiteralPath $jsPath
        foreach ($reference in [regex]::Matches($jsText, 'sourceMappingURL=([^\r\n]+)')) {
            $referencedPath = [IO.Path]::GetFullPath($reference.Groups[1].Value.Trim(), (Split-Path -Parent $jsPath))
            Assert-Contained $referencedPath
            Assert-That (Test-Path -LiteralPath $referencedPath -PathType Leaf) 'A JavaScript map reference does not resolve.'
        }
    }
}

Assert-That (-not $WithRestrictedDeclarations -or $WithSignature) 'WithRestrictedDeclarations requires WithSignature.'
$driverPath = (Resolve-Path -LiteralPath $Driver).Path
$artifactDirectory = [IO.Path]::GetFullPath($Artifacts)
Assert-That (-not (Test-Path -LiteralPath $artifactDirectory)) 'The artifact directory must not exist before the smoke test.'
New-Item -ItemType Directory -Path $artifactDirectory | Out-Null
$fixtureDirectory = Join-Path $artifactDirectory 'fixture'
New-Item -ItemType Directory -Path $fixtureDirectory | Out-Null
foreach ($file in @('Client.fs', 'JavaScriptFixture.fsproj', 'NuGet.Config', 'wsconfig.json', 'verify.mjs')) {
    Copy-Item -LiteralPath (Join-Path (Join-Path $PSScriptRoot 'fixture') $file) -Destination $fixtureDirectory
}
if ($WithSignature) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'fixture/Client.fsi') -Destination $fixtureDirectory
}
if ($WithRestrictedDeclarations) {
    $restrictedSourcePath = Join-Path $fixtureDirectory 'Restricted.fs'
    $restrictedSignaturePath = Join-Path $fixtureDirectory 'Restricted.fsi'
    $restrictedSource = @'
namespace JavaScriptFixture

type IRestricted =
    abstract member Read: unit -> string

module Restricted =
    let body () = "restricted-baseline"
'@
    $restrictedSignature = @'
namespace JavaScriptFixture

type IRestricted =
    abstract member Read: unit -> string

module Restricted =
    val body: unit -> string
'@
    Set-Content -LiteralPath $restrictedSourcePath -Value $restrictedSource -Encoding utf8 -NoNewline
    Set-Content -LiteralPath $restrictedSignaturePath -Value $restrictedSignature -Encoding utf8 -NoNewline
}
if ($SourceMap) {
    $configPath = Join-Path $fixtureDirectory 'wsconfig.json'
    $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
    $config.sourceMap = $true
    Set-Content -LiteralPath $configPath -Value ($config | ConvertTo-Json) -Encoding utf8
}
$projectPath = (Resolve-Path -LiteralPath (Join-Path $fixtureDirectory 'JavaScriptFixture.fsproj')).Path
$sourcePath = (Resolve-Path -LiteralPath (Join-Path $fixtureDirectory 'Client.fs')).Path
$source = Get-Content -Raw -LiteralPath $sourcePath
$sourceHash = Get-HashOrMissing $sourcePath
$signaturePath = Join-Path $fixtureDirectory 'Client.fsi'
$signatureHash = Get-HashOrMissing $signaturePath
$sourceTexts = @{ $sourcePath = $source }
if ($WithRestrictedDeclarations) {
    $sourceTexts[$restrictedSourcePath] = $restrictedSource
    $sourceTexts[$restrictedSignaturePath] = $restrictedSignature
}
$caseNames = [Collections.Generic.List[string]]::new()
$publishedMetadata = @{}
$metadataDifferences = [Collections.Generic.List[object]]::new()
$outputDirectory = Join-Path $artifactDirectory 'output'
$capturePath = Join-Path $artifactDirectory 'arguments.json'
$reportsPath = Join-Path $artifactDirectory 'reports.jsonl'

Push-Location $fixtureDirectory
try {
    $capture = & dotnet msbuild $projectPath -restore -target:Compile -verbosity:quiet -nologo `
        -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false `
        "-p:BaseIntermediateOutputPath=$(Join-Path $artifactDirectory 'obj')/" `
        "-p:BaseOutputPath=$(Join-Path $artifactDirectory 'bin')/" `
        "-p:WebSharperSourceMap=$($SourceMap.IsPresent.ToString().ToLowerInvariant())" `
        "-p:FixtureWithSignature=$($WithSignature.IsPresent.ToString().ToLowerInvariant())" `
        "-p:FixtureRestrictedDeclarations=$($WithRestrictedDeclarations.IsPresent.ToString().ToLowerInvariant())" `
        -p:SkipCompilerExecution=true -p:WebSharperRunCompiler=false -p:ProvideCommandLineArgs=true -getItem:FscCommandLineArgs `
        '-getProperty:WebSharperSourceMap,WebSharperProject,WebSharperConfigFile' `
        "-binaryLogger:$(Join-Path $artifactDirectory 'capture.binlog')" 2>&1
    Assert-That ($LASTEXITCODE -eq 0) "Compiler argument capture failed. $($capture -join [Environment]::NewLine)"
    $captureText = $capture -join [Environment]::NewLine
    $arguments = $captureText | ConvertFrom-Json -Depth 100
    Assert-That ($arguments.Items.FscCommandLineArgs.Count -gt 0) 'The capture contains no F# compiler arguments.'
    $clientArguments = @($arguments.Items.FscCommandLineArgs.Identity | Where-Object {
        -not $_.StartsWith('-') -and [IO.Path]::GetFileName($_) -in @('Client.fsi', 'Client.fs')
    } | ForEach-Object { [IO.Path]::GetFileName($_) })
    $expectedClientArguments = if ($WithSignature) { 'Client.fsi,Client.fs' } else { 'Client.fs' }
    Assert-That (($clientArguments -join ',') -eq $expectedClientArguments) "The client compiler arguments must be ordered as $expectedClientArguments."
    $restrictedArguments = @($arguments.Items.FscCommandLineArgs.Identity | Where-Object {
        -not $_.StartsWith('-') -and [IO.Path]::GetFileName($_) -in @('Restricted.fsi', 'Restricted.fs')
    } | ForEach-Object { [IO.Path]::GetFileName($_) })
    $expectedRestrictedArguments = if ($WithRestrictedDeclarations) { 'Restricted.fsi,Restricted.fs' } else { '' }
    Assert-That (($restrictedArguments -join ',') -eq $expectedRestrictedArguments) 'The restricted compiler arguments do not match the requested fixture mode.'
    Set-Content -LiteralPath $capturePath -Value $captureText -Encoding utf8
}
finally {
    Pop-Location
}

$outputArgument = @($arguments.Items.FscCommandLineArgs.Identity | Where-Object { $_ -match '^(--out:|-o:)' })
Assert-That ($outputArgument.Count -eq 1) 'The capture must contain one current-assembly output path.'
$currentAssembly = $outputArgument[0] -replace '^(--out:|-o:)', ''
$currentAssembly = [IO.Path]::GetFullPath($currentAssembly.Trim('"'), $fixtureDirectory)
$assemblyHash = Get-HashOrMissing $currentAssembly
Assert-That ($assemblyHash -eq '<missing>') 'Compiler argument capture emitted the current assembly.'

$startInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardInput = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.WorkingDirectory = $fixtureDirectory
foreach ($argument in @($driverPath, '--project', $projectPath, '--arguments-json', $capturePath, '--output', $outputDirectory)) {
    $startInfo.ArgumentList.Add($argument)
}
$driverProcess = [Diagnostics.Process]::new()
$driverProcess.StartInfo = $startInfo
$stderrTask = $null
$driverStarted = $false

try {
    $driverStarted = $driverProcess.Start()
    Assert-That $driverStarted 'The driver process did not start.'
    $stderrTask = $driverProcess.StandardError.ReadToEndAsync()
    $ready = Read-Report
    Assert-That ($ready.event -eq 'ready') "Driver initialization failed. $($ready | ConvertTo-Json -Depth 20 -Compress)"

    $casePrefix = if ($SourceMap) { 'source-map.disk' } else { 'overlay' }
    if ($WithSignature) { $casePrefix = "signature.$casePrefix" }
    $baseline = Invoke-Compile "$casePrefix.baseline"
    Assert-That ($baseline.status -eq 'success') 'The baseline compile failed. See reports.jsonl.'
    Assert-That (@($baseline.files).Count -gt 0) 'The baseline compile produced no files.'
    Assert-ReportedFiles $baseline
    Assert-JavaScript $baseline 'baseline-message'
    Assert-SourceMaps $baseline 'baseline-message'
    $baselineHashes = Get-OutputHashes
    $baselineWriteTimes = @{}
    foreach ($file in $baseline.files) {
        if ($WithRestrictedDeclarations -and [IO.Path]::GetFileName($file.path) -eq 'WebSharper.meta') { continue }
        $outputFile = Get-Item -LiteralPath (Join-Path $outputDirectory $file.path)
        $outputFile.LastWriteTimeUtc = [DateTime]::new(2000, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        $baselineWriteTimes[$file.path] = $outputFile.LastWriteTimeUtc.Ticks
    }

    $unchanged = Invoke-Compile "$casePrefix.unchanged"
    Assert-That ($unchanged.status -eq 'success') 'The unchanged compile failed. See reports.jsonl.'
    Assert-ReportedFiles $unchanged
    $unexpectedWrites = @($unchanged.files | Where-Object {
        $_.changed -and (-not $WithRestrictedDeclarations -or [IO.Path]::GetFileName($_.path) -ne 'WebSharper.meta')
    })
    Assert-That ($unexpectedWrites.Count -eq 0) 'The unchanged compile rewrote generated files.'
    Assert-SameHashes (Get-SuccessComparisonHashes $baselineHashes) (Get-SuccessComparisonHashes (Get-OutputHashes)) 'The unchanged compile changed generated content.'
    foreach ($path in $baselineWriteTimes.Keys) {
        $writeTime = (Get-Item -LiteralPath (Join-Path $outputDirectory $path)).LastWriteTimeUtc.Ticks
        Assert-That ($writeTime -eq $baselineWriteTimes[$path]) "The unchanged compile wrote the output file again: $path"
    }

    if ($WithRestrictedDeclarations) {
        $beforeRestrictedEdit = Get-OutputHashes
        $restrictedChanged = $restrictedSource.Replace('"restricted-baseline"', '"restricted-changed"')
        Assert-That ($restrictedChanged -ne $restrictedSource) 'The restricted body case did not change its literal.'
        $restrictedEdit = Invoke-Compile "$casePrefix.restricted.body-change" $restrictedChanged $restrictedSourcePath
        Assert-RestrictedRejection $restrictedEdit $beforeRestrictedEdit
        $restrictedRetry = Invoke-Compile "$casePrefix.restricted.identical-retry" $restrictedChanged $restrictedSourcePath
        Assert-RestrictedRejection $restrictedRetry $beforeRestrictedEdit
        $restrictedRecovery = Invoke-Compile "$casePrefix.restricted.recovery" $null $restrictedSourcePath
        Assert-That ($restrictedRecovery.status -eq 'success') 'The driver did not recover after the restricted body change.'
        Assert-ReportedFiles $restrictedRecovery
        Assert-SameHashes (Get-SuccessComparisonHashes $baselineHashes) (Get-SuccessComparisonHashes (Get-OutputHashes)) 'Restricted body recovery did not preserve baseline output.'
        Assert-JavaScript $restrictedRecovery 'baseline-message'

        if (-not $SourceMap) {
            $beforeSignatureEdit = Get-OutputHashes
            $signatureEdit = $restrictedSignature + "`n"
            $restrictedSignatureEdit = Invoke-Compile "$casePrefix.restricted.signature-overlay" $signatureEdit $restrictedSignaturePath
            Assert-RestrictedRejection $restrictedSignatureEdit $beforeSignatureEdit
            $restrictedSignatureRetry = Invoke-Compile "$casePrefix.restricted.signature-identical-retry" $signatureEdit $restrictedSignaturePath
            Assert-RestrictedRejection $restrictedSignatureRetry $beforeSignatureEdit
            $signatureRecovery = Invoke-Compile "$casePrefix.restricted.signature-recovery" $null $restrictedSignaturePath
            Assert-That ($signatureRecovery.status -eq 'success') 'The driver did not recover after the restricted signature overlay.'
            Assert-ReportedFiles $signatureRecovery
            Assert-SameHashes (Get-SuccessComparisonHashes $baselineHashes) (Get-SuccessComparisonHashes (Get-OutputHashes)) 'Restricted signature recovery did not preserve baseline output.'
        }
    }

    $changedSource = $source.Replace('"baseline-message"', '"changed-message"')
    Assert-That ($changedSource -ne $source) 'The changed-source request did not change the literal.'
    $changed = Invoke-Compile "$casePrefix.changed-literal" $changedSource
    Assert-That ($changed.status -eq 'success') 'The changed-literal compile failed. See reports.jsonl.'
    Assert-ReportedFiles $changed
    Assert-That (@($changed.files | Where-Object { $_.path -like '*.js' -and $_.changed }).Count -gt 0) 'The changed literal did not change a JavaScript file.'
    Assert-JavaScript $changed 'changed-message'
    Assert-SourceMaps $changed 'changed-message'
    $changedHashes = Get-OutputHashes

    $invalidSource = $source.Replace('"baseline-message"', '42')
    $invalid = Invoke-Compile "$casePrefix.type-error" $invalidSource
    Assert-That ($invalid.status -eq 'failed') 'The type-error request did not fail.'
    $typeMismatch = @($invalid.diagnostics | Where-Object {
        $_.stage -eq 'fsharp' -and $_.severity -ieq 'error' -and
        [IO.Path]::GetFileName($_.file) -eq 'Client.fs' -and $_.startLine -eq 7 -and
        $_.message.Contains("'string'") -and $_.message.Contains("'int'")
    })
    Assert-That ($typeMismatch.Count -eq 1) 'The type-error request did not return the expected F# string/int mismatch for Client.fs.'
    Assert-SameHashes $changedHashes (Get-OutputHashes) 'The failed compile changed generated content.'
    Assert-JavaScript $changed 'changed-message'

    $recovered = Invoke-Compile "$casePrefix.recovery"
    Assert-That ($recovered.status -eq 'success') 'The recovery compile failed. See reports.jsonl.'
    Assert-ReportedFiles $recovered
    Assert-JavaScript $recovered 'baseline-message'
    Assert-SourceMaps $recovered 'baseline-message'
    Assert-SameHashes (Get-SuccessComparisonHashes $baselineHashes) (Get-SuccessComparisonHashes (Get-OutputHashes)) 'The recovery compile did not restore the baseline content.'
    Assert-That ((Get-HashOrMissing $sourcePath) -eq $sourceHash) 'The compile loop changed the source file.'
    Assert-That ((Get-HashOrMissing $signaturePath) -eq $signatureHash) 'The compile loop changed the signature file.'
    if ($WithRestrictedDeclarations) {
        Assert-That ((Get-Content -Raw -LiteralPath $restrictedSourcePath) -eq $restrictedSource) 'The compile loop changed the restricted implementation file.'
        Assert-That ((Get-Content -Raw -LiteralPath $restrictedSignaturePath) -eq $restrictedSignature) 'The compile loop changed the restricted signature file.'
    }
    Assert-That ((Get-HashOrMissing $currentAssembly) -eq $assemblyHash) 'The compile loop changed the current assembly.'

    $driverProcess.StandardInput.Close()
    Assert-That ($driverProcess.WaitForExit(10000)) 'The driver did not exit after stdin closed.'
    Assert-That ($driverProcess.ExitCode -eq 0) "The driver exited with code $($driverProcess.ExitCode)."

    $summary = [pscustomobject]@{
        status = 'passed'
        requests = $caseNames.Count
        cases = $caseNames.ToArray()
        artifacts = $artifactDirectory
        currentAssembly = $assemblyHash
    }
    if ($WithRestrictedDeclarations) {
        $summary | Add-Member -NotePropertyName metadataDifferences -NotePropertyValue $metadataDifferences.ToArray()
        Set-Content -LiteralPath (Join-Path $artifactDirectory 'summary.json') -Value ($summary | ConvertTo-Json -Depth 10) -Encoding utf8
    }
    $summary
}
finally {
    if ($driverStarted -and -not $driverProcess.HasExited) {
        $driverProcess.Kill($true)
        $driverProcess.WaitForExit()
    }
    if ($null -ne $stderrTask) {
        Set-Content -LiteralPath (Join-Path $artifactDirectory 'driver.stderr.log') -Value $stderrTask.GetAwaiter().GetResult() -Encoding utf8
    }
    $driverProcess.Dispose()
}
