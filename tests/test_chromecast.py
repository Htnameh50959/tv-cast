"""Chromecasts: the real pychromecast talks to a pretend device over the real protocol."""
import importlib
import json
import socket
import ssl
import struct
import threading
import time
import uuid

import pytest

import chromecast
import netcast
from conftest import free_port

if not chromecast.available():
    pytest.skip("python3-pychromecast is not installed", allow_module_level=True)

quiet = lambda _text: None  # noqa: E731
URL = "http://192.0.2.5:8090/hls/secret/tv.m3u8"
MEDIA, RECEIVER = "urn:x-cast:com.google.cast.media", "urn:x-cast:com.google.cast.receiver"


def message_type():
    for name in ("pychromecast.cast_channel_pb2", "pychromecast.generated.cast_channel_pb2"):
        try:
            return importlib.import_module(name).CastMessage
        except ImportError:
            pass
    raise AssertionError("pychromecast's messages have moved")


class PretendCast:
    """A Cast device: TLS, length + protobuf messages, JSON inside."""

    def __init__(self, certificate, plays=True):
        self.plays, self.loads, self.app, self.stopped = plays, [], None, threading.Event()
        self.connection, self.lock = None, threading.Lock()
        self.server = socket.create_server(("127.0.0.1", 0))
        self.port = self.server.getsockname()[1]
        self.context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.context.load_cert_chain(*certificate)
        threading.Thread(target=self.serve, daemon=True).start()

    def serve(self):
        while True:
            try:
                self.connection = self.context.wrap_socket(self.server.accept()[0], server_side=True)
                while True:
                    size = struct.unpack(">I", self.read(4))[0]
                    message = message_type()()
                    message.ParseFromString(self.read(size))
                    self.answer(message, json.loads(message.payload_utf8))
            except (OSError, EOFError):
                if self.server.fileno() < 0:
                    return

    def read(self, n):
        data = b""
        while len(data) < n:
            part = self.connection.recv(n - len(data))
            if not part:
                raise EOFError
            data += part
        return data

    def send(self, namespace, data, source="receiver-0", to="*"):
        message = message_type()()
        message.protocol_version = message.CASTV2_1_0
        message.source_id, message.destination_id, message.namespace = source, to, namespace
        message.payload_type, message.payload_utf8 = message.STRING, json.dumps(data)
        raw = message.SerializeToString()
        with self.lock:
            self.connection.sendall(struct.pack(">I", len(raw)) + raw)

    def receiver_status(self, request=0):
        apps = [{"appId": self.app, "displayName": "Player", "namespaces": [{"name": MEDIA}],
                 "sessionId": "s1", "transportId": "t1", "statusText": ""}] if self.app else []
        self.send(RECEIVER, {"type": "RECEIVER_STATUS", "requestId": request, "status": {
            "applications": apps, "volume": {"level": 1.0, "muted": False}}})

    def media_status(self, state, request=0, url=URL, **more):
        self.send(MEDIA, {"type": "MEDIA_STATUS", "requestId": request, "status": [
            {"mediaSessionId": 1, "playerState": state, "currentTime": 0, "media": {"contentId": url}, **more}]}, "t1")

    def answer(self, message, data):
        kind, request = data.get("type"), data.get("requestId", 0)
        if kind == "PING":
            self.send(message.namespace, {"type": "PONG"})
        elif message.namespace == RECEIVER:
            if kind == "LAUNCH":
                self.app = data["appId"]
            elif kind == "STOP":
                self.app = None
                self.stopped.set()
            self.receiver_status(request)
        elif kind == "GET_STATUS":
            self.send(MEDIA, {"type": "MEDIA_STATUS", "requestId": request, "status": []}, "t1")
        elif kind == "LOAD":
            self.loads.append(data)
            if self.plays:
                self.media_status("BUFFERING", request)
                self.media_status("PLAYING")
            else:
                self.send(MEDIA, {"type": "LOAD_FAILED", "requestId": request, "detailedErrorCode": 301}, "t1")

    def close(self):
        self.server.close()
        if self.connection:
            try:
                self.connection.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass


@pytest.fixture
def device(certificate):
    made = []

    def make(**kw):
        made.append(PretendCast(certificate, **kw))
        return made[-1]
    yield make
    for d in made:
        d.close()


def remote(device, events):
    return chromecast.ChromecastRemote({"kind": "cast", "ip": "127.0.0.1", "port": device.port, "name": "TV",
                                        "id": str(uuid.uuid4()), "model": "Chromecast"}, quiet, events)


def test_play_and_stop(device, events):
    d = device()
    r = remote(d, events)
    r.open_url(URL)
    events.wait("tv_playing")
    load = d.loads[0]
    assert d.app == "CC1AD845" and load["autoplay"] is True
    assert load["media"]["contentId"] == URL and load["media"]["streamType"] == "LIVE"
    assert load["media"]["contentType"] == "application/x-mpegurl"
    assert load["media"]["hlsVideoSegmentFormat"] == "mpeg2_ts" and load["media"]["hlsSegmentFormat"] == "ts"
    r.close_browser()
    assert d.stopped.wait(3) and events.names() == ["tv_playing"]


def test_stopped_from_a_phone(device, events):
    d = device()
    r = remote(d, events)
    r.open_url(URL)
    events.wait("tv_playing")
    d.media_status("IDLE", idleReason="CANCELLED")
    events.wait("cast_ended")
    r.close_browser()


def test_another_app_is_left_alone(device, events):
    d = device()
    r = remote(d, events)
    r.open_url(URL)
    events.wait("tv_playing")
    d.media_status("PLAYING", url="https://example.com/film")
    events.wait("cast_ended")
    r.close_browser()
    assert not d.stopped.is_set()


def test_it_cannot_play_it(device, events):
    r = remote(device(plays=False), events)
    r.open_url(URL)
    events.wait("cast_failed")
    assert "tv_playing" not in events.names()
    r.close_browser()


def test_switched_off(events):
    r = chromecast.ChromecastRemote({"ip": "127.0.0.1", "port": free_port(), "name": "TV",
                                     "id": str(uuid.uuid4())}, quiet, events)
    began = time.monotonic()
    with pytest.raises(netcast.TVError, match="Couldn't reach TV"):
        r.open_url(URL)
    assert time.monotonic() - began < 8 and events == []


def test_only_devices_with_a_screen_are_found():
    """On this computer's own loopback network."""
    import zeroconf
    zc = zeroconf.Zeroconf(interfaces=["127.0.0.1"], ip_version=zeroconf.IPVersion.V4Only)

    def add(name, ca, model="Chromecast"):
        uid = uuid.uuid4()
        zc.register_service(zeroconf.ServiceInfo(
            chromecast.SERVICE, f"{name}.{chromecast.SERVICE}", addresses=[socket.inet_aton("127.0.0.1")], port=8009,
            server=f"{name}.local.", properties={"id": uid.hex, "fn": f"The {name}", "md": model, "ca": str(ca)}))
        return str(uid)
    try:
        uid = add("tv", 201221)
        add("speaker", 199172)
        add("group", 199173, "Google Cast Group")
        found = chromecast.find(timeout=1.0, interfaces=["127.0.0.1"])
    finally:
        zc.close()
    assert found == [{"kind": "cast", "ip": "127.0.0.1", "port": 8009, "id": uid, "name": "The tv",
                      "model": "Chromecast"}]
