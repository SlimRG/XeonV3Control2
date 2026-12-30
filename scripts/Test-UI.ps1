[CmdletBinding()]
param(
    [string]$Executable,
    [string]$Image,
    [ValidateRange(1, 600)]
    [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
# The updater captures stdout/stderr as UTF-8. Keep native and managed output consistent.
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [Console]::OutputEncoding
$env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
$env:VSLANG = '1033'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'UI tests require an elevated PowerShell 7 (Windows error 740). Use the UAC-enabled updater.'
}
if (-not [Environment]::UserInteractive) { throw 'UI tests require an interactive Windows desktop session.' }
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectPath = Join-Path $root 'src\XeonV3Control.App\XeonV3Control.App.csproj'
$localizationPath = Join-Path $root 'src\XeonV3Control.Core\Localization'
$uiSmokeSwitch = '--ui-smoke'

if (-not $Executable) {
    $projectXml = [xml](Get-Content -LiteralPath $projectPath -Raw)
    $assemblyNameNode = @($projectXml.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
    $assemblyName = [string]$assemblyNameNode
    if ([string]::IsNullOrWhiteSpace($assemblyName) -or [IO.Path]::GetFileName($assemblyName) -ne $assemblyName) {
        throw 'Application AssemblyName is missing or invalid.'
    }
    $Executable = Join-Path $root (Join-Path 'publish' ($assemblyName + '.exe'))
}
if (-not $Image) { throw 'Pass -Image with a known UEFI image. This check never loads the driver or reads the board.' }

$Executable = (Resolve-Path -LiteralPath $Executable).Path
$Image = (Resolve-Path -LiteralPath $Image).Path
$cultures = @(Get-ChildItem -LiteralPath $localizationPath -Filter '*.json' -File | ForEach-Object BaseName | Sort-Object -Unique)
if ($cultures.Count -eq 0) { throw 'No localization resources were found.' }

[int]$timeoutMilliseconds = $TimeoutSeconds * 1000
$cases = @($cultures | ForEach-Object { @{ Culture = $_; Rename = $false } })
$cases += @{ Culture = $cultures[0]; Rename = $true }
$index = 0
foreach ($case in $cases) {
    $index++
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $culture = $case.Culture
    $output = Join-Path $root ("artifacts\ui-$culture-" + [Guid]::NewGuid().ToString('N'))
    $candidate = $Executable
    if ($case.Rename) {
        $renamedDirectory = New-Item -ItemType Directory -Path (Join-Path $output 'renamed') -Force
        $filename = [IO.Path]::GetFileNameWithoutExtension($Executable) + ' (1).exe'
        $candidate = Join-Path $renamedDirectory.FullName $filename
        Copy-Item -LiteralPath $Executable -Destination $candidate
    }
    $scenario = "$culture / $([IO.Path]::GetFileName($candidate))"
    Write-Host "[UI $index/$($cases.Count)] START $scenario | limit ${TimeoutSeconds}s"
    $startInfo = [Diagnostics.ProcessStartInfo]::new($candidate)
    $startInfo.UseShellExecute = $false
    $startInfo.WorkingDirectory = Split-Path -Parent $candidate
    $startInfo.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    foreach ($argument in @($uiSmokeSwitch, $output, $culture, $Image)) {
        $startInfo.ArgumentList.Add($argument)
    }

    try {
        $process = [Diagnostics.Process]::Start($startInfo)
    }
    catch {
        $cause = $_.Exception
        while ($null -ne $cause -and $cause -isnot [ComponentModel.Win32Exception]) { $cause = $cause.InnerException }
        if ($null -ne $cause) {
            $code = $cause.NativeErrorCode
            if ($code -eq 740) { throw 'UI launch failed: Win32 740 (elevation required). Use the UAC-enabled updater.' }
            throw "UI launch failed: culture=$culture; Win32=$code; executable=$candidate; message=$($cause.Message)"
        }
        throw
    }
    if ($null -eq $process) { throw "UI process could not be started: $scenario" }
    try {
        while (-not $process.HasExited) {
            $remaining = [Math]::Max(0, $timeoutMilliseconds - $timer.ElapsedMilliseconds)
            if ($remaining -eq 0) {
                if (-not $process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(15000) }
                throw "UI timeout: $scenario after ${TimeoutSeconds}s"
            }
            if (-not $process.WaitForExit([int][Math]::Min(10000, $remaining))) {
                Write-Host ("[UI {0}/{1}] RUNNING {2} | elapsed {3:N0}s / {4}s | PID {5}" -f $index, $cases.Count, $scenario, $timer.Elapsed.TotalSeconds, $TimeoutSeconds, $process.Id)
            }
        }

        if ($process.ExitCode -ne 0) { throw "UI process failed: $scenario, exit $($process.ExitCode)" }
        $result = Join-Path $output 'result.txt'
        if (-not (Test-Path -LiteralPath $result)) { throw "UI startup failure: $scenario, exit $($process.ExitCode)" }
        $content = Get-Content -LiteralPath $result -Raw
        if ($content -notlike 'PASS *') { throw $content }
        Write-Host ("[UI {0}/{1}] {2} | elapsed {3:N1}s : {4}" -f $index, $cases.Count, $content, $timer.Elapsed.TotalSeconds, $output)
    }
    finally {
        $process.Dispose()
        if ($case.Rename) { Remove-Item -LiteralPath $candidate -ErrorAction SilentlyContinue }
    }
}
