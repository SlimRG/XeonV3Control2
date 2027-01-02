#requires -Version 5.1
<#
.SYNOPSIS
Validates a vendor-signed Intel RST/RSTe Windows storage driver package and
optionally injects it into Windows Setup media or the running Windows image.

.DESCRIPTION
This is the OS-compatible Windows RAID0 path for X99: Intel RST/RSTe firmware
RAID exposes the bootable RAID0 volume to Windows, and the matching signed
Intel Windows driver handles normal I/O and S3 power transitions. The script
never modifies firmware, partitions, physical disks or boot configuration.

.PARAMETER DriverDirectory
Directory containing the extracted vendor Intel RST/RSTe Windows driver package
(.inf, .sys and .cat files).

.PARAMETER InfName
Optional INF file name when the directory contains more than one INF.

.PARAMETER SetupMediaPath
Root of mounted/extracted Windows installation media (contains sources\boot.wim).

.PARAMETER BootImageIndex
Indices in sources\boot.wim to inject into. Defaults to every index.

.PARAMETER InstallImageIndex
Optional indices in sources\install.wim to inject into. When omitted,
install.wim is not modified; boot.wim injection is enough for Windows Setup to
detect the RAID0 volume. Specify indices to add the driver offline as well.

.PARAMETER InstallOnline
Install the verified driver into the currently running Windows with pnputil.

.PARAMETER VerifyOnly
Only verify provenance and Authenticode signatures (default when no action is
selected).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$DriverDirectory,
    [string]$InfName,
    [string]$SetupMediaPath,
    [int[]]$BootImageIndex = @(),
    [int[]]$InstallImageIndex = @(),
    [switch]$InstallOnline,
    [switch]$VerifyOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) {
    Write-Host "[Raid0Windows] $Message"
}

