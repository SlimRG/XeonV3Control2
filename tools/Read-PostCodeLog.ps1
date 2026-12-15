<#
.SYNOPSIS
Reads the PostCodeLog UEFI variable written by the PostCodeLog debug driver.

.DESCRIPTION
The debug driver samples port 0x80 during DXE and stores the sequence of POST
codes in an NVRAM variable at ReadyToBoot. This script reads that variable so
the codes seen before, during and after an S3 resume can be compared.

Run it from an elevated PowerShell (the SeSystemEnvironmentPrivilege is
required). The driver FFS is firmware/PostCodeLog/out/XeonV3PostCodeLog.ffs and
is intentionally not part of the application; insert it into a test image with
UEFITool and flash that image.
#>
[CmdletBinding()]
param()

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class PostLogFirmware
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    public struct TokenPrivileges { public uint Count; public Luid Luid; public uint Attributes; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint GetFirmwareEnvironmentVariableEx(
        string name, string guid, byte[] buffer, uint size, out uint attributes);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool LookupPrivilegeValue(string system, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool AdjustTokenPrivileges(
        IntPtr token, bool disableAll, ref TokenPrivileges state, uint length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();
}
'@

$ErrorActionPreference = 'Stop'
$guid = '{6f2c9a51-3d47-4e8b-9a10-5c7e2d4b8f63}'
$token = [IntPtr]::Zero
if (-not [PostLogFirmware]::OpenProcessToken([PostLogFirmware]::GetCurrentProcess(), 0x28, [ref]$token)) {
    throw "OpenProcessToken failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
}
$luid = [PostLogFirmware+Luid]::new()
if (-not [PostLogFirmware]::LookupPrivilegeValue($null, 'SeSystemEnvironmentPrivilege', [ref]$luid)) {
    throw "LookupPrivilegeValue failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
}
$state = [PostLogFirmware+TokenPrivileges]::new()
$state.Count = 1
$state.Luid = $luid
$state.Attributes = 2 # SE_PRIVILEGE_ENABLED
if (-not [PostLogFirmware]::AdjustTokenPrivileges($token, $false, [ref]$state, 0, [IntPtr]::Zero, [IntPtr]::Zero)) {
    throw "AdjustTokenPrivileges failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
}

function Get-ImageVariable([string]$name, [string]$variableGuid) {
    $data = [byte[]]::new(1024)
    $variableAttributes = [uint32]0
    [uint32]$length = [PostLogFirmware]::GetFirmwareEnvironmentVariableEx(
        $name, $variableGuid, $data, [uint32]$data.Length, [ref]$variableAttributes)
    if ($length -eq 0) {
        Write-Warning "$name not found (error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))"
        return $null
    }
    return $data[0..($length - 1)]
}

# DXE driver log: entry code, then the POST code sequence with TSC deltas.
$buffer = Get-ImageVariable 'PostCodeLog' $guid
if ($null -ne $buffer) {
    $signature = [BitConverter]::ToUInt32($buffer, 0)
    if ($signature -ne 0x314C4350) { throw ('Unexpected PostCodeLog signature 0x{0:X8}' -f $signature) }
    $count = [BitConverter]::ToUInt32($buffer, 4)
    $dropped = [BitConverter]::ToUInt32($buffer, 8)
    $initial = $buffer[12]
    if ($count -gt 64 -or $buffer.Length -lt 16 + 8 * $count) { throw "Truncated or invalid PostCodeLog data" }

    'DXE: initial POST code at driver entry: 0x{0:X2}; entries: {1}; dropped: {2}' -f $initial, $count, $dropped
    $previous = [uint64]0
    for ($index = 0; $index -lt $count; ++$index) {
        $base = 16 + 8 * $index
        $tsc = [uint32][BitConverter]::ToUInt32($buffer, $base)
        $code = $buffer[$base + 4]
        $delta = ([uint64]$tsc - $previous) -band 0xFFFFFFFF
        '  {0,3}: POST 0x{1:X2}  tsc+{2}' -f $index, $code, $delta
        $previous = $tsc
    }
}

# PEI debug PEIM log: boot mode and the port 0x80 value at PEIM entry.
$pei = Get-ImageVariable 'PostCodeLogPei' '{7e5d2c91-4b8a-4f03-9c21-6d840a3fb572}'
if ($null -ne $pei) {
    $signature = [BitConverter]::ToUInt32($pei, 0)
    if ($signature -ne 0x314E4350) { throw ('Unexpected PostCodeLogPei signature 0x{0:X8}' -f $signature) }
    $mode = [BitConverter]::ToUInt32($pei, 4)
    $modeName = switch ($mode) { 0 { 'normal boot' } 0x10 { 'S2 resume' } 0x11 { 'S3 resume' } default { 'other' } }
    'PEI: boot mode 0x{0:X2} ({1}); port 0x80 at PEIM entry: 0x{2:X2}' -f $mode, $modeName, $pei[8]
}
