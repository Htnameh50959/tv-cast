"""The screen for a Chromecast.

A Chromecast can't be sent to our web page: its own player plays a video address. So the
picture (H.264) and the sound (AAC) go together into short pieces of video, and a playlist
always names the newest ones (HLS live streaming). The player stays a few pieces behind the
newest one, so the TV is several seconds late: good for films, not for working on the TV.
"""
import collections
import datetime
import os
import re
import secrets
import shutil
import tempfile
import threading
import time

from gi.repository import GLib, Gst

import netcast

PIECE = 1            # seconds in one piece
LISTED = 6           # pieces in the playlist (players start 3 from the end)
KEPT = 14            # pieces kept, for a player that asks late
FIRST = 3            # pieces needed before the player may start
DELAY = 5.0          # about how late the TV is, in seconds (measured with the same player in a browser)


class Pieces:
    """The newest pieces of the stream, and the playlist that names them."""

    def __init__(self):
        self.cond = threading.Condition()
        self.items = collections.deque()     # (number, data, seconds, wall time, new stream?)
        self.next = 0
        self.breaks = 0                      # stream breaks among the pieces already dropped from the list
        self.closed = False

    def add(self, data, seconds, wall, fresh=False):
        with self.cond:
            self.items.append((self.next, data, seconds, wall, fresh and self.next > 0))
            self.next += 1
            while len(self.items) > KEPT:
                self.items.popleft()
            if len(self.items) > LISTED and self.items[-LISTED - 1][4]:
                self.breaks += 1
            self.cond.notify_all()

    def wait(self, count, timeout):
        with self.cond:
            return self.cond.wait_for(lambda: self.next >= count or self.closed, timeout) and not self.closed

    def close(self):
        with self.cond:
            self.closed = True
            self.cond.notify_all()

    def get(self, number):
        with self.cond:
            return next((item[1] for item in self.items if item[0] == number), None)

    def playlist(self):
        with self.cond:
            items = list(self.items)[-LISTED:]
            breaks = self.breaks
        lines = ["#EXTM3U", "#EXT-X-VERSION:3",
                 f"#EXT-X-TARGETDURATION:{max([PIECE] + [round(i[2]) for i in items])}",
                 f"#EXT-X-MEDIA-SEQUENCE:{items[0][0] if items else 0}"]
        if breaks:
            lines.append(f"#EXT-X-DISCONTINUITY-SEQUENCE:{breaks}")
        for number, _data, seconds, wall, fresh in items:
            if fresh:
                lines.append("#EXT-X-DISCONTINUITY")
            when = datetime.datetime.fromtimestamp(wall, datetime.timezone.utc)
            lines += [f"#EXT-X-PROGRAM-DATE-TIME:{when.strftime('%Y-%m-%dT%H:%M:%S.%f')[:-3]}Z",
                      f"#EXTINF:{seconds:.5f},", f"{number}.ts"]
        return "\n".join(lines) + "\n"


