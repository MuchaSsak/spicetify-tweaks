# One-shot setup for a Windows PC. Safe to re-run (it updates everything in place).
#   1. Installs Spicetify + Marketplace if missing
#   2. Installs the .NET 10 SDK via winget if missing (needed to build Subtitle Overlay)
#   3. Copies + enables every extension in ./extensions
#   4. Builds Subtitle Overlay into %LOCALAPPDATA%\SubtitleOverlay, adds a Start Menu entry,
#      makes it start with Windows and launches it
#   5. Applies Spicetify (restarts Spotify)
# Run:  powershell -ExecutionPolicy Bypass -File .\install.ps1
# Skip the overlay with -NoOverlay, skip autostart with -NoAutostart.
param([switch]$NoOverlay, [switch]$NoAutostart)

$ErrorActionPreference = "Continue"  # native tools print progress to stderr
function Step($t) { Write-Host "`n== $t" -ForegroundColor Green }
function Refresh-Path {
    $env:Path = [Environment]::GetEnvironmentVariable("Path", "Machine") + ";" +
                [Environment]::GetEnvironmentVariable("Path", "User") + ";" +
                "$env:LOCALAPPDATA\spicetify"
}

# ---------- 1. Spicetify ----------
Step "Spicetify"
Refresh-Path
if (-not (Get-Command spicetify -ErrorAction SilentlyContinue)) {
    if (-not (Test-Path "$env:APPDATA\Spotify\Spotify.exe")) {
        Write-Host "Spotify desktop (from spotify.com, not the Microsoft Store) must be installed and opened once first." -ForegroundColor Yellow
        exit 1
    }
    Write-Host "installing Spicetify (official installer)..."
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/spicetify/cli/main/install.ps1" | Invoke-Expression
    Refresh-Path
    Write-Host "installing Spicetify Marketplace (official installer)..."
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/spicetify/marketplace/main/resources/install.ps1" | Invoke-Expression
} else {
    Write-Host "found $(spicetify -v)"
}

# ---------- 2. .NET SDK ----------
if (-not $NoOverlay) {
    Step ".NET SDK"
    $hasSdk = (Get-Command dotnet -ErrorAction SilentlyContinue) -and ((dotnet --list-sdks) -match "^1\d\.")
    if (-not $hasSdk) {
        Write-Host "installing .NET 10 SDK with winget..."
        winget install --id Microsoft.DotNet.SDK.10 -e --accept-source-agreements --accept-package-agreements
        Refresh-Path
    } else {
        Write-Host "found .NET SDK"
    }
}

# ---------- 3. Extensions ----------
Step "Extensions"
$dst = Join-Path (spicetify path userdata) "Extensions"
New-Item -ItemType Directory -Force $dst | Out-Null
Get-ChildItem (Join-Path $PSScriptRoot "extensions") -Filter *.js | ForEach-Object {
    Copy-Item $_.FullName $dst -Force
    spicetify config extensions $_.Name | Out-Null
    Write-Host "enabled $($_.Name)"
}

# ---------- 4. Subtitle Overlay ----------
if (-not $NoOverlay) {
    Step "Subtitle Overlay"
    $out = Join-Path $env:LOCALAPPDATA "SubtitleOverlay"
    $exe = Join-Path $out "SubtitleOverlay.exe"
    Get-Process SubtitleOverlay -ErrorAction SilentlyContinue | Stop-Process -Force
    dotnet publish (Join-Path $PSScriptRoot "overlay") -c Release -o $out `
        -p:PublishSingleFile=true --self-contained false -nologo -v q
    if (Test-Path $exe) {
        # Start Menu shortcut (searchable as "Subtitle Overlay")
        $lnk = Join-Path ([Environment]::GetFolderPath("Programs")) "Subtitle Overlay.lnk"
        $sc = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
        $sc.TargetPath = $exe
        $sc.WorkingDirectory = $out
        $sc.IconLocation = "$exe,0"
        $sc.Description = "Podcast subtitles on top of every window"
        $sc.Save()
        Write-Host "Start Menu: $lnk"

        if (-not $NoAutostart) {
            Set-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" "SubtitleOverlay" "`"$exe`""
            Write-Host "starts with Windows"
        }
        Start-Process $exe
        Write-Host "running (tray icon CC; shortcuts in its Settings)"
    } else {
        Write-Host "build failed, see output above" -ForegroundColor Red
    }
}

# ---------- 5. Apply ----------
Step "Apply"
$applied = spicetify apply 2>&1 | Out-String
if ($applied -match "backup") {
    spicetify backup apply 2>&1 | Out-Null  # fresh install or Spotify updated
}
Write-Host "done. Play a podcast with a transcript: subtitles appear automatically." -ForegroundColor Green
