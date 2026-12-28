using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TVCast.Core;

public sealed record Tv(string Ip, string Name, bool Missing = false);

public static class Net
{
    public static List<IPAddress> LocalIPv4() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct()];

    /// <summary>This computer's address on the network that reaches <paramref name="ip"/>.</summary>
    public static string LocalIpTowards(string ip)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(IPAddress.Parse(ip), 9);
        return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
    }
}

public static class TvFinder
{
    /// <summary>LG webOS TVs on every network this computer is on (SSDP).</summary>
    public static async Task<List<Tv>> FindAsync(double seconds = 3)
    {
        static byte[] Msg(string st) => Encoding.ASCII.GetBytes(
            $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {st}\r\n\r\n");
        byte[] lg = Msg("urn:lge-com:service:webos-second-screen:1"), all = Msg("ssdp:all");
        var found = new Dictionary<string, string?>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));

        // Windows sends multicast out of one network card only: ask on each of them.
        async Task Ask(IPAddress local)
        {
            try
            {
                using var u = new UdpClient(new IPEndPoint(local, 0));
                var to = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                foreach (var m in new[] { lg, all, lg }) await u.SendAsync(m, to);
                while (true)
                {
                    UdpReceiveResult r;
                    try { r = await u.ReceiveAsync(stop.Token); }
                    catch (SocketException) { continue; }
                    if (Parse(Encoding.UTF8.GetString(r.Buffer)) is { } loc)
                        lock (found) found.TryAdd(r.RemoteEndPoint.Address.ToString(), loc);
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
        }
        await Task.WhenAll(Net.LocalIPv4().Select(Ask));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var tvs = new List<Tv>();
        foreach (var (ip, loc) in found)
        {
            var name = "LG TV";
            try
            {
                var xml = await http.GetStringAsync(loc);
                int i = xml.IndexOf("<friendlyName>", StringComparison.Ordinal);
                if (i >= 0) name = WebUtility.HtmlDecode(xml[(i + 14)..].Split('<')[0].Trim());
            }
            catch (Exception) { }
            tvs.Add(new Tv(ip, name));
        }
        return tvs;
    }

    /// <summary>The description address in an answer from an LG webOS TV ("" if it gave none), null for anything else.</summary>
    public static string? Parse(string answer)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in answer.Split("\r\n"))
        {
            int i = line.IndexOf(':');
            if (i > 0) h[line[..i].Trim()] = line[(i + 1)..].Trim();
        }
        var who = h.GetValueOrDefault("SERVER", "") + h.GetValueOrDefault("ST", "");
        return who.Contains("webos", StringComparison.OrdinalIgnoreCase) ? h.GetValueOrDefault("LOCATION", "") : null;
    }
}

/// <summary>Minimal webOS remote (SSAP): pairs, opens and closes the browser, clicks.</summary>
public sealed class LgRemote(string ip, string keyFile, Action<string> log, Action? onPrompt = null, int port = 3000)
{
    const string Browser = "com.webos.app.browser";

    static async Task<ClientWebSocket> Connect(Uri uri, int seconds)
    {
        var ws = new ClientWebSocket();
        // The TV's certificate is its own; this is only ever a TV on the local network.
        if (uri.Scheme == "wss") ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var c = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await ws.ConnectAsync(uri, c.Token); return ws; }
        catch (OperationCanceledException) { ws.Dispose(); throw new TimeoutException("connect timed out"); }
        catch { ws.Dispose(); throw; }
    }

    async Task<ClientWebSocket> Open()
    {
        try { return await Connect(new Uri($"ws://{ip}:{port}"), 5); }
        catch (Exception) when (port == 3000)
        {
            // Newer TV software only takes the encrypted port.
            return await Connect(new Uri($"wss://{ip}:3001"), 5);
        }
    }

    static async Task Send(ClientWebSocket ws, string text) =>
        await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    static async Task<JsonObject> Receive(ClientWebSocket ws, int seconds)
    {
        using var c = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var buf = new byte[16384];
        var all = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult r;
            try { r = await ws.ReceiveAsync(buf, c.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("the TV timed out"); }
            if (r.MessageType == WebSocketMessageType.Close) throw new IOException("the TV closed the connection");
            all.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return JsonNode.Parse(all.ToArray())!.AsObject();
        }
    }

    async Task<List<JsonObject>> Session(params (string Uri, JsonObject Payload)[] requests)
    {
        using var res = typeof(LgRemote).Assembly.GetManifestResourceStream("lg_register.json")!;
        var payload = JsonNode.Parse(res)!.AsObject();
        if (File.Exists(keyFile)) payload["client-key"] = File.ReadAllText(keyFile).Trim();
        var replies = new List<JsonObject>();
        using var ws = await Open();
        await Send(ws, new JsonObject { ["type"] = "register", ["id"] = "reg0", ["payload"] = payload }.ToJsonString());
        while (true)
        {
            var m = await Receive(ws, 60);
            var type = (string?)m["type"];
            if (type == "response" && (string?)m["payload"]?["pairingType"] == "PROMPT") onPrompt?.Invoke();
            else if (type == "registered")
            {
                if ((string?)m["payload"]?["client-key"] is { Length: > 0 } key)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
                    File.WriteAllText(keyFile, key);
                }
                break;
            }
            else if (type == "error") throw new IOException((string?)m["error"] ?? "TV refused");
        }
        for (int i = 0; i < requests.Length; i++)
        {
            await Send(ws, new JsonObject { ["type"] = "request", ["id"] = $"r{i}", ["uri"] = requests[i].Uri, ["payload"] = requests[i].Payload }.ToJsonString());
            JsonObject m;
            do m = await Receive(ws, 15); while ((string?)m["id"] != $"r{i}");
            replies.Add(m);
        }
        return replies;
    }

    public async Task OpenUrlAsync(string url)
    {
        var r = (await Session(("ssap://system.launcher/open", new JsonObject { ["target"] = url })))[0];
        if ((string?)r["type"] == "error") throw new IOException((string?)r["error"] ?? "the TV couldn't open its browser");
    }

    public async Task CloseBrowserAsync()
    {
        try { await Session(("ssap://system.launcher/close", new JsonObject { ["id"] = Browser })); }
        catch (Exception e) { log($"close browser: {e.Message}"); }
    }

    /// <summary>Moves the TV pointer to the middle and clicks: the page takes that as a person's
    /// click and goes full screen.</summary>
    public async Task ClickCenterAsync()
    {
        var r = (await Session(("ssap://com.webos.service.networkinput/getPointerInputSocket", [])))[0];
        var path = (string?)r["payload"]?["socketPath"] ?? throw new IOException("the TV gave no pointer");
        using var ws = await Connect(new Uri(path), 5);
        static string Move(int dx, int dy) => $"type:move\ndx:{dx}\ndy:{dy}\ndown:0\n\n";
        foreach (var m in Enumerable.Repeat(Move(-200, -200), 10).Concat(Enumerable.Repeat(Move(80, 50), 8)).Append("type:click\n\n"))
        {
            await Send(ws, m);
            await Task.Delay(50);
        }
        await Task.Delay(300);
    }
}
