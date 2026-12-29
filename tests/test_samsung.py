"""Samsung TVs, against a pretend one that answers like the real ones do."""
import asyncio
import http.server
import json
import os
import socket
import ssl
import stat
import threading
import time
import urllib.parse

import pytest
import websockets

import netcast
import samsung
from conftest import free_port

quiet = lambda _text: None  # noqa: E731
CONNECT = {"event": "ms.channel.connect", "data": {"id": "1", "clients": []}}


class PretendTV:
    """Port 8001's information page and the remote control's WebSocket."""

    def __init__(self, certificate, first=(), token="12345678", known=(), browser=True):
        self.first, self.token, self.known = list(first), token, set(known)
        self.asked, self.got, self.closed = [], [], []
        tv = self

        class Info(http.server.BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_GET(self):
                body = json.dumps({"id": "uuid:tv-1", "name": "[TV] Living room", "type": "Samsung SmartTV",
                                   "device": {"TokenAuthSupport": "true" if tv.token else "false"}}).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_DELETE(self):
                tv.closed.append(self.path)
                self.send_response(200 if browser else 404)
                self.send_header("Content-Length", "0")
                self.end_headers()
        self.info = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Info)
        threading.Thread(target=self.info.serve_forever, daemon=True).start()
        self.port, ready = free_port(), threading.Event()
        context = None
        if token:
            context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            context.load_cert_chain(*certificate)

        async def talk(ws, *path):
            path = path[0] if path else getattr(ws, "path", None) or ws.request.path
            query = urllib.parse.parse_qs(urllib.parse.urlsplit(path).query)
            tv.asked.append(query)
            given = query.get("token", [None])[0]
            if given and given not in tv.known:
                await ws.send(json.dumps({"event": "ms.channel.unauthorized"}))
                return
            if not given:
                for item in tv.first:
                    if isinstance(item, (int, float)):
                        await asyncio.sleep(item)
                    else:
                        await ws.send(json.dumps(item))
            tv.known.add(tv.token)
            answer = json.loads(json.dumps(CONNECT))
            if tv.token and not given:
                answer["data"]["token"] = tv.token
            await ws.send(json.dumps(answer))
            async for message in ws:
                tv.got.append(json.loads(message))

        async def serve():
            async with websockets.serve(talk, "127.0.0.1", self.port, ssl=context):
                ready.set()
                await asyncio.Future()
        threading.Thread(target=lambda: asyncio.run(serve()), daemon=True).start()
        assert ready.wait(5)


def arrived(tv, count):
    end = time.monotonic() + 3
    while len(tv.got) < count and time.monotonic() < end:
        time.sleep(0.01)


@pytest.fixture
def pretend(monkeypatch, certificate):
    monkeypatch.setattr(samsung, "ASK_AFTER", 0.2)

    def make(**kw):
        tv = PretendTV(certificate, **kw)
        monkeypatch.setattr(samsung, "INFO_PORT", tv.info.server_port)
        monkeypatch.setattr(samsung, "PLAIN_PORT", tv.port)
        monkeypatch.setattr(samsung, "SAFE_PORT", tv.port)
        return tv
    return make


def test_first_time_the_tv_asks_and_gives_a_token(pretend):
    tv = pretend(first=[{"event": "ed.edenTV.update"}, 0.5])
    said, log = [], []
    remote = samsung.SamsungRemote(samsung.describe("127.0.0.1"), log.append, lambda: said.append(1))
    remote.open_url("http://192.0.2.5:8090/")
    assert said == [1]                                       # "choose Allow on the TV", once
    arrived(tv, 1)
    assert tv.got == [{"method": "ms.channel.emit", "params": {
        "event": "ed.apps.launch", "to": "host", "data": {
            "action_type": "NATIVE_LAUNCH", "appId": "org.tizen.browser", "metaTag": "http://192.0.2.5:8090/"}}}]
    assert tv.asked[0]["name"] == ["VFYgQ2FzdA=="] and "token" not in tv.asked[0]
    assert json.load(open(samsung.TOKENS_FILE)) == {"uuid:tv-1": "12345678"}
    assert stat.S_IMODE(os.stat(samsung.TOKENS_FILE).st_mode) == 0o600

    remote.click_center()
    remote.close_browser()
    assert tv.got[1]["params"]["DataOfCmd"] == "KEY_ENTER"
    assert tv.closed == ["/api/v2/applications/org.tizen.browser"]
    assert len(tv.asked) == 1                                # a second connection could make it ask again

    samsung.SamsungRemote(samsung.describe("127.0.0.1"), log.append, lambda: said.append(1)).open_url("http://x/")
    assert tv.asked[1]["token"] == ["12345678"] and said == [1]      # next time it comes back with the token
    assert "12345678" not in "".join(log)


