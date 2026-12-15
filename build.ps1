param(
    [switch]$SkipTests,
    [switch]$SelfContained,
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $root "dist" }

$dotnet = Join-Path $env:LOCALAPPDATA "dotnet8\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd) { throw "dotnet 8 SDK not found. Install .NET 8 SDK." }
    $dotnet = $cmd.Source
}

Write-Host "Using $dotnet"

# The BepInEx shim is built separately (net472, against the 0.0.5 game).
$shimProject = Join-Path $root "src\DWMP.BepInExShim\DWMP.BepInExShim.csproj"
$shimOut = Join-Path $root "assets\DWMP.BepInExShim.dll"
$game005 = "C:\Games\DummyWar-005-Multiplayer"
$bepCore = Join-Path $env:LOCALAPPDATA "DummyWarContentManager\tools\BepInEx_5.4.23.6_win_x64\BepInEx\core"
if ((Test-Path (Join-Path $game005 "DummyWar_Data\Managed\mscorlib.dll")) -and (Test-Path (Join-Path $bepCore "BepInEx.dll"))) {
    Write-Host "Building DWMP BepInEx shim..."
    & $dotnet build $shimProject -c Release -v minimal -p:GameDir="$game005" -p:BepInExCore="$bepCore"
    if ($LASTEXITCODE -ne 0) { throw "Shim build failed." }
    New-Item -ItemType Directory -Force -Path (Split-Path $shimOut) | Out-Null
    Copy-Item (Join-Path $root "src\DWMP.BepInExShim\bin\Release\net472\DWMP.BepInExShim.dll") $shimOut -Force
} else {
    Write-Warning "Skipping shim build: game 0.0.5 or BepInEx references not found. Using existing assets/DWMP.BepInExShim.dll."
}

Write-Host "Building solution..."
& $dotnet build (Join-Path $root "DummyWarContentManager.sln") -c Release -v minimal
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

if (-not $SkipTests) {
    Write-Host "Running self-test..."
    & $dotnet run --project (Join-Path $root "src\DWCM.SelfTest\DWCM.SelfTest.csproj") -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Self-test failed." }
}

$publish = Join-Path $OutDir "DummyWarContentManager"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publish | Out-Null

$publishArgs = @(
    "publish", (Join-Path $root "src\DWCM.App\DWCM.App.csproj"),
    "-c", "Release", "-r", "win-x64",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:DebugType=None",
    "-p:DebugSymbols=false",
    "-o", $publish
)
if ($SelfContained) { $publishArgs += @("--self-contained", "true", "-p:PublishTrimmed=false") }
else { $publishArgs += @("--self-contained", "false") }

Write-Host "Publishing..."
& $dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

Copy-Item (Join-Path $root "README_RU.md") $publish -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root "LICENSE") $publish -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root "THIRD_PARTY_NOTICES.md") $publish -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root "TEST_REPORT.md") $publish -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root "MIGRATION_REPORT.md") $publish -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $root "RELEASE_NOTES.md") $publish -Force -ErrorAction SilentlyContinue
"Version: 1.5.3" | Set-Content (Join-Path $publish "version.txt") -Encoding UTF8
$buildVariant = if ($SelfContained) { "self-contained" } else { "framework-dependent" }
$buildVariant | Set-Content (Join-Path $publish "build-variant.txt") -Encoding ASCII

Write-Host ""
Write-Host "Done: $publish"
Get-ChildItem $publish | Select-Object Name, Length
