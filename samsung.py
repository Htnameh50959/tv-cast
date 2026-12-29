"""Samsung TVs from 2016 on (Tizen): finding them and opening TV Cast's page in their browser.

The TV is controlled as a phone would: a WebSocket on port 8002 (8001 on the oldest ones).
The first time the TV asks whether TV Cast may do that, and then gives it a token to come
back with. Some newer TVs don't open the browser for others: the app then shows the address.
"""
import asyncio
import base64
import json
import os
import socket
import ssl
import threading
import time
import urllib.parse
import urllib.request
from concurrent.futures import CancelledError, ThreadPoolExecutor

import netcast

TOKENS_FILE = os.path.expanduser("~/.config/tv-cast/samsung-tokens.json")
SEARCHES = ("urn:samsung.com:device:RemoteControlReceiver:1",
            "urn:samsung.com:service:MainTVAgent2:1",
            "urn:dial-multiscreen-org:service:dial:1")
GROUP = ("239.255.255.250", 1900)
INFO_PORT, PLAIN_PORT, SAFE_PORT = 8001, 8001, 8002
BROWSER = "org.tizen.browser"
NAME = base64.b64encode(b"TV Cast").decode()
ASK_AFTER = 1.5              # no answer for this long: the TV is asking the person in front of it


# ---------------------------------------------------------------- discovery
def find(timeout=3.0):
    """[{'kind', 'ip', 'name', 'id', 'token'}] of the Samsung TVs on the network."""
    ips = set()
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.settimeout(0.3)
        for st in SEARCHES * 2:
            s.sendto(('M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: "ssdp:discover"\r\n'
                      f'MX: 2\r\nST: {st}\r\n\r\n').encode(), GROUP)
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            try:
                data, addr = s.recvfrom(4096)
            except socket.timeout:
                continue
            if b"samsung" in data.lower():
                ips.add(addr[0])
    if not ips:
        return []
    with ThreadPoolExecutor(8) as pool:
        return [tv for tv in pool.map(describe, sorted(ips)) if tv]


def describe(ip):
    """What the TV says about itself, or None when it isn't a Samsung TV that can be controlled."""
    try:
        with urllib.request.urlopen(f"http://{ip}:{INFO_PORT}/api/v2/", timeout=2) as r:
            info = json.loads(r.read(100000))
        device = info.get("device") or {}
        if "SmartTV" not in str(info.get("type") or device.get("type")):
            return None
        name = str(info.get("name") or device.get("name") or "Samsung TV").removeprefix("[TV] ")
        return {"kind": "samsung", "ip": ip, "name": name, "id": str(info.get("id") or device.get("id") or ip),
                "token": str(device.get("TokenAuthSupport")).lower() == "true"}
    except (OSError, ValueError, AttributeError):
        return None


# ---------------------------------------------------------------- tokens
def _tokens():
    try:
        with open(TOKENS_FILE, encoding="utf-8") as f:
            found = json.load(f)
        return found if isinstance(found, dict) else {}
    except (OSError, ValueError):
        return {}


