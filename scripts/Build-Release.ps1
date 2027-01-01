[CmdletBinding()]
param([string]$SmokeImage)

$ErrorActionPreference = 'Stop'
if ($SmokeImage) {
    $smokeFile = Get-Item -LiteralPath $SmokeImage
    if ($smokeFile -isnot [IO.FileInfo]) { throw 'SmokeImage must point to a file.' }
    $SmokeImage = $smokeFile.FullName
}

# The updater captures stdout/stderr as UTF-8. Keep native and managed output consistent.
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
$env:VSLANG = '1033'

$configuration = 'Release'
$platform = 'x64'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$appProject = Join-Path $root 'src\XeonV3Control.App\XeonV3Control.App.csproj'
$testProject = Join-Path $root 'tests\XeonV3Control.Tests\XeonV3Control.Tests.csproj'
$probeProject = Join-Path $root 'tools\HardwareProbe\HardwareProbe.csproj'
$driverRoot = Join-Path $root 'third_party\ThrottleStop'
$integrityPath = Join-Path $driverRoot 'integrity.json'
$publishDirectory = Join-Path $root 'publish'
$stage = $null
$python = $env:XEON_VALIDATION_PYTHON
if (-not $python) {
    $pythonCommand = Get-Command py.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $pythonCommand) {
        $pythonCommand = Get-Command python.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    }
    if (-not $pythonCommand) {
        throw 'Python was not found. Install Python or set XEON_VALIDATION_PYTHON to its executable path.'
    }
    $python = $pythonCommand.Source
}
$processRunner = Join-Path $PSScriptRoot 'process_runner.py'
$releaseTimer = [Diagnostics.Stopwatch]::StartNew()
function Invoke-ReleaseCommand {
    param([string]$Label, [int]$TimeoutSeconds, [string[]]$CommandArguments)
    & $python $processRunner --label $Label --timeout $TimeoutSeconds -- @CommandArguments
    if ($LASTEXITCODE -ne 0) { throw "$Label failed (exit $LASTEXITCODE)." }
}
. (Join-Path $PSScriptRoot 'Install-ReleaseExecutable.ps1')

$integrity = Get-Content -LiteralPath $integrityPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($integrity.FileName) -or
    [IO.Path]::GetFileName($integrity.FileName) -ne $integrity.FileName -or
    $integrity.Sha256 -notmatch '^[0-9A-Fa-f]{64}$' -or
    $integrity.SignerCertificateSha256 -notmatch '^[0-9A-Fa-f]{64}$') {
    throw 'ThrottleStop integrity manifest is invalid.'
}
$driverPath = Join-Path $driverRoot $integrity.FileName

