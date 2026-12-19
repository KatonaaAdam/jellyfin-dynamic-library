# Upgrades the local Jellyfin 10.10.7 to 10.11.11 with a full backup, and swaps in the matching plugin.
# If the installer is cancelled, the old plugin is put back and the old server is started again.
param(
    [Parameter(Mandatory)][string]$Installer,
    [string]$Backup = "D:\Jellyfin-backup-10.10.7-$(Get-Date -Format yyyyMMdd-HHmm)"
)
$ErrorActionPreference = 'Stop'
$program = "$env:ProgramFiles\Jellyfin\Server"
$data = "$env:ProgramData\Jellyfin\Server"
$tray = "$program\jellyfin-windows-tray\Jellyfin.Windows.Tray.exe"
$sha256 = '29F4960865B1AB5317696173497513BFC5865E609C7EA0F198F0FBC52EED6275'

function Get-ServerVersion { (Get-Item "$program\jellyfin.dll").VersionInfo.FileVersion }
function Stop-Server {
    Get-Process jellyfin, Jellyfin.Windows.Tray -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep 3
    if (Get-Process jellyfin -ErrorAction SilentlyContinue) { throw 'Jellyfin is still running.' }
}
function Copy-Tree([string]$From, [string]$To, [string[]]$Skip) {
    $arguments = @($From, $To, '/E', '/COPY:DAT', '/R:2', '/W:2', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    if ($Skip) { $arguments += '/XD'; $arguments += $Skip }
    robocopy @arguments | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying $From failed (robocopy $LASTEXITCODE)." }
}

if ((Get-FileHash $Installer -Algorithm SHA256).Hash -ne $sha256) { throw 'The installer file is damaged or is not 10.11.11.' }
if ((Get-ServerVersion) -notlike '10.10.7*') { throw "Expected Jellyfin 10.10.7, found $(Get-ServerVersion)." }
if (Test-Path $Backup) { throw "$Backup already exists." }

Write-Host 'Building the plugin...'
$project = "$PSScriptRoot\Jellyfin.Plugin.DynamicLibrary"
dotnet build $project -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed.' }
$newDll = "$project\bin\Release\net9.0\Jellyfin.Plugin.DynamicLibrary.dll"

Write-Host 'Stopping Jellyfin and making the backup...'
Stop-Server
try {
    Copy-Tree $data "$Backup\data" @("$data\cache", "$data\log")
    Copy-Tree $program "$Backup\program"
    foreach ($db in 'library.db', 'jellyfin.db') {
        if ((Get-FileHash "$data\data\$db").Hash -ne (Get-FileHash "$Backup\data\data\$db").Hash) { throw "The backup of $db differs." }
    }
    Write-Host "Backup complete: $Backup"

    $plugin = "$data\plugins\DynamicLibrary"
    Remove-Item "$plugin\meta.json" -ErrorAction SilentlyContinue
    Copy-Item $newDll $plugin -Force

    Write-Host 'Starting the installer. Accept the Windows prompt and click through with the defaults.'
    try { Start-Process $Installer -Verb RunAs -Wait } catch { Write-Host "Installer not started: $($_.Exception.Message)" }

    if ((Test-Path "$program\jellyfin.dll") -and (Get-ServerVersion) -like '10.10.7*') {
        Copy-Item "$Backup\data\plugins\DynamicLibrary\*" $plugin -Force
        throw 'The upgrade was not carried out. Jellyfin 10.10.7 is unchanged.'
    }
} finally {
    if ((Test-Path $tray) -and -not (Get-Process Jellyfin.Windows.Tray, jellyfin -ErrorAction SilentlyContinue)) { Start-Process $tray }
}

Write-Host 'Waiting for the new server (the database is converted on first start)...'
$deadline = (Get-Date).AddMinutes(15)
do {
    Start-Sleep 3
    try { $info = Invoke-RestMethod 'http://127.0.0.1:8096/System/Info/Public' -TimeoutSec 5 } catch { $info = $null }
} until ($info.StartupWizardCompleted -or (Get-Date) -gt $deadline)
if (-not $info.StartupWizardCompleted) { throw "Jellyfin did not start within 15 minutes. Logs: $data\log. Backup: $Backup" }
Write-Host "Running: Jellyfin $($info.Version). Backup: $Backup"
