"""End-to-end test: runs the Jellyfin 10.11 binary (JELLYFIN_SERVER or the installed one) on its own port and data folder.

    dotnet build Jellyfin.Plugin.DynamicLibrary -c Release
    python tests/integration_test.py <empty work folder> [--keep]

The regular Jellyfin server and its data are not touched. Needs internet (Cinemeta, TMDB, posters).
"""
import json
import os
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

REPO = Path(__file__).resolve().parent.parent
SERVER = Path(os.environ.get("JELLYFIN_SERVER", r"C:\Program Files\Jellyfin\Server"))
DLL = REPO / "Jellyfin.Plugin.DynamicLibrary/bin/Release/net9.0/Jellyfin.Plugin.DynamicLibrary.dll"
BASE = "http://127.0.0.1:8097"
PLUGIN = "bc6b8d94-3800-4ab9-8f61-cf26ca1ab98c"
KEY = "test-key-123"
work = Path(sys.argv[1]).resolve()
token = ""
failures = 0


def call(path, body=None, method=None, raw=False):
    auth = 'MediaBrowser Client="test", Device="test", DeviceId="test", Version="1"' + (f', Token="{token}"' if token else "")
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(BASE + path, data, {"Authorization": auth, "Content-Type": "application/json"},
                                     method=method or ("GET" if body is None else "POST"))
    with urllib.request.urlopen(request, timeout=60) as response:
        content = response.read()
        return content if raw else (json.loads(content) if content else None)


def fetch(url, byte_range=None):
    """Plain GET like a video player: no login header. Returns the status, the body and the final URL after redirects."""
    request = urllib.request.Request(url, headers={"Range": byte_range} if byte_range else {})
    try:
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.status, response.read(), response.geturl()
    except urllib.error.HTTPError as error:
        return error.code, b"", url


def check(name, ok, detail=""):
    global failures
    failures += not ok
    print(("PASS " if ok else "FAIL ") + name + (f"  -> {detail}" if detail != "" else ""), flush=True)


def wait(condition, seconds, what):
    end = time.time() + seconds
    while time.time() < end:
        try:
            result = condition()
            if result:
                return result
        except (OSError, KeyError, TypeError, ValueError):  # 10.11 answers differently while starting
            pass
        time.sleep(1)
    raise TimeoutError(what)


def task(key):
    return next(t for t in call("/ScheduledTasks") if t["Key"] == key)


def run_sync():
    before = (task("DynamicLibraryCatalogSync").get("LastExecutionResult") or {}).get("EndTimeUtc")
    call(f"/ScheduledTasks/Running/{task('DynamicLibraryCatalogSync')['Id']}", method="POST")

    def finished():
        result = task("DynamicLibraryCatalogSync").get("LastExecutionResult") or {}
        return result if result.get("EndTimeUtc") not in (None, before) else None

    result = wait(finished, 180, "sync")
    time.sleep(3)
    wait(lambda: task("RefreshLibrary")["State"] == "Idle", 300, "library scan")
    return result["Status"]


def items(kind, **query):
    query = {"IncludeItemTypes": kind, "Recursive": "true", "Fields": "Overview,ProviderIds,Tags,Path,Genres", **query}
    return call(f"/Items?userId={user}&" + urllib.parse.urlencode(query))["Items"]


def set_state(**state):
    (work / "state.json").write_text(json.dumps(state), "utf-8")


def ffmpeg(tool, *args):
    return subprocess.run([SERVER / f"{tool}.exe", "-v", "error", *map(str, args)], capture_output=True, check=True).stdout


def profile(audio):
    """A browser-like device profile that can play MKV with the given audio codecs."""
    return {"MaxStreamingBitrate": 120_000_000,
            "DirectPlayProfiles": [{"Container": "mkv,mp4", "Type": "Video", "VideoCodec": "h264", "AudioCodec": audio}],
            "TranscodingProfiles": [{"Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac", "Protocol": "hls",
                                     "Context": "Streaming", "MaxAudioChannels": "2", "MinSegments": 1}],
            "CodecProfiles": [], "SubtitleProfiles": [{"Format": "vtt", "Method": "External"}], "ContainerProfiles": []}


