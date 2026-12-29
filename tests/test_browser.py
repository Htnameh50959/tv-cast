"""TV Cast's page in a real browser (Chrome or Chromium, without a window), as on a Samsung TV
or any other device. A new, empty profile each time, and no way out to the internet."""
import asyncio
import json
import re
import shutil
import subprocess
import time
import urllib.request

import pytest
import websockets

import netcast

CHROME = next(filter(None, map(shutil.which, (
    "google-chrome", "chromium", "chromium-browser", "microsoft-edge"))), None)
pytestmark = pytest.mark.skipif(not CHROME, reason="no Chrome or Chromium here")
OFF = ("MediaRouter,DialMediaRouteProvider,CastMediaRouteProvider,GlobalMediaControls,"
       "OptimizationHints,Translate,DialMediaRouteProvider")


@pytest.fixture
def browser(tmp_path):
    started = []

    def open_page(url, *more):
        profile = tmp_path / "profile"
        p = subprocess.Popen(
            [CHROME, "--headless=new", f"--user-data-dir={profile}", "--remote-debugging-port=0", "--no-first-run",
             "--no-default-browser-check", "--disable-background-networking", "--disable-component-update",
             "--disable-sync", "--disable-default-apps", "--disable-extensions", "--no-pings", "--mute-audio",
             "--disable-gpu", "--window-size=1280,720", f"--disable-features={OFF}",
             "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1", *more, url],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        started.append(p)
        end = time.time() + 15
        while not (profile / "DevToolsActivePort").exists():
            assert time.time() < end and p.poll() is None, "the browser didn't start"
            time.sleep(0.1)
        return int((profile / "DevToolsActivePort").read_text().split()[0])
    yield open_page
    for p in started:
        p.terminate()
        p.wait(10)


def devtools(port, *calls):
    """Send commands to the page and return the answers."""
    with urllib.request.urlopen(f"http://127.0.0.1:{port}/json", timeout=5) as r:
        page = next(t for t in json.load(r) if t["type"] == "page")

    async def talk():
        out = []
        async with websockets.connect(page["webSocketDebuggerUrl"], max_size=None) as ws:
            for i, (method, params) in enumerate(calls):
                await ws.send(json.dumps({"id": i, "method": method, "params": params}))
                while True:
                    m = json.loads(await ws.recv())
                    if m.get("id") == i:
                        out.append(m.get("result"))
                        break
        return out
    return asyncio.run(talk())


def look(port, script):
    return devtools(port, ("Runtime.evaluate", {"expression": script, "returnByValue": True}))[0]["result"].get("value")


def click(port):
    at = {"x": 640, "y": 360, "button": "left", "clickCount": 1}
    devtools(port, ("Input.dispatchMouseEvent", {"type": "mousePressed", **at}),
             ("Input.dispatchMouseEvent", {"type": "mouseReleased", **at}))


@pytest.fixture
def serve(test_picture, events):
    made = []

    def start(mode, sound=None):
        log = []
        server = netcast.CastServer(log.append, events)
        server.hw, server.bitrate, server.mode, server.audio_device = False, 6000, mode, sound
        server.tap_for_sound = True
        server.start(0, 0, 1280, 720, 30)
        made.append(server)
        return server, log
    yield start
    for server in made:
        server.stop()


def test_smooth_video_with_sound_after_a_click(serve, browser, events):
    server, log = serve("video", "tvcast_audio.monitor")
    port = browser(server.url_for(None))
    events.wait("tv_page")
    events.wait("tv_playing", 15)
    events.wait("tv_audio_waiting")                  # browsers keep a page silent until it's clicked
    assert "tv_audio_blocked" not in events.names()  # so the sound isn't moved back to the laptop
    click(port)
    events.wait("tv_audio_on")
    time.sleep(4)
    state = look(port, "[v.currentTime, v.muted, v.paused, v.videoWidth, v.webkitAudioDecodedByteCount]")
    time.sleep(1)
    later = look(port, "[v.currentTime, v.muted, v.paused, v.videoWidth, v.webkitAudioDecodedByteCount]")
    assert 0.8 < later[0] - state[0] < 1.4 and later[1:4] == [False, False, 1280]
    assert later[4] > state[4] > 0                   # sound is really being played
    delays, end = [], time.time() + 14               # the page corrects itself to 2 s behind
    while not delays or abs(delays[-1] - netcast.DELAY) > 0.1:
        assert time.time() < end, delays
        time.sleep(0.3)
        delays = [float(d) for line in log for d in re.findall(r"stats&delay=([\d.]+)", line)]
    print("delays", delays)
    assert server.heard_from(None, 5) and server.heard_from("127.0.0.1", 5)


def test_live_pictures(serve, browser, events):
    server, _log = serve("live")
    port = browser(server.url_for(None))
    events.wait("tv_mjpeg", 15)
    sent = server.jpeg_sent
    time.sleep(2)
    assert server.jpeg_sent - sent > 15
    assert look(port, "[...document.images].some(i => i.naturalWidth >= 1280)")
