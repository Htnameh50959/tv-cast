// End-to-end check without a TV: Chrome plays the page the TV would open.
//   dotnet run -- video|live|pair
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TVCast.Core;

var mode = args.FirstOrDefault() ?? "video";
int bad = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) bad++; }

if (mode == "pair") await Pair(); else if (mode == "time") Time(); else if (mode == "tv") await FakeTv(); else await Cast();
Console.WriteLine(bad == 0 ? $"{mode}: all passed" : $"{mode}: {bad} FAILED");
return bad;

void Time()
{
    var f = new FakeScreen(1920, 1080) { Moving = true };
    var small = new byte[1280 * 720 * 4];
    for (int i = 0; i < 5; i++)
    {
        var sw = Stopwatch.StartNew(); double At() { var t = sw.Elapsed.TotalMilliseconds; sw.Restart(); return t; }
        var b = f.Grab(); double grab = At();
        Pictures.Scale(b, 1920, 1080, small, 1280, 720); double scale = At();
        int fast = Pictures.Jpeg(small, 1280, 720, 75, false).Length; double jf = At();
        int sharp = Pictures.Jpeg(b, 1920, 1080, 90, true).Length; double js = At();
        Console.WriteLine($"grab {grab:0.0} ms, scale {scale:0.0}, fast jpeg {jf:0.0} ({fast / 1024} KB), sharp jpeg {js:0.0} ({sharp / 1024} KB)");
    }
}

// A pretend LG TV on this computer: pairs, then plays whatever address it is told to open.
//   dotnet run -- tv [seconds]
async Task FakeTv()
{
    int secs = args.Length > 1 ? int.Parse(args[1]) : 30;
    var web = new HttpListener(); web.Prefixes.Add("http://127.0.0.1:3000/"); web.Start();
    Process? chrome = null;
    var profile = Path.Combine(Path.GetTempPath(), $"tvcast-chrome-tv-{Environment.ProcessId}");
    _ = Task.Run(async () =>
    {
        while (true)
        {
            var ctx = await web.GetContextAsync();
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            var path = ctx.Request.Url!.AbsolutePath;
            _ = Task.Run(async () =>
            {
                var buf = new byte[65536];
                try
                {
                    while (true)
                    {
                        var all = new MemoryStream(); WebSocketReceiveResult r;
                        do { r = await ws.ReceiveAsync(buf, default); if (r.MessageType == WebSocketMessageType.Close) return; all.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
                        var text = Encoding.UTF8.GetString(all.ToArray());
                        if (path == "/pointer") { if (text.Contains("click")) Console.WriteLine("TV: clicked"); continue; }
                        var m = JsonNode.Parse(text)!; var uri = (string?)m["uri"] ?? "register"; Console.WriteLine("TV: " + uri);
                        string reply = uri == "register" ? """{"type":"registered","id":"reg0","payload":{"client-key":"KEY1"}}"""
                            : $$$"""{"type":"response","id":"{{{(string?)m["id"]}}}","payload":{"socketPath":"ws://127.0.0.1:3000/pointer"}}""";
                        await ws.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, default);
                        if (m["payload"]?["target"] is { } t)
                        {
                            Console.WriteLine($"TV: opening {t}");
                            var psi = new ProcessStartInfo("google-chrome") { RedirectStandardError = true, RedirectStandardOutput = true };
                            foreach (var a in new[] { "--headless=new", "--disable-gpu", "--mute-audio", "--no-first-run", "--autoplay-policy=no-user-gesture-required", "--window-size=1280,720", "--remote-debugging-port=9333", $"--user-data-dir={profile}", (string)t! }) psi.ArgumentList.Add(a);
                            chrome = Process.Start(psi)!; chrome.BeginErrorReadLine(); chrome.BeginOutputReadLine();
                        }
                        if (uri.EndsWith("launcher/close")) { chrome?.Kill(true); chrome = null; }
                    }
                }
                catch (Exception e) when (e is WebSocketException or IOException) { }
            });
        }
    });
    await Task.Delay(secs * 1000);
    try { chrome?.Kill(true); chrome?.WaitForExit(3000); Directory.Delete(profile, true); } catch { }
}

