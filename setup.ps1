# Configures the installed plugin, adds the two libraries and runs the first sync.
# Asks for the Jellyfin admin login and the StremHU key; neither is stored by this script.
param(
    [string]$Server = 'http://127.0.0.1:8096',
    [string]$LibraryPath = 'D:\StremHU',
    [pscredential]$Credential,
    [securestring]$Key,
    [string]$AddonBase = 'https://catalog.stremhu.app/api'
)
$ErrorActionPreference = 'Stop'
$pluginId = 'bc6b8d94-3800-4ab9-8f61-cf26ca1ab98c'
$script:auth = 'MediaBrowser Client="StremHU setup", Device="PowerShell", DeviceId="stremhu-setup", Version="1"'

function ConvertTo-Plain([securestring]$Value) { [System.Net.NetworkCredential]::new('', $Value).Password }

function Invoke-Jellyfin([string]$Path, [string]$Method = 'GET', $Body) {
    $request = @{ Uri = "$Server$Path"; Method = $Method; Headers = @{ Authorization = $script:auth } }
    if ($null -ne $Body) {
        $request.Body = [System.Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $Body -Depth 20))
        $request.ContentType = 'application/json; charset=utf-8'
    }
    Invoke-RestMethod @request
}

if (-not $Credential) {
    $name = Read-Host 'Jellyfin admin user name'
    $password = Read-Host 'Jellyfin password (may be empty)' -AsSecureString
} else {
    $name = $Credential.UserName
    $password = $Credential.Password
}
if (-not $Key) { $Key = Read-Host 'StremHU key' -AsSecureString }

# Accepts the bare key as well as the full addon link
$plainKey = (ConvertTo-Plain $Key).Trim() -replace '/manifest\.json$', '' -replace '^.*/', ''
if (-not $plainKey) { throw 'No StremHU key was given.' }
$addonUrl = "$AddonBase/$plainKey"

try { $manifest = Invoke-RestMethod "$addonUrl/manifest.json" }
catch { throw "StremHU did not accept the key: $($_.Exception.Message)" }
Write-Host "StremHU key accepted, catalogs: $(@($manifest.catalogs).Count)"
if (@($manifest.catalogs).Count -eq 0) { throw 'You do not follow any catalog yet. Follow one on catalog.stremhu.app, then run this again.' }

try { $login = Invoke-Jellyfin '/Users/AuthenticateByName' POST @{ Username = $name; Pw = (ConvertTo-Plain $password) } }
catch { throw "Jellyfin login failed: $($_.Exception.Message)" }
if (-not $login.User.Policy.IsAdministrator) { throw "$name is not a Jellyfin administrator." }
$script:auth += ", Token=`"$($login.AccessToken)`""

try {
    $plugin = Invoke-Jellyfin '/Plugins' | ForEach-Object { $_ } | Where-Object Name -eq 'Dynamic Library'
    if ($plugin.Status -ne 'Active') { throw 'The Dynamic Library plugin is not active. Run install.ps1 and restart Jellyfin.' }

    New-Item -ItemType Directory -Force "$LibraryPath\movies", "$LibraryPath\tv" | Out-Null
    $config = Invoke-Jellyfin "/Plugins/$pluginId/Configuration"
    $config.Enabled = $true
    $config.CatalogProvider = 'StremioAddon'
    $config.StremioCatalogUrl = $addonUrl
    $config.EnableCatalogSync = $true
    $config.PersistentLibraryPath = $LibraryPath
    Invoke-Jellyfin "/Plugins/$pluginId/Configuration" POST $config | Out-Null
    Write-Host 'Plugin configured.'

    $existing = Invoke-Jellyfin '/Library/VirtualFolders' | ForEach-Object { $_ }
    foreach ($library in @(
            @{ Name = 'StremHU filmek'; Type = 'movies'; Path = "$LibraryPath\movies" },
            @{ Name = 'StremHU sorozatok'; Type = 'tvshows'; Path = "$LibraryPath\tv" })) {
        if ($existing | Where-Object { $_.Locations -contains $library.Path }) {
            Write-Host "Library for $($library.Path) already exists."
            continue
        }
        $query = "name=$([uri]::EscapeDataString($library.Name))&collectionType=$($library.Type)&refreshLibrary=false"
        Invoke-Jellyfin "/Library/VirtualFolders?$query" POST @{ LibraryOptions = @{
                PreferredMetadataLanguage = 'hu'; MetadataCountryCode = 'HU'; PathInfos = @(@{ Path = $library.Path }) } } | Out-Null
        Write-Host "Library added: $($library.Name)"
    }

    $task = Invoke-Jellyfin '/ScheduledTasks' | ForEach-Object { $_ } | Where-Object Key -eq 'DynamicLibraryCatalogSync'
    $before = $task.LastExecutionResult.EndTimeUtc
    Invoke-Jellyfin "/ScheduledTasks/Running/$($task.Id)" POST | Out-Null
    Write-Host 'Sync started. A large catalog can take several minutes...'
    do {
        Start-Sleep 3
        $task = Invoke-Jellyfin "/ScheduledTasks/$($task.Id)"
    } while ($task.State -ne 'Idle' -or $task.LastExecutionResult.EndTimeUtc -eq $before)

    $movies = @(Get-ChildItem "$LibraryPath\movies" -Directory).Count
    $series = @(Get-ChildItem "$LibraryPath\tv" -Directory).Count
    Write-Host "Sync: $($task.LastExecutionResult.Status). Movies: $movies, series: $series."
    if ($task.LastExecutionResult.Status -ne 'Completed') { throw "Sync failed: $($task.LastExecutionResult.ErrorMessage)" }
    Write-Host 'Done. Posters and descriptions appear as Jellyfin scans the new libraries.'
} finally {
    Invoke-Jellyfin '/Sessions/Logout' POST | Out-Null
}
