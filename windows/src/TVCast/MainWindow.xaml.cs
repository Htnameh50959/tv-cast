using System.ComponentModel;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TVCast.Core;
using WinCommon;
using Forms = System.Windows.Forms;

namespace TVCast;

public sealed record TvRow(Tv Tv)
{
    public string Name => Tv.Name;
    public string Detail => Tv.Ip + (Tv.Missing ? "  ·  not answering right now" : "");
}
public sealed record Choice(string Id, string Text);
public sealed class Saved
{
    public string Mode { get; set; } = "video";
    public string Output { get; set; } = "tv";
    public string? Encoder { get; set; }
    public Tv? LastTv { get; set; }
}

public partial class MainWindow : Window
{
    enum Phase { Idle, Starting, Casting, Stopping }
    static readonly string[] StepNames = ["Capture this screen", "Open on the TV", "Picture on the TV"];

    readonly string _settingsFile = Path.Combine(AppHost.DataDir, "settings.json"), _muteFile = Path.Combine(AppHost.DataDir, "muted.txt");
    readonly Saved _saved;
    readonly DispatcherTimer _scanTimer = new() { Interval = TimeSpan.FromSeconds(15) }, _leftTimer = new() { Interval = TimeSpan.FromSeconds(8) };
    Phase _phase = Phase.Idle;
    bool _scanning, _loading = true, _fullscreenTried;
    int _session;
    Tv? _tv;
    CastServer? _server;
    LgRemote? _remote;
    SoundRoute? _sound;
    string _soundOn = "pc";

    public MainWindow()
    {
        InitializeComponent();
        _saved = Load();
        AppHost.Logged += line => Dispatcher.BeginInvoke(() =>
        {
            if (LogBox.LineCount > 600) LogBox.Clear();
            LogBox.AppendText(line + "\n"); LogBox.ScrollToEnd();
        });
        (_saved.Mode == "live" ? Live : Smooth).IsChecked = true;
        var screens = Forms.Screen.AllScreens;
        ScreenBox.ItemsSource = screens.Select((s, i) => new Choice(s.DeviceName, $"Screen {i + 1} ({s.Bounds.Width}×{s.Bounds.Height}){(s.Primary ? ", main" : "")}")).ToList();
        ScreenBox.SelectedIndex = Math.Max(0, Array.FindIndex(screens, s => s.Primary));
        ScreenRow.Visibility = screens.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        SoundRoute.Recover(_muteFile, AppHost.Log);
        FillOutputs();
        _loading = false;
        SoundHint();
        _scanTimer.Tick += (_, _) => { if (_phase == Phase.Idle) Scan(); };
        _scanTimer.Start();
        _leftTimer.Tick += (_, _) =>
        {
            // A dropped connection is often just a Wi-Fi hiccup: keep going while the TV still talks to us.
            if (_server != null && _tv != null && _server.HeardFrom(_tv.Ip, 30)) return;
            _leftTimer.Stop();
            StopCast("The TV stopped showing the screen (browser closed or TV off).", closeTv: false);
        };
        Loaded += (_, _) =>
        {
            Scan();
            // TVCast.exe --cast 192.168.1.20 [--live]: start right away, e.g. from a desktop shortcut
            var args = Environment.GetCommandLineArgs();
            int at = Array.IndexOf(args, "--cast");
            if (args.Contains("--live")) Live.IsChecked = true;
            if (at > 0 && at + 1 < args.Length) { IpBox.Text = args[at + 1]; CastIp_Click(this, new RoutedEventArgs()); }
        };
    }

