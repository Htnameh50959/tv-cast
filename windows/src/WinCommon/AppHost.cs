using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace WinCommon;

/// <summary>What all three apps share: folders, log file, one running copy, crash reports, start with Windows.</summary>
public static class AppHost
{
    static readonly Lock Gate = new();
    static Mutex? _mutex;
    static EventWaitHandle? _wake;

    public static string Name { get; private set; } = "App";
    public static string DataDir { get; private set; } = "";
    public static string LogPath => Path.Combine(DataDir, "log.txt");
    public static event Action<string>? Logged;

    /// <summary>False when another copy is already running (it is asked to show its window).</summary>
    public static bool Start(string name, Action showWindow)
    {
        Name = name;
        DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name);
        Directory.CreateDirectory(DataDir);
        _mutex = new Mutex(true, $@"Local\{name}-running", out bool first);
        _wake = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}-show");
        if (!first) { _wake.Set(); return false; }
        try { if (new FileInfo(LogPath) is { Exists: true, Length: > 1_000_000 }) File.Move(LogPath, LogPath + ".old", true); } catch (IOException) { }
        Log($"--- {name} started, Windows {Environment.OSVersion.Version}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"CRASH: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => { Log($"background error: {e.Exception.GetBaseException()}"); e.SetObserved(); };
        Application.Current.DispatcherUnhandledException += (_, e) =>
        {
            Log($"error: {e.Exception}");
            e.Handled = true;       // keep running: one failed click shouldn't end a cast or a phone link
        };
        ThreadPool.RegisterWaitForSingleObject(_wake, (_, _) => Application.Current?.Dispatcher.BeginInvoke(showWindow), null, -1, false);
        return true;
    }

    public static void Log(string text)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {text}";
        lock (Gate) { try { File.AppendAllText(LogPath, line + Environment.NewLine); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        Logged?.Invoke(line);
    }

    /// <summary>Runs something optional; a failure is logged and reported as false.</summary>
    public static bool Try(string what, Action run)
    {
        try { run(); return true; }
        catch (Exception e) { Log($"{what}: {e.Message}"); return false; }
    }

    public static bool Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); return true; }
        catch (Exception e) { Log($"open {target}: {e.Message}"); return false; }
    }

    public static void ShowInFolder(string path)
    {
        if (Directory.Exists(path)) Open(path);
        else Try("show in folder", () => Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose());
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool StartsWithWindows
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(Name) is string s && s.Contains(Environment.ProcessPath ?? "?", StringComparison.OrdinalIgnoreCase); }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(Name, $"\"{Environment.ProcessPath}\" --tray"); else k.DeleteValue(Name, false);
        }
    }

    public static Tray AddTray(string tip, Action open, params (string Text, Action Run)[] items) => new(tip, open, items);
}

/// <summary>The icon next to the clock.</summary>
public sealed class Tray : IDisposable
{
    readonly Forms.NotifyIcon _icon;
    Action? _onBalloon;

    public Tray(string tip, Action open, (string Text, Action Run)[] items)
    {
        using var s = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        _icon = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(s), Text = tip, Visible = true, ContextMenuStrip = new Forms.ContextMenuStrip() };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
        _icon.BalloonTipClicked += (_, _) => _onBalloon?.Invoke();
        foreach (var (text, run) in items)
            if (text == "-") _icon.ContextMenuStrip.Items.Add(new Forms.ToolStripSeparator());
            else _icon.ContextMenuStrip.Items.Add(text, null, (_, _) => run());
    }

    public string Tip { set => _icon.Text = value.Length > 120 ? value[..120] : value; }

    public void Notify(string title, string text, Action? click = null)
    {
        _onBalloon = click;
        _icon.ShowBalloonTip(6000, title, text.Length == 0 ? " " : text, Forms.ToolTipIcon.None);
    }

    public void Dispose() { _icon.Visible = false; _icon.Dispose(); }
}