[xml]$projectXml = Get-Content -LiteralPath $appProject -Raw -Encoding UTF8
$assemblyNameNode = @($projectXml.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
$assemblyName = [string]$assemblyNameNode
if ([string]::IsNullOrWhiteSpace($assemblyName) -or [IO.Path]::GetFileName($assemblyName) -ne $assemblyName) {
    throw 'Application AssemblyName is missing or invalid.'
}

$compressionNode = @($projectXml.Project.PropertyGroup.EnableCompressionInSingleFile | Where-Object { $_ }) | Select-Object -First 1
if ([string]$compressionNode -ne 'true') {
    throw 'Single-file compression must remain enabled for release publishing.'
}

$readyToRunNode = @($projectXml.Project.PropertyGroup.PublishReadyToRun | Where-Object { $_ }) | Select-Object -First 1
if ([string]$readyToRunNode -ne 'false') {
    throw 'ReadyToRun must remain disabled for the compact portable release.'
}

$maximumExecutableMiBNode = @($projectXml.Project.PropertyGroup.ReleaseMaximumExecutableMiB | Where-Object { $_ }) | Select-Object -First 1
$maximumExecutableMiB = 0
if (-not [int]::TryParse([string]$maximumExecutableMiBNode, [ref]$maximumExecutableMiB) -or $maximumExecutableMiB -le 0) {
    throw 'ReleaseMaximumExecutableMiB is missing or invalid.'
}
$maximumExecutableBytes = [int64]$maximumExecutableMiB * 1MB
$executableName = $assemblyName + '.exe'
$releaseId = [Guid]::NewGuid().ToString('N')
$stage = Join-Path ([IO.Path]::GetTempPath()) ($assemblyName + '-release-' + $releaseId)

Push-Location $root
try {
    Write-Host "[Release 1/5] Verify driver SHA-256 and Authenticode"
    $actualDriverHash = (Get-FileHash -LiteralPath $driverPath -Algorithm SHA256).Hash
    if ($actualDriverHash -ne $integrity.Sha256.ToUpperInvariant()) {
        throw 'ThrottleStop driver SHA-256 mismatch.'
    }

    $driverSignature = Get-AuthenticodeSignature -LiteralPath $driverPath
    if ($driverSignature.Status -ne [System.Management.Automation.SignatureStatus]::Valid -or
        $null -eq $driverSignature.SignerCertificate) {
        throw "ThrottleStop driver Authenticode signature is not valid: $($driverSignature.Status)."
    }

    $signerHash = [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData($driverSignature.SignerCertificate.RawData))
    if ($signerHash -ne $integrity.SignerCertificateSha256.ToUpperInvariant()) {
        throw 'ThrottleStop driver signer certificate mismatch.'
    }

    Write-Host '[PASS] Driver integrity and signature'
    Invoke-ReleaseCommand -Label 'NvUnlock resource integrity' -TimeoutSeconds 60 -CommandArguments @(
        $python, (Join-Path $PSScriptRoot 'Verify-FirmwareResources.py'), '--vendor-only'
    )
    Write-Host '[Release 2/5] .NET regression tests'
    $results = Join-Path $root ('artifacts/test-results-' + $releaseId)
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    Write-Host "Test diagnostics: $results"
    Invoke-ReleaseCommand -Label 'MSTest restore' -TimeoutSeconds 900 -CommandArguments @('dotnet', 'restore', $testProject)
    Invoke-ReleaseCommand -Label 'MSTest compile' -TimeoutSeconds 900 -CommandArguments @('dotnet', 'build', $testProject, '-c', $configuration, '--no-restore')
    Write-Host 'Each completed test will be printed with its result and duration. Hang limit: 5 minutes per test (VSTest); session limit: 60 minutes.'
    Invoke-ReleaseCommand -Label 'MSTest execution' -TimeoutSeconds 3600 -CommandArguments @(
        'dotnet', 'test', $testProject, '-c', $configuration, '--no-build', '--no-restore',
        '--logger', 'console;verbosity=detailed', '--logger', 'trx;LogFileName=results.trx',
        '--results-directory', $results, '--diag', (Join-Path $results 'vstest.log'),
        '--blame-hang', '--blame-hang-timeout', '5m', '--blame-hang-dump-type', 'none')

    # HardwareProbe shares the low-level driver transport; compile it so shared hardware changes cannot silently break it.
    Write-Host '[Release 3/5] HardwareProbe build'
    Invoke-ReleaseCommand -Label 'HardwareProbe build' -TimeoutSeconds 900 -CommandArguments @('dotnet', 'build', $probeProject, '-c', $configuration)

    Write-Host '[Release 4/5] WinUI single-file publish'
    Invoke-ReleaseCommand -Label 'WinUI publish' -TimeoutSeconds 1800 -CommandArguments @('dotnet', 'publish', $appProject, '-c', $configuration, "-p:Platform=$platform", '-o', $stage)

    Write-Host '[Release 5/5] Verify published executable and install candidate'
    $entries = @(Get-ChildItem -LiteralPath $stage -Force)
    if ($entries.Count -ne 1 -or $entries[0].PSIsContainer -or $entries[0].Name -ne $executableName) {
        throw "Single EXE publish invariant failed. Found: $($entries.Name -join ', ')"
    }

    $stageExecutableBytes = [int64]$entries[0].Length
    $stageExecutableMiB = $stageExecutableBytes / 1MB
    Write-Host ("Release size: {0:N2} MiB ({1:N0} bytes); limit: {2} MiB" -f
        $stageExecutableMiB, $stageExecutableBytes, $maximumExecutableMiB)
    if ($stageExecutableBytes -gt $maximumExecutableBytes) {
        throw ("Release executable exceeds configured size limit: {0:N2} MiB > {1} MiB." -f
            $stageExecutableMiB, $maximumExecutableMiB)
    }

    if ($SmokeImage) {
        Invoke-ReleaseCommand -Label 'WinUI smoke tests' -TimeoutSeconds 1200 -CommandArguments @(
            (Get-Process -Id $PID).Path, '-NoLogo', '-NoProfile', '-NonInteractive', '-File',
            (Join-Path $PSScriptRoot 'Test-UI.ps1'), '-Executable', $entries[0].FullName,
            '-Image', $SmokeImage, '-TimeoutSeconds', '120')
    }

    $publishedExecutable = Join-Path $publishDirectory $executableName
    Install-VerifiedReleaseExecutable -Source $entries[0].FullName -Destination $publishedExecutable -ReleaseId $releaseId

    Write-Host "Release: $publishedExecutable"
    Write-Host ("Release size: {0:N2} MiB ({1:N0} bytes)" -f
        ((Get-Item -LiteralPath $publishedExecutable).Length / 1MB),
        (Get-Item -LiteralPath $publishedExecutable).Length)
    Write-Host 'Single-file compression: enabled; ReadyToRun: disabled; trimming: disabled.'
    Get-FileHash -LiteralPath $publishedExecutable -Algorithm SHA256
    Write-Host ("[PASS] Release pipeline | elapsed {0}" -f $releaseTimer.Elapsed.ToString('hh\:mm\:ss'))
}
finally {
    if (Test-Path -LiteralPath $stage) {
        try {
            Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction Stop
        }
        catch {
            Write-Warning "Failed to remove temporary release path '$stage': $_"
        }
    }
    Pop-Location
}