# Catalog membership uses CryptCATOpen/EnumerateMember for local .cat files and
# CryptCATAdmin hashes, so catalog-signed .sys files are handled without signtool.
if (-not ('CatalogMembership' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class CatalogMembership {
    [StructLayout(LayoutKind.Sequential)] struct DATA_BLOB { public uint cbData; public IntPtr pbData; }
    [StructLayout(LayoutKind.Sequential)] struct ATTR_TYPE_VALUE { public IntPtr pszObjId; public DATA_BLOB Value; }
    [StructLayout(LayoutKind.Sequential)] struct ALG_ID { public IntPtr pszObjId; public DATA_BLOB Parameters; }
    [StructLayout(LayoutKind.Sequential)] struct SIP_INDIRECT_DATA { public ATTR_TYPE_VALUE Data; public ALG_ID DigestAlgorithm; public DATA_BLOB Digest; }
    [StructLayout(LayoutKind.Sequential)] struct CRYPTCATMEMBER {
        public uint cbStruct; public IntPtr pwszReferenceTag; public IntPtr pwszFileName; public Guid gSubjectType;
        public uint fdwMemberFlags; public IntPtr pIndirectData; public uint dwCertVersion; public uint dwReserved;
        public IntPtr hReserved; public DATA_BLOB sReserved;
    }
    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CryptCATOpen(string file, uint flags, IntPtr prov, uint ver, uint enc);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern IntPtr CryptCATEnumerateMember(IntPtr cat, IntPtr previous);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern bool CryptCATClose(IntPtr cat);
    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptCATAdminAcquireContext2(out IntPtr context, ref Guid subsystem, string hashAlgorithm, IntPtr policy, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr context, IntPtr file, ref uint size, byte[] hash, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    static extern bool CryptCATAdminReleaseContext(IntPtr context, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint attributes, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    static string FileHash(string file, string algorithm) {
        IntPtr context = IntPtr.Zero, handle = IntPtr.Zero;
        try {
            Guid subsystem = new Guid("F750E6C3-38EE-11D1-85E5-00C04FC295EE");
            if (!CryptCATAdminAcquireContext2(out context, ref subsystem, algorithm, IntPtr.Zero, 0))
                throw new InvalidOperationException("Cannot acquire catalog context for " + algorithm + " (error " + Marshal.GetLastWin32Error() + ")");
            handle = CreateFileW(file, 0x80000000, 7, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            if (handle == new IntPtr(-1))
                throw new InvalidOperationException("Cannot open file for catalog hashing: " + file + " (error " + Marshal.GetLastWin32Error() + ")");
            uint size = 0;
            if (!CryptCATAdminCalcHashFromFileHandle2(context, handle, ref size, null, 0))
                throw new InvalidOperationException("Cannot calculate catalog hash size (error " + Marshal.GetLastWin32Error() + ")");
            byte[] hash = new byte[size];
            if (!CryptCATAdminCalcHashFromFileHandle2(context, handle, ref size, hash, 0))
                throw new InvalidOperationException("Cannot calculate catalog hash (error " + Marshal.GetLastWin32Error() + ")");
            return BitConverter.ToString(hash).Replace("-", "");
        } finally {
            if (handle != IntPtr.Zero && handle != new IntPtr(-1)) CloseHandle(handle);
            if (context != IntPtr.Zero) CryptCATAdminReleaseContext(context, 0);
        }
    }

    public static bool Contains(string file, string catalog) {
        string[] hashes = new string[] { FileHash(file, "SHA256"), FileHash(file, "SHA1") };
        IntPtr handle = CryptCATOpen(catalog, 0, IntPtr.Zero, 0, 0);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("Cannot open catalog: " + catalog + " (error " + Marshal.GetLastWin32Error() + ")");
        try {
            IntPtr previous = IntPtr.Zero;
            while ((previous = CryptCATEnumerateMember(handle, previous)) != IntPtr.Zero) {
                CRYPTCATMEMBER member = (CRYPTCATMEMBER)Marshal.PtrToStructure(previous, typeof(CRYPTCATMEMBER));
                string tag = Marshal.PtrToStringUni(member.pwszReferenceTag);
                if (tag == null) continue;
                foreach (string hash in hashes)
                    if (string.Equals(tag, hash, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        } finally {
            CryptCATClose(handle);
        }
    }
}
'@
}

function Test-AllowedSigner($Signature, [string]$FileName) {
    if ($Signature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        return $false
    }
    $signer = $Signature.SignerCertificate
    if ($null -eq $signer) {
        return $false
    }
    return (($signer.Subject -match '(?i)\bIntel\b') -or
        ($signer.Subject -match '(?i)Microsoft Windows Hardware Compatibility Publisher'))
}

function Test-CatalogMembership([string]$SysPath, $Catalogs) {
    foreach ($catalog in $Catalogs) {
        if ([CatalogMembership]::Contains($SysPath, $catalog.FullName)) {
            return $catalog
        }
    }
    return $null
}

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Assert-Administrator {
    if (-not (Test-Administrator)) {
        throw 'Administrator rights are required to modify Windows media or install a driver.'
    }
}

function Get-VerifiedDriverPackage([string]$Directory, [string]$PreferredInf) {
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) {
        throw "Driver directory does not exist: $Directory"
    }
    $root = (Resolve-Path -LiteralPath $Directory).Path
    $allFiles = @(Get-ChildItem -LiteralPath $root -Recurse -File)
    $infs = @($allFiles | Where-Object { $_.Extension -ieq '.inf' })
    if ($PreferredInf) {
        $infs = @($infs | Where-Object { $_.Name -ieq $PreferredInf })
    }
    if ($infs.Count -ne 1) {
        throw "Expected exactly one Intel RST/RSTe INF in '$root' (found $($infs.Count)). Use -InfName to select one."
    }
    $inf = $infs[0]
    $infText = Get-Content -LiteralPath $inf.FullName -Raw
    if ($infText -notmatch '(?i)\bIntel\b') {
        throw "The selected INF does not identify Intel as provider: $($inf.Name)"
    }
    $sys = @($allFiles | Where-Object { $_.Extension -ieq '.sys' })
    $cat = @($allFiles | Where-Object { $_.Extension -ieq '.cat' })
    if ($sys.Count -eq 0) {
        throw "No .sys driver found in '$root'."
    }
    if ($cat.Count -eq 0) {
        throw "No signed .cat catalog found in '$root'."
    }

    $signedFiles = @($sys + $cat)
    $manifest = @()
    foreach ($file in ($allFiles | Sort-Object FullName)) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        $relative = $file.FullName.Substring($root.Length).TrimStart('\', '/')
        $manifest += [PSCustomObject]@{
            RelativePath = $relative
            Length = $file.Length
            Sha256 = $hash
        }
    }
    $verifiedSys = @()
    foreach ($file in $cat) {
        $signature = Get-AuthenticodeSignature -FilePath $file.FullName
        if (-not (Test-AllowedSigner $signature $file.Name)) {
            $signer = if ($null -ne $signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { 'none' }
            throw "Authenticode signature is not valid for $($file.Name): $($signature.Status) $($signature.StatusMessage) (signer: $signer)"
        }
    }
    foreach ($file in $sys) {
        $signature = Get-AuthenticodeSignature -FilePath $file.FullName
        if ($signature.Status -eq [System.Management.Automation.SignatureStatus]::NotSigned) {
            $matchedCatalog = Test-CatalogMembership -SysPath $file.FullName -Catalogs $cat
            if ($null -eq $matchedCatalog) {
                throw "Driver binary is neither embedded-signed nor present in a verified catalog: $($file.Name)"
            }
            $verifiedSys += [PSCustomObject]@{
                Name = $file.Name
                Kind = 'Catalog'
                Catalog = $matchedCatalog.Name
            }
        }
        elseif (Test-AllowedSigner $signature $file.Name) {
            $verifiedSys += [PSCustomObject]@{
                Name = $file.Name
                Kind = 'Embedded'
                Catalog = ''
            }
        }
        else {
            $signer = if ($null -ne $signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { 'none' }
            throw "Authenticode signature is not valid for $($file.Name): $($signature.Status) $($signature.StatusMessage) (signer: $signer)"
        }
    }
    return [PSCustomObject]@{
        Root = $root
        Inf = $inf
        Sys = $sys
        Cat = $cat
        VerifiedSys = $verifiedSys
        Manifest = $manifest
    }
}

function Invoke-Dism([string[]]$Arguments, [string]$FailureMessage) {
    & dism.exe @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "$FailureMessage (dism exit code $LASTEXITCODE)"
    }
}

function Get-WimIndices([string]$WimPath) {
    $lines = & dism.exe /English /Get-WimInfo "/ImageFile:$WimPath"
    if ($LASTEXITCODE -ne 0) {
        throw "Cannot read WIM metadata: $WimPath"
    }
    $indices = @()
    foreach ($line in $lines) {
        if ($line -match '^\s*Index\s*:\s*(\d+)\s*$') {
            $indices += [int]$Matches[1]
        }
    }
    if ($indices.Count -eq 0) {
        throw "No images found in WIM: $WimPath"
    }
    return $indices
}

function Add-DriverToWim([string]$WimPath, [int[]]$Indices, [string]$InfPath) {
    $mounted = @()
    try {
        foreach ($index in $Indices) {
            $mount = Join-Path $env:TEMP ("raid0-wim-{0}-{1}" -f $PID, [Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $mount | Out-Null
            $mounted += $mount
            Write-Step "Mounting $([IO.Path]::GetFileName($WimPath)) index $index"
            Invoke-Dism @('/Mount-Wim', "/WimFile:$WimPath", "/Index:$index", "/MountDir:$mount") "Failed to mount $WimPath index $index"
            Invoke-Dism @('/Add-Driver', "/Image:$mount", "/Driver:$InfPath", '/Recurse') "Failed to add driver to $WimPath index $index"
            Invoke-Dism @('/Unmount-Wim', "/MountDir:$mount", '/Commit') "Failed to commit $WimPath index $index"
        }
    }
    catch {
        foreach ($mount in $mounted) {
            if (Test-Path -LiteralPath $mount) {
                & dism.exe /Unmount-Wim "/MountDir:$mount" /Discard | Out-Host
            }
            if (Test-Path -LiteralPath $mount) {
                Remove-Item -LiteralPath $mount -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        throw
    }
    foreach ($mount in $mounted) {
        if (Test-Path -LiteralPath $mount) {
            Remove-Item -LiteralPath $mount -Force -ErrorAction SilentlyContinue
        }
    }
}

$actions = 0
if ($SetupMediaPath) { $actions++ }
if ($InstallOnline) { $actions++ }
if ($VerifyOnly -and $actions -gt 0) {
    throw '-VerifyOnly cannot be combined with -SetupMediaPath or -InstallOnline.'
}
if (-not $VerifyOnly -and $actions -eq 0) {
    $VerifyOnly = $true
}

Write-Step "Verifying driver package: $DriverDirectory"
$package = Get-VerifiedDriverPackage -Directory $DriverDirectory -PreferredInf $InfName
$package.Manifest | ForEach-Object {
    Write-Host ("  {0}  {1}  ({2} bytes)" -f $_.Sha256, $_.RelativePath, $_.Length)
}
Write-Host ("  INF: {0}" -f $package.Inf.FullName)
foreach ($verified in $package.VerifiedSys) {
    if ($verified.Kind -eq 'Catalog') {
        Write-Host ("  Driver: {0} (catalog-signed: {1})" -f $verified.Name, $verified.Catalog)
    }
    else {
        Write-Host ("  Driver: {0} (embedded signature)" -f $verified.Name)
    }
}
Write-Host "  Signature: Valid (Intel or Microsoft Windows Hardware Compatibility Publisher)"
if ($VerifyOnly) {
    Write-Step 'Verification passed; no Windows media or running system was modified.'
    exit 0
}

Assert-Administrator

if ($SetupMediaPath) {
    $media = (Resolve-Path -LiteralPath $SetupMediaPath).Path
    $sources = Join-Path $media 'sources'
    $bootWim = Join-Path $sources 'boot.wim'
    if (-not (Test-Path -LiteralPath $bootWim -PathType Leaf)) {
        throw "Windows Setup boot.wim not found: $bootWim"
    }
    $copyTarget = Join-Path $media 'Raid0WindowsDriver'
    if (Test-Path -LiteralPath $copyTarget) {
        Remove-Item -LiteralPath $copyTarget -Recurse -Force
    }
    Copy-Item -LiteralPath $package.Root -Destination $copyTarget -Recurse -Force
    Write-Step "Copied driver package to $copyTarget for manual Load Driver use."

    $bootIndices = $BootImageIndex
    if ($bootIndices.Count -eq 0) {
        $bootIndices = Get-WimIndices -WimPath $bootWim
    }
    Add-DriverToWim -WimPath $bootWim -Indices $bootIndices -InfPath $package.Inf.FullName

    $installWim = Join-Path $sources 'install.wim'
    if ($InstallImageIndex.Count -gt 0) {
        if (-not (Test-Path -LiteralPath $installWim -PathType Leaf)) {
            throw "Windows Setup install.wim not found: $installWim"
        }
        Add-DriverToWim -WimPath $installWim -Indices $InstallImageIndex -InfPath $package.Inf.FullName
    }
    else {
        Write-Step 'install.wim was not modified. Pass -InstallImageIndex to inject offline as well.'
    }
    Write-Step 'Windows Setup media updated. Boot into Intel RST/RSTe setup, create RAID0, then install Windows from this media.'
    exit 0
}

if ($InstallOnline) {
    Write-Step "Installing verified driver into running Windows: $($package.Inf.FullName)"
    & pnputil.exe /add-driver $package.Inf.FullName /install | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "pnputil failed to install the driver (exit code $LASTEXITCODE)"
    }
    Write-Step 'Driver installed. Reboot only after confirming the RAID0 volume and Windows installation media are ready.'
    exit 0
}
