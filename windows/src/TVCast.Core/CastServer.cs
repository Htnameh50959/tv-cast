using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TVCast.Core;

public sealed record CastOptions(string Mode, int MaxWidth, int MaxHeight, int Fps, int Rate)
{
    public static readonly CastOptions Smooth = new("video", 1280, 720, 30, 6000);
    public static readonly CastOptions Live = new("live", 1920, 1080, 30, 90);
    public bool IsLive => Mode == "live";
}

/// <summary>16-bit stereo 48 kHz sound waiting to be sent to the TV.</summary>
public sealed class SoundBuffer
{
    readonly Lock _lock = new();
    readonly Queue<byte[]> _q = new();
    int _head, _bytes;
    const int Max = 48000 * 4 / 4;      // 250 ms: older sound is dropped rather than played late

    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_lock)
        {
            _q.Enqueue(pcm.ToArray());
            _bytes += pcm.Length;
            while (_bytes > Max && _q.Count > 1) { _bytes -= _q.Dequeue().Length - _head; _head = 0; }
        }
    }

    /// <summary>Fills the block, with silence where no sound was playing.</summary>
    public void Read(Span<byte> to)
    {
        lock (_lock)
        {
            int n = 0;
            while (n < to.Length && _q.Count > 0)
            {
                var b = _q.Peek();
                int k = Math.Min(b.Length - _head, to.Length - n);
                b.AsSpan(_head, k).CopyTo(to[n..]);
                n += k; _head += k; _bytes -= k;
                if (_head == b.Length) { _q.Dequeue(); _head = 0; }
            }
            to[n..].Clear();
        }
    }
}

/// <summary>Sends the screen to the TV's web browser over HTTP. Events can come from any thread.</summary>
public sealed class CastServer(string ffmpeg, Action<string> log, Action<string, string> onEvent) : IDisposable
{
    public const double Delay = 2.0;        // seconds the TV picture is held back in Smooth video
    const int LiveFastQuality = 75;
    const int LiveBusy = 3;                 // this many changes within LiveBusyWindow s = "busy screen"
    const double LiveBusyWindow = 0.3;

    sealed class Client
    {
        public readonly BlockingCollection<byte[]> Q = [];
        public bool NeedKey = true;
        public volatile bool Alive = true;
    }

    readonly Lock _lock = new();
    readonly List<Client> _video = [], _audio = [];
    readonly object _jpegGate = new();
    readonly ConcurrentDictionary<string, long> _seen = new();
    readonly Dictionary<string, (int N, long At)> _frameClients = [];
    readonly List<double> _keys = [];

    volatile bool _running;
    IFrameSource? _source;
    CastOptions _opt = CastOptions.Smooth;
    TcpListener? _listener;
    Ffmpeg? _venc, _aenc;
    SoundBuffer? _sound;
    byte[]? _init, _audioInit, _jpeg;
    string? _codec;
    uint _scale;
    double _videoZero, _audioZero;          // wall-clock time of media time 0
    int _jpegN, _mjpegClients, _sentVideo, _sentPictures, _skips;
    Thread? _pump;

    public string Encoder { get; private set; } = "";
    public volatile bool TvFullscreen;
    public int Port { get; private set; } = 8090;
    public CastOptions Options => _opt;

    static double Now() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    public void Start(IFrameSource source, CastOptions options, string? encoder = null, SoundBuffer? sound = null, int port = 8090)
    {
        _source = source; _opt = options; Port = port;
        // Bind first: a clash on the port should fail before anything else starts.
        for (int attempt = 0; ; attempt++)
        {
            try { _listener = new TcpListener(IPAddress.Any, port); _listener.Start(64); break; }
            catch (SocketException) when (attempt < 15) { Thread.Sleep(200); }
            catch (SocketException e) { throw new IOException($"Port {port} is used by another program ({e.Message})"); }
        }
        if (port == 0) Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _running = true;
        if (options.IsLive) { _codec = "mjpeg"; log($"Live pictures: up to {options.MaxWidth}x{options.MaxHeight}, {options.Fps} fps"); }
        else
        {
            Encoder = encoder ?? Ffmpeg.PickEncoder(ffmpeg, options.Fps, options.Rate, log);
            if (sound != null) StartSound(sound);
        }
        _pump = new Thread(options.IsLive ? LiveLoop : VideoLoop) { IsBackground = true, Name = "pictures", Priority = ThreadPriority.AboveNormal };
        _pump.Start();
        new Thread(Accept) { IsBackground = true, Name = "http" }.Start();
        new Thread(Stats) { IsBackground = true, Name = "stats" }.Start();
    }

