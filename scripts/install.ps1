param(
    [string]$GameDir = "",
    [string]$PluginDll = (Join-Path $PSScriptRoot "..\build\WorldBoxAIBridge.dll"),
    [switch]$SkipBepInExDownload
)

$ErrorActionPreference = "Stop"

# Auto-detect common Steam paths if GameDir not provided
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $candidates = @(
        "C:\Program Files (x86)\Steam\steamapps\common\worldbox",
        "D:\SteamLibrary\steamapps\common\worldbox",
        "E:\SteamLibrary\steamapps\common\worldbox"
    )
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c "worldbox.exe")) {
            $GameDir = $c
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($GameDir) -or -not (Test-Path (Join-Path $GameDir "worldbox.exe"))) {
    throw "WorldBox directory not found. Please pass -GameDir 'path\to\worldbox'"
}

Write-Host "Target WorldBox directory: $GameDir"

# 1. Install BepInEx 5 (x64) if missing
$bepCore = Join-Path $GameDir "BepInEx\core\BepInEx.dll"
if (-not (Test-Path $bepCore)) {
    if ($SkipBepInExDownload) {
        throw "BepInEx 5 is not installed in $GameDir and -SkipBepInExDownload was set."
    }
    $bepUrl = "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.2/BepInEx_win_x64_5.4.23.2.zip"
    $tmpZip = Join-Path $env:TEMP "BepInEx_win_x64_5.4.23.2.zip"
    Write-Host "Downloading BepInEx 5.4.23.2 (x64)..."
    Invoke-WebRequest -Uri $bepUrl -OutFile $tmpZip -UseBasicParsing
    Write-Host "Extracting BepInEx into $GameDir..."
    Expand-Archive -Path $tmpZip -DestinationPath $GameDir -Force
    Remove-Item $tmpZip -Force -ErrorAction SilentlyContinue
}

# 2. Ensure HideManagerGameObject = true (required for Unity 2022 scene transitions)
$cfgDir = Join-Path $GameDir "BepInEx\config"
$cfgFile = Join-Path $cfgDir "BepInEx.cfg"
if (Test-Path $cfgFile) {
    $content = Get-Content $cfgFile -Raw
    if ($content -match "HideManagerGameObject\s*=\s*false") {
        $content = $content -replace "HideManagerGameObject\s*=\s*false", "HideManagerGameObject = true"
        Set-Content -Path $cfgFile -Value $content -NoNewline
        Write-Host "Updated BepInEx.cfg: HideManagerGameObject = true"
    }
}

# 3. Build plugin if DLL does not exist yet
if (-not (Test-Path $PluginDll)) {
    Write-Host "Plugin DLL not found at $PluginDll, building from source..."
    & (Join-Path $PSScriptRoot "build.ps1") -GameDir $GameDir
}

# 4. Copy plugin into BepInEx\plugins
$pluginsDir = Join-Path $GameDir "BepInEx\plugins"
New-Item -ItemType Directory -Force -Path $pluginsDir | Out-Null
Copy-Item -Path $PluginDll -Destination (Join-Path $pluginsDir "WorldBoxAIBridge.dll") -Force

Write-Host "Installed WorldBoxAIBridge.dll to $pluginsDir"
Write-Host "Done! Launch worldbox.exe and test with: python client/god.py ping"
