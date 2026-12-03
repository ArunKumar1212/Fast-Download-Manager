$ErrorActionPreference = "Stop"

$projectRoot = $PSScriptRoot
$projectFile = Join-Path $projectRoot "FastDownloadManager.csproj"
$publishDirectory = Join-Path $projectRoot "publish_standalone"
$installerDirectory = Join-Path $projectRoot "Installer"
$installerScript = Join-Path $installerDirectory "FastDownloadManager.iss"

& dotnet publish $projectFile -c Release -r win-x64 --self-contained true -o $publishDirectory
if ($LASTEXITCODE -ne 0) {
    throw "Self-contained publish failed with exit code $LASTEXITCODE."
}

$isccCommand = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
$isccPath = if ($isccCommand) { $isccCommand.Source } else { $null }
$candidatePaths = @(
    (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
    (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
)

if (-not $isccPath) {
    $isccPath = $candidatePaths | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

if (-not $isccPath) {
    $winget = Get-Command "winget.exe" -ErrorAction SilentlyContinue
    if (-not $winget) {
        throw "Inno Setup is missing and winget.exe is unavailable. Install Inno Setup 6 and rerun this script."
    }

    & $winget.Source install --id JRSoftware.InnoSetup --exact --silent --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) {
        throw "Installing Inno Setup with winget failed with exit code $LASTEXITCODE."
    }

    $isccCommand = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    $isccPath = if ($isccCommand) { $isccCommand.Source } else { $null }
    if (-not $isccPath) {
        $isccPath = $candidatePaths | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}

if (-not $isccPath) {
    throw "Inno Setup installed, but ISCC.exe could not be located."
}

Push-Location $installerDirectory
try {
    & $isccPath $installerScript
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

$setupFile = Join-Path $installerDirectory "FastDownloadManager_Setup.exe"
if (-not (Test-Path -LiteralPath $setupFile)) {
    throw "Installer compilation completed without producing $setupFile."
}

Write-Output "Installer created: $setupFile"