    public void ShowUp() { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); }

    // ------------------------------------------------------------ settings --
    Saved Load()
    {
        try { return JsonSerializer.Deserialize<Saved>(File.ReadAllText(_settingsFile)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException) { return new(); }
    }
    void Save() => AppHost.Try("saving settings", () => File.WriteAllText(_settingsFile, JsonSerializer.Serialize(_saved)));

    void Mode_Changed(object s, RoutedEventArgs e)
    {
        if (_loading) return;
        _saved.Mode = Live.IsChecked == true ? "live" : "video";
        Save(); SoundHint();
    }

    void FillOutputs()
    {
        var keep = (OutputBox.SelectedItem as Choice)?.Id ?? _saved.Output;
        List<Choice> list = [new("tv", "TV speakers"), new("pc", "This PC")];
        list.AddRange(SoundRoute.Others().Select(o => new Choice(o.Id, o.Name)));
        if (OutputBox.ItemsSource is List<Choice> old && old.SequenceEqual(list)) return;
        bool was = _loading; _loading = true;
        OutputBox.ItemsSource = list;
        OutputBox.SelectedItem = list.Find(c => c.Id == keep) ?? list[0];
        _loading = was;
    }

    string Output => (OutputBox.SelectedItem as Choice)?.Id ?? "tv";

    void Output_Changed(object s, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _saved.Output = Output; Save(); SoundHint();
        if (_phase != Phase.Casting || _server == null) return;
        RouteSound();
        _server.SetSound(_soundOn == "tv" ? _sound?.Buffer : null);
    }

    void SoundHint() => SoundNote.Text = (Live.IsChecked == true, Output) switch
    {
        (true, "tv") => "With Live, the TV can't play sound, so it stays on this PC.",
        (true, _) => "Sound plays without delay.",
        (_, "tv") => "This PC is muted while the TV plays the sound, in step with the picture.",
        (_, "pc") => "Sound on this PC will be 2 seconds ahead of the TV: Windows can't delay its own speakers. Pick the TV, or another speaker or headphones.",
        _ => "Sound is held back 2 seconds to match the TV picture.",
    };

    /// <summary>Sends the sound where it was asked to go, or leaves it on this PC if that fails.</summary>
    void RouteSound()
    {
        _sound?.Dispose(); _sound = null; _soundOn = "pc";
        bool live = (_server?.Options.IsLive) ?? Live.IsChecked == true;
        var to = Output;
        if (to == "pc" || live && to == "tv") return;
        try
        {
            _sound = to == "tv" ? new SoundRoute(AppHost.Log, _muteFile, true)
                : new SoundRoute(AppHost.Log, _muteFile, true, to, live ? TimeSpan.Zero : TimeSpan.FromSeconds(CastServer.Delay));
            _soundOn = to;
        }
        catch (Exception e)
        {
            AppHost.Log($"Sound stays on this PC: {e}");
            SoundNote.Text = $"Couldn't move the sound: {e.Message}";
        }
    }

    // ----------------------------------------------------------- finding --
    async void Scan()
    {
        if (_scanning) return;
        _scanning = true;
        FillOutputs();
        Searching.Text = "Searching…";
        List<Tv> found = [];
        try { found = await Task.Run(() => TvFinder.FindAsync()); }
        catch (Exception e) { AppHost.Log($"search failed: {e.Message}"); }
        if (_saved.LastTv is { } last && found.All(t => t.Ip != last.Ip)) found.Add(last with { Missing = true });
        TvList.ItemsSource = found.Select(t => new TvRow(t)).ToList();
        Searching.Text = "No TV found yet. Is it switched on and on the same network?";
        Searching.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _scanning = false;
    }

    void Refresh_Click(object s, RoutedEventArgs e) => Scan();
    void Cast_Click(object s, RoutedEventArgs e) => StartCast(((TvRow)((Button)s).Tag).Tv);
    void CastIp_Click(object s, RoutedEventArgs e)
    {
        if (IPAddress.TryParse(IpBox.Text.Trim(), out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) StartCast(new Tv(ip.ToString(), "LG TV"));
        else Message.Text = "Type the TV's address like 192.168.1.20. It's in the TV's network settings.";
    }
    void OpenLog_Click(object s, RoutedEventArgs e) => AppHost.Open(AppHost.DataDir);
    void Stop_Click(object s, RoutedEventArgs e) => StopCast("Casting stopped.");

    // ----------------------------------------------------------- casting --
    void Step(int i, string mark, string detail)
    {
        var t = new[] { Step0, Step1, Step2 }[i];
        t.Text = $"{mark}  {StepNames[i]}{(detail.Length > 0 ? "\n      " + detail : "")}";
        t.Opacity = mark == "○" ? .5 : 1;
    }

    void Status(string title, Color color)
    {
        StatusTitle.Text = title; Dot.Background = new SolidColorBrush(color);
        bool busy = _phase is Phase.Starting or Phase.Casting;
        StopButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        TvPanel.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        PicturePanel.IsEnabled = !busy;
    }

    async void StartCast(Tv tv)
    {
        if (_phase != Phase.Idle) return;
        _phase = Phase.Starting; _tv = tv; _fullscreenTried = false;
        int session = ++_session;
        bool Current() => session == _session && _phase == Phase.Starting;
        for (int i = 0; i < 3; i++) Step(i, "○", "");
        StepsPanel.Visibility = Visibility.Visible;
        Status($"Connecting to {tv.Name}…", Colors.Orange);
        Message.Text = "Getting ready… The first time takes a little longer.";
        AppHost.Log($"--- Casting to {tv.Name} ({tv.Ip})");
        Step(0, "●", "");
        var opt = Live.IsChecked == true ? CastOptions.Live : CastOptions.Smooth;
        var screen = (ScreenBox.SelectedItem as Choice)?.Id;
        CastServer? server = null;
        string url;
        try
        {
            var saved = _saved.Encoder;
            var (ffmpeg, encoder) = await Task.Run(() =>
            {
                if (opt.IsLive) return ("", "");
                var exe = BundledFfmpeg.Path();
                return (exe, saved ?? Core.Ffmpeg.PickEncoder(exe, opt.Fps, opt.Rate, AppHost.Log));
            });
            if (!Current()) return;
            if (!opt.IsLive && saved == null) { _saved.Encoder = encoder; Save(); }
            server = new CastServer(ffmpeg, AppHost.Log, (ev, d) => Dispatcher.BeginInvoke(() => { if (session == _session) OnEvent(ev, d); }));
            _server = server;
            RouteSound();
            // A new encoder choice next time if this one breaks: see OnEvent("error").
            var sound = _soundOn == "tv" ? _sound?.Buffer : null;
            await Task.Run(() => server.Start(new ScreenCapture(AppHost.Log, screen), opt, encoder, sound));
            url = $"http://{Net.LocalIpTowards(tv.Ip)}:{server.Port}/";
        }
        catch (Exception e) { AppHost.Log($"{e}"); if (session == _session) Fail(0, $"Couldn't start: {e.Message}"); return; }
        if (!Current()) { server.Dispose(); return; }
        Step(0, "✓", "");
        Step(1, "●", "Look at the TV: press OK on its remote if it asks.");
        Message.Text = "Opening on the TV… If Windows asks about the firewall, choose Allow.";
        var remote = _remote = new LgRemote(tv.Ip, Path.Combine(AppHost.DataDir, "lg-client-key.txt"), AppHost.Log, () => Dispatcher.BeginInvoke(() =>
        {
            if (!Current()) return;
            Step(1, "●", "The TV is asking: press OK on the TV remote."); Message.Text = "Press OK on the TV remote.";
        }));
        try
        {
            await Task.Run(() => remote.OpenUrlAsync(url));
            _saved.LastTv = tv with { Missing = false }; Save();
            if (!Current()) return;
            Step(1, "✓", ""); Step(2, "●", "Waiting for the picture…"); Message.Text = "Starting the picture…";
            await Task.Delay(25000);
            if (Current()) Fail(2, "The TV opened the page but never showed the picture. Usually Windows Firewall is blocking it: allow TVCast for private networks, then try again.");
        }
        catch (Exception e)
        {
            AppHost.Log($"opening on the TV: {e.Message}");
            if (!Current()) return;
            var m = e.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                ? "The TV said no. Stop, click Cast again and press OK on the TV remote when it asks."
                : "Couldn't reach the TV's remote control. Is it switched on and on the same network?";
            Step(1, "✕", m); Step(2, "●", $"You can also open {url} in the TV's web browser yourself."); Message.Text = m;
        }
    }

    void OnEvent(string ev, string detail)
    {
        if (_phase is not (Phase.Starting or Phase.Casting) || _server == null || _tv == null) return;
        switch (ev)
        {
            case "tv_playing" or "tv_mjpeg":
                _leftTimer.Stop();
                _phase = Phase.Casting;
                Step(0, "✓", ""); Step(1, "✓", "");
                Step(2, "✓", ev == "tv_playing" ? "Smooth video" : _server.Options.IsLive ? "Live, no delay" : "Picture mode (this TV can't play the live video)");
                Status($"Casting to {_tv.Name}", Color.FromRgb(48, 209, 88));
                Message.Text = "Your screen is on the TV. If the browser bar is still showing, press OK on the TV remote once.";
                if (!_fullscreenTried) { _fullscreenTried = true; MakeFullscreen(_server, _remote); }
                break;
            case "tv_streaming": _leftTimer.Stop(); break;
            case "tv_left" when _phase == Phase.Casting: _leftTimer.Start(); break;
            case "tv_no_audio" or "tv_audio_blocked" or "tv_audio_error" or "tv_audio_append_error" when _soundOn == "tv":
                AppHost.Log("Sound: the TV can't play it, so it plays on this PC");
                _sound?.Dispose(); _sound = null; _soundOn = "pc";
                _server.SetSound(null);
                SoundNote.Text = "The TV couldn't play the sound, so it's back on this PC.";
                break;
            case "error": _saved.Encoder = null; Save(); Fail(2, $"Video problem: {detail}"); break;
        }
    }

    static async void MakeFullscreen(CastServer server, LgRemote? remote)
    {
        for (int i = 0; i < 2 && remote != null; i++)
        {
            await Task.Delay(1000);
            if (server.TvFullscreen) return;
            try { await Task.Run(remote.ClickCenterAsync); }
            catch (Exception e) { AppHost.Log($"full screen click failed: {e.Message}"); return; }
            await Task.Delay(2500);
        }
        if (!server.TvFullscreen) AppHost.Log("TV did not go full screen: press OK on the TV remote once");
    }

    void Fail(int step, string why)
    {
        if (_phase is Phase.Idle or Phase.Stopping) return;
        StopCast(why, failed: true);
        Step(step, "✕", why);
    }

    void StopCast(string why, bool failed = false, bool closeTv = true)
    {
        if (_phase is Phase.Idle or Phase.Stopping) return;
        _phase = Phase.Stopping; _session++;
        _leftTimer.Stop();
        var (server, remote) = (_server, _remote);
        _server = null; _remote = null;
        _sound?.Dispose(); _sound = null; _soundOn = "pc";
        if (server != null) _closing = Task.Run(server.Dispose);
        if (closeTv && !failed && remote != null) _closing = Task.WhenAll(_closing, Task.Run(remote.CloseBrowserAsync));
        _phase = Phase.Idle;
        StepsPanel.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        Status(failed ? "Casting stopped" : "Ready to cast", failed ? Color.FromRgb(255, 69, 58) : Colors.Gray);
        Message.Text = why;
        AppHost.Log("--- " + why);
    }
    Task _closing = Task.CompletedTask;

    protected override void OnClosing(CancelEventArgs e)
    {
        StopCast("Closing");
        _closing.Wait(3000);        // let the TV's browser close and ffmpeg end
        base.OnClosing(e);
    }
}
