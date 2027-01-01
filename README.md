# Jellyfin Dynamic Library Plugin

> **This fork** (plugin version 1.5.3) targets **Jellyfin 10.11.x on .NET 9** and adds StremHU Catalog sync,
> nCore playback through StremHU Source, and server-side codec checks. Setup guide (Hungarian): [STREMHU.md](STREMHU.md)

A Jellyfin plugin that creates an "infinite library" by displaying content from TVDB, TMDB, or Stremio addons even when media files don't exist locally. Search results appear as virtual items that can be browsed for metadata or streamed via configurable providers.

## This Fork: Components

| Component | Role |
|---|---|
| **Jellyfin 10.11.x** (Windows, tray app) | Media server; serves the UI, API and transcoding on port `8096` |
| **Dynamic Library plugin** (this repo) | Syncs catalogs into libraries, adds search results, prepares playback |
| **[StremHU Catalog](https://catalog.stremhu.app)** | Stremio catalog addon with the catalogs you follow (`Addon URL`) |
| **Cinemeta** | Search addon for titles outside your catalogs (`Search Addon URL`) |
| **[StremHU Source](https://github.com/s4pp1/stremhu-source)** (Docker, port `7070`) | Finds titles on nCore by IMDb ID and streams the torrents (`AIOStreams URL`) |
| **OpenSubtitles** | Hungarian (or other) subtitles for dynamic items |
| **Tailscale** (optional) | Private network for reaching Jellyfin from outside the home network |

```
 catalog.stremhu.app ──(every 6 h)──► CatalogSync ──► .strm files in D:\StremHU\movies|tv ──► Jellyfin libraries
 Cinemeta ──────────────(search)────► SearchActionFilter ──► opened result is imported as a .strm item

 Client ──PlaybackInfo──► Jellyfin + plugin ──► StremHU Source (stream list for the IMDb ID)
                              │
                              ├─ ffprobe reads the codecs (via /DynamicLibrary/Source/{id} redirect)
                              ├─ DirectPlay: the client receives the StremHU Source stream URL
                              └─ Transcode:  Jellyfin's ffmpeg reads the stream and the client gets HLS from Jellyfin
```

## Prerequisites

- Jellyfin 10.11.x (the original upstream 1.5.0 targets Jellyfin 12.0; this fork does not)
- .NET SDK 9 or later to build
- At least one metadata source:
  - [TVDB API key](https://thetvdb.com/api-information) - for TV shows and anime
  - [TMDB API key](https://www.themoviedb.org/settings/api) - for movies
  - Stremio catalog addon URL (e.g., Cinemeta, AIOMetadata)
- (Optional) Stream provider for playback:
  - AIOStreams addon (recommended), OR
  - Embedarr instance, OR
  - Direct URL templates to your streaming service

## Installation

### This Fork (Windows)

1. Stop Jellyfin from its tray icon.
2. Build and copy the plugin into the server's plugin folder:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```
3. Start Jellyfin. **Dashboard > Plugins** should list "Dynamic Library 1.5.3.0" as active.
4. Configure it with `setup.ps1` (plugin settings, the two libraries, first sync), or by hand as described in
   [STREMHU.md](STREMHU.md).

`upgrade.ps1` upgrades a Jellyfin 10.10.7 server to 10.11.11 with a full backup and swaps in the matching plugin.

### From Plugin Repository (upstream only)

These steps install the original upstream plugin, not this fork.

1. In Jellyfin, go to **Dashboard > Plugins > Repositories**
2. Click **Add** and enter:
   - **Repository Name:** Dynamic Library
   - **Repository URL:** `https://pythcon.github.io/jellyfin-dynamic-library/manifest.json`
3. Click **Save**
4. Go to the **Catalog** tab and find "Dynamic Library"
5. Click **Install**
6. Restart Jellyfin

### Manual Installation

1. Download the latest release from [GitHub Releases](https://github.com/pythcon/jellyfin-dynamic-library/releases)
2. Extract the ZIP to your Jellyfin plugins directory:
   - **Linux:** `/var/lib/jellyfin/plugins/DynamicLibrary/`
   - **Docker:** `/config/plugins/DynamicLibrary/` (mapped volume)
   - **Windows:** `C:\ProgramData\Jellyfin\Server\plugins\DynamicLibrary\`
3. Restart Jellyfin

## Quick Start

1. Go to **Dashboard > Plugins > Dynamic Library**
2. Choose a **Catalog Provider**:
   - **Stremio Addon**: Enter a Stremio catalog URL (e.g., `https://v3-cinemeta.strem.io`)
   - **Direct**: Enter your TVDB and/or TMDB API keys
3. (Optional) Configure a **Stream Provider** for playback:
   - **AIOStreams**: Enter your AIOStreams addon URL
   - **Direct**: Configure URL templates
   - **Embedarr**: Enter your Embedarr instance URL
4. (Optional) Enable **Persistence** to save items to your library
5. Save and restart Jellyfin
6. Search for any movie or TV show - results will include virtual items from the configured sources

## Features

### Virtual Library Items
- Search returns results from your configured catalog source alongside your existing library
- Full metadata including posters, backdrops, cast, descriptions, and ratings
- Virtual items are distinguished by a `DynamicLibrary` provider ID

### Dynamic Media Metadata
Dynamic items display rich metadata sourced from TMDB and Stremio addons:

| Field | TMDB Direct | Stremio |
|-------|:-----------:|:-------:|
| Poster / Backdrop | Yes | Yes |
| Logo | Yes | Yes |
| Tagline | Yes | Yes |
| Studios | Yes | Yes |
| Cast & Directors | Yes | Yes |
| Writers | Yes | Yes |
| Content Rating (e.g., PG-13) | Yes | — |
| Keywords / Tags | Yes | — |
| Countries | — | Yes |
| Status (Released, etc.) | Yes | Yes |

TMDB metadata is fetched in a single API call using `append_to_response` (credits, release_dates, keywords, and images).

### Catalog Providers
- **Stremio Addon**: Use Cinemeta, AIOMetadata, or any compatible Stremio addon
- **Direct APIs**: Query TVDB/TMDB directly for metadata

### Multiple Stream Providers
- **None**: Browse-only mode for metadata exploration
- **AIOStreams**: Use your configured AIOStreams Stremio addon for multi-source streaming with version selection
- **Embedarr**: Automatic STRM generation via Embedarr API
- **Direct**: Custom URL templates with placeholder support

### Persistent Library
- Optionally save virtual items as real Jellyfin library items (.strm files)
- Full playback tracking, watched status, and resume support
- Automatic detection of new episodes for ongoing series

### Anime Audio Versions
- Optional sub/dub track selection for anime content
- Configurable audio track options (e.g., "sub,dub")
- Works with Direct mode URL templates

### Next Episode Preloading
- While an episode plays, the codecs, index and first 32 MB of the next one are fetched from the same release
- Starts only after the current episode is completely read (or at 80% when it plays without conversion)
- Needs an addon that sends `bingeGroup`, such as StremHU Source

### Automatic Subtitles
- Fetches subtitles from OpenSubtitles for virtual items
- Supports multiple languages
- Caches subtitles locally for performance
- Matches the timing to the video: a subtitle made for the 25 fps release of a film would run minutes ahead on a 24 fps
  copy, so one made for the right speed is used, or else the times are converted

### Language Override
- Display metadata in your preferred language
- Supports 20+ languages via ISO 639-2/3 codes

## Configuration

### General Settings

| Setting | Default | Description |
|---------|---------|-------------|
| `Enabled` | true | Enable/disable the plugin |
| `CacheTtlMinutes` | 60 | How long to cache API responses |

### Catalog Provider

| Setting | Options | Description |
|---------|---------|-------------|
| `CatalogProvider` | StremioAddon, Direct | Source for metadata and search results |
| `StremioCatalogUrl` | - | Stremio addon URL (when using StremioAddon mode) |
| `EnableCatalogSync` | false | Sync the addon's catalogs into the library as .strm items (fork). Runs as the *Dynamic Library: Catalog Sync* scheduled task, every 6 hours by default |
| `StremioSearchUrl` | `https://v3-cinemeta.strem.io` | Addon searched for titles outside the library (fork). Empty: search only the library |

**Stremio Addon Examples:**
```
# Cinemeta (official Stremio catalog)
https://v3-cinemeta.strem.io

# AIOMetadata (your configured instance)
https://your-aiometadata-instance.com/xxxxx
```

### Direct API Settings (when CatalogProvider=Direct)

| Setting | Description |
|---------|-------------|
| `TvdbApiKey` | TVDB v4 API key for TV shows and anime |
| `TmdbApiKey` | TMDB v3 API key for movies |
| `MovieApiSource` | API source for movies: None, TMDB, or TVDB |
| `TvShowApiSource` | API source for TV shows: None, TVDB, or TMDB |
| `MaxMovieResults` | Maximum movie search results (default: 20) |
| `MaxTvShowResults` | Maximum TV show search results (default: 20) |

### Stream Provider

| Setting | Description |
|---------|-------------|
| `StreamProvider` | None (browse only), AIOStreams, Embedarr, or Direct |

#### AIOStreams Settings

| Setting | Description |
|---------|-------------|
| `AIOStreamsUrl` | Full AIOStreams addon URL including encrypted config (e.g., `https://aiostreams.elfhosted.com/E2_xxxxx`). Any Stremio stream addon works, including StremHU Source (see below) |
| `EnableHlsProbing` | Probe HLS streams for accurate duration (helps with scrubbing on Android TV). Disable if experiencing playback issues with token-based streams. Default: false |

#### StremHU Source (nCore)

StremHU Source runs in Docker on the Jellyfin machine (`docker-compose.yaml`, port `7070`), together with the
subtitle helper. `start.bat` sets `HOST_IP` to the current LAN IP (kept in `.env`) and starts both. Its
addon URL uses a `local-ip.medicmobile.org` host name, a public DNS name that resolves to the IP written in it
(`192-168-0-11.local-ip.medicmobile.org` → `192.168.0.11`) and comes with a valid HTTPS certificate.

Two addresses matter, and they are set separately:

| Where | What it controls | Recommended value |
|---|---|---|
| Plugin `AIOStreamsUrl` | How Jellyfin reaches StremHU Source | `https://127-0-0-1.local-ip.medicmobile.org:7070/api/<key>/stremio/manifest.json`. Loopback, so it never changes |
| StremHU Source `HOST_IP` | The host in the stream URLs it returns | The Jellyfin machine's LAN IP; `start.bat` keeps it up to date |

Clients never open these stream URLs (see *Stream Proxy*), and Jellyfin reaches them through the `AIOStreamsUrl` host:
a stream URL with the same scheme and port whose host is a LAN or loopback address, or a `local-ip.medicmobile.org`
name for one, is fetched from the `AIOStreamsUrl` host instead (`StreamProxyService.ForServer`). An out-of-date
`HOST_IP` after the machine changed networks therefore no longer breaks playback. It still matters to other apps that
use StremHU Source directly, such as Stremio.

#### Playback Preparation (fork)

When a dynamic item is played, `StreamPreparationService`:

1. asks the stream addon for streams and probes the chosen one with ffprobe through
   `/DynamicLibrary/Source/{id}`. That endpoint only redirects (to the `ForServer` address), so the addon URL, which
   holds the user's key, stays out of Jellyfin's ffmpeg log. The ID is a hash of the URL and cannot be guessed;
2. registers the probed codecs through `PreparedMediaSourceProvider`, so Jellyfin's transcoder knows the source;
3. runs Jellyfin's `StreamBuilder` against the client's device profile and returns either **DirectPlay** (the original
   file, through the stream proxy) or **Transcode** (for example AC3 audio or AVI in a browser).

If the probe fails or times out, the stream is offered unchecked as DirectPlay.

#### Stream Proxy (fork)

Clients play dynamic streams through Jellyfin and never receive the addon URL:

- `StreamUrlFilter` (a result filter, so it also sees answers other filters return early) replaces the `Path` of each
  addon source in a PlaybackInfo answer with
  `{scheme}://{host the client used}/DynamicLibrary/Play/{token}/stream.{container}?ApiKey={the client's token}`.
  The token is derived from the addon URL and kept in memory for 12 hours (sliding).
- `/DynamicLibrary/Play/{token}/{file}` requires a login and streams the addon URL, passing `Range` through for seeking.
- `VideoStreamFilter` streams `/Videos/{id}/stream` requests for dynamic items the same way instead of redirecting.

Because the URL uses the address the client reached Jellyfin on, the same item plays at home (LAN) and remotely
(Tailscale). Each proxied request is logged as `Stream proxy: GET <range> from <client> -> <status>`.

#### Embedarr Settings

| Setting | Description |
|---------|-------------|
| `EmbedarrUrl` | Embedarr instance URL |
| `EmbedarrApiKey` | Embedarr API key (if required) |
| `CreateMediaOnView` | Pre-trigger Embedarr when viewing item details (default: false) |

#### Direct URL Templates

| Setting | Description |
|---------|-------------|
| `DirectMovieUrlTemplate` | URL template for movie streams |
| `DirectTvUrlTemplate` | URL template for TV show streams |
| `DirectAnimeUrlTemplate` | URL template for anime streams |
| `ShowUnreleasedStreams` | Generate stream URLs for unreleased content (default: false) |

**Template Placeholders:**

| Placeholder | Description |
|-------------|-------------|
| `{id}` | Preferred provider ID based on config |
| `{imdb}` | IMDB ID (tt1234567) |
| `{tmdb}` | TMDB ID |
| `{tvdb}` | TVDB ID |
| `{anilist}` | AniList ID (anime only) |
| `{season}` | Season number |
| `{episode}` | Episode number |
| `{absolute}` | Absolute episode number |
| `{audio}` | Audio track (sub/dub) |
| `{title}` | URL-encoded title |

**Example Templates:**
```
# Movies
https://stream.example.com/movie/{imdb}

# TV Shows
https://stream.example.com/tv/{imdb}/{season}/{episode}

# Anime with audio selection
https://stream.example.com/anime/{anilist}/{episode}?audio={audio}
```

### Provider ID Preferences

Control which ID is used for stream lookups:

| Setting | Options | Default |
|---------|---------|---------|
| `MoviePreferredId` | IMDB, TMDB | IMDB |
| `TvShowPreferredId` | IMDB, TVDB | IMDB |
| `AnimePreferredId` | IMDB, TVDB, AniList | IMDB |

### Anime Audio Versions

| Setting | Default | Description |
|---------|---------|-------------|
| `EnableAnimeAudioVersions` | false | Show audio track selector for anime |
| `AnimeAudioTracks` | "sub,dub" | Comma-separated track options |

### Language Settings

| Setting | Options | Description |
|---------|---------|-------------|
| `LanguageMode` | Default, Override | Default uses original language from API |
| `PreferredLanguage` | ISO 639-2 code | Language code (eng, jpn, spa, fra, deu, etc.) |

### Subtitle Settings

| Setting | Default | Description |
|---------|---------|-------------|
| `EnableSubtitles` | false | Enable automatic subtitle fetching |
| `OpenSubtitlesApiKey` | - | API key from [OpenSubtitles](https://www.opensubtitles.com/consumers) |
| `SubtitleLanguages` | "en" | Comma-separated ISO 639-1 codes (e.g., "en,es,fr") |
| `MaxSubtitlesPerLanguage` | 1 | Maximum subtitles to download per language |
| `UseJellyfinOpenSubtitlesCredentials` | true | Use credentials from Jellyfin's OpenSubtitles plugin |
| `SubtitleCachePath` | /tmp/jellyfin-dynamiclibrary-subtitles | Local path for cached subtitle files |

### Persistence Settings

Enable persistence to save virtual items as real Jellyfin library items with full playback tracking.

| Setting | Default | Description |
|---------|---------|-------------|
| `EnablePersistence` | false | Enable persistent library items (.strm files) |
| `PersistentLibraryPath` | /dynamic-library | Root folder for persistent items (add as a Jellyfin library) |
| `TriggerLibraryScan` | true | Automatically scan library after creating new items |
| `CreateUnreleasedMedia` | false | Create media for unreleased content |
| `CheckForUpdatesOnView` | true | Check for new episodes when viewing persisted series |

**Setting Up Persistence:**

1. Enable `EnablePersistence` in plugin settings
2. Set `PersistentLibraryPath` to a folder (e.g., `/media/dynamic-library`)
3. Add this folder as a Jellyfin library (Movies and/or Shows)
4. When you click on a virtual item, it creates a .strm file in this folder
5. Library scan adds it as a real item with full tracking

## How It Works

```
Search Query
    |
    v
SearchActionFilter intercepts request
    |
    v
Query catalog source (Stremio addon or TVDB/TMDB)
    |
    v
Create virtual BaseItemDto objects with unique GUIDs
    |
    v
Cache items in memory
    |
    v
Return results to Jellyfin UI
    |
    v
User clicks item -> ItemLookupFilter returns cached DTO
    |
    v
(Optional) PersistenceService creates .strm files
    |
    v
User plays item -> PlaybackInfoFilter gets stream URL
    |
    v
(Optional) SubtitleFilter serves cached subtitles
```

Virtual items use deterministic GUIDs generated from a unique prefix (`jellyfin-dynamiclibrary-plugin:`) to prevent collisions with real library items.

## Remote Access (Tailscale)

Jellyfin is reached from other networks, even from abroad, through [Tailscale](https://tailscale.com), a private
encrypted network between your own and shared devices. No router port is opened, so the server stays invisible from the
internet. Everything below is needed for playback to work reliably from outside the home network.

### 1. Server Machine

| # | What | Why | How / check |
|---|---|---|---|
| 1 | Machine stays on and never sleeps | A sleeping machine cannot be reached | *Settings > System > Power*: sleep on power *Never*; on a laptop also set closing the lid to *Do nothing*. Check: `powercfg /query SCHEME_CURRENT SUB_SLEEP STANDBYIDLE` shows `0x00000000` |
| 2 | Someone is signed in after a restart | The Jellyfin tray app and Docker Desktop start only at sign-in; Windows Update restarts the machine | Sign in after each restart, or enable automatic sign-in |
| 3 | Jellyfin starts at sign-in | | Jellyfin tray: *Run at startup* (`JellyfinTray` under the `Run` registry key) |
| 4 | Docker Desktop starts at sign-in | StremHU Source runs in it; the container itself has `restart: unless-stopped` | Docker Desktop *Settings > General > Start Docker Desktop when you sign in*. Check: `docker ps` lists `stremhu-source` and `stremhu-subtitles` after a restart |
| 5 | One network, preferably a cable, with a DHCP reservation | A changing LAN IP confuses LAN clients and StremHU Source (`HOST_IP`) | Router: reserve the machine's IP for its MAC address. Remote playback no longer depends on it (see *Stream Proxy*) |
| 6 | Upload speed | Every remote viewer is served from the home connection | Measure it (for example speedtest.net). Roughly 8–10 Mbit/s per 1080p viewer with transcoding, far more for large original files |

### 2. Tailscale on the Server

1. Install Tailscale and sign in. Note the machine's `100.x.y.z` address (tray icon or `tailscale ip -4`).
2. In the [admin console](https://login.tailscale.com/admin/machines), open the machine's **⋯** menu and select
   **Disable key expiry**, otherwise the machine drops out after 180 days.
3. Tray icon **> Preferences > Run unattended**: keeps the machine connected when nobody is signed in to Windows.
4. Protect the account you sign in to Tailscale with (Google, Microsoft…) with two-step verification. Whoever controls
   it controls the network.
5. Allow Jellyfin through the Windows firewall for Tailscale addresses only. Jellyfin's own rule covers the *Public*
   profile, while the Tailscale adapter is *Private*. In an elevated PowerShell:
   ```powershell
   New-NetFirewallRule -DisplayName "Jellyfin - Tailscale" -Direction Inbound -Protocol TCP -LocalPort 8096 -RemoteAddress 100.64.0.0/10 -Action Allow
   ```

### 3. Jellyfin Settings

| Setting | Value | Without it |
|---|---|---|
| *Dashboard > Networking > Allow remote connections to this server* | On | Remote clients are refused; the log shows `RejectDueToRemoteAccessDisabled` |
| *Dashboard > Networking > LAN networks* | Leave `100.64.0.0/10` out | Tailscale clients would count as local and skip the bitrate limit |
| *Dashboard > Playback > Internet streaming bitrate limit* | About 70–80% of the upload speed | Remote playback stutters when a file's bitrate exceeds the upload |
| *Dashboard > Playback > Transcoding* | Hardware acceleration on (see *Transcoding Performance*) | Software transcoding of 1080p stutters on a laptop CPU |
| *Dashboard > Users > (user)* | Strong password; *Allow remote connections* and video/audio transcoding allowed | The user cannot sign in remotely, or a file the device cannot play does not start |
| *Dashboard > Plugins > Dynamic Library* | `AIOStreamsUrl` with the `127-0-0-1` host; this fork with the stream proxy installed | nCore titles do not start remotely |

### 4. Each Remote Viewer

1. **A Tailscale account of their own** (Google, Microsoft, Apple or GitHub sign-in). For a device you set up for someone,
   a separate account you create for it works too, so you can fix it later.
2. **Share the server with it:** admin console, the machine's **⋯** menu, **Share…**, then send the invite. The viewer
   sees only this machine, not your other devices, and the share can be revoked at any time. Inviting them as a
   member of your network instead would show them all your devices.
3. Optional: limit shared users to port 8096 with an access rule (ACL) in the admin console. By default they can reach
   every open port on the machine, for example StremHU Source's web UI on 7070.
4. **A device that runs Tailscale:** phone, Android TV / Google TV, Apple TV or a computer. Samsung (Tizen) and LG (webOS)
   TVs cannot run it, so use a Google TV device on their HDMI port. On a TV device, check after a restart that Tailscale
   reconnects by itself.
5. **The Jellyfin app** with the server address `http://100.x.y.z:8096` and their own Jellyfin user.

At home, use the LAN address instead: a client connecting through the `100.x` address counts as remote and gets the
bitrate limit.

### 5. Checking It

1. On a phone with Tailscale, switch off Wi-Fi so it uses mobile data.
2. Open `http://100.x.y.z:8096` in its browser: the Jellyfin sign-in page must load.
3. In the Jellyfin app, play a local file and an nCore title, and seek in both.
4. The Jellyfin log shows what happened:

| Log line | Meaning |
|---|---|
| `Blocking request ... RejectDueToRemoteAccessDisabled` | *Allow remote connections* is off |
| `Stream proxy: 1 source(s) handed out as "100.x.y.z:8096" URLs (login key: True)` | The client received a Jellyfin URL |
| `Stream proxy: "GET" ... from "100.x.y.z" -> 200` (or `206`) | The client is streaming through Jellyfin |
| `"<title>": DirectPlay` | The original file is played |
| `"<title>": Transcode (DirectPlayError)` | The client could not play the original and fell back to transcoding |
| `Stream proxy: the source did not answer` | Jellyfin cannot reach StremHU Source |

Nothing loads at all: check that Tailscale shows the server as connected on the client (`tailscale ping 100.x.y.z` from
the server should answer), and that the firewall rule exists.

### Playback Status

nCore streams play remotely through the stream proxy: the client receives the Jellyfin URL, fetches the stream through
it, and seeking works.

**Open issue: DirectPlay fails on Jellyfin for Android.** In two tests over mobile data (Jellyfin for Android 2.7.3 on a
Pixel 8a), the server offered DirectPlay, the phone fetched the proxied stream successfully (`200 video/x-matroska`,
requests without a `Range` header), then reported `DirectPlayError` within a few seconds, and Jellyfin switched to
transcoding:

| Film | Streams | Result |
|---|---|---|
| 101 kiskutya | MKV, H.264, AC3 (hun) ×2 | DirectPlayError → Transcode |
| 2067 – Időhurok (26.8 GB) | MKV, H.264, AC3 (hun), DTS (eng) | DirectPlayError → Transcode |

The proxy answers correctly, so the suspected cause is the phone's player failing on the AC3/DTS audio although its
device profile claims support. Not yet confirmed: the next step is to play a title with AAC audio and compare.

### Transcoding Performance

Fallback transcoding runs on the server. With hardware acceleration off (`HardwareAccelerationType` = `none`), a laptop
CPU (i5-9300HF) cannot keep up with a high-bitrate 1080p film and playback stutters. The machine has an NVIDIA GTX 1050
(no integrated GPU, so no Quick Sync):

1. Update the NVIDIA driver. The installed one (457.49, from 2020) is likely too old for the ffmpeg bundled with
   Jellyfin 10.11.
2. **Dashboard > Playback > Transcoding**: hardware acceleration *Nvidia NVENC*, hardware decoding for H264 and HEVC
   (not HEVC 10-bit, which the GTX 1050 cannot decode), hardware encoding on.
3. Check the `FFmpeg.Transcode-*.log` files in the log folder: the encoder should be `h264_nvenc`, not `libx264`.

Large remux files (around 30 Mbit/s) can also exceed the home upload speed or a mobile connection even without
transcoding. Pick a smaller version in the client, or rely on the internet bitrate limit, which applies once the
stream's codecs have been read.

## Known Limitations

- Proxied streams pass through the Jellyfin machine, so remote viewing uses its upload bandwidth (as any remote Jellyfin
  playback does)
- Jellyfin for Android falls back from DirectPlay to transcoding for proxied MKV streams with AC3/DTS audio (see
  *Remote Access*)
- When a torrent has not started within 20 seconds, the stream is offered unchecked, so the bitrate limit and codec checks
  apply only on a later attempt
- HLS (`.m3u8`) addon streams are not proxied, because their segment URLs are relative to the playlist
- Virtual items (without persistence) are ephemeral and exist only in memory cache
- Playback requires a configured stream provider (AIOStreams, Embedarr, or Direct URLs)
- Some metadata may be incomplete depending on API availability
- Episode translations may not be available for all languages in TVDB
- Android TV may have quirks with version selection (the plugin includes workarounds)

## Troubleshooting

### Version Selection Not Working on Android TV
The plugin includes workarounds for Android TV's version selection quirks. If you're still experiencing issues, try:
1. Clear the Jellyfin app cache on Android TV
2. Ensure you're on the latest plugin version

### Playback Fails Immediately
1. Check that your stream provider is correctly configured
2. For AIOStreams, verify your addon URL is valid and not expired
3. For Direct mode, ensure URL templates include all required placeholders

### Dynamic Item Does Not Start (StremHU Source)
Check the Jellyfin log (`C:\ProgramData\Jellyfin\Server\log\log_YYYYMMDD.log`):

| Log line | Cause | Fix |
|---|---|---|
| `Error fetching movie streams from AIOStreams ... (…:7070)` | Jellyfin cannot reach StremHU Source | Start the container (`docker ps`), and set `AIOStreamsUrl` to the `127-0-0-1` host |
| `AIOStreams returned no streams` | Nothing found on nCore for that IMDb ID, or the source is down | Check the source's web UI |
| `Could not read the codecs of ... ffprobe failed` | The stream did not start in time, or its host is unreachable and not a LAN address `ForServer` can redirect | Check the source; the stream still plays unchecked |
| `Stream proxy: the source did not answer` | Jellyfin cannot reach the stream URL | Check that StremHU Source runs and `AIOStreamsUrl` works |

`AIOStreamsUrl` changes take effect after a Jellyfin restart when the config file is edited directly. Saving them
from the plugin page applies them right away.

### Missing Subtitles
1. Verify OpenSubtitles API key is correct
2. Check that the language codes in `SubtitleLanguages` are valid ISO 639-1 codes
3. Subtitles may not be available for all content

### Subtitles Out of Sync
1. The log line `Subtitle hu of <item> ...` shows the frame rate the subtitle was made for, the video's, and what was done
2. `made for 0 fps` means OpenSubtitles does not know it, so the timing is left alone; a wrong value is
   noticed only if the converted subtitle would run past the end of the video (`labelled 25 fps, but ...` in the log)
3. Off by a few seconds only after seeking or resuming in a browser: look for `keyframes in the index` in the log. Until it
   appears (slow source) or without it (non-MKV files) Jellyfin announces wrong segment times. Reading goes on in the
   background, so stopping and starting again helps once the line is there
4. Subtitles embedded in the video file are not offered, because reading them means downloading the whole file first

## Support

- **Issues:** [GitHub Issues](https://github.com/pythcon/jellyfin-dynamic-library/issues)
- **Discussions:** [GitHub Discussions](https://github.com/pythcon/jellyfin-dynamic-library/discussions)

## Development

### Building Locally

```bash
dotnet build Jellyfin.Plugin.DynamicLibrary/Jellyfin.Plugin.DynamicLibrary.csproj -c Release
```

### Local Testing

```bash
python tests/integration_test.py <empty work folder>
```

The test starts the installed Jellyfin on port 8097 with its own data folder; `tests/mock_addon.py` stands in for
StremHU Catalog and the stream addon.

### Release Process

1. Update version in `Jellyfin.Plugin.DynamicLibrary/Jellyfin.Plugin.DynamicLibrary.csproj`:
   ```xml
   <Version>X.Y.Z</Version>
   <AssemblyVersion>X.Y.Z.0</AssemblyVersion>
   <FileVersion>X.Y.Z.0</FileVersion>
   ```

2. Update version in `.github/workflows/build.yaml`:
   - `meta.json` version field
   - ZIP filename (`dynamic-library-X.Y.Z.zip`)

3. Commit changes:
   ```bash
   git add -A && git commit -m "Bump version to X.Y.Z"
   ```

4. Create and push version tag:
   ```bash
   git tag vX.Y.Z && git push && git push --tags
   ```

5. GitHub Actions will automatically:
   - Build the plugin
   - Create a GitHub Release with the ZIP
   - Update `manifest.json` on gh-pages

## License

MIT - See [LICENSE](LICENSE) file for details.