def play(item, audio, **extra):
    return call(f"/Items/{item}/PlaybackInfo?userId={user}",
                {"UserId": user, "DeviceProfile": profile(audio), "MaxStreamingBitrate": 120_000_000, **extra})["MediaSources"][0]


def first_segment(url):
    """Follows the playlists like a player and returns the codecs, length and language-marking tone of the first segment."""
    for _ in range(3):
        body = call(url, raw=True)
        if not body.startswith(b"#EXTM3U"):
            break
        url = urllib.parse.urljoin(url, next(l for l in body.decode().splitlines() if l and not l.startswith("#")))
    path = work / "segment.ts"
    path.write_bytes(body)
    codecs = ffmpeg("ffprobe", "-show_entries", "stream=codec_name", "-of", "csv=p=0", path).decode().split()
    pcm = memoryview(ffmpeg("ffmpeg", "-i", path, "-map", "0:a:0", "-ac", "1", "-ar", "8000", "-t", "1", "-f", "s16le", "-")).cast("h")
    crossings = sum((a < 0) != (b < 0) for a, b in zip(pcm, pcm[1:]))
    return sorted(set(codecs)), round(crossings / 2 / (len(pcm) / 8000), -2)


if work.exists() and any(work.iterdir()):
    sys.exit(f"{work} is not empty")
library = work / "library"
for folder in ("config", "library/movies", "library/tv", "data/plugins/DynamicLibrary"):
    (work / folder).mkdir(parents=True)
shutil.copy(DLL, work / "data/plugins/DynamicLibrary")
(work / "config/network.xml").write_text(
    '<?xml version="1.0" encoding="utf-8"?><NetworkConfiguration><InternalHttpPort>8097</InternalHttpPort>'
    "<PublicHttpPort>8097</PublicHttpPort><AutoDiscovery>false</AutoDiscovery>"
    "<LocalNetworkAddresses><string>127.0.0.1</string></LocalNetworkAddresses></NetworkConfiguration>", "utf-8")

