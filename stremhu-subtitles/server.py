"""Hands out the subtitle files that lie next to a video in StremHU Source's torrents, as WebVTT.

GET /subtitles/<stream token>  ->  {"subtitles": [{"language": "hu", "source": "ncore", "vtt": "WEBVTT..."}], "pending": false}

<stream token> is the last part of a StremHU Source stream URL; it names the torrent and the file. Only reads StremHU
Source's data: a subtitle is there once the video's first or last piece, which usually holds it, has been downloaded.
"pending" tells that the torrent has a subtitle that has not arrived yet.
"""
import base64
import json
import os
import re
import sqlite3
import sys
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

DATA = Path(os.environ.get("STREMHU_DATA", "/data"))
MAX_SIZE = 5 * 1024 * 1024
SUBTITLES = (".srt", ".ass", ".ssa")
VIDEOS = (".mkv", ".mp4", ".avi", ".m4v", ".ts", ".mov", ".wmv", ".webm")
LANGUAGES = {"hun": "hu", "hu": "hu", "hungarian": "hu", "magyar": "hu", "eng": "en", "en": "en", "english": "en"}
# Common words that the other language does not have
WORDS = {"hu": {"hogy", "nem", "egy", "és", "van", "ez", "azt", "csak", "még", "mit", "vagy", "igen", "ha", "már", "itt"},
         "en": {"the", "you", "and", "to", "of", "that", "is", "it", "what", "this", "for", "we", "are", "my", "have"}}


def bdecode(data, i=0):
    kind = data[i:i + 1]
    if kind == b"i":
        end = data.index(b"e", i)
        return int(data[i + 1:end]), end + 1
    if kind in (b"l", b"d"):
        items, i = [], i + 1
        while data[i:i + 1] != b"e":
            item, i = bdecode(data, i)
            items.append(item)
        return (items if kind == b"l" else dict(zip(items[::2], items[1::2]))), i + 1
    colon = data.index(b":", i)
    start, size = colon + 1, int(data[i:colon])
    return data[start:start + size], start + size


def torrent_files(torrent):
    """Returns (path relative to the downloads folder, size) in torrent order, so positions equal StremHU's file index."""
    info = bdecode(torrent)[0][b"info"]
    name = (info.get(b"name.utf-8") or info[b"name"]).decode("utf-8", "replace")
    if b"files" not in info:
        return [(name, info[b"length"])]
    return [("/".join([name, *(p.decode("utf-8", "replace") for p in f.get(b"path.utf-8") or f[b"path"])]), f[b"length"])
            for f in info[b"files"]]


def stem(path):
    return os.path.splitext(path.rsplit("/", 1)[-1])[0].lower()


def episode(name):
    match = re.search(r"s(\d{1,2})[ ._-]?e(\d{1,3})(?!\d)", name)
    return match and (int(match[1]), int(match[2]))


def matching(files, index):
    """The subtitles of one video: same name, same episode number, or any when it is the only video."""
    video = stem(files[index][0])
    subtitles = [f for f in files if f[0].lower().endswith(SUBTITLES) and 0 < f[1] <= MAX_SIZE]
    named = [f for f in subtitles if re.match(re.escape(video) + r"(?![a-z0-9])", stem(f[0]))]
    if named:
        return named
    videos = [f for f in files if f[0].lower().endswith(VIDEOS) and "sample" not in f[0].lower()]
    if len(videos) == 1:
        return subtitles
    return [f for f in subtitles if episode(video) and episode(stem(f[0])) == episode(video)]


