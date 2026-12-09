# Undoes install.ps1 for this repo's tweaks only. Safe to re-run.
#   1. Stops Subtitle Overlay, removes its autostart entry, Start Menu shortcut, program folder and settings
#   2. Disables + deletes this repo's extensions from Spicetify, then re-applies (restarts Spotify)
# Spicetify, Marketplace and the .NET SDK stay installed.
# Run:  powershell -ExecutionPolicy Bypass -File .\uninstall.ps1

$ErrorActionPreference = "Continue"
function Step($t) { Write-Host "`n== $t" -ForegroundColor Green }
$env:Path += ";$env:LOCALAPPDATA\spicetify"

# ---------- 1. Subtitle Overlay ----------
Step "Subtitle Overlay"
Get-Process SubtitleOverlay -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500  # let the exe release its files
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" "SubtitleOverlay" -ErrorAction SilentlyContinue
$lnk = Join-Path ([Environment]::GetFolderPath("Programs")) "Subtitle Overlay.lnk"
if (Test-Path $lnk) { Remove-Item $lnk -Force; Write-Host "removed Start Menu shortcut" }
# program + speech models + sync.log, and settings.json
foreach ($d in (Join-Path $env:LOCALAPPDATA "SubtitleOverlay"), (Join-Path $env:APPDATA "SubtitleOverlay")) {
    if (Test-Path $d) { Remove-Item $d -Recurse -Force; Write-Host "removed $d" }
}

# ---------- 2. Extensions ----------
if (-not (Get-Command spicetify -ErrorAction SilentlyContinue)) {
    Write-Host "Spicetify not found, nothing more to undo." -ForegroundColor Yellow
    exit 0
}
Step "Extensions"
$dst = Join-Path (spicetify path userdata) "Extensions"
Get-ChildItem (Join-Path $PSScriptRoot "extensions") -Filter *.js | ForEach-Object {
    spicetify config extensions "$($_.Name)-" | Out-Null   # trailing '-' disables
    $f = Join-Path $dst $_.Name
    if (Test-Path $f) { Remove-Item $f -Force }
    Write-Host "removed $($_.Name)"
}

Step "Apply"
spicetify apply 2>&1 | Out-Null
Write-Host "done. Spicetify itself is untouched." -ForegroundColor Green