log = open(work / "server.log", "w", encoding="utf-8")
processes = [
    subprocess.Popen([sys.executable, REPO / "tests/mock_addon.py", "--state", work / "state.json"]),
    subprocess.Popen([SERVER / "jellyfin.exe", "--datadir", work / "data", "--configdir", work / "config",
                      "--cachedir", work / "cache", "--logdir", work / "log", "--webdir", SERVER / "jellyfin-web",
                      "--ffmpeg", SERVER / "ffmpeg.exe"], stdout=log, stderr=log),
]
try:
    wait(lambda: call("/System/Info/Public")["Version"], 120, "server start")
    wait(lambda: call("/Startup/User"), 60, "wizard")
    call("/Startup/Configuration", {"UICulture": "hu", "MetadataCountryCode": "HU", "PreferredMetadataLanguage": "hu"})
    call("/Startup/User", {"Name": "test", "Password": "test"})
    call("/Startup/Complete", method="POST")
    login = call("/Users/AuthenticateByName", {"Username": "test", "Pw": "test"})
    token, user = login["AccessToken"], login["User"]["Id"]

    plugin = next((p for p in call("/Plugins") if p["Name"] == "Dynamic Library"), {})
    check("plugin is active in Jellyfin " + call("/System/Info")["Version"], plugin.get("Status") == "Active", plugin.get("Version"))
    page = call("/web/ConfigurationPage?name=Dynamic%20Library", raw=True).decode()
    check("settings page has the sync option", "chkEnableCatalogSync" in page)
    triggers = task("DynamicLibraryCatalogSync")["Triggers"]
    check("sync is scheduled every 6 hours", [t.get("IntervalTicks") for t in triggers] == [6 * 36_000_000_000])

    for name, kind, sub in (("StremHU filmek", "movies", "movies"), ("StremHU sorozatok", "tvshows", "tv")):
        query = urllib.parse.urlencode({"name": name, "collectionType": kind, "refreshLibrary": "false"})
        call(f"/Library/VirtualFolders?{query}", {"LibraryOptions": {
            "PreferredMetadataLanguage": "hu", "MetadataCountryCode": "HU", "PathInfos": [{"Path": str(library / sub)}]}})

    config = call(f"/Plugins/{PLUGIN}/Configuration")
    check("search addon defaults to Cinemeta", config.get("StremioSearchUrl") == "https://v3-cinemeta.strem.io", config.get("StremioSearchUrl"))
    config.update(StremioCatalogUrl=f"http://127.0.0.1:8098/api/{KEY}/manifest.json", EnableCatalogSync=True,
                  PersistentLibraryPath=str(library), StreamProvider="None",
                  StremioSearchUrl="http://127.0.0.1:8098/search/manifest.json")
    call(f"/Plugins/{PLUGIN}/Configuration", config)

    check("first sync completes", run_sync() == "Completed")
    movies = {m["ProviderIds"].get("Imdb"): m for m in items("Movie")}
    check("all pages read; unreleased and non-IMDb titles left out", len(movies) == 6, sorted(m["Name"] for m in movies.values()))
    check("addon titles are used", movies["tt3808342"]["Name"] == "Saul fia")
    check("addon description is used", "árvíztűrő" in movies["tt0082736"].get("Overview", ""))
    check("missing description filled by TMDB", bool(movies["tt3808342"].get("Overview")), movies["tt3808342"].get("Overview", "")[:90])
    check("numeric year and rating are read", movies["tt0373981"].get("ProductionYear") == 2003 and movies["tt0373981"].get("CommunityRating") == 7.6,
          (movies["tt0373981"].get("ProductionYear"), movies["tt0373981"].get("CommunityRating")))
    check("catalog names become tags", set(movies["tt0082736"]["Tags"]) >= {"Magyar filmek", "Díjnyertes"}, movies["tt0082736"]["Tags"])
    series = {s["ProviderIds"].get("Imdb"): s for s in items("Series")}
    check("both series listed", len(series) == 2, [s["Name"] for s in series.values()])
    check("year range with en dash is read", series["tt0903747"].get("ProductionYear") == 2008, series["tt0903747"].get("ProductionYear"))
    episodes = items("Episode", Limit=200)
    check("series has episodes", len(episodes) == 62, len(episodes))
    posters = {i["Name"]: len(call(f"/Items/{i['Id']}/Images/Primary", raw=True)) if i["ImageTags"].get("Primary") else 0
               for i in [*movies.values(), series["tt0903747"]]}
    check("posters are served", all(size > 1000 for size in posters.values()), posters)
    found = [i["Name"] for i in items("Movie", searchTerm="saul")]
    check("search finds a title exactly once", found == ["Saul fia"], found)
    check("search for a missing title does not fail", items("Movie,Series", searchTerm="zzzz") == [])
    outside = items("Movie", searchTerm="shawshank")
    check("search finds a title that is not in the catalog", [i["Name"] for i in outside] == ["The Shawshank Redemption"],
          [i["Name"] for i in outside])
    playback = call(f"/Items/{movies['tt3808342']['Id']}/PlaybackInfo?userId={user}", {})
    print("INFO playback without stream provider:", json.dumps(playback)[:300])

    # Film like the ones on nCore: a subtitle before the audio tracks, AC3 default audio. Each track has its own tone.
    (work / "sub.srt").write_text("1\n00:00:01,000 --> 00:00:02,000\nhello\n", "utf-8")
    ffmpeg("ffmpeg", "-f", "lavfi", "-i", "testsrc=size=640x360:rate=24:duration=40", "-i", work / "sub.srt",
           "-f", "lavfi", "-i", "sine=frequency=400:duration=40", "-f", "lavfi", "-i", "sine=frequency=1500:duration=40",
           "-map", "0:v", "-map", "1:s", "-map", "2:a", "-map", "3:a", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
           "-g", "250", "-sc_threshold", "0", "-c:s", "srt", "-c:a", "ac3", "-ac", "2", "-metadata:s:a:0", "language=hun", "-metadata:s:a:1", "language=eng",
           "-disposition:a:0", "default", "-disposition:a:1", "0", work / "film.mkv")
    config = call(f"/Plugins/{PLUGIN}/Configuration")
    config.update(StreamProvider="AIOStreams", TorrentSubtitlesUrl="http://127.0.0.1:9", AIOStreamsUrl=f"http://127.0.0.1:8098/api/{KEY}/manifest.json")
    call(f"/Plugins/{PLUGIN}/Configuration", config)
    film = movies["tt3808342"]["Id"]
    version = call(f"/Users/{user}/Items/{film}")["MediaSources"]
    check("details page lists the playable version only", len(version) == 1, [v["Name"] for v in version])
    source = play(film, "aac", MediaSourceId=version[0]["Id"], AudioStreamIndex=1)
    audio = [(s["Index"], s["Codec"], s.get("Language")) for s in source["MediaStreams"] if s["Type"] == "Audio"]
    check("real audio tracks are reported", audio == [(2, "ac3", "hun"), (3, "ac3", "eng")], audio)
    check("real length is reported", 39 < source["RunTimeTicks"] / 1e7 < 41, source["RunTimeTicks"] / 1e7)
    check("AC3 is converted for a player without AC3", not source["SupportsDirectPlay"] and bool(source.get("TranscodingUrl")))
    result = first_segment(source["TranscodingUrl"])
    check("player receives H.264 with the Hungarian track as AAC", result == (["aac", "h264"], 400), result)
    # Resuming: a segment must start at the time the playlist announces, or the player's clock and the subtitles are off
    url = urllib.parse.urljoin(source["TranscodingUrl"], next(
        l for l in call(source["TranscodingUrl"], raw=True).decode().splitlines() if l and not l.startswith("#")))
    lines = call(url, raw=True).decode().splitlines()
    lengths = [float(l[8:].split(",")[0]) for l in lines if l.startswith("#EXTINF:")]
    check("playlist follows the keyframes of the film", [round(l, 1) for l in lengths[:3]] == [10.4, 10.4, 10.4], lengths)

    def start(segment):
        (work / "part.ts").write_bytes(call(urllib.parse.urljoin(url, [l for l in lines if l and not l.startswith("#")][segment]), raw=True))
        return float(ffmpeg("ffprobe", "-select_streams", "v", "-show_entries", "stream=start_time", "-of", "csv=p=0",
                            work / "part.ts").decode().split()[0].strip(","))

    resumed = start(2) - start(0)
    check("a resumed film starts at the announced time", abs(resumed - sum(lengths[:2])) < 0.1, (resumed, sum(lengths[:2])))
    english = play(film, "aac", MediaSourceId=version[0]["Id"], AudioStreamIndex=3)
    result = first_segment(english["TranscodingUrl"])
    check("switching to the English track works", result == (["aac", "h264"], 1500), result)
    direct = play(film, "aac,ac3", MediaSourceId=version[0]["Id"])
    check("a player with AC3 still gets the original", direct["SupportsDirectPlay"] and not direct.get("TranscodingUrl"))
    # Clients get a Jellyfin URL, so they need to reach only Jellyfin (LAN or Tailscale) and never see the addon key
    path, original = direct.get("Path") or "", (work / "film.mkv").read_bytes()
    check("player gets a Jellyfin URL without the addon key", path.startswith(BASE + "/DynamicLibrary/Play/") and KEY not in path, path)
    check("the stream needs a login", fetch(path.split("?")[0])[0] == 401)
    status, body, final = fetch(path, "bytes=100-199")
    check("the stream plays through Jellyfin and can seek", (status, body, final) == (206, original[100:200], path), (status, len(body), final))
    stream = f"{BASE}/Videos/{film}/stream?static=true&mediaSourceId={direct['Id']}&ApiKey={token}"
    status, body, final = fetch(stream, "bytes=0-99")
    check("the stream endpoint serves the film instead of redirecting to the addon", (status, body, final) == (206, original[:100], stream),
          (status, len(body), final))
    # A subtitle timed for the 25 fps release of a film drifts minutes away on a 24 fps copy unless it is converted
    subtitles = work / "subtitles"
    subtitles.mkdir()
    config = call(f"/Plugins/{PLUGIN}/Configuration")
    call(f"/Plugins/{PLUGIN}/Configuration", {**config, "SubtitleCachePath": str(subtitles)})
    cue = "WEBVTT\n\nNOTE fps=25\n\n1\n01:36:00.000 --> 01:36:02.400\nAt 00:00:10.000\n"
    (subtitles / f"{uuid.UUID(film)}_hu.vtt").write_text(cue, "utf-8", newline="\n")

    def subtitle(suffix):
        return call(f"/DynamicLibrary/Subtitles/{film}/hu.{suffix}", raw=True).decode()

    text = subtitle("vtt?fps=24")
    check("25 fps subtitle is converted for a 24 fps video", "01:40:00.000 --> 01:40:02.500\nAt 00:00:10.000" in text, text)
    event = json.loads(subtitle("js?fps=23.976025"))["TrackEvents"][0]
    check("the web player's format is converted too", abs(event["StartPositionTicks"] / 1e7 - 5760 * 25 / 23.976) < 0.1, event)
    check("subtitle stays as it is for a 25 fps video and for an unknown frame rate",
          all("01:36:00.000 --> 01:36:02.400" in subtitle(s) for s in ("vtt?fps=25", "vtt?fps=30", "vtt")))
    check("25 fps subtitle is converted when it fits the video's length", "01:40:00.000 -->" in subtitle("vtt?fps=24&length=6010"))
    check("subtitle wrongly labelled 25 fps stays as it is", "01:36:00.000 -->" in subtitle("vtt?fps=24&length=5900"))
    check("playing without choosing a version works", bool(play(film, "aac").get("TranscodingUrl")))
    episode = next(e for e in items("Episode", Limit=200) if e.get("ParentIndexNumber") == 1 and e.get("IndexNumber") == 1)
    # Most synced episodes on a real server have no air date
    dto = call(f"/Users/{user}/Items/{episode['Id']}")
    call(f"/Items/{episode['Id']}", {**dto, "PremiereDate": None})
    check("episode air date removed", not call(f"/Users/{user}/Items/{episode['Id']}").get("PremiereDate"))
    check("synced episode without air date plays from the source", bool(play(episode["Id"], "aac").get("TranscodingUrl")))
    # Subtitles released with the video; the helper is not running at first
    def subtitles_of(source):
        return [s for s in source["MediaStreams"] if s["Type"] == "Subtitle"]

    check("playback works without the subtitle helper", subtitles_of(play(film, "aac")) == [])
    config = call(f"/Plugins/{PLUGIN}/Configuration")
    call(f"/Plugins/{PLUGIN}/Configuration", {**config, "TorrentSubtitlesUrl": "http://127.0.0.1:8098", "SubtitleLanguages": "hu"})
    check("a torrent without subtitles adds none", subtitles_of(play(film, "aac")) == [])
    set_state(subtitles=True)
    source = play(film, "aac")
    found = subtitles_of(source)
    check("the torrent's subtitle is offered in the chosen language only", [(s["Language"], s.get("Title")) for s in found] == [("hu", "Magyar (nCore)")], found)
    link = found[0]["DeliveryUrl"].lstrip("/").replace(".vtt", ".js")
    event = json.loads(call("/" + link, raw=True))["TrackEvents"][0]
    check("its times and letters are untouched", (event["StartPositionTicks"], event["Text"]) == (10_000_000, "árvíztűrő"), (link, event))
    check("it is not turned on for a film with Hungarian sound", source.get("DefaultSubtitleStreamIndex") != found[0]["Index"])
    source = play(film, "aac", MediaSourceId=source["Id"], AudioStreamIndex=3)
    check("it is turned on for a film with English sound", source.get("DefaultSubtitleStreamIndex") == subtitles_of(source)[0]["Index"],
          (source.get("DefaultAudioStreamIndex"), source.get("DefaultSubtitleStreamIndex")))
    set_state()
    # A slow torrent delivers the index, at the end of the file, long after the start
    season = {e["IndexNumber"]: e["Id"] for e in items("Episode", Limit=200) if e.get("ParentIndexNumber") == 1}

    def versions(item):
        return call(f"/Users/{user}/Items/{item}")["MediaSources"]

    def segment_lengths(source):
        master = source["TranscodingUrl"]
        media = urllib.parse.urljoin(master, next(l for l in call(master, raw=True).decode().splitlines() if l and not l.startswith("#")))
        return [round(float(l[8:].split(",")[0]), 1) for l in call(media, raw=True).decode().splitlines() if l.startswith("#EXTINF:")]

    set_state(no_index=True)
    chosen, began = versions(season[4])[0]["Id"], time.time()
    source = play(season[4], "aac", MediaSourceId=chosen)
    check("an episode starts without waiting long for a late index", bool(source.get("TranscodingUrl")) and time.time() - began < 20, round(time.time() - began, 1))
    check("without the index the segment lengths are a guess", segment_lengths(source)[0] != 10.4, segment_lengths(source)[:3])
    set_state()
    time.sleep(3)
    check("starting the same version again uses the index that came late", segment_lengths(play(season[4], "aac", MediaSourceId=chosen))[:2] == [10.4, 10.4])
    fresh = versions(season[4])[0]["Id"]
    check("the addon gives the same file a new id", fresh != chosen)
    set_state(no_video=True)
    began = time.time()
    source = play(season[4], "aac", MediaSourceId=fresh)
    check("the same file under a new id is recognised", segment_lengths(source)[:2] == [10.4, 10.4] and time.time() - began < 5, round(time.time() - began, 1))
    # The next episode is fetched while the current one plays, but not before that is completely read
    set_state()
    current = versions(season[1])[0]["Id"]
    info = call(f"/Items/{season[1]}/PlaybackInfo?userId={user}", {"UserId": user, "DeviceProfile": profile("aac"), "MediaSourceId": current})
    first_segment(info["MediaSources"][0]["TranscodingUrl"])
    report = {"ItemId": season[1], "MediaSourceId": current, "PlaySessionId": info["PlaySessionId"], "PlayMethod": "Transcode", "CanSeek": True}

    def server_log():
        return (work / "server.log").read_text("utf-8", "replace")

    call("/Sessions/Playing", {**report, "PositionTicks": 0})
    time.sleep(3)
    call("/Sessions/Playing/Progress", {**report, "PositionTicks": 10_000_000})
    time.sleep(2)
    check("the next episode is not fetched right at the start", "Preloading" not in server_log())
    for _ in range(3):
        call("/Sessions/Playing/Progress", {**report, "PositionTicks": 200_000_000})
    wait(lambda: "ready to start" in server_log(), 30, "preload")
    check("the next episode is fetched once", server_log().count("Preloading the start of") == 1)
    set_state(no_video=True)
    began = time.time()
    source = play(season[2], "aac", MediaSourceId=versions(season[2])[0]["Id"])
    check("the next episode is ready although the source is stuck", segment_lengths(source)[:2] == [10.4, 10.4] and time.time() - began < 5, round(time.time() - began, 1))
    audio = [(s["Index"], s["Codec"]) for s in source["MediaStreams"] if s["Type"] == "Audio"]
    check("its audio tracks and default are right", audio == [(2, "ac3"), (3, "ac3")] and source["DefaultAudioStreamIndex"] == 2, (audio, source["DefaultAudioStreamIndex"]))
    call("/Sessions/Playing/Stopped", {**report, "PositionTicks": 200_000_000})
    set_state()
    # Titles opened from search become library items, so they get the codec check and audio conversion
    twin = [i["Name"] for i in items("Series", searchTerm="breaking")]
    check("search shows the library series found by its English title", twin == ["Breaking Bad – Totál szívás"], twin)
    if outside:
        details = call(f"/Users/{user}/Items/{outside[0]['Id']}")
        check("movie opened from search is added to the library",
              details.get("Id") != outside[0]["Id"] and str(library / "movies") in (details.get("Path") or ""), details.get("Path"))
        again = call(f"/Users/{user}/Items/{outside[0]['Id']}")
        check("opening it again gives the same library item", again.get("Id") == details.get("Id"))
        check("movie from search is listed in the library", details.get("Id") in [m["Id"] for m in items("Movie")])
        check("searching again finds the library movie", [m["Id"] for m in items("Movie", searchTerm="shawshank")] == [details.get("Id")],
              [(m["Name"], m["Id"]) for m in items("Movie", searchTerm="shawshank")])
        source = play(details["Id"], "aac")
        check("movie from search gets AC3 converted", not source["SupportsDirectPlay"] and bool(source.get("TranscodingUrl")),
              {k: source.get(k) for k in ("Container", "SupportsDirectPlay", "TranscodingUrl")})
        check("search result id plays through the library item", bool(play(outside[0]["Id"], "aac").get("TranscodingUrl")))
    set_state(stale_host=True)
    found = items("Series", searchTerm="chernobyl")
    check("search finds a series that is not in the catalog", [i["Name"] for i in found] == ["Chernobyl"], [i["Name"] for i in found])
    if found:
        show = call(f"/Users/{user}/Items/{found[0]['Id']}")
        check("series opened from search is added to the library",
              show.get("Type") == "Series" and str(library / "tv") in (show.get("Path") or ""), show.get("Path"))
        check("series from search is listed in the library", show.get("Id") in [x["Id"] for x in items("Series")])
        parts = call(f"/Shows/{show['Id']}/Episodes?userId={user}")["Items"]
        check("its episodes are in the library", len(parts) == 5, len(parts))
        if parts:
            check("its first episode plays with conversion, though the stream URLs name an outdated LAN IP",
                  bool(play(parts[0]["Id"], "aac").get("TranscodingUrl")))
            direct = play(parts[0]["Id"], "aac,ac3")
            status, body, _ = fetch(direct.get("Path") or "", "bytes=0-99")
            check("direct play also works with the outdated LAN IP", (status, body) == (206, original[:100]), (status, direct.get("Path")))
    set_state()

    counts = len(items("Movie")), len(items("Series"))
    stamp = {f: f.stat().st_mtime_ns for f in library.rglob("*") if f.suffix in (".nfo", ".strm")}
    check("second sync completes", run_sync() == "Completed")
    check("second sync rewrites nothing", stamp == {f: f.stat().st_mtime_ns for f in library.rglob("*") if f.suffix in (".nfo", ".strm")})

    set_state(fail=True)
    check("addon error marks the task as failed", run_sync() == "Failed")
    set_state(empty=True)
    run_sync()
    check("nothing is removed on error or empty answer", (len(items("Movie")), len(items("Series"))) == counts, counts)

    keep = next(library.glob("movies/Kontroll*"))
    (keep / "own.mkv.txt").write_text("user file")
    set_state(drop=["tt0065067", "tt0373981"], rename={"tt3808342": "Saul fia (új cím)"})
    check("sync after changes completes", run_sync() == "Completed")
    names = sorted(m["Name"] for m in items("Movie"))
    check("removed title disappears", "A tanú" not in names, names)
    check("renamed title is updated", "Saul fia (új cím)" in names and len(list(library.glob("movies/Saul*"))) == 1)
    check("folder with user files is kept", (keep / "own.mkv.txt").exists())
    check("titles added from search survive the sync", len(list(library.glob("movies/The Shawshank*"))) == 1
          and len(list(library.glob("tv/Chernobyl*"))) == 1)

    logs = "".join(f.read_text("utf-8", "replace") for f in (work / "log").glob("*.log")) + (work / "server.log").read_text("utf-8", "replace")
    check("addon key is not logged", KEY not in logs)
    print("\n".join(line for line in logs.splitlines() if "[ERR]" in line)[:3000])
    print("FAILURES:", failures)
    if "--keep" in sys.argv:
        print(f"Running at {BASE} (test/test). Create {work / 'stop'} to end.", flush=True)
        while not (work / "stop").exists():
            time.sleep(1)
finally:
    for process in processes:
        process.terminate()
        process.wait()
sys.exit(1 if failures else 0)