def read_text(path, size):
    """The text of a completely downloaded file, or None. Missing pieces are zeros in the file."""
    try:
        data = path.read_bytes()
    except OSError:
        return None
    if len(data) != size:
        return None
    if data[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return None if b"\0\0\0\0" in data else data.decode("utf-16", "replace")
    if b"\0" in data:
        return None
    try:
        return data.decode("utf-8-sig")
    except UnicodeDecodeError:
        return data.decode("cp1250", "replace")


def clock(text):
    hours, minutes, seconds = text.replace(",", ".").split(":")
    return round((int(hours) * 3600 + int(minutes) * 60 + float(seconds)) * 1000)


def srt_cues(text):
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    time = r"(\d+:\d\d:\d\d[,.]\d+)"
    for match in re.finditer(time + r"[ \t]*-->[ \t]*" + time + r"[^\n]*\n(.*?)(?=\n[ \t]*\n|\n\d+[ \t]*\n\d+:\d\d:\d\d|\Z)", text, re.S):
        yield clock(match[1]), clock(match[2]), re.sub(r"\{\\[^}]*\}", "", match[3]).replace("\\N", "\n")


def ass_cues(text):
    """The spoken lines and readable signs. Drawings, letters placed one by one and sung Japanese are left out."""
    for line in text.splitlines():
        if not line.startswith("Dialogue:"):
            continue
        fields = line[9:].split(",", 9)
        if len(fields) < 10 or re.search(r"romaji|kanji|karaoke|\bjp\b", fields[3], re.I) or re.search(r"\\p[1-9]", fields[9]):
            continue
        plain = re.sub(r"\{[^}]*\}", "", fields[9]).replace("\\N", "\n").replace("\\n", "\n").replace("\\h", " ").strip()
        placed = re.search(r"\\(pos|move)\(", fields[9])
        if re.search(r"\w", plain) and not re.fullmatch(r"[\W_]+", plain) and not (placed and len(plain) < 3):
            yield clock(fields[1].strip()), clock(fields[2].strip()), plain


def to_vtt(cues):
    """Sorts the cues and joins repeated ones: animated signs consist of one cue per video frame."""
    joined, last = [], {}
    for start, end, text in sorted(cues, key=lambda c: (c[0], c[1])):
        text = re.sub(r"\n\s*\n", "\n", text.strip())
        if not text or end <= start:
            continue
        previous = last.get(text)
        if previous is not None and start <= previous[1] + 100:
            previous[1] = max(previous[1], end)
            continue
        last[text] = cue = [start, end, text]
        joined.append(cue)

    def stamp(ms):
        return f"{ms // 3600000:02}:{ms // 60000 % 60:02}:{ms // 1000 % 60:02}.{ms % 1000:03}"

    return "WEBVTT\n\n" + "".join(f"{stamp(s)} --> {stamp(e)}\n{t.replace('-->', '->')}\n\n" for s, e, t in joined), len(joined)


def language(path, video, text):
    for tag in reversed(re.split(r"[^a-z]+", stem(path).removeprefix(stem(video)))):
        if tag in LANGUAGES:
            return LANGUAGES[tag]
    words = re.findall(r"\w+", re.sub(r"\{[^}]*\}", " ", text).lower())
    counts = {code: sum(word in known for word in words) for code, known in WORDS.items()}
    best, other = sorted(counts, key=counts.get, reverse=True)
    return best if counts[best] >= 5 and counts[best] > 3 * counts[other] else None


def find(token):
    payload = token.removeprefix(".").split(".")[0]
    data = base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4))
    info = json.loads(zlib.decompressobj().decompress(data, 65536) if token.startswith(".") else data)
    database = sqlite3.connect(f"file:{DATA}/system/database/app.db?mode=ro", uri=True, timeout=5)
    try:
        row = database.execute("select torrent_bytes from torrent_files where indexer_id = ? and torrent_id = ?",
                               (str(info["indexer_id"]), str(info["torrent_id"]))).fetchone()
    finally:
        database.close()
    if not row:
        return {"subtitles": [], "pending": False}
    files, index = torrent_files(row[0]), int(info["file_index"])
    if not 0 <= index < len(files):
        raise ValueError("no such file")

    root = (DATA / "downloads").resolve()
    found, pending = [], False
    for path, size in matching(files, index):
        target = (root / path).resolve()
        if not target.is_relative_to(root) or re.search(r"forced|kenyszer|kényszer", path.rsplit("/", 1)[-1], re.I):
            continue
        text = read_text(target, size)
        if text is None:
            pending = True
            continue
        vtt, count = to_vtt(srt_cues(text) if path.lower().endswith(".srt") else ass_cues(text))
        if count:
            found.append((count, {"language": language(path, files[index][0], text), "source": info["indexer_id"], "vtt": vtt}))
    # A second, much shorter file in the same language only translates signs for the dubbed version
    most = {}
    for count, subtitle in found:
        most[subtitle["language"]] = max(most.get(subtitle["language"], 0), count)
    kept = [(c, s) for c, s in found if c * 4 >= most[s["language"]]]
    return {"subtitles": [s for _, s in sorted(kept, key=lambda f: -f[0])], "pending": pending}


class Handler(BaseHTTPRequestHandler):
    timeout = 30

    def do_GET(self):
        match = re.fullmatch(r"/subtitles/([\w.-]{1,4096})", self.path)
        if self.path == "/health":
            self.reply(200, {"ok": (DATA / "system/database/app.db").exists()})
        elif not match:
            self.reply(404, {"error": "not found"})
        else:
            try:
                self.reply(200, find(match[1]))
            except (ValueError, KeyError, TypeError, zlib.error) as error:
                self.reply(400, {"error": f"bad token: {type(error).__name__}"})
            except (sqlite3.Error, OSError) as error:
                print(f"cannot read StremHU Source's data: {error}", file=sys.stderr, flush=True)
                self.reply(503, {"error": "data not available"})

    def reply(self, status, body):
        data = json.dumps(body, ensure_ascii=False).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    ThreadingHTTPServer(("0.0.0.0", 7071), Handler).serve_forever()
