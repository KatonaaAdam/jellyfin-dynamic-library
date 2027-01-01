"""Tests for stremhu-subtitles/server.py: python tests/test_subtitle_helper.py"""
import base64
import json
import sqlite3
import sys
import tempfile
import unittest
import zlib
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "stremhu-subtitles"))
import server

HU = "".join(f"{i}\r\n00:00:{i:02},500 --> 00:00:{i:02},900\r\nEz nem az, hogy már itt van, {i}\r\n\r\n" for i in range(1, 30))


def bencode(value):
    if isinstance(value, int):
        return b"i%de" % value
    if isinstance(value, list):
        return b"l" + b"".join(map(bencode, value)) + b"e"
    if isinstance(value, dict):
        return b"d" + b"".join(bencode(k) + bencode(v) for k, v in sorted(value.items())) + b"e"
    value = value.encode() if isinstance(value, str) else value
    return b"%d:%s" % (len(value), value)


class HelperTest(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        server.DATA = Path(folder.name)
        (server.DATA / "system/database").mkdir(parents=True)

    def torrent(self, files):
        """files: path -> content, or a size for a file that is not downloaded"""
        for path, content in files.items():
            if isinstance(content, bytes):
                target = server.DATA / "downloads/T" / path
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(content)
        info = {b"name": "T", b"files": [{b"length": c if isinstance(c, int) else len(c), b"path": p.split("/")} for p, c in files.items()]}
        database = sqlite3.connect(server.DATA / "system/database/app.db")
        database.execute("create table torrent_files (indexer_id, torrent_id, torrent_bytes)")
        database.execute("insert into torrent_files values ('ncore', '1', ?)", (bencode({b"info": info}),))
        database.commit()
        database.close()

    def find(self, index=0):
        data = zlib.compress(json.dumps({"indexer_id": "ncore", "torrent_id": "1", "file_index": index}).encode())
        return server.find("." + base64.urlsafe_b64encode(data).decode().rstrip("=") + ".time.signature")

    def test_right_episode(self):
        self.torrent({"A - 01.mkv": 9, "A - 01.srt": HU.encode(), "A - 011.srt": HU.encode(), "A - 02.mkv": 9})
        self.assertEqual(len(self.find(0)["subtitles"]), 1)
        self.assertEqual(self.find(3), {"subtitles": [], "pending": False})

    def test_episode_number(self):
        self.torrent({"x.S01E02.1080p.mkv": 9, "x.S01E03.mkv": 9, "Subs/y.s01e02.hun.srt": HU.encode()})
        self.assertEqual([s["language"] for s in self.find(0)["subtitles"]], ["hu"])
        self.assertEqual(self.find(1)["subtitles"], [])

    def test_old_encoding(self):
        self.torrent({"film.mkv": 9, "film.srt": HU.replace("már", "őű").encode("cp1250")})
        self.assertIn("őű", self.find()["subtitles"][0]["vtt"])
        self.assertIn("00:00:01.500 --> 00:00:01.900\nEz nem az", self.find()["subtitles"][0]["vtt"])

    def test_incomplete(self):
        data = HU.encode()
        self.torrent({"film.mkv": 9, "film.srt": data[:100] + bytes(len(data) - 100)})
        self.assertEqual(self.find(), {"subtitles": [], "pending": True})

    def test_missing(self):
        self.torrent({"film.mkv": 9, "film.srt": 500})
        self.assertEqual(self.find(), {"subtitles": [], "pending": True})

    def test_signs_only(self):
        short = HU[:HU.index("5\r\n00:00:05")].encode()
        self.torrent({"film.mkv": 9, "film.hun.srt": short, "Sub/film.hun.srt": HU.encode(), "film.hun.forced.srt": HU.encode()})
        found = self.find()["subtitles"]
        self.assertEqual([s["vtt"].count("-->") for s in found], [29])

    def test_outside_folder(self):
        (server.DATA / "secret.srt").write_bytes(HU.encode())
        self.torrent({"film.mkv": 9, "../../secret.srt": len(HU.encode())})
        self.assertEqual(self.find(), {"subtitles": [], "pending": False})

    def test_ass(self):
        line = "Dialogue: 0,0:00:0{},0:00:0{},{},,0,0,0,,{}\n"
        text = (line.format("3.00", "4.00", "Default", r"{\i1}Szia,{\i0}\Nvilág") + line.format("1.00", "1.04", "Sign", r"{\pos(1,2)}Tábla")
                + line.format("1.04", "1.08", "Sign", r"{\pos(1,2)}Tábla") + line.format("1.00", "2.00", "Sign", r"{\pos(1,2)}G")
                + line.format("1.00", "2.00", "Sign", r"{\p1}m 0 0 l 32 0{\p0}") + line.format("1.00", "2.00", "Ending Romaji", "kono sekai"))
        self.assertEqual(server.to_vtt(server.ass_cues(text))[0],
                         "WEBVTT\n\n00:00:01.000 --> 00:00:01.080\nTábla\n\n00:00:03.000 --> 00:00:04.000\nSzia,\nvilág\n\n")


if __name__ == "__main__":
    unittest.main()
