"""Chromecasts, and TVs with Google Cast inside: finding them and playing our stream on them.

Needs python3-pychromecast. Without it TV Cast works as usual and only lacks Chromecasts.
"""
import threading
import time
import uuid

import netcast

try:
    import pychromecast
    import zeroconf
except Exception:                # missing, or too old for the installed protobuf
    pychromecast = zeroconf = None

SERVICE = "_googlecast._tcp.local."
PLAYER = "CC1AD845"              # Google's own player ("Default Media Receiver")
HAS_SCREEN = 1                   # bit in a device's "ca" value: it can show video


def available():
    return pychromecast is not None


def find(timeout=3.0, interfaces=None):
    """[{'kind', 'ip', 'port', 'name', 'id', 'model'}] of the Cast devices with a screen."""
    if not available():
        return []
    zc = zeroconf.Zeroconf(interfaces=interfaces or zeroconf.InterfaceChoice.All,
                           ip_version=zeroconf.IPVersion.V4Only)
    names = set()

    def changed(zeroconf, service_type, name, state_change):  # noqa: ARG001 (zeroconf's own names)
        names.add(name)
    found = {}
    try:
        browser = zeroconf.ServiceBrowser(zc, SERVICE, handlers=[changed])
        time.sleep(timeout)
        browser.cancel()
        for name in sorted(names):
            info = zc.get_service_info(SERVICE, name, timeout=1000)
            tv = info and _describe(info)
            if tv:
                found[tv["id"]] = tv
    finally:
        zc.close()
    return list(found.values())


def _describe(info):
    text = {k.decode(errors="ignore"): (v or b"").decode(errors="ignore") for k, v in info.properties.items()}
    addresses = info.parsed_addresses(zeroconf.IPVersion.V4Only)
    try:
        uid, can = str(uuid.UUID(text.get("id", ""))), int(text.get("ca") or HAS_SCREEN)
    except ValueError:
        return None
    # Speakers have no screen, and a group is only a name for several speakers
    if not addresses or not can & HAS_SCREEN or text.get("md", "").lower() == "google cast group":
        return None
    return {"kind": "cast", "ip": addresses[0], "port": info.port, "id": uid,
            "name": text.get("fn") or "Chromecast", "model": text.get("md", "")}


class ChromecastRemote:
    """Plays an address on one Cast device. Blocking calls; events come from another thread.

    on_event: "tv_playing", "cast_ended" (stopped with a phone or remote, or gone), "cast_failed".
    """

    def __init__(self, tv, log, on_event):
        self.tv = tv
        self.log = log
        self.on_event = on_event
        self.cast = None
        self.url = None
        self.loaded = False         # we have asked it to play
        self.playing = False
        self.gone = False           # no connection any more
        self.over = False           # no more events
        self.lock = threading.Lock()

    def open_url(self, url):
        if not available():
            raise netcast.TVError("Chromecasts need the package python3-pychromecast.")
        self.url = url
        tv = self.tv
        try:
            # tries: or it would keep trying for ever
            cast = pychromecast.get_chromecast_from_host(
                (tv["ip"], tv.get("port") or 8009, uuid.UUID(tv["id"]), tv.get("model") or "Chromecast", tv["name"]),
                tries=2, retry_wait=2, timeout=10)
            with self.lock:
                if self.over:            # stopped meanwhile
                    return
                self.cast = cast
            cast.register_connection_listener(self)
            cast.start()
        except pychromecast.error.PyChromecastError as e:
            raise netcast.TVError(self._unreachable()) from e
        end = time.monotonic() + 15      # cast.wait() would also wait for a device that's gone
        while cast.status is None and not self.gone and time.monotonic() < end:
            time.sleep(0.05)
        if cast.status is None:
            with self.lock:
                self.over = True
            self._disconnect()
            raise netcast.TVError(self._unreachable())
        media = cast.media_controller
        self._listen_for_refusals(media)
        media.register_status_listener(self)
        self.loaded = True
        media.play_media(url, "application/x-mpegurl", title="Laptop screen", stream_type="LIVE",
                         media_info={"hlsSegmentFormat": "ts", "hlsVideoSegmentFormat": "mpeg2_ts"})

    def _unreachable(self):
        return f"Couldn't reach {self.tv['name']}. Is it switched on and on the same Wi-Fi?"

    def _listen_for_refusals(self, media):
        """Older pychromecast doesn't pass on the player's "can't play this"."""
        handle = media.receive_message

        def receive(message, data):
            if data.get("type") in ("LOAD_FAILED", "LOAD_CANCELLED", "INVALID_REQUEST"):
                self.log(f"Chromecast: {data.get('type')} {data.get('detailedErrorCode', '')}")
                if data["type"] != "INVALID_REQUEST" or not self.playing:
                    self._end("cast_failed")
            return handle(message, data)
        media.receive_message = receive

    # -- pychromecast calls these
    def new_media_status(self, status):
        if status.content_id != self.url:
            if self.playing and status.content_id:        # someone plays something else on it
                self._end("cast_ended")
            return
        if status.player_state == "PLAYING" and not self.playing:
            self.playing = True
            self.on_event("tv_playing", self.tv["ip"])
        elif status.player_state == "IDLE":
            if self.playing:
                self._end("cast_ended")
            elif status.idle_reason == "ERROR":
                self._end("cast_failed")

    def load_media_failed(self, *_args):
        pass                                # _listen_for_refusals has seen it

    def new_connection_status(self, status):
        if status.status == "DISCONNECTED":      # it has given up connecting
            self.gone = True
            if self.loaded:
                self._end("cast_ended" if self.playing else "cast_failed")

    def _end(self, event):
        with self.lock:
            if self.over:
                return
            self.over = True
        self.on_event(event, self.tv["ip"])

    # -- stopping
    def close_browser(self):
        """Close the player, unless something else is on the device by now."""
        with self.lock:
            self.over = True
            cast = self.cast
        if cast is None:
            return
        try:
            media = cast.media_controller.status
            if cast.app_id == PLAYER and media.content_id in (None, self.url):
                cast.quit_app()
                time.sleep(0.5)             # let it go out before the connection closes
        except Exception as e:
            self.log(f"Chromecast: closing the player: {e}")
        self._disconnect()

    def _disconnect(self):
        try:
            self.cast.disconnect(timeout=2)
        except Exception as e:
            self.log(f"Chromecast: {e}")
