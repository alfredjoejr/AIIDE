[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$ForceBuild,
    [switch]$Restore,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
$projectRoot = $PSScriptRoot

foreach ($commandName in @("dotnet", "npm.cmd")) {
    if (-not (Get-Command $commandName -ErrorAction SilentlyContinue)) {
        throw "$commandName is required. Install the .NET 10 SDK and Node.js, then run this script again."
    }
}

function Test-BuildUpToDate {
    param(
        [string]$RootPath,
        [string]$OutputDir,
        [string]$DllPath,
        [string]$ExePath
    )

    if (-not (Test-Path -LiteralPath $ExePath) -or -not (Test-Path -LiteralPath $DllPath)) {
        return $false
    }

    $requiredAssets = @(
        (Join-Path $OutputDir "WebAssets\vs\loader.js"),
        (Join-Path $OutputDir "WebAssets\xterm\xterm.js")
    )
    foreach ($asset in $requiredAssets) {
        if (-not (Test-Path -LiteralPath $asset)) {
            return $false
        }
    }

    $outputTimeUtc = (Get-Item -LiteralPath $DllPath).LastWriteTimeUtc
    $sourceDirs = @(
        (Join-Path $RootPath "src\AIIDE"),
        (Join-Path $RootPath "src\AIIDE.Core")
    )

    foreach ($dir in $sourceDirs) {
        $newerSource = Get-ChildItem -Path $dir -Recurse -File -Include *.cs, *.xaml, *.csproj, *.manifest |
            Where-Object {
                $_.FullName -notmatch '\\(bin|obj)\\' -and
                $_.FullName -notmatch '\\WebAssets\\(vs|xterm)\\' -and
                $_.LastWriteTimeUtc -gt $outputTimeUtc
            } |
            Select-Object -First 1
        if ($null -ne $newerSource) {
            return $false
        }
    }

    $webAssetsDir = Join-Path $RootPath "src\AIIDE\WebAssets"
    if (Test-Path -LiteralPath $webAssetsDir) {
        $newerWebAsset = Get-ChildItem -Path $webAssetsDir -File |
            Where-Object { $_.LastWriteTimeUtc -gt $outputTimeUtc } |
            Select-Object -First 1
        if ($null -ne $newerWebAsset) {
            return $false
        }
    }

    return $true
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

    $appProject = Join-Path $projectRoot "src\AIIDE\AIIDE.csproj"
    $coreProject = Join-Path $projectRoot "src\AIIDE.Core\AIIDE.Core.csproj"
    $outputDir = Join-Path $projectRoot "src\AIIDE\bin\$Configuration\net10.0-windows10.0.19041.0"
    $exePath = Join-Path $outputDir "AIIDE.exe"
    $dllPath = Join-Path $outputDir "AIIDE.dll"

    $isUpToDate = (-not $ForceBuild) -and (Test-BuildUpToDate -RootPath $projectRoot -OutputDir $outputDir -DllPath $dllPath -ExePath $exePath)
    if ($isUpToDate) {
        Write-Host "AIIDE ($Configuration) is up-to-date; skipping build."
    }
    else {
        $runningInstance = Get-Process -Name "AIIDE" -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -eq $exePath } catch { $false }
        } | Select-Object -First 1
        if ($null -ne $runningInstance) {
            throw "An AIIDE ($Configuration) instance is already running (PID $($runningInstance.Id)) and locking '$exePath'. Close that window first and run again."
        }

        $appAssetsJson = Join-Path $projectRoot "src\AIIDE\obj\project.assets.json"
        $coreAssetsJson = Join-Path $projectRoot "src\AIIDE.Core\obj\project.assets.json"
        $canSkipRestore = (-not $Restore) -and
            (Test-Path -LiteralPath $appAssetsJson) -and
            (Test-Path -LiteralPath $coreAssetsJson) -and
            ((Get-Item -LiteralPath $appAssetsJson).LastWriteTimeUtc -ge (Get-Item -LiteralPath $appProject).LastWriteTimeUtc) -and
            ((Get-Item -LiteralPath $appAssetsJson).LastWriteTimeUtc -ge (Get-Item -LiteralPath $coreProject).LastWriteTimeUtc) -and
            ((Get-Item -LiteralPath $coreAssetsJson).LastWriteTimeUtc -ge (Get-Item -LiteralPath $coreProject).LastWriteTimeUtc)

        $buildArgs = @("build", $appProject, "-c", $Configuration, "-p:CopyRetryCount=2")
        if ($canSkipRestore) {
            $buildArgs += "--no-restore"
        }

        Write-Host "Building AIIDE ($Configuration)..."
        & dotnet @buildArgs
        if ($LASTEXITCODE -ne 0) {
            throw "AIIDE build failed with exit code $LASTEXITCODE."
        }

        if (-not $canSkipRestore) {
            $nowUtc = [DateTime]::UtcNow
            if (Test-Path -LiteralPath $appAssetsJson) {
                (Get-Item -LiteralPath $appAssetsJson).LastWriteTimeUtc = $nowUtc
            }
            if (Test-Path -LiteralPath $coreAssetsJson) {
                (Get-Item -LiteralPath $coreAssetsJson).LastWriteTimeUtc = $nowUtc
            }
        }
    }

    if (-not $NoLaunch) {
        Write-Host "Starting AIIDE ($Configuration)..."
        $proc = Start-Process -FilePath $exePath -WorkingDirectory $outputDir -PassThru
        Start-Sleep -Milliseconds 1500
        if ($proc.HasExited -and $proc.ExitCode -ne 0) {
            $hexCode = "0x{0:X8}" -f ($proc.ExitCode -band 0xFFFFFFFFL)
            throw "AIIDE exited immediately with code $($proc.ExitCode) ($hexCode)."
        }
    }
}
finally {
    Pop-Location
}