    public bool HeardFrom(string ip, double seconds) =>
        _seen.TryGetValue(ip, out var t) && Stopwatch.GetElapsedTime(t).TotalSeconds < seconds;

    // ------------------------------------------------------- smooth video --
    void VideoLoop()
    {
        var src = _source!;
        var (w, h) = Pictures.Fit(src.Width, src.Height, _opt.MaxWidth, _opt.MaxHeight);
        var small = new byte[w * h * 4];
        var failures = new Queue<long>();
        while (_running)
        {
            try { EncodeUntilStopped(src, small, w, h); }
            catch (Exception e)
            {
                if (!_running) return;
                var why = _venc?.LastError is { Length: > 0 } x ? x : e.Message;
                log($"video error: {why}");
                while (failures.Count > 0 && Stopwatch.GetElapsedTime(failures.Peek()).TotalSeconds > 300) failures.Dequeue();
                failures.Enqueue(Stopwatch.GetTimestamp());
                if (failures.Count > 3) { onEvent("error", why); return; }
                if (failures.Count > 1 && Encoder != "libx264") { log("switching to the software encoder"); Encoder = "libx264"; }
                log("restarting the video…");
                DropVideoClients();     // the TV page reconnects and gets the new stream
            }
            finally { _venc?.Dispose(); _venc = null; _init = null; }
        }
    }

    void EncodeUntilStopped(IFrameSource src, byte[] small, int w, int h)
    {
        var enc = _venc = new Ffmpeg(ffmpeg, Ffmpeg.VideoArgs(Encoder, w, h, _opt.Fps, _opt.Rate));
        log($"Encoding {w}x{h}@{_opt.Fps} {_opt.Rate} kbit/s ({Encoder})");
        lock (_keys) _keys.Clear();
        var reader = new FragmentReader(OnVideoInit, OnVideoFragment);
        var output = new Thread(() => ReadAll(enc.Output, reader)) { IsBackground = true, Name = "video-out" };
        output.Start();
        // Picture number k shows the screen at zero + k/fps, so the TV page can work out
        // exactly how old the picture it's showing is.
        long start = Stopwatch.GetTimestamp();
        _videoZero = Now();
        long k = 0;
        while (_running)
        {
            double due = (double)k / _opt.Fps - Stopwatch.GetElapsedTime(start).TotalSeconds;
            if (due > 0.001) Thread.Sleep(TimeSpan.FromSeconds(due));
            if (!enc.Alive || !output.IsAlive) throw new IOException("the video encoder stopped");
            Pictures.Scale(src.Grab(), src.Width, src.Height, small, w, h);
            // After a hiccup, repeat the picture to catch up: the timeline must never slip.
            long want = (long)(Stopwatch.GetElapsedTime(start).TotalSeconds * _opt.Fps) + 1;
            do { enc.Input.Write(small); k++; } while (k < want && _running);
            enc.Input.Flush();
            if (_mjpegClients > 0) Publish(Pictures.Jpeg(small, w, h, 80, false));
        }
    }

