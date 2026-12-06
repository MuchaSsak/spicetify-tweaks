# Copies every extension in ./extensions into Spicetify, registers it, and applies.
# Also builds the desktop Subtitle Overlay (needs the .NET 10 SDK) into %LOCALAPPDATA%\SubtitleOverlay.
$ErrorActionPreference = "Stop"
$src = Join-Path $PSScriptRoot "extensions"
$dst = Join-Path (spicetify path userdata) "Extensions"
New-Item -ItemType Directory -Force $dst | Out-Null

Get-ChildItem $src -Filter *.js | ForEach-Object {
    Copy-Item $_.FullName $dst -Force
    spicetify config extensions $_.Name | Out-Null
    Write-Host "installed $($_.Name)"
}

$ErrorActionPreference = "Continue"  # native tools print progress to stderr

if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    $out = Join-Path $env:LOCALAPPDATA "SubtitleOverlay"
    Get-Process SubtitleOverlay -ErrorAction SilentlyContinue | Stop-Process -Force
    dotnet publish (Join-Path $PSScriptRoot "overlay") -c Release -o $out -p:PublishSingleFile=true --self-contained false -nologo -v q
    Write-Host "built Subtitle Overlay -> $out\SubtitleOverlay.exe"
    Start-Process (Join-Path $out "SubtitleOverlay.exe")
} else {
    Write-Host "skipped Subtitle Overlay (install the .NET 10 SDK to build it)"
}

spicetify apply
