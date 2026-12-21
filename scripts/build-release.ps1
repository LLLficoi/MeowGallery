param(
    [switch]$NoRestore
)

# Keep this script ASCII-only so Windows PowerShell 5.1 and PowerShell 7 read it identically.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src\PicViewer\PicViewer.csproj'
$dist = Join-Path $root 'dist\MeowGallery'
$zip = Join-Path $root 'dist\MeowGallery-1.0.0-win-x64.zip'
$stage = Join-Path $root 'dist\package'
$distData = Join-Path $dist 'Data'
$dataBackup = Join-Path $root ('.packaging-data-' + [Guid]::NewGuid().ToString('N'))
$dataMoved = $false

Push-Location $root
try {
    # Never delete a library that was created while running the portable build
    # from dist\MeowGallery. Refuse to touch anything while that instance runs.
    $distExe = Join-Path $dist 'MeowGallery.exe'
    $runningDist = Get-Process -Name 'MeowGallery' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.Equals($distExe, [StringComparison]::OrdinalIgnoreCase) }
    if ($runningDist) {
        throw "MeowGallery is running from dist\MeowGallery. Close it before repackaging. Nothing was deleted."
    }

    if (Test-Path -LiteralPath (Join-Path $distData 'store.lock')) {
        $lockProbe = $null
        try {
            $lockProbe = [System.IO.File]::Open((Join-Path $distData 'store.lock'), 'Open', 'ReadWrite', 'None')
        }
        catch {
            throw "dist\MeowGallery\Data is in use. Close MeowGallery before repackaging. Nothing was deleted."
        }
        finally {
            if ($lockProbe) { $lockProbe.Close() }
        }
    }

    # Move user data out of the way instead of deleting it with the old publish output.
    # It is restored to dist\MeowGallery\Data after the clean zip has been built; Data
    # never goes into the zip itself.
    if (Test-Path -LiteralPath $distData) {
        Move-Item -LiteralPath $distData -Destination $dataBackup -ErrorAction Stop
        $dataMoved = $true
    }

    if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }

    $publishArgs = @('publish', $project, '-c', 'Release', '-o', $dist, '-p:DebugType=None', '-p:DebugSymbols=false', '-v:minimal')
    if ($NoRestore) { $publishArgs += '--no-restore' }
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    # Never ship demo state or caches. A clean first run shows onboarding.
    foreach ($name in @('Data', 'SampleGallery', 'docs', 'scripts')) {
        $target = Join-Path $dist $name
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    }

    Copy-Item -LiteralPath (Join-Path $root 'samples\demo-gallery') -Destination (Join-Path $dist 'SampleGallery') -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'docs') -Destination (Join-Path $dist 'docs') -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'openspec') -Destination (Join-Path $dist 'openspec') -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'scripts') -Destination (Join-Path $dist 'scripts') -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'tag-library') -Destination (Join-Path $dist 'tag-library') -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination (Join-Path $dist 'README.md') -Force

    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    New-Item -ItemType Directory -Path $stage | Out-Null
    Copy-Item -LiteralPath $dist -Destination (Join-Path $stage 'MeowGallery') -Recurse
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $stage 'MeowGallery') -DestinationPath $zip -CompressionLevel Optimal
    Remove-Item -LiteralPath $stage -Recurse -Force

    # A DSH-managed workspace can carry a Low Mandatory Label that is inherited by the
    # published EXE. Windows then runs the app at Low Integrity even when launched from
    # Explorer, which blocks Explorer/browser/default-viewer launches (0xc0000142 or
    # Access Denied). Explicitly relabel the published folder and zip as Medium.
    # This needs a normal (Medium Integrity) build shell; a Low process cannot raise it.
    $icacls = Join-Path $env:SystemRoot 'System32\icacls.exe'
    & $icacls $dist /setintegritylevel '(OI)(CI)Medium' /T /C /Q | Out-Null
    $distLabelExit = $LASTEXITCODE
    & $icacls $zip /setintegritylevel Medium /Q | Out-Null
    $zipLabelExit = $LASTEXITCODE
    if ($distLabelExit -ne 0 -or $zipLabelExit -ne 0) {
        Write-Warning "Could not set Medium integrity label (dist=$distLabelExit zip=$zipLabelExit). If dist was inherited from a Low-labeled workspace, launch from a normal Medium shell or relabel dist; external-open buttons are blocked at Low Integrity."
    }
    else {
        Write-Host "Published integrity: Medium (app folder + zip)"
    }

    Write-Host "Published app folder: $dist"
    Write-Host "Published zip:        $zip"
}
finally {
    if ($dataMoved -and (Test-Path -LiteralPath $dataBackup)) {
        if (-not (Test-Path -LiteralPath $dist)) {
            New-Item -ItemType Directory -Path $dist | Out-Null
        }
        $restoredData = Join-Path $dist 'Data'
        if (Test-Path -LiteralPath $restoredData) {
            Remove-Item -LiteralPath $restoredData -Recurse -Force
        }
        Move-Item -LiteralPath $dataBackup -Destination $restoredData -ErrorAction SilentlyContinue
    }
    Pop-Location
}
