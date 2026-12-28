using System.Diagnostics;

namespace TVCast.Core;

/// <summary>Runs ffmpeg with raw pictures or sound going in and fragmented MP4 coming out.</summary>
public sealed class Ffmpeg : IDisposable
{
    readonly Process _p;
    public Stream Input => _p.StandardInput.BaseStream;
    public Stream Output => _p.StandardOutput.BaseStream;
    public bool Alive => !_p.HasExited;
    public string LastError { get; private set; } = "";

    public Ffmpeg(string exe, IEnumerable<string> args)
    {
        var si = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) si.ArgumentList.Add(a);
        _p = Process.Start(si) ?? throw new IOException("ffmpeg didn't start");
        _p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LastError = e.Data; };
        _p.BeginErrorReadLine();
    }

    static readonly string[] Quiet = ["-hide_banner", "-loglevel", "error", "-nostats"];
    static readonly string[] Fragments =
        ["-movflags", "frag_every_frame+empty_moov+default_base_moof", "-flush_packets", "1", "-f", "mp4", "pipe:1"];

    /// <summary>H.264 encoders to try, fastest first. The last one is software and always there.</summary>
    public static readonly string[] Encoders = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264"];

    static string[] EncoderArgs(string enc, int fps, int kbit)
    {
        string[] rate = ["-b:v", $"{kbit}k", "-maxrate", $"{kbit}k", "-bufsize", $"{kbit / 2}k", "-g", $"{fps}", "-bf", "0"];
        string[] own = enc switch
        {
            "h264_nvenc" => ["-preset", "p3", "-tune", "ull", "-rc", "cbr", "-profile:v", "baseline", "-zerolatency", "1"],
            "h264_qsv" => ["-preset", "veryfast", "-profile:v", "baseline", "-async_depth", "1", "-look_ahead", "0"],
            "h264_amf" => ["-usage", "ultralowlatency", "-quality", "speed", "-profile:v", "constrained_baseline"],
            "h264_mf" => ["-hw_encoding", "1", "-scenario", "live_streaming"],
            _ => ["-preset", "veryfast", "-tune", "zerolatency", "-profile:v", "baseline", "-threads", "4", "-sc_threshold", "0"],
        };
        string fmt = enc is "h264_qsv" or "h264_mf" or "h264_amf" ? "nv12" : "yuv420p";
        return ["-vf", $"scale=out_color_matrix=bt709:out_range=tv,format={fmt}", "-c:v", enc, .. own, .. rate,
                "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709"];
    }

    public static string[] VideoArgs(string enc, int w, int h, int fps, int kbit) =>
        [.. Quiet, "-f", "rawvideo", "-pix_fmt", "bgra", "-video_size", $"{w}x{h}", "-framerate", $"{fps}", "-i", "pipe:0",
         "-an", .. EncoderArgs(enc, fps, kbit), .. Fragments];

    public static string[] AudioArgs() =>
        [.. Quiet, "-f", "s16le", "-ar", "48000", "-ac", "2", "-probesize", "32", "-analyzeduration", "0", "-i", "pipe:0",
         "-vn", "-c:a", "aac", "-b:a", "160k", "-use_editlist", "0", .. Fragments];

    /// <summary>The first encoder that really works on this computer (tried with a few blank pictures).</summary>
    public static string PickEncoder(string exe, int fps, int kbit, Action<string> log)
    {
        foreach (var enc in Encoders[..^1])
        {
            try
            {
                string[] args = [.. Quiet, "-f", "lavfi", "-i", $"color=black:s=1280x720:r={fps}", "-frames:v", "8",
                                 .. EncoderArgs(enc, fps, kbit), "-f", "null", "-"];
                using var f = new Ffmpeg(exe, args);
                f.Input.Close();
                if (f._p.WaitForExit(6000) && f._p.ExitCode == 0) return enc;
                log($"{enc}: not usable here");
            }
            catch (Exception e) { log($"{enc}: {e.Message}"); }
        }
        return Encoders[^1];
    }

    public void Dispose()
    {
        try { Input.Close(); } catch { }
        try { if (!_p.WaitForExit(300)) _p.Kill(true); } catch { }
        _p.Dispose();
    }
}
