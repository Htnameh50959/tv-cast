"""The stream for a Chromecast, made by the real pipeline and read as its player reads it."""
import json
import re
import subprocess
import time
import urllib.error
import urllib.request

import pytest

import hls
import netcast

quiet = lambda _text: None  # noqa: E731


def get(url, method="GET"):
    with urllib.request.urlopen(urllib.request.Request(url, method=method), timeout=15) as r:
        return r.read(), r.headers


def streams(piece, tmp_path):
    path = tmp_path / "piece.ts"
    path.write_bytes(piece)
    out = subprocess.run(["ffprobe", "-v", "error", "-count_frames", "-show_streams", "-of", "json", path],
                         capture_output=True, text=True, check=True)
    assert not out.stderr, out.stderr
    return {s["codec_type"]: s for s in json.loads(out.stdout)["streams"]}


HARDWARE = hls.Gst.ElementFactory.find("vah264lpenc") and hls.Gst.ElementFactory.find("vapostproc")


@pytest.mark.parametrize("hw, sound", [
    (False, None),
    pytest.param(True, "tvcast_audio.monitor", marks=pytest.mark.skipif(not HARDWARE, reason="no Intel encoder"))])
def test_live_stream(test_picture, events, tmp_path, hw, sound):
    server = hls.HlsServer(quiet, events)
    server.hw, server.bitrate, server.audio_device = hw, 6000, sound
    server.start(0, 0, 1280, 720, 30)
    try:
        assert server.hw == hw                                          # not quietly the other encoder
        url = server.url_for("127.0.0.1")
        base = url.rsplit("/", 1)[0]
        main, headers = get(url)
        assert headers["Access-Control-Allow-Origin"] == "*"
        assert "mpegurl" in headers["Content-Type"]
        assert re.search(r'CODECS="avc1\.42[0-9A-F]{4},mp4a\.40\.2"', main.decode())
        assert server.codec and main.decode().endswith("\nlive.m3u8\n")

        first = get(f"{base}/live.m3u8")[0].decode()
        time.sleep(2.2)
        later = get(f"{base}/live.m3u8")[0].decode()
        assert "ENDLIST" not in later                                   # it is live
        numbers = [[int(n) for n in re.findall(r"^(\d+)\.ts", text, re.M)] for text in (first, later)]
        assert numbers[1][-1] >= numbers[0][-1] + 2                     # and goes on
        assert numbers[1] == list(range(numbers[1][0], numbers[1][-1] + 1))
        assert all(abs(float(s) - 1) < 0.05 for s in re.findall(r"#EXTINF:([\d.]+)", later))
        stamp = re.findall(r"DATE-TIME:(\S+)Z", later)[-1]
        age = time.time() - __import__("calendar").timegm(time.strptime(stamp[:19], "%Y-%m-%dT%H:%M:%S"))
        assert 1 < age < 5                                              # the newest piece really is new

        ends = []
        for n in numbers[1][-3:]:
            piece, headers = get(f"{base}/{n}.ts")                      # each plays without the ones before
            assert headers["Content-Type"] == "video/mp2t"
            found = streams(piece, tmp_path)
            assert found["video"]["codec_name"] == "h264" and found["video"]["width"] == 1280
            assert int(found["video"]["nb_read_frames"]) == 30
            assert found["audio"]["codec_name"] == "aac" and int(found["audio"]["nb_read_frames"]) > 40
            start = {k: float(found[k]["start_time"]) for k in found}
            assert abs(start["video"] - start["audio"]) < 0.1           # sound and picture together
            ends.append(start["video"])
        assert all(abs(b - a - 1) < 0.05 for a, b in zip(ends, ends[1:]))
        level = subprocess.run(["ffmpeg", "-v", "info", "-i", tmp_path / "piece.ts", "-af", "volumedetect", "-vn",
                                "-f", "null", "-"], capture_output=True, text=True).stderr
        loud = float(re.search(r"max_volume: (-?[\d.]+|-inf)", level)[1])
        assert (loud > -20) if sound else (loud < -80)
        assert "tv_streaming" in events.names()

        for wrong in (f"http://127.0.0.1:{netcast.PORT}/hls/guess/tv.m3u8", f"http://127.0.0.1:{netcast.PORT}/",
                      f"{base}/9999.ts", f"{base}/../../etc/passwd"):
            with pytest.raises(urllib.error.HTTPError) as e:
                get(wrong)
            assert e.value.code == 404
        with pytest.raises(urllib.error.HTTPError) as e:                # no permission for other pages
            get(f"http://127.0.0.1:{netcast.PORT}/hls/guess/tv.m3u8")
        assert "Access-Control-Allow-Origin" not in e.value.headers
        assert get(url, "HEAD")[0] == b"" and get(url, "OPTIONS")[0] == b""
        folder = server.folder
    finally:
        server.stop()
    assert not __import__("os").path.exists(folder)


def test_a_restart_goes_on_with_the_same_list(test_picture, events):
    server = hls.HlsServer(quiet, events)
    server.hw = False
    server.start(0, 0, 640, 360, 30)
    try:
        assert server.wait_ready()
        # The picture breaks: _on_bus makes a new pipeline
        server.pipe.get_by_name("par").message_full(
            __import__("gi.repository.Gst", fromlist=["Gst"]).MessageType.ERROR,
            __import__("gi.repository.Gst", fromlist=["Gst"]).stream_error_quark(), 1, "test", None, "f", "f", 1)
        before = server.pieces.next
        assert server.pieces.wait(before + 2, 10)
        text = server.pieces.playlist()
        assert text.count("#EXT-X-DISCONTINUITY\n") == 1 and "error" not in events.names()
    finally:
        server.stop()


def test_playlist_counts_breaks_it_no_longer_lists():
    pieces = hls.Pieces()
    for i in range(3):
        pieces.add(b"x", 1.0, i, fresh=i == 0)
    for i in range(20):
        pieces.add(b"x", 1.0, i, fresh=i == 0)
        assert pieces.playlist().count("#EXT-X-DISCONTINUITY\n") + pieces.breaks == 1
    assert "#EXT-X-DISCONTINUITY-SEQUENCE:1\n" in pieces.playlist()
    assert pieces.get(22) == b"x" and pieces.get(0) is None
