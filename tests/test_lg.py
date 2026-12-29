"""LG TVs work as in version 1.0, and the kinds of TV don't get in each other's way."""
import asyncio
import json

import pytest
import websockets

import chromecast
import netcast
import samsung
import tvs
from conftest import free_port

quiet = lambda _text: None  # noqa: E731


def test_an_lg_tv_gets_the_plain_page():
    server = netcast.CastServer(quiet, quiet)
    server.codec = "avc1.42C01F"
    text = netcast.page(server)
    assert text == (netcast.PAGE.replace("__CODEC__", "avc1.42C01F").replace("__MODE__", "video")
                    .replace("__DELAY__", "2.0").replace("__AUDIO__", "0"))
    assert "tapForSound" not in text and netcast.BLOCKED in text
    server.tap_for_sound = True
    text = netcast.page(server)
    assert text.count("tapForSound()") == 2 and netcast.BLOCKED not in text


def test_opening_and_closing_the_lg_browser(monkeypatch):
    got, port = [], free_port()

    async def tv(ws, *_path):
        async for raw in ws:
            m = json.loads(raw)
            got.append(m)
            if m["type"] == "register":
                if "client-key" not in m["payload"]:
                    await ws.send(json.dumps({"type": "response", "id": "reg0", "payload": {"pairingType": "PROMPT"}}))
                await ws.send(json.dumps({"type": "registered", "payload": {"client-key": "key1"}}))
            else:
                await ws.send(json.dumps({"type": "response", "id": m["id"], "payload": {"returnValue": True}}))
    real, asked = websockets.connect, []

    def connect(address, **kw):
        assert address == "ws://127.0.0.1:3000"
        return real(f"ws://127.0.0.1:{port}", **kw)
    monkeypatch.setattr(websockets, "connect", connect)
    import threading
    ready = threading.Event()

    async def serve():
        async with websockets.serve(tv, "127.0.0.1", port):
            ready.set()
            await asyncio.Future()
    threading.Thread(target=lambda: asyncio.run(serve()), daemon=True).start()
    assert ready.wait(5)
    remote = netcast.LGRemote("127.0.0.1", quiet, lambda: asked.append(1))
    remote.open_url("http://192.0.2.5:8090/")
    remote.close_browser()
    assert asked == [1]                                  # only the first time
    assert [m.get("uri") for m in got] == [None, "ssap://system.launcher/open", None, "ssap://system.launcher/close"]
    assert got[1]["payload"] == {"target": "http://192.0.2.5:8090/"} and got[2]["payload"]["client-key"] == "key1"
    assert got[3]["payload"] == {"id": "com.webos.app.browser"}


def test_lists_are_put_together(monkeypatch):
    monkeypatch.setattr(netcast, "find_tvs", lambda: [{"ip": "10.0.0.2", "name": "LG"}])
    monkeypatch.setattr(chromecast, "find", lambda: [{"kind": "cast", "ip": "10.0.0.2", "name": "LG's Cast"},
                                                     {"kind": "cast", "ip": "10.0.0.3", "name": "Stick"}])

    def broken():
        raise OSError("no network")
    monkeypatch.setattr(samsung, "find", broken)
    log = []
    assert [(t["kind"], t["name"]) for t in tvs.find(log.append)] == [("lg", "LG"), ("cast", "Stick")]
    assert log == ["search failed (Samsung): no network"]


def test_the_last_tv_stays_what_it_was():
    lg, stick = {"ip": "10.0.0.2", "name": "LG"}, {"kind": "cast", "ip": "10.0.0.3", "name": "Stick"}
    as_cast = {"kind": "cast", "ip": "10.0.0.2", "name": "LG's Cast"}
    assert tvs.with_last([stick, as_cast], lg) == [stick, {**lg, "missing": True}]
    assert tvs.with_last([stick], lg) == [stick, {**lg, "missing": True}]
    assert tvs.with_last([as_cast], as_cast) == [as_cast]
    assert tvs.with_last([{**lg, "kind": "lg"}], lg) == [{**lg, "kind": "lg"}]
    assert tvs.with_last([stick], None) == [stick]


def test_the_tv_remembered_by_version_1_0_is_an_lg():
    netcast.remember_tv({"ip": "10.0.0.2", "name": "LG"})
    assert tvs.kind(netcast.last_tv()) == "lg"


def test_without_pychromecast(monkeypatch):
    monkeypatch.setattr(chromecast, "pychromecast", None)
    assert chromecast.find() == []
    with pytest.raises(netcast.TVError, match="python3-pychromecast"):
        chromecast.ChromecastRemote({}, quiet, quiet).open_url("x")
