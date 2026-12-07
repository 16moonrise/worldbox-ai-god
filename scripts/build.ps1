param(
    [Parameter(Mandatory=$true)]
    [string]$GameDir,
    [string]$BepInExDll = "",
    [string]$OutDir = (Join-Path $PSScriptRoot "..\build")
)

$ErrorActionPreference = "Stop"

$managed = Join-Path $GameDir "worldbox_Data\Managed"
if (-not (Test-Path $managed)) {
    throw "Could not find worldbox_Data\Managed under: $GameDir"
}

if ([string]::IsNullOrWhiteSpace($BepInExDll)) {
    $BepInExDll = Join-Path $GameDir "BepInEx\core\BepInEx.dll"
}
if (-not (Test-Path $BepInExDll)) {
    throw "Could not find BepInEx.dll at: $BepInExDll. Install BepInEx 5 (x64) first or pass -BepInExDll."
}

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "Could not find Windows .NET Framework csc.exe at: $csc"
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$outDll = Join-Path $OutDir "WorldBoxAIBridge.dll"
$srcFile = Join-Path $PSScriptRoot "..\plugin\WorldBoxAIBridge.cs"

Write-Host "Building WorldBoxAIBridge.dll..."
& $csc /nologo /target:library /nostdlib /noconfig `
    /out:"$outDll" `
    /r:"$managed\mscorlib.dll" `
    /r:"$managed\netstandard.dll" `
    /r:"$managed\System.dll" `
    /r:"$managed\System.Core.dll" `
    /r:"$managed\UnityEngine.dll" `
    /r:"$managed\UnityEngine.CoreModule.dll" `
    /r:"$managed\Newtonsoft.Json.dll" `
    /r:"$BepInExDll" `
    "$srcFile"

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Built successfully: $outDll"
Get-Item $outDll | Select-Object Name, Length, LastWriteTime