def _save_token(tv_id, token):
    tokens = _tokens()
    if tokens.get(tv_id) == token:
        return
    tokens[tv_id] = token
    if token is None:
        del tokens[tv_id]
    os.makedirs(os.path.dirname(TOKENS_FILE), exist_ok=True)
    new = TOKENS_FILE + ".new"
    if os.path.exists(new):
        os.unlink(new)
    with os.fdopen(os.open(new, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w", encoding="utf-8") as f:
        json.dump(tokens, f)
    os.replace(new, TOKENS_FILE)


# ---------------------------------------------------------------- TV remote
class SamsungRemote:
    """Same calls as LGRemote. All are blocking; call them from a thread.

    One connection is kept for the whole cast: many TVs ask again at each new one.
    """

    def __init__(self, tv, log, on_prompt=None):
        self.tv = tv
        self.log = log
        self.on_prompt = on_prompt or (lambda: None)
        self.loop = self.ws = self.job = None

    def _address(self, token):
        """The WebSocket address. It holds the token, so it never goes into the log."""
        query = {"name": NAME}
        if token:
            query["token"] = token
        scheme, port = ("wss", SAFE_PORT) if self.tv.get("token", True) else ("ws", PLAIN_PORT)
        return f"{scheme}://{self.tv['ip']}:{port}/api/v2/channels/samsung.remote.control?{urllib.parse.urlencode(query)}"

    async def _connect(self):
        token = _tokens().get(self.tv.get("id"))
        try:
            await self._session(token)
        except PermissionError:
            if not token:
                raise
            _save_token(self.tv["id"], None)       # the TV forgot us: let it ask again
            await self._session(None)

    async def _session(self, token):
        import websockets
        options = {}
        if self.tv.get("token", True):
            # The TV signs its own certificate: there's nobody to check it with
            options["ssl"] = context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            context.check_hostname = False
            context.verify_mode = ssl.CERT_NONE
        ws = await websockets.connect(self._address(token), open_timeout=8, close_timeout=2, max_size=None,
                                      max_queue=None, ping_interval=None, **options)
        try:
            await self._allowed(ws)
        except BaseException:
            await ws.close()
            raise
        self.ws = ws

    async def _allowed(self, ws):
        """Wait until the TV lets us in; the person may have to choose Allow first."""
        end, asked = time.monotonic() + 60, False
        while True:
            left = end - time.monotonic()
            if left <= 0:
                raise TimeoutError("no answer")
            try:
                message = json.loads(await asyncio.wait_for(ws.recv(), left if asked else ASK_AFTER))
            except asyncio.TimeoutError:
                if not asked:
                    asked = True
                    self.on_prompt()
                continue
            event = message.get("event") if isinstance(message, dict) else None
            if event == "ms.channel.connect":
                token = (message.get("data") or {}).get("token")
                if token:
                    _save_token(self.tv.get("id"), str(token))
                return
            if event == "ms.channel.unauthorized":
                raise PermissionError("not allowed")
            if event == "ms.channel.timeOut":
                raise TimeoutError("no answer")

    def _wait_for(self, job):
        """Run an async job on the connection's own thread."""
        if self.loop is None:
            self.loop = asyncio.new_event_loop()
            threading.Thread(target=self.loop.run_forever, daemon=True).start()
        self.job = asyncio.run_coroutine_threadsafe(job, self.loop)
        return self.job.result()

    async def _send(self, method, params):
        await self.ws.send(json.dumps({"method": method, "params": params}))

    def open_url(self, url):
        fresh = describe(self.tv["ip"])            # the last TV used may be a different one now
        if fresh:
            self.tv = fresh
        try:
            self._wait_for(self._connect())
            self._wait_for(self._send("ms.channel.emit", {
                "event": "ed.apps.launch", "to": "host",
                "data": {"action_type": "NATIVE_LAUNCH", "appId": BROWSER, "metaTag": url}}))
        except PermissionError as e:
            raise netcast.TVError("The TV said no. On the TV, open the settings and look for Device Connection "
                                  "Manager: allow TV Cast in its device list, then click Cast again.") from e
        except TimeoutError as e:
            raise netcast.TVError("The TV didn't answer. Click Cast again and choose Allow on the TV "
                                  "when it asks.") from e
        except CancelledError as e:
            raise netcast.TVError("Stopped.") from e
        except Exception as e:                     # refused, closed, no TLS…
            self.log(f"Samsung TV: {type(e).__name__}")
            raise netcast.TVError("Couldn't control the TV. Is it switched on and on the same Wi-Fi?") from e

    def _key(self, key):
        """Press a key, if the connection is still there. A new one could make the TV ask again."""
        if self.ws is None:
            return
        try:
            self._wait_for(self._send("ms.remote.control", {
                "Cmd": "Click", "DataOfCmd": key, "Option": "false", "TypeOfRemote": "SendRemoteKey"}))
        except Exception as e:
            self.log(f"Samsung TV: the connection is gone ({type(e).__name__})")
            self.ws = None

    def click_center(self):
        """OK on the page: it goes full screen."""
        self._key("KEY_ENTER")

    def close_browser(self):
        if self.ws is None:                        # still waiting for Allow, or never let in
            if self.job:
                self.job.cancel()
            return
        try:
            urllib.request.urlopen(urllib.request.Request(
                f"http://{self.tv['ip']}:{INFO_PORT}/api/v2/applications/{BROWSER}", method="DELETE"), timeout=5).close()
        except OSError as e:
            self.log(f"close browser: {e}")
            self._key("KEY_HOME")
            time.sleep(0.5)                        # closing at once can lose the last message
        if self.ws:
            try:
                self._wait_for(self.ws.close())
            except Exception as e:
                self.log(f"Samsung TV: {type(e).__name__}")
            self.ws = None
            self.loop.call_soon_threadsafe(self.loop.stop)
