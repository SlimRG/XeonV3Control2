function Install-VerifiedReleaseExecutable {
    param([string]$Source, [string]$Destination, [string]$ReleaseId)

    $directory = Split-Path -Parent $Destination
    [void][IO.Directory]::CreateDirectory($directory)
    $baseName = [IO.Path]::GetFileNameWithoutExtension($Destination)
    $candidate = Join-Path $directory ("$baseName-candidate-$ReleaseId.exe")
    $expectedHash = (Get-FileHash -LiteralPath $Source -Algorithm SHA256).Hash
    $ownsCandidate = $false
    $verified = $false
    try {
        $inputStream = [IO.File]::OpenRead($Source)
        try {
            $outputStream = [IO.File]::Open($candidate, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            $ownsCandidate = $true
            try {
                $inputStream.CopyTo($outputStream)
                $outputStream.Flush($true)
            }
            finally {
                $outputStream.Dispose()
            }
        }
        finally {
            $inputStream.Dispose()
        }

        if ((Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash -ne $expectedHash) {
            throw 'Candidate publish copy failed integrity verification.'
        }
        $verified = $true

        # Moving within one directory leaves the old EXE intact if Windows refuses replacement.
        try {
            [IO.File]::Move($candidate, $Destination, $true)
        }
        catch {
            if ([IO.File]::Exists($candidate)) {
                throw [IO.IOException]::new(
                    "Could not replace '$Destination'. Verified release candidate retained at '$candidate'.",
                    $_.Exception)
            }
            throw
        }

        if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $expectedHash) {
            throw 'Final publish integrity verification failed.'
        }
    }
    finally {
        if ($ownsCandidate -and -not $verified) {
            try {
                [IO.File]::Delete($candidate)
            }
            catch {
                Write-Warning "Failed to remove incomplete release candidate '$candidate': $_"
            }
        }
    }
}
