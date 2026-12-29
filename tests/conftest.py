"""Tests run without a TV, a screen or a sound card: the capture is a test picture, and
nothing may leave this computer."""
import os
import re
import socket
import struct
import sys
import threading
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT), str(ROOT / "tests")]

import audio  # noqa: E402
import netcast  # noqa: E402
from gi.repository import GLib, Gst  # noqa: E402


def _local(sock, address):
    host = address[0] if isinstance(address, tuple) else "127.0.0.1"
    if host.startswith("224.") or host.startswith("239."):
        return sock.getsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, 4) == socket.inet_aton("127.0.0.1")
    return host in ("127.0.0.1", "localhost", "", "::1")


@pytest.fixture(autouse=True)
def _nothing_leaves(monkeypatch, tmp_path):
    real_sendto, real_connect = socket.socket.sendto, socket.socket.connect

    def sendto(self, data, *rest):
        assert _local(self, rest[-1]), f"a test tried to send to {rest[-1]}"
        return real_sendto(self, data, *rest)

    def connect(self, address):
        # connecting UDP sends nothing: it only asks the system for a route
        assert self.type & socket.SOCK_DGRAM or _local(self, address), f"a test tried to reach {address}"
        return real_connect(self, address)
    monkeypatch.setattr(socket.socket, "sendto", sendto)
    monkeypatch.setattr(socket.socket, "connect", connect)

    def no_sound(*_args, **_kw):
        raise AssertionError("a test tried to change the sound")
    monkeypatch.setattr(audio, "_pactl", no_sound)
    monkeypatch.setattr(audio, "SoundRoute", no_sound)
    for module, name in (("netcast", "KEY_FILE"), ("netcast", "LAST_TV_FILE"), ("samsung", "TOKENS_FILE")):
        monkeypatch.setattr(__import__(module), name, str(tmp_path / "config" / name.lower()))
    monkeypatch.setenv("XDG_RUNTIME_DIR", str(tmp_path))
    monkeypatch.setattr(netcast, "HOST", "127.0.0.1")
    monkeypatch.setattr(netcast, "PORT", free_port())
    monkeypatch.setattr(netcast, "local_ip_towards", lambda ip: "127.0.0.1")


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


@pytest.fixture(autouse=True)
def loop():
    """GStreamer's messages need a running main loop, as in the app."""
    main = GLib.MainLoop()
    threading.Thread(target=main.run, daemon=True).start()
    yield main
    main.quit()


@pytest.fixture
def test_picture(monkeypatch):
    """A moving test picture and a tone where the screen and the sound would be recorded."""
    real = Gst.parse_launch

    def launch(text):
        text, n = re.subn(r"pipewiresrc name=cap .*?resend-last=true",
                          "videotestsrc name=cap is-live=true pattern=ball ! "
                          "video/x-raw,format=BGRx,width=1280,height=720,framerate=30/1", text)
        assert n == 1 or "pulsesrc" in text
        text = re.sub(r"pulsesrc name=asrc .*?latency-time=10000",
                      "audiotestsrc name=asrc is-live=true freq=440 volume=0.3", text)
        assert "pulsesrc" not in text and "pipewiresrc" not in text
        return real(text)
    monkeypatch.setattr(Gst, "parse_launch", launch)


class Events(list):
    """Collects on_event calls and lets a test wait for one."""

    def __init__(self):
        super().__init__()
        self.cond = threading.Condition()

    def __call__(self, name, detail=None):
        with self.cond:
            self.append((name, detail))
            self.cond.notify_all()

    def names(self):
        return [e[0] for e in self]

    def wait(self, name, timeout=10):
        with self.cond:
            assert self.cond.wait_for(lambda: name in self.names(), timeout), f"no {name} in {self}"


@pytest.fixture
def events():
    return Events()


@pytest.fixture(scope="session")
def certificate(tmp_path_factory):
    """A certificate that a TV signed for itself."""
    import subprocess
    folder = tmp_path_factory.mktemp("cert")
    subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-subj", "/CN=TV",
                    "-keyout", folder / "key", "-out", folder / "cert"], check=True, capture_output=True)
    return str(folder / "cert"), str(folder / "key")


__all__ = ["os", "struct"]
