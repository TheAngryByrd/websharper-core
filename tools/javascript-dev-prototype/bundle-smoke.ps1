#Requires -Version 7.0
[CmdletBinding()]
param(
    [string] $Driver = (Join-Path $PSScriptRoot 'bin/Release/net10.0/JavaScriptDevPrototype.dll'),
    [string] $Artifacts = (Join-Path ([IO.Path]::GetTempPath()) ('javascript-bundle-smoke-' + [Guid]::NewGuid().ToString('N'))),
    [switch] $PrepareOnly,
    [switch] $UsePrepared,
    [switch] $HappyPathOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-That([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
}

function Get-HashOrMissing([string] $Path) {
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    }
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

function Assert-SameHashes($Expected, $Actual, [string] $Message) {
    Assert-That ($Expected.Count -eq $Actual.Count) "$Message File counts differ."
    foreach ($path in $Expected.Keys) {
        Assert-That ($Actual.ContainsKey($path) -and $Actual[$path] -eq $Expected[$path]) "$Message File: $path"
    }
}

function Get-RecoveryHashes($Hashes) {
    $result = @{}
    foreach ($path in $Hashes.Keys) {
        if ($path -notlike '*.meta' -and [IO.Path]::GetFileName($path) -ne '.javascript-dev-prototype.json') {
            $result[$path] = $Hashes[$path]
        }
    }
    return $result
}

function Record-MetadataDrift([string] $Case, $Expected, $Actual) {
    foreach ($path in $Expected.Keys) {
        if ($path -like '*.meta' -and $Actual[$path] -ne $Expected[$path]) {
            $metadataDrift.Add([pscustomobject]@{ case = $Case; path = $path; baseline = $Expected[$path]; recovered = $Actual[$path] })
        }
    }
}

function Set-Source([string] $Path, [string] $Text) {
    if ((Get-Content -Raw -LiteralPath $Path) -ne $Text) {
        Set-Content -LiteralPath $Path -Value $Text -Encoding utf8 -NoNewline
    }
}

function Invoke-Capture([string] $Project, [string] $Capture, [bool] $Build) {
    $target = if ($Build) { 'Build' } else { 'Compile' }
    $skip = (-not $Build).ToString().ToLowerInvariant()
    $compile = $Build.ToString().ToLowerInvariant()
    Push-Location (Split-Path -Parent $Project)
    try {
        $result = & dotnet msbuild $Project -restore "-target:$target" -verbosity:quiet -nologo `
            -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false `
            "-p:SkipCompilerExecution=$skip" "-p:WebSharperRunCompiler=$compile" `
            -p:BuildProjectReferences=false -p:ProvideCommandLineArgs=true -getItem:FscCommandLineArgs `
            '-getProperty:WebSharperSourceMap,WebSharperProject,WebSharperConfigFile,TargetPath' `
            "-binaryLogger:$([IO.Path]::ChangeExtension($Capture, '.binlog'))" 2>&1
        Assert-That ($LASTEXITCODE -eq 0) "Fixture preparation failed. $($result -join [Environment]::NewLine)"
        $captureText = $result -join [Environment]::NewLine
        $captureData = $captureText | ConvertFrom-Json -Depth 100
        Assert-That ($captureData.Items.FscCommandLineArgs.Count -gt 0) 'The capture contains no F# compiler arguments.'
        Set-Content -LiteralPath $Capture -Value $captureText -Encoding utf8
    }
    finally { Pop-Location }
}

function Get-CurrentAssembly($Capture, [string] $Project) {
    $arguments = @($Capture.Items.FscCommandLineArgs.Identity | Where-Object { $_ -match '^(--out:|-o:)' })
    Assert-That ($arguments.Count -eq 1) 'The capture must contain one current-assembly output path.'
    $path = ($arguments[0] -replace '^(--out:|-o:)', '').Trim('"')
    return [IO.Path]::GetFullPath($path, (Split-Path -Parent $Project))
}

function Assert-AssembliesUnchanged {
    foreach ($path in $assemblyHashes.Keys) {
        Assert-That ((Get-HashOrMissing $path) -eq $assemblyHashes[$path]) "The compile loop changed an assembly: $path"
    }
}

function Read-Report {
    $lineTask = $driverProcess.StandardOutput.ReadLineAsync()
    Assert-That ($lineTask.Wait(60000)) 'The driver did not return a JSON report within 60 seconds.'
    $line = $lineTask.Result
    Assert-That ($null -ne $line) 'The driver closed stdout before it returned a JSON report.'
    Add-Content -LiteralPath $reportsPath -Value $line -Encoding utf8
    return ($line | ConvertFrom-Json -Depth 100)
}

function Invoke-Compile([string] $Id) {
    $driverProcess.StandardInput.WriteLine((@{ id = $Id; operation = 'compile' } | ConvertTo-Json -Compress))
    $driverProcess.StandardInput.Flush()
    $report = Read-Report
    Assert-That ($report.id -eq $Id) "Expected report '$Id', but received '$($report.id)'."
    Assert-That ($null -eq $report.PSObject.Properties['output']) 'Default bundle output must not include a per-type descriptor.'
    Assert-AssembliesUnchanged
    $caseNames.Add($Id)
    return $report
}

function Assert-Files($Report) {
    Assert-That (@($Report.files).Count -gt 0) 'The compile produced no files.'
    foreach ($file in $Report.files) {
        $path = [IO.Path]::GetFullPath((Join-Path $outputDirectory $file.path))
        $relative = [IO.Path]::GetRelativePath($outputDirectory, $path)
        Assert-That (-not [IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar)) "An output path escapes the output directory: $($file.path)"
        Assert-That ((Get-HashOrMissing $path) -eq $file.sha256) "The reported output hash is incorrect: $($file.path)"
        Assert-That ((Get-Item -LiteralPath $path).Length -eq $file.bytes) "The reported byte count is incorrect: $($file.path)"
    }
}

function Assert-Bundle($Report, [string] $Expected) {
    $bundles = @($Report.files | Where-Object { [IO.Path]::GetFileName($_.path) -in @('BundleApp.js', 'BundleApp.min.js') })
    Assert-That ($bundles.Count -eq 2) 'The response must contain the readable and minified BundleApp bundles.'
    foreach ($bundle in $bundles) {
        $result = & node --experimental-default-type=module (Join-Path $fixtureDirectory 'verify.mjs') (Join-Path $outputDirectory $bundle.path) $Expected 2>&1
        Assert-That ($LASTEXITCODE -eq 0) "Bundle execution failed. $($result -join [Environment]::NewLine)"
    }
}

function Assert-TypeMismatch($Report) {
    Assert-That ($Report.status -eq 'failed') 'The type-error request did not fail.'
    $mismatch = @($Report.diagnostics | Where-Object {
        $_.stage -eq 'fsharp' -and $_.severity -ieq 'error' -and
        [IO.Path]::GetFileName($_.file) -eq 'Client.fs' -and
        $_.message.Contains("'string'") -and $_.message.Contains("'int'")
    })
    Assert-That ($mismatch.Count -eq 1) 'The request did not return the expected F# string/int mismatch.'
}

Assert-That (-not ($PrepareOnly -and $UsePrepared)) 'PrepareOnly and UsePrepared cannot be combined.'
$driverPath = (Resolve-Path -LiteralPath $Driver).Path
$artifactDirectory = [IO.Path]::GetFullPath($Artifacts)
$fixtureDirectory = Join-Path $artifactDirectory 'fixture'
$libraryProject = Join-Path $fixtureDirectory 'Library/BundleLibrary.fsproj'
$appProject = Join-Path $fixtureDirectory 'App/BundleApp.fsproj'
$libraryCapturePath = Join-Path $artifactDirectory 'library-arguments.json'
$appCapturePath = Join-Path $artifactDirectory 'bundle-arguments.json'
$outputDirectory = Join-Path $artifactDirectory 'output'
$reportsPath = Join-Path $artifactDirectory 'reports.jsonl'

if (-not $UsePrepared) {
    Assert-That (-not (Test-Path -LiteralPath $artifactDirectory)) 'The artifact directory must not exist before fixture preparation.'
    New-Item -ItemType Directory -Path $fixtureDirectory | Out-Null
    $templateDirectory = Join-Path $PSScriptRoot 'fixture/bundle'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'fixture/NuGet.Config') -Destination $fixtureDirectory
    Copy-Item -LiteralPath (Join-Path $templateDirectory 'verify.mjs') -Destination $fixtureDirectory
    foreach ($project in @('Library', 'App')) {
        $destination = Join-Path $fixtureDirectory $project
        New-Item -ItemType Directory -Path $destination | Out-Null
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $templateDirectory $project) -File) {
            Copy-Item -LiteralPath $file.FullName -Destination $destination
        }
    }
    Invoke-Capture $libraryProject $libraryCapturePath $true
    Invoke-Capture $appProject $appCapturePath $false
}

$libraryCapture = Get-Content -Raw -LiteralPath $libraryCapturePath | ConvertFrom-Json -Depth 100
$appCapture = Get-Content -Raw -LiteralPath $appCapturePath | ConvertFrom-Json -Depth 100
$libraryCurrentAssembly = Get-CurrentAssembly $libraryCapture $libraryProject
$appCurrentAssembly = Get-CurrentAssembly $appCapture $appProject
$libraryTargetAssembly = $libraryCapture.Properties.TargetPath
$assemblyHashes = @{}
foreach ($path in @($libraryCurrentAssembly, $libraryTargetAssembly)) {
    $hash = Get-HashOrMissing $path
    Assert-That ($hash -ne '<missing>') "The built library assembly is missing: $path"
    $assemblyHashes[$path] = $hash
}
$assemblyHashes[$appCurrentAssembly] = Get-HashOrMissing $appCurrentAssembly
Assert-That ($assemblyHashes[$appCurrentAssembly] -eq '<missing>') 'Compiler argument capture emitted the BundleOnly current assembly.'
Assert-That (-not (Test-Path -LiteralPath $outputDirectory)) 'The driver output directory must not exist before the test.'

if ($PrepareOnly) {
    [pscustomobject]@{ status = 'prepared'; artifacts = $artifactDirectory; libraryAssembly = $libraryTargetAssembly }
    return
}

$librarySourcePath = Join-Path $fixtureDirectory 'Library/Client.fs'
$appSourcePath = Join-Path $fixtureDirectory 'App/App.fs'
$librarySource = Get-Content -Raw -LiteralPath $librarySourcePath
$appSource = Get-Content -Raw -LiteralPath $appSourcePath
$caseNames = [Collections.Generic.List[string]]::new()
$metadataDrift = [Collections.Generic.List[object]]::new()
$startInfo = [Diagnostics.ProcessStartInfo]::new('dotnet')
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardInput = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.WorkingDirectory = $fixtureDirectory
foreach ($argument in @($driverPath, '--project', $libraryProject, '--arguments-json', $libraryCapturePath, '--output', $outputDirectory, '--bundle-project', $appProject, '--bundle-arguments-json', $appCapturePath)) {
    $startInfo.ArgumentList.Add($argument)
}
$driverProcess = [Diagnostics.Process]::new()
$driverProcess.StartInfo = $startInfo
$driverStarted = $false
$stderrTask = $null

try {
    $driverStarted = $driverProcess.Start()
    Assert-That $driverStarted 'The driver process did not start.'
    $stderrTask = $driverProcess.StandardError.ReadToEndAsync()
    $ready = Read-Report
    Assert-That ($ready.event -eq 'ready') "Driver initialization failed. $($ready | ConvertTo-Json -Depth 20 -Compress)"

    Set-Source $librarySourcePath ($librarySource.Replace('Text: string', 'Text: int').Replace('"baseline-message"', '42'))
    $firstError = Invoke-Compile 'bundle.first-error-does-not-set-baseline'
    Assert-TypeMismatch $firstError
    Assert-That ((Get-OutputHashes).Count -eq 0) 'The first failed compile published output.'

    Set-Source $librarySourcePath $librarySource
    $baseline = Invoke-Compile 'bundle.baseline'
    Assert-That ($baseline.status -eq 'success') 'The first successful bundle compile failed.'
    Assert-Files $baseline
    Assert-Bundle $baseline 'baseline-message'
    $baselineHashes = Get-OutputHashes

    Set-Source $librarySourcePath ($librarySource.Replace('"baseline-message"', '"changed-message"'))
    $changed = Invoke-Compile 'bundle.changed-literal'
    Assert-That ($changed.status -eq 'success') 'The changed-literal bundle compile failed.'
    Assert-Files $changed
    Assert-Bundle $changed 'changed-message'
    $changedHashes = Get-OutputHashes

    Set-Source $librarySourcePath ($librarySource.Replace('"baseline-message"', '42'))
    $typeError = Invoke-Compile 'bundle.type-error-preserves-output'
    Assert-TypeMismatch $typeError
    Assert-SameHashes $changedHashes (Get-OutputHashes) 'The F# error changed published output.'
    Assert-Bundle $changed 'changed-message'

    Set-Source $librarySourcePath $librarySource
    $recovery = Invoke-Compile 'bundle.recovery'
    Assert-That ($recovery.status -eq 'success') 'The bundle compile did not recover after the F# error.'
    Assert-Files $recovery
    Assert-Bundle $recovery 'baseline-message'
    $recoveredHashes = Get-OutputHashes
    Assert-SameHashes (Get-RecoveryHashes $baselineHashes) (Get-RecoveryHashes $recoveredHashes) 'The bundle recovery did not restore baseline text output.'
    Record-MetadataDrift 'bundle.recovery' $baselineHashes $recoveredHashes

    $shapeCases = @(
        @{ name = 'bundle.library.public-api'; path = $librarySourcePath; text = $librarySource.Replace('Message()', 'MessageRenamed()') },
        @{ name = 'bundle.library.type-shape'; path = $librarySourcePath; text = $librarySource.Replace('Text: string', 'Text: int') },
        @{ name = 'bundle.library.rpc-shape'; path = $librarySourcePath; text = $librarySource.Replace('    static member Message()', "    [<Remote>]`n    static member Message()") },
        @{ name = 'bundle.app.public-api'; path = $appSourcePath; text = $appSource.Replace('let main ()', 'let renamedMain ()') },
        @{ name = 'bundle.app.type-shape'; path = $appSourcePath; text = $appSource.Replace('Text: string', 'Text: int') },
        @{ name = 'bundle.app.rpc-shape'; path = $appSourcePath; text = $appSource.Replace('    let main ()', "    [<Remote>]`n    let main ()") }
    )
    foreach ($case in $(if ($HappyPathOnly) { @() } else { $shapeCases })) {
        $beforeRejection = Get-OutputHashes
        Assert-That ($case.text -ne (Get-Content -Raw -LiteralPath $case.path)) "The shape case did not change its source: $($case.name)"
        Set-Source $case.path $case.text
        $rejected = Invoke-Compile $case.name
        Assert-That ($rejected.status -eq 'full-build-required') "The shape edit did not require a full build: $($case.name)"
        Assert-SameHashes $beforeRejection (Get-OutputHashes) "The rejected shape edit changed published output: $($case.name)"
        Set-Source $librarySourcePath $librarySource
        Set-Source $appSourcePath $appSource
        $restored = Invoke-Compile ($case.name + '.recovery')
        Assert-That ($restored.status -eq 'success') "The driver did not recover after the shape edit: $($case.name)"
        $restoredHashes = Get-OutputHashes
        Assert-SameHashes (Get-RecoveryHashes $baselineHashes) (Get-RecoveryHashes $restoredHashes) "Shape recovery changed baseline text output: $($case.name)"
        Record-MetadataDrift ($case.name + '.recovery') $baselineHashes $restoredHashes
    }

    Assert-Bundle $baseline 'baseline-message'
    $driverProcess.StandardInput.Close()
    Assert-That ($driverProcess.WaitForExit(10000)) 'The driver did not exit after stdin closed.'
    Assert-That ($driverProcess.ExitCode -eq 0) "The driver exited with code $($driverProcess.ExitCode)."
    $summary = [pscustomobject]@{ status = 'passed'; requests = $caseNames.Count; cases = $caseNames.ToArray(); artifacts = $artifactDirectory; metadataRecoveryDifferences = $metadataDrift.ToArray() }
    Set-Content -LiteralPath (Join-Path $artifactDirectory 'summary.json') -Value ($summary | ConvertTo-Json -Depth 10) -Encoding utf8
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
