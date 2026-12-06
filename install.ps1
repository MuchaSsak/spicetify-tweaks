# Copies every extension in ./extensions into Spicetify, registers it, and applies.
$ErrorActionPreference = "Stop"
$src = Join-Path $PSScriptRoot "extensions"
$dst = Join-Path (spicetify path userdata) "Extensions"
New-Item -ItemType Directory -Force $dst | Out-Null

Get-ChildItem $src -Filter *.js | ForEach-Object {
    Copy-Item $_.FullName $dst -Force
    spicetify config extensions $_.Name | Out-Null
    Write-Host "installed $($_.Name)"
}
$ErrorActionPreference = "Continue"  # spicetify prints progress to stderr
spicetify apply
