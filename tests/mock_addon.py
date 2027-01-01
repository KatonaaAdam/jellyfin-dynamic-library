"""Stand-in for StremHU Catalog: same URL layout (/api/<key>/...), catalogs only, no search, no meta.
Also a search-only addon like Cinemeta under /search/, and streams like StremHU Source under /api/<key>/stream/.

state.json next to --state controls it at runtime: {"drop": ["tt..."], "fail": false, "empty": false, "rename": {"tt...": "New name"},
"no_index": the end of the video does not arrive, "no_video": none of it does, like a slow torrent}
"""
import argparse
import json
import re
import time
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

KEY = "test-key-123"
PAGE = 3


def meta(type_, id_, name, year, **extra):
    return {"id": id_, "type": type_, "name": name, "releaseInfo": year,
            "poster": f"https://images.metahub.space/poster/small/{id_}/img", **extra}


MOVIES = [
    meta("movie", "tt0082736", "Mephisto", "1981", description="Magyar leírás: árvíztűrő tükörfúrógép."),
    meta("movie", "tt3808342", "Saul fia", "2015", imdbRating="7.4"),
    meta("movie", "tt0373981", "Kontroll", 2003, imdbRating=7.6),
    meta("movie", "tt0065067", "A tanú", "1969"),
    meta("movie", "tt5607714", "Testről és lélekről", "2017"),
    meta("movie", "tt0249241", "Werckmeister harmóniák", "2000"),
    meta("movie", "tt99999991", "Jövőbeli film", "2099"),
    meta("movie", "kitsu:1", "Nem IMDb-s", "2001"),
]
SERIES = [
    meta("series", "tt0903747", "Breaking Bad – Totál szívás", "2008–2013"),
    meta("series", "tt99999992", "Epizód nélküli sorozat", "2020-"),
]
# What the search addon finds: one title that is in the catalog, one that is not
SEARCH = {
    "saul": [meta("movie", "tt3808342", "Son of Saul", "2015")],
    "shawshank": [meta("movie", "tt0111161", "The Shawshank Redemption", "1994")],
    "breaking": [meta("series", "tt0903747", "Breaking Bad", "2008-2013")],
    "chernobyl": [meta("series", "tt7366338", "Chernobyl", "2019")],
}
STREAMED = ("tt3808342", "tt0111161", "tt0903747", "tt7366338")

CATALOGS = {
    ("movie", "magyar-filmek"): MOVIES,
    ("movie", "dijnyertes"): MOVIES[:2],
    ("series", "magyar-sorozatok"): SERIES,
}


class Handler(BaseHTTPRequestHandler):
    state_path = Path()

    def send(self, code, body):
        data = json.dumps(body, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def send_video(self, path):
        size = path.stat().st_size
        match = re.fullmatch(r"bytes=(\d+)-(\d*)", self.headers.get("Range", ""))
        start, end = (int(match[1]), min(int(match[2] or size - 1), size - 1)) if match else (0, size - 1)
        for _ in range(600):
            state = json.loads(self.state_path.read_text("utf-8") or "{}") if self.state_path.exists() else {}
            if not state.get("no_video") and not (state.get("no_index") and start > size // 2):
                break
            time.sleep(0.1)
        self.send_response(206 if match else 200)
        self.send_header("Content-Type", "video/x-matroska")
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(end - start + 1))
        if match:
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.end_headers()
        with path.open("rb") as file:
            file.seek(start)
            try:
                self.wfile.write(file.read(end - start + 1))
            except ConnectionError:
                pass

    def do_GET(self):
        state = json.loads(self.state_path.read_text("utf-8")) if self.state_path.exists() else {}
        if self.path.startswith("/subtitles/"):  # the stremhu-subtitles helper
            subtitle = {"language": "hu", "source": "ncore", "vtt": "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nárvíztűrő\n\n"}
            return self.send(200, {"pending": False, "subtitles": [dict(subtitle, language="en"), subtitle] if state.get("subtitles") else []})
        if self.path == "/search/manifest.json":
            return self.send(200, {
                "id": "mock-search", "version": "0.0.1", "name": "Mock Search", "resources": ["catalog"],
                "types": ["movie", "series"], "idPrefixes": ["tt"],
                "catalogs": [{"type": t, "id": "top", "name": "Top", "extra": [{"name": "search"}]} for t in ("movie", "series")]})
        match = re.fullmatch(r"/search/catalog/(\w+)/top/search=([^/]+)\.json", self.path)
        if match:
            query = urllib.parse.unquote(match[2]).lower()
            return self.send(200, {"metas": [m for word, found in SEARCH.items() if word in query
                                             for m in found if m["type"] == match[1]]})
        if not self.path.startswith(f"/api/{KEY}/"):
            return self.send(401, {"message": "A kulcs érvénytelen vagy nincs megadva!", "statusCode": 401})
        rest = self.path[len(f"/api/{KEY}"):]
        match = re.fullmatch(r"/stream/(?:movie|series)/(tt\d+)(?::\d+:\d+)?\.json", rest)
        if match and match[1] in STREAMED:  # StremHU Source layout
            # stale_host: like StremHU Source after the machine's LAN IP changed and HOST_IP did not
            host = "192.168.250.250" if state.get("stale_host") else "127.0.0.1"
            base = f"http://{host}:{self.server.server_port}/api/{KEY}"
            return self.send(200, {"streams": [
                {"name": "1080p", "description": "test", "url": f"{base}/video/one?playback={uuid.uuid4()}", "externalUrl": None,
                 "behaviorHints": {"notWebReady": True, "filename": "film.mkv", "bingeGroup": "mock-1"}},
                {"name": "Hiba", "description": "error row", "url": None, "externalUrl": "http://x", "behaviorHints": None}]})
        if rest.split("?")[0] == "/video/one":
            return self.send_video(self.state_path.parent / "film.mkv")
        if rest == "/manifest.json":
            skip = [{"name": "skip"}]
            return self.send(200, {
                "id": "mock", "version": "0.0.1", "name": "Mock Catalog",
                "resources": ["catalog"], "types": ["movie", "series"], "idPrefixes": ["tt"],
                "catalogs": [
                    {"type": "movie", "id": "magyar-filmek", "name": "Magyar filmek", "extra": skip},
                    {"type": "movie", "id": "dijnyertes", "name": "Díjnyertes"},
                    {"type": "series", "id": "magyar-sorozatok", "name": "Magyar sorozatok", "extra": skip},
                ]})
        match = re.fullmatch(r"/catalog/(\w+)/([\w-]+)(?:/skip=(\d+))?\.json", rest)
        if not match or (match[1], match[2]) not in CATALOGS:
            return self.send(404, {"statusCode": 404})
        start = int(match[3] or 0)
        if state.get("fail") and start > 0:
            return self.send(500, {"statusCode": 500})
        items = [] if state.get("empty") else CATALOGS[match[1], match[2]]
        items = [dict(i, name=state.get("rename", {}).get(i["id"], i["name"]))
                 for i in items if i["id"] not in state.get("drop", [])]
        return self.send(200, {"metas": items[start:start + PAGE]})


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=8098)
    parser.add_argument("--state", type=Path, required=True)
    args = parser.parse_args()
    Handler.state_path = args.state
    ThreadingHTTPServer(("127.0.0.1", args.port), Handler).serve_forever()