async Task Pair()
{
    // resizing: a flat colour stays the same, a left/right split stays put, 4K goes through halving
    foreach (var (sw, sh, dw, dh) in new[] { (1920, 1080, 1280, 720), (3840, 2160, 1280, 720), (2560, 1440, 1280, 720), (1366, 768, 1280, 718) })
    {
        var a = new byte[sw * sh * 4]; var o = new byte[dw * dh * 4];
        for (int y = 0; y < sh; y++) for (int x = 0; x < sw; x++) BitConverter.TryWriteBytes(a.AsSpan((y * sw + x) * 4), x < sw / 2 ? 0xFF10C8FEu : 0xFFFF0180u);
        Pictures.Scale(a, sw, sh, o, dw, dh);
        uint At(int x, int y) => BitConverter.ToUInt32(o, (y * dw + x) * 4);
        bool Near(uint p, uint q) => Enumerable.Range(0, 4).All(i => Math.Abs((int)(p >> 8 * i & 255) - (int)(q >> 8 * i & 255)) <= 1);
        Check(Near(At(3, 3), 0xFF10C8FE) && Near(At(dw / 2 - 4, dh - 1), 0xFF10C8FE) && Near(At(dw - 1, dh - 1), 0xFFFF0180) && Near(At(dw / 2 + 4, 0), 0xFFFF0180), $"resizes {sw}x{sh} to {dw}x{dh} correctly");
    }
    Check(TvFinder.Parse("HTTP/1.1 200 OK\r\nLOCATION: http://1.2.3.4:1/\r\nSERVER: WebOS/4.1\r\n\r\n") == "http://1.2.3.4:1/", "finds an LG TV's answer");
    Check(TvFinder.Parse("HTTP/1.1 200 OK\r\nSERVER: Linux UPnP\r\n\r\n") == null, "ignores other devices");
    Check(Pictures.Fit(1920, 1200, 1280, 720) == (1152, 720), "keeps the shape of a 16:10 screen");
    Check(Pictures.Fit(1366, 768, 1920, 1080) == (1366, 768), "never enlarges");

    const int port = 38123;
    var got = new List<JsonObject>();
    var clicks = new List<string>();
    var web = new HttpListener(); web.Prefixes.Add($"http://127.0.0.1:{port}/"); web.Start();
    _ = Task.Run(async () =>
    {
        while (true)
        {
            var ctx = await web.GetContextAsync();
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            bool pointer = ctx.Request.Url!.AbsolutePath == "/pointer";
            _ = Task.Run(async () =>
            {
                var buf = new byte[65536];
                async Task Say(string t) => await ws.SendAsync(Encoding.UTF8.GetBytes(t), WebSocketMessageType.Text, true, default);
                try
                {
                    while (true)
                    {
                        var all = new MemoryStream(); WebSocketReceiveResult r;
                        do { r = await ws.ReceiveAsync(buf, default); if (r.MessageType == WebSocketMessageType.Close) return; all.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
                        var text = Encoding.UTF8.GetString(all.ToArray());
                        if (pointer) { lock (clicks) clicks.Add(text); continue; }
                        var m = JsonNode.Parse(text)!.AsObject(); lock (got) got.Add(m);
                        if ((string?)m["type"] == "register")
                        {
                            if (m["payload"]!["client-key"] == null) await Say("""{"type":"response","id":"reg0","payload":{"pairingType":"PROMPT"}}""");
                            await Say("""{"type":"registered","id":"reg0","payload":{"client-key":"KEY1"}}""");
                        }
                        else await Say($$$"""{"type":"response","id":"{{{(string?)m["id"]}}}","payload":{"socketPath":"ws://127.0.0.1:{{{port}}}/pointer"}}""");
                    }
                }
                catch { }
            });
        }
    });
    var key = Path.Combine(Path.GetTempPath(), $"lgkey-{Guid.NewGuid():N}");
    int prompts = 0;
    var tv = new LgRemote("127.0.0.1", key, Console.WriteLine, () => prompts++, port);
    await tv.OpenUrlAsync("http://pc:8090/");
    Check(prompts == 1 && File.ReadAllText(key) == "KEY1", "asks once to pair and saves the TV's key");
    Check((string?)got[^1]["payload"]!["target"] == "http://pc:8090/", "opens the TV browser at this computer");
    await tv.ClickCenterAsync();
    await Task.Delay(100);
    Check(prompts == 1 && got.Any(g => (string?)g["payload"]?["client-key"] == "KEY1"), "pairs without asking the second time");
    Check(clicks.Count == 19 && clicks[^1] == "type:click\n\n", "clicks the middle of the TV");
    await tv.CloseBrowserAsync();
    Check((string?)got[^1]["uri"] == "ssap://system.launcher/close", "closes the TV browser");
    File.Delete(key);
}

async Task Cast()
{
    bool live = mode == "live";
    var lines = new List<string>(); var events = new List<string>();
    var sound = live ? null : new SoundBuffer();
    using var server = new CastServer("ffmpeg", s => { lock (lines) lines.Add(s); }, (e, d) => { lock (events) events.Add(e + (e == "error" ? ":" + d : "")); });
    var screen = new FakeScreen(1920, 1080);
    server.Start(screen, live ? CastOptions.Live : CastOptions.Smooth, "libx264", sound, port: live ? 38201 : 38202);
    using var stop = new CancellationTokenSource();
    if (sound != null) _ = Task.Run(async () =>
    {
        double ph = 0; var b = new byte[4800 * 4 / 10];
        var sw = Stopwatch.StartNew(); long n = 0;
        while (!stop.IsCancellationRequested)
        {
            for (int i = 0; i < b.Length; i += 4) { short v = (short)(Math.Sin(ph += 0.0576) * 9000); BitConverter.TryWriteBytes(b.AsSpan(i), v); BitConverter.TryWriteBytes(b.AsSpan(i + 2), v); }
            sound.Write(b); n += 480;
            while (sw.Elapsed.TotalSeconds * 48000 < n) await Task.Delay(2);
        }
    });
    var profile = Path.Combine(Path.GetTempPath(), $"tvcast-chrome-{mode}-{Environment.ProcessId}");
    var psi = new ProcessStartInfo("google-chrome") { RedirectStandardError = true, RedirectStandardOutput = true };
    foreach (var a in new[] { "--headless=new", "--disable-gpu", "--mute-audio", "--no-first-run", "--autoplay-policy=no-user-gesture-required", "--window-size=1280,720", $"--user-data-dir={profile}", $"http://127.0.0.1:{server.Port}/" }) psi.ArgumentList.Add(a);
    using var chrome = Process.Start(psi)!; chrome.BeginErrorReadLine(); chrome.BeginOutputReadLine();
    screen.Moving = true;
    await Task.Delay(live ? 9000 : 26000);
    int liveBusy = 0;
    if (live) { lock (lines) liveBusy = lines.Count; screen.Moving = false; await Task.Delay(4000); }
    stop.Cancel();
    try { chrome.Kill(true); chrome.WaitForExit(3000); } catch { }
    lock (events) Console.WriteLine("events: " + string.Join(", ", events));
    List<string> log; lock (lines) log = [.. lines];
    foreach (var l in log.Where(l => !l.StartsWith("TV screen")).TakeLast(9)) Console.WriteLine("  " + l);
    var ev = events.ToArray();
    Check(!ev.Any(e => e.StartsWith("error")), "no errors");
    if (live)
    {
        var fps = log.Select(l => Regex.Match(l, @"shown_fps=([\d.]+)")).Where(m => m.Success).Select(m => double.Parse(m.Groups[1].Value)).ToList();
        Check(ev.Contains("tv_mjpeg"), "live pictures reach the page");
        Check(fps.Count > 0 && fps.Max() > 15, $"moving screen: {(fps.Count > 0 ? fps.Max() : 0)} pictures/s shown");
        Check(fps.Count > 0 && fps[^1] < 5, "still screen: no needless pictures");
    }
    else
    {
        var st = log.Where(l => l.StartsWith("TV stats")).Select(l => Regex.Match(l, @"delay=([\d.]+).*dec=(\d+)&drop=(\d+).*sound=(\w+)&abuf=([-\d.]+).*&w=(\d+)")).Where(m => m.Success).ToList();
        Check(ev.Contains("tv_playing"), "the video plays");
        Check(st.Count >= 3, $"{st.Count} status reports with sound");
        if (st.Count >= 3)
        {
            double d = st.Skip(2).Select(m => double.Parse(m.Groups[1].Value)).Order().ElementAt((st.Count - 2) / 2);
            Check(Math.Abs(d - 2) < 0.12, $"picture usually held {d:0.000} s behind (wanted 2.000)");
            double rate = (int.Parse(st[^1].Groups[2].Value) - int.Parse(st[0].Groups[2].Value)) / (3.0 * (st.Count - 1));
            Check(rate > 26, $"{rate:0.0} pictures/s decoded");
            Check(st[^1].Groups[4].Value == "on" && double.Parse(st[^1].Groups[5].Value) > 0.3, $"sound is on, {st[^1].Groups[5].Value} s buffered");
            Check(st[^1].Groups[6].Value == "1280", "1280 pixels wide");
        }
        Check(!ev.Any(e => e.Contains("audio") || e == "tv_mjpeg"), "no fallback to pictures or silence");
    }
    server.Dispose();
    try { Directory.Delete(profile, true); } catch { }
}

sealed class FakeScreen(int w, int h) : IFrameSource
{
    readonly byte[] _b = new byte[w * h * 4];
    int _x;
    public volatile bool Moving;
    public int Width => w; public int Height => h;
    public byte[] Grab()
    {
        if (!Moving && _x > 0) return _b;
        _x = (_x + 8) % (w - 200);
        Array.Fill(_b, (byte)40);
        for (int y = 300; y < 700; y++) _b.AsSpan((y * w + _x) * 4, 800).Fill((byte)(y & 255));
        return _b;
    }
    public void Dispose() { }
}
