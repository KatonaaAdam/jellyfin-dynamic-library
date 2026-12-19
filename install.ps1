# Builds the plugin and copies it into the local Jellyfin 10.11.x server. Does not restart Jellyfin.
param([string]$DataDir = "$env:ProgramData\Jellyfin\Server")
$ErrorActionPreference = 'Stop'

$exe = "$env:ProgramFiles\Jellyfin\Server\jellyfin.dll"
if (Test-Path $exe) {
    $version = (Get-Item $exe).VersionInfo.FileVersion
    if ($version -notlike '10.11.*') { throw "This build needs Jellyfin 10.11.x, found $version." }
}
if (-not (Test-Path "$DataDir\plugins")) { throw "No Jellyfin plugins folder under $DataDir." }

$project = "$PSScriptRoot\Jellyfin.Plugin.DynamicLibrary"
dotnet build $project -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$target = "$DataDir\plugins\DynamicLibrary"
New-Item -ItemType Directory -Force $target | Out-Null
try {
    Remove-Item "$target\meta.json" -ErrorAction SilentlyContinue  # holds the previous version number
    Copy-Item "$project\bin\Release\net9.0\Jellyfin.Plugin.DynamicLibrary.dll" $target -Force
} catch [System.IO.IOException] {
    throw 'The plugin file is in use. Stop Jellyfin from its tray icon, run this script again, then start Jellyfin.'
}
Write-Host "Installed to $target. Restart Jellyfin to load it."
