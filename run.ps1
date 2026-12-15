[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$projectRoot = $PSScriptRoot

foreach ($commandName in @("dotnet", "npm.cmd")) {
    if (-not (Get-Command $commandName -ErrorAction SilentlyContinue)) {
        throw "$commandName is required. Install the .NET 10 SDK and Node.js, then run this script again."
    }
}

Push-Location -LiteralPath $projectRoot
try {
    $monacoPackage = Join-Path $projectRoot "node_modules\monaco-editor\min\vs\loader.js"
    if (-not (Test-Path -LiteralPath $monacoPackage)) {
        Write-Host "Installing JavaScript dependencies..."
        & npm.cmd ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) {
            throw "npm dependency installation failed with exit code $LASTEXITCODE."
        }
    }

    $monacoAssets = Join-Path $projectRoot "src\AIIDE\WebAssets\vs\loader.js"
    $xtermAssets = Join-Path $projectRoot "src\AIIDE\WebAssets\xterm\xterm.js"
    if (-not (Test-Path -LiteralPath $monacoAssets) -or -not (Test-Path -LiteralPath $xtermAssets)) {
        Write-Host "Preparing Monaco and xterm web assets..."
        & npm.cmd run copy:monaco
        if ($LASTEXITCODE -ne 0) {
            throw "Web asset preparation failed with exit code $LASTEXITCODE."
        }
    }

    Write-Host "Building and starting AIIDE ($Configuration)..."
    & dotnet run --project (Join-Path $projectRoot "src\AIIDE\AIIDE.csproj") --configuration $Configuration
    if ($LASTEXITCODE -ne 0) {
        throw "AIIDE exited with code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}