class HlsServer(netcast.CastServer):
    """CastServer for a Chromecast: same screen, encoder and port, another kind of stream."""

    def __init__(self, log, on_event):
        super().__init__(log, on_event)
        self.mode = "hls"
        self.pieces = Pieces()
        # Any web page may read the stream (a Chromecast's player is one), so its address
        # can't be guessed.
        self.secret = secrets.token_urlsafe(16)
        self.folder = None
        self.size = (1280, 720, 30)

    # -- pipeline
    def _pipeline_desc(self, fd, node, width, height, fps, hw):
        video = (f"pipewiresrc name=cap fd={fd} path={node} do-timestamp=true keepalive-time=200 resend-last=true "
                 "! queue leaky=downstream max-size-buffers=2 ")
        # A key picture exactly once per piece, also when the scene changes: else pieces get uneven
        if hw:
            video += (f"! vapostproc ! video/x-raw(memory:VAMemory),format=NV12,width={width},height={height},"
                      f"pixel-aspect-ratio=1/1 ! videorate ! video/x-raw(memory:VAMemory),framerate={fps}/1 "
                      f"! vah264lpenc name=enc rate-control=cbr bitrate={self.bitrate} key-int-max={fps * PIECE} "
                      "b-frames=0 target-usage=7 ")
        else:
            video += (f"! videoconvert ! videoscale ! video/x-raw,format=I420,width={width},height={height},"
                      f"pixel-aspect-ratio=1/1 ! videorate ! video/x-raw,framerate={fps}/1 "
                      f"! x264enc name=enc tune=zerolatency speed-preset=veryfast bitrate={self.bitrate} "
                      f"key-int-max={fps * PIECE} bframes=0 threads=4 option-string=scenecut=0 ")
        video += ("! video/x-h264,profile=constrained-baseline ! h264parse name=par config-interval=-1 "
                  "! video/x-h264,stream-format=byte-stream,alignment=au ! queue ! seg.video ")
        # The silence keeps the sound track going when nothing plays, or there's no sound to send
        sound = ("audiotestsrc is-live=true wave=silence ! audio/x-raw,format=S16LE,rate=48000,channels=2 ! mix. "
                 "audiomixer name=mix ! audio/x-raw,rate=48000,channels=2 ! audioconvert "
                 "! voaacenc bitrate=160000 ! aacparse ! audio/mpeg,mpegversion=4,stream-format=adts "
                 "! queue ! seg.audio_0 ")
        if self.audio_device:
            sound += (f"pulsesrc name=asrc device={self.audio_device} provide-clock=false buffer-time=40000 "
                      "latency-time=10000 ! audio/x-raw,rate=48000,channels=2 ! queue ! audioconvert ! audioresample "
                      "! audio/x-raw,format=S16LE,rate=48000,channels=2 ! mix. ")
        cut = (f"splitmuxsink name=seg muxer-factory=mpegtsmux reset-muxer=false send-keyframe-requests=false "
               f"async-finalize=false max-size-time={PIECE * Gst.SECOND} location={self.folder}/%05d.ts ")
        return cut + video + sound

    def _start_video(self, fd, node, width, height, fps):
        self.size = (width, height, fps)
        self._remove_folder()
        self.folder = tempfile.mkdtemp(prefix="tv-cast-", dir=os.environ.get("XDG_RUNTIME_DIR") or None)
        for hw in (True, False) if self.hw else (False,):
            name = "Intel hardware" if hw else "software"
            try:
                pipe = Gst.parse_launch(self._pipeline_desc(fd, node, width, height, fps, hw))
            except GLib.Error as e:
                self.log(f"{name} encoder unavailable: {e.message}")
                continue
            self.last_capture = time.monotonic()
            pipe.get_by_name("cap").get_static_pad("src").add_probe(Gst.PadProbeType.BUFFER, self._captured)
            pipe.get_by_name("par").get_static_pad("src").add_probe(Gst.PadProbeType.BUFFER, self._encoded)
            state = {"start": None, "wall": None, "fresh": True}
            bus = pipe.get_bus()
            bus.add_signal_watch()
            bus.connect("message", self._on_bus)
            bus.connect("message::element", self._on_piece, pipe, state)
            if pipe.set_state(Gst.State.PLAYING) == Gst.StateChangeReturn.FAILURE:
                bus.remove_signal_watch()
                pipe.set_state(Gst.State.NULL)
                self.log(f"{name} encoder failed to start")
                continue
            self.pipe, self.enc, self.hw = pipe, pipe.get_by_name("enc"), hw
            self.log(f"Encoding {width}x{height}@{fps} {self.bitrate} kbit/s ({name} H.264) for a Chromecast, "
                     + ("with sound" if self.audio_device else "without sound"))
            return
        raise RuntimeError("Could not start the video encoder")

    def _captured(self, _pad, _info):
        self.last_capture = time.monotonic()
        self.cap_frames = getattr(self, "cap_frames", 0) + 1
        return Gst.PadProbeReturn.OK

    def _encoded(self, _pad, info):
        self.nfrag = getattr(self, "nfrag", 0) + 1
        if self.codec is None:
            buf = info.get_buffer()
            head = buf.extract_dup(0, min(buf.get_size(), 200))
            sps = re.search(rb"\x00\x00\x01[\x67\x47\x27](...)", head, re.S)     # H.264's own description
            if sps:
                self.codec = "avc1." + sps[1].hex().upper()
                self.log(f"Video format {self.codec}")
        return Gst.PadProbeReturn.OK

    def _on_piece(self, _bus, msg, pipe, state):
        s = msg.get_structure()
        if s is None or self.pipe not in (None, pipe):
            return
        if s.get_name() == "splitmuxsink-fragment-opened":
            state["start"] = s.get_value("running-time")
            if state["wall"] is None:       # wall-clock time of the pipeline's time 0
                now = pipe.get_clock().get_time() - pipe.get_base_time()
                state["wall"] = time.time() - now / Gst.SECOND
        elif s.get_name() == "splitmuxsink-fragment-closed" and state["start"] is not None:
            path, start = s.get_value("location"), state["start"]
            try:
                with open(path, "rb") as f:
                    data = f.read()
                os.unlink(path)
            except OSError as e:
                self.log(f"a piece of video was lost: {e}")
                return
            seconds = (s.get_value("running-time") - start) / Gst.SECOND
            if data and seconds > 0:
                self.pieces.add(data, seconds, state["wall"] + start / Gst.SECOND, state["fresh"])
                state["fresh"] = False

    def _on_bus(self, bus, msg):
        # A problem with the sound only: go on with the picture and silence
        if msg.type == Gst.MessageType.ERROR and self.audio_device and msg.src.get_name() == "asrc":
            self.audio_device = None
            self.on_event("tv_audio_error", "sound")
        super()._on_bus(bus, msg)

    # The sound is part of the stream, so there's nothing to start or switch
    def _start_audio(self):
        pass

    def set_tv_sound(self, device, delay_ms=None):
        return False

    # -- http
    def url_for(self, tv_ip):
        return f"http://{netcast.local_ip_towards(tv_ip)}:{netcast.PORT}/hls/{self.secret}/tv.m3u8"

    def wait_ready(self, timeout=20):
        return self.pieces.wait(FIRST, timeout)

    def main_playlist(self):
        w, h, fps = self.size
        return ("#EXTM3U\n#EXT-X-VERSION:3\n"
                f"#EXT-X-STREAM-INF:BANDWIDTH={self.bitrate * 1250 + 200000},RESOLUTION={w}x{h},"
                f'FRAME-RATE={fps:.3f},CODECS="{self.codec or "avc1.42C01F"},mp4a.40.2"\nlive.m3u8\n')

    def serve_other(self, h, path):
        folder, _, name = path.rpartition("/")
        body = kind = None
        if not secrets.compare_digest(folder.encode(), f"/hls/{self.secret}".encode()):
            h.send_error(404)
            return True
        if h.command == "OPTIONS":
            body, kind = b"", "text/plain"
        elif name in ("tv.m3u8", "live.m3u8"):
            if self.wait_ready():
                body = (self.main_playlist() if name == "tv.m3u8" else self.pieces.playlist()).encode()
                kind = "application/vnd.apple.mpegurl"
        elif re.fullmatch(r"\d{1,9}\.ts", name):
            body, kind = self.pieces.get(int(name[:-3])), "video/mp2t"
            if body and h.command == "GET" and not getattr(self, "watched", False):
                self.watched = True
                self.log(f"TV {h.client_address[0]} is receiving video")
                self.on_event("tv_streaming", h.client_address[0])
        h.send_response(404 if body is None else 200)
        h.send_header("Access-Control-Allow-Origin", "*")
        h.send_header("Access-Control-Allow-Methods", "GET, HEAD, OPTIONS")
        h.send_header("Access-Control-Allow-Headers", "Range, Content-Type, Accept-Encoding")
        h.send_header("Access-Control-Allow-Private-Network", "true")
        h.send_header("Cache-Control", "no-cache, no-store")
        h.send_header("Content-Type", kind or "text/plain")
        h.send_header("Content-Length", str(len(body or b"")))
        h.end_headers()
        if h.command == "GET" and body:
            h.wfile.write(body)
        return True

    def stop(self):
        super().stop()
        self.pieces.close()
        self._remove_folder()

    def _remove_folder(self):
        folder, self.folder = self.folder, None
        if folder:
            shutil.rmtree(folder, ignore_errors=True)