def test_a_forgotten_token_is_asked_for_again(pretend):
    tv = pretend(token="222")
    samsung._save_token("uuid:tv-1", "old")
    samsung._save_token("uuid:other", "keep")
    samsung.SamsungRemote(samsung.describe("127.0.0.1"), quiet).open_url("http://x/")
    arrived(tv, 1)
    assert [("token" in q) for q in tv.asked] == [True, False] and len(tv.got) == 1
    assert json.load(open(samsung.TOKENS_FILE)) == {"uuid:tv-1": "222", "uuid:other": "keep"}


@pytest.mark.parametrize("answer, words", [("ms.channel.unauthorized", "said no"),
                                           ("ms.channel.timeOut", "didn't answer")])
def test_no_is_explained(pretend, answer, words):
    tv = pretend(first=[{"event": answer}])
    with pytest.raises(netcast.TVError, match=words):
        samsung.SamsungRemote(samsung.describe("127.0.0.1"), quiet).open_url("http://x/")
    assert tv.got == []


def test_stop_while_the_tv_is_asking(pretend):
    tv = pretend(first=[30])
    asked, ended = threading.Event(), []
    remote = samsung.SamsungRemote(samsung.describe("127.0.0.1"), quiet, asked.set)

    def cast():
        try:
            remote.open_url("http://x/")
        except netcast.TVError as e:
            ended.append(str(e))
    t = threading.Thread(target=cast)
    t.start()
    assert asked.wait(5)
    remote.close_browser()
    t.join(5)
    assert ended == ["Stopped."] and tv.got == []


def test_oldest_models_without_token_and_a_browser_that_does_not_close(pretend):
    tv = pretend(token=None, browser=False)
    remote = samsung.SamsungRemote(samsung.describe("127.0.0.1"), quiet)
    remote.open_url("http://x/")
    remote.close_browser()
    assert [m["params"].get("DataOfCmd") for m in tv.got] == [None, "KEY_HOME"]
    assert not os.path.exists(samsung.TOKENS_FILE)


def test_switched_off(monkeypatch):
    for name in ("INFO_PORT", "SAFE_PORT"):
        monkeypatch.setattr(samsung, name, free_port())
    with pytest.raises(netcast.TVError, match="switched on"):
        samsung.SamsungRemote({"ip": "127.0.0.1", "id": "x"}, quiet).open_url("http://x/")


@pytest.mark.parametrize("who, count", [("Samsung UPnP SDK/1.0", 1), ("Router/1.0", 0)])
def test_search(pretend, monkeypatch, who, count):
    pretend()
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as answerer:
        answerer.bind(("127.0.0.1", 0))
        monkeypatch.setattr(samsung, "GROUP", answerer.getsockname())

        def answer():
            data, who_asked = answerer.recvfrom(4096)
            assert data.startswith(b"M-SEARCH * HTTP/1.1\r\n") and data.endswith(b"\r\n\r\n")
            answerer.sendto(f"HTTP/1.1 200 OK\r\nSERVER: {who}\r\n\r\n".encode(), who_asked)
        threading.Thread(target=answer, daemon=True).start()
        found = samsung.find(timeout=0.6)
    assert len(found) == count
    if count:
        assert found[0] == {"kind": "samsung", "ip": "127.0.0.1", "name": "Living room", "id": "uuid:tv-1",
                            "token": True}