    static void ReadAll(Stream s, FragmentReader r)
    {
        var buf = new byte[1 << 16];
        try { int n; while ((n = s.Read(buf)) > 0) r.Feed(buf.AsSpan(0, n)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    void OnVideoInit(byte[] init)
    {
        _scale = Mp4.TimeScale(init);
        _codec = Mp4.CodecString(init);
        _init = init;
        log($"Video format {_codec}");
    }

    void OnVideoFragment(byte[] moof, byte[] frag)
    {
        bool key = Mp4.FragmentIsKey(moof);
        if (key && _scale > 0 && Mp4.FragmentTime(moof) is ulong t)
            lock (_keys) { _keys.Add((double)t / _scale); if (_keys.Count > 20) _keys.RemoveAt(0); }
        _sentVideo++;
        lock (_lock)
            foreach (var c in _video)
            {
                if (c.NeedKey) { if (!key) continue; c.NeedKey = false; }
                if (c.Q.Count > 20)     // the TV fell behind: skip ahead to the next keyframe
                {
                    while (c.Q.TryTake(out _)) { }
                    c.NeedKey = true; _skips++;
                    continue;
                }
                c.Q.Add(frag);
            }
    }

    void DropVideoClients() { lock (_lock) foreach (var c in _video) c.Alive = false; }

    // --------------------------------------------------------------- live --
    void LiveLoop()
    {
        var src = _source!;
        var (w, h) = Pictures.Fit(src.Width, src.Height, _opt.MaxWidth, _opt.MaxHeight);
        var (fw, fh) = Pictures.Fit(src.Width, src.Height, 1280, 720);
        byte[] last = new byte[src.Width * src.Height * 4], fast = new byte[fw * fh * 4];
        var changes = new Queue<long>();
        bool first = true, sharpSent = false;
        // Sharp pictures take longer to make: on a thread of their own, one at a time, so
        // they never hold up the fast ones.
        var sharp = new byte[w * h * 4];
        Task making = Task.CompletedTask;
        double gap = 1.0 / _opt.Fps;
        int failures = 0;
        while (_running)
        {
            long began = Stopwatch.GetTimestamp();
            try
            {
                var frame = src.Grab();
                bool changed = first || !frame.AsSpan(0, last.Length).SequenceEqual(last);
                first = false;
                if (changed)
                {
                    Buffer.BlockCopy(frame, 0, last, 0, last.Length);
                    changes.Enqueue(began);
                    if (changes.Count > LiveBusy) changes.Dequeue();
                    sharpSent = false;
                }
                // Busy (scrolling, video): small pictures that arrive fast. Calm: full size, crisp text.
                bool busy = changes.Count == LiveBusy && Stopwatch.GetElapsedTime(changes.Peek()).TotalSeconds < LiveBusyWindow;
                if (busy && changed)
                {
                    Pictures.Scale(last, src.Width, src.Height, fast, fw, fh);
                    Publish(Pictures.Jpeg(fast, fw, fh, LiveFastQuality, false));
                }
                else if (!busy && !sharpSent && making.IsCompleted)
                {
                    if (making.IsFaulted) throw making.Exception.GetBaseException();
                    Pictures.Scale(last, src.Width, src.Height, sharp, w, h);
                    int n = Volatile.Read(ref _jpegN);
                    making = Task.Run(() => Publish(Pictures.Jpeg(sharp, w, h, _opt.Rate, true), n));
                    sharpSent = true;
                }
                failures = 0;
            }
            catch (Exception e)
            {
                if (!_running) return;
                log($"live picture: {e.Message}");
                if (++failures > 20) { onEvent("error", e.Message); return; }
            }
            double left = gap - Stopwatch.GetElapsedTime(began).TotalSeconds;
            if (left > 0.001) Thread.Sleep(TimeSpan.FromSeconds(left));
        }
    }

    /// <param name="after">Skip it if another picture went out since number <paramref name="after"/>: never go back to an older one.</param>
    void Publish(byte[] jpeg, int after = -1)
    {
        lock (_jpegGate) { if (after >= 0 && _jpegN != after) return; _jpeg = jpeg; _jpegN++; Monitor.PulseAll(_jpegGate); }
    }

    // --------------------------------------------------------------- sound --
    void StartSound(SoundBuffer sound)
    {
        var enc = new Ffmpeg(ffmpeg, Ffmpeg.AudioArgs());
        _audioInit = null; _sound = sound; _aenc = enc;
        var reader = new FragmentReader(init => _audioInit = init, (_, frag) =>
        {
            lock (_lock)
                foreach (var c in _audio)
                {
                    if (c.Q.Count > 100) while (c.Q.TryTake(out _)) { }
                    c.Q.Add(frag);
                }
        });
        new Thread(() => ReadAll(enc.Output, reader)) { IsBackground = true, Name = "sound-out" }.Start();
        new Thread(() =>
        {
            // Steady sound, silence included, a little behind so captured blocks are there in time.
            const double lag = 0.06;
            long start = Stopwatch.GetTimestamp(), sent = 0;
            _audioZero = Now();
            var block = new byte[480 * 4];
            try
            {
                while (_running && _aenc == enc)
                {
                    long want = (long)((Stopwatch.GetElapsedTime(start).TotalSeconds - lag) * 48000);
                    if (sent + 480 > want) { Thread.Sleep(5); continue; }
                    sound.Read(block);
                    enc.Input.Write(block);
                    enc.Input.Flush();
                    sent += 480;
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                if (_running && _aenc == enc)
                {
                    log($"sound error: {(enc.LastError.Length > 0 ? enc.LastError : e.Message)} (the picture keeps going)");
                    StopSound();
                    onEvent("tv_audio_error", e.Message);
                }
            }
        }) { IsBackground = true, Name = "sound-in" }.Start();
        log("Sending sound to the TV (AAC 160 kbit/s)");
    }

    void StopSound()
    {
        var enc = _aenc;
        _aenc = null; _audioInit = null; _sound = null;
        enc?.Dispose();
        lock (_lock) foreach (var c in _audio) c.Alive = false;
    }

    /// <summary>Turns the TV's sound on or off during a cast. The TV page reconnects for a moment.</summary>
    public void SetSound(SoundBuffer? sound)
    {
        if (_opt.IsLive || !_running || ReferenceEquals(sound, _sound)) return;
        StopSound();
        if (sound != null) StartSound(sound);
        DropVideoClients();
        log($"TV page reconnects to {(sound != null ? "add" : "drop")} the TV sound");
    }

    // ---------------------------------------------------------------- http --
    void Accept()
    {
        while (_running)
        {
            TcpClient c;
            try { c = _listener!.AcceptTcpClient(); }
            catch (Exception) { if (!_running) return; continue; }
            new Thread(() => Serve(c)) { IsBackground = true, Name = "tv" }.Start();
        }
    }

    void Serve(TcpClient tcp)
    {
        using var _ = tcp;
        try
        {
            tcp.NoDelay = true;
            // If the TV stops reading (Wi-Fi drop, TV asleep), give up on this connection;
            // the TV page reconnects by itself.
            tcp.SendTimeout = tcp.ReceiveTimeout = 15000;
            var ip = ((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.ToString();
            using var s = tcp.GetStream();
            var reader = new StreamReader(s, Encoding.ASCII, false, 2048, true);
            while (_running)
            {
                var line = reader.ReadLine();
                if (string.IsNullOrEmpty(line)) return;
                int lines = 0;
                while (reader.ReadLine() is { Length: > 0 }) if (++lines > 100) return;
                var parts = line.Split(' ');
                if (parts.Length < 2 || parts[0] != "GET") { Reply(s, 405, "text/plain", "GET only"u8); return; }
                _seen[ip] = Stopwatch.GetTimestamp();
                int i = parts[1].IndexOf('?');
                var path = i < 0 ? parts[1] : parts[1][..i];
                var query = i < 0 ? "" : parts[1][(i + 1)..];
                if (!Route(s, tcp, ip, path, query)) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        catch (Exception e) { log($"web server: {e.Message}"); }
    }

    static void Reply(Stream s, int code, string type, ReadOnlySpan<byte> body)
    {
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(code == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\n" +
            $"Cache-Control: no-cache, no-store\r\nContent-Length: {body.Length}\r\n\r\n");
        s.Write([.. head, .. body]);
    }

    static void StreamHead(Stream s, string type) => s.Write(Encoding.ASCII.GetBytes(
        $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nCache-Control: no-cache, no-store\r\nConnection: close\r\n\r\n"));

    bool Route(Stream s, TcpClient tcp, string ip, string path, string q)
    {
        switch (path)
        {
            case "/live": ServeVideo(s, tcp, ip); return false;
            case "/audio": ServeAudio(s, ip); return false;
            case "/mjpeg": ServeMjpeg(s, tcp, ip); return false;
            case "/frame": ServeFrame(s, ip, q); return true;
            case "/clock": Reply(s, 200, "application/json", Encoding.ASCII.GetBytes(Clock())); return true;
            case "/hello":
                var what = q.Split('&')[0];
                if (what == "screen") TvFullscreen = q.Contains("fs=1");
                int t = q.LastIndexOf("&t=", StringComparison.Ordinal);
                if (what is "stats" or "screen" or "ping" or "alive") log("TV " + (t < 0 ? q : q[..t]));
                else { log($"TV says: {what}"); onEvent("tv_" + what.Replace('-', '_'), ip); }
                Reply(s, 200, "text/plain", "ok"u8);
                return true;
            case "/favicon.ico": Reply(s, 404, "text/plain", default); return true;
            default:
                for (int i = 0; _codec == null && _running && i < 100; i++) Thread.Sleep(100);
                using (var res = typeof(CastServer).Assembly.GetManifestResourceStream("page.html")!)
                {
                    var page = new StreamReader(res).ReadToEnd()
                        .Replace("__CODEC__", _codec ?? "avc1.640028").Replace("__MODE__", _opt.Mode)
                        .Replace("__DELAY__", Num(Delay)).Replace("__AUDIO__", _aenc != null ? "1" : "0")
                        .Replace("Connecting to the laptop", "Connecting to the computer");
                    Reply(s, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(page));
                }
                onEvent("tv_page", ip);
                return true;
        }
    }

    static string Num(double d) => d.ToString("0.0#####", CultureInfo.InvariantCulture);

    string Clock()
    {
        string keys;
        lock (_keys) keys = string.Join(",", _keys.Select(Num));
        return $"{{\"now\":{Num(Now())},\"media\":{(_init != null ? Num(_videoZero) : "null")},\"keys\":[{keys}]," +
               $"\"amedia\":{(_audioInit != null ? Num(_audioZero) : "null")},\"ashift\":0.0,\"delay\":{Num(Delay)}}}";
    }

    void ServeVideo(Stream s, TcpClient tcp, string ip)
    {
        tcp.SendBufferSize = 512 * 1024;
        for (int i = 0; _init == null && _running && i < 200; i++) Thread.Sleep(50);
        if (_init is not { } init) { Reply(s, 503, "text/plain", "video not ready"u8); return; }
        var c = new Client();
        lock (_lock) _video.Add(c);
        StreamHead(s, "video/mp4");
        s.Write(init);
        log($"TV {ip} is receiving video");
        onEvent("tv_streaming", ip);
        try { while (c.Alive && _running) if (c.Q.TryTake(out var f, 1000)) s.Write(f); }
        finally
        {
            bool others;
            lock (_lock) { _video.Remove(c); others = _video.Count > 0; }
            log($"TV {ip} stopped receiving video");
            if (!others) onEvent("tv_left", ip);
        }
    }

    void ServeAudio(Stream s, string ip)
    {
        for (int i = 0; _audioInit == null && _aenc != null && i < 200; i++) Thread.Sleep(50);
        if (_audioInit is not { } init) { Reply(s, 503, "text/plain", "no sound"u8); return; }
        var c = new Client();
        lock (_lock) _audio.Add(c);
        StreamHead(s, "audio/mp4");
        s.Write(init);
        log($"TV {ip} is receiving sound");
        try { while (c.Alive && _running) if (c.Q.TryTake(out var f, 1000)) s.Write(f); }
        finally { lock (_lock) _audio.Remove(c); }
    }

    (byte[]? Data, int N) WaitJpeg(int last, int ms)
    {
        long began = Stopwatch.GetTimestamp();
        lock (_jpegGate)
        {
            while (_running && (_jpeg == null || _jpegN == last))
            {
                int left = ms - (int)Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                if (left <= 0) break;
                Monitor.Wait(_jpegGate, left);
            }
            return (_jpeg, _jpegN);
        }
    }

    void ServeFrame(Stream s, string ip, string q)
    {
        var id = q.Split('&').FirstOrDefault(x => x.StartsWith("c="))?[2..] ?? ip;
        bool known; int last;
        lock (_lock) { known = _frameClients.TryGetValue(id, out var x); last = known ? x.N : -1; }
        if (!known) { log($"TV {ip} is receiving live pictures"); onEvent("tv_streaming", ip); }
        var (data, n) = WaitJpeg(last, 3000);
        if (data == null) { Reply(s, 503, "text/plain", "no picture yet"u8); return; }
        Reply(s, 200, "image/jpeg", data);
        _sentPictures++;
        lock (_lock) _frameClients[id] = (n, Stopwatch.GetTimestamp());
    }

    void ServeMjpeg(Stream s, TcpClient tcp, string ip)
    {
        tcp.SendBufferSize = 128 * 1024;
        StreamHead(s, "multipart/x-mixed-replace; boundary=frame");
        Interlocked.Increment(ref _mjpegClients);
        log($"TV {ip} is receiving pictures (MJPEG)");
        onEvent("tv_streaming", ip);
        int last = -1;
        try
        {
            while (_running)
            {
                byte[]? data; (data, last) = WaitJpeg(last, 5000);
                if (data == null) continue;
                s.Write([.. Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {data.Length}\r\n\r\n"), .. data, .. "\r\n"u8]);
                _sentPictures++;
            }
        }
        finally { if (Interlocked.Decrement(ref _mjpegClients) == 0) onEvent("tv_left", ip); }
    }

    void Stats()
    {
        int video = 0, pictures = 0;
        while (_running)
        {
            for (int i = 0; i < 50 && _running; i++) Thread.Sleep(100);
            if (!_running) return;
            log(_opt.IsLive ? $"computer: {(_sentPictures - pictures) / 5.0:0.0} pictures/s sent to the TV, ~{(_jpeg?.Length ?? 0) / 1024} KB each"
                : $"computer: {(_sentVideo - video) / 5.0:0.0} fps encoded, skips={_skips}");
            video = _sentVideo; pictures = _sentPictures;
        }
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        lock (_lock) { foreach (var c in _video) c.Alive = false; }
        lock (_jpegGate) Monitor.PulseAll(_jpegGate);
        StopSound();
        try { _venc?.Dispose(); } catch { }
        try { _listener?.Stop(); } catch { }
        _pump?.Join(2000);
        _source?.Dispose();
    }
}
