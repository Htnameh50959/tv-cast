using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using TVCast.Core;

namespace WinCommon;

public sealed record Speaker(string Id, string Name);

/// <summary>Records what the computer plays and sends it elsewhere: to the TV, or late to other
/// speakers. The computer's own speakers are muted meanwhile and put back afterwards.</summary>
public sealed class SoundRoute : IDisposable
{
    readonly Action<string> _log;
    readonly MMDevice _device;
    readonly string _id;
    readonly WasapiLoopbackCapture _capture;
    readonly BufferedWaveProvider _in;
    readonly IWaveProvider _pcm;
    readonly byte[] _block = new byte[48000 * 4];
    readonly bool _wasMuted;
    readonly string _muteFile;
    WasapiOut? _out;
    WasapiOut? _silence;
    BufferedWaveProvider? _late;
    Timer? _watch;
    int _silentWhilePlaying;
    volatile float _peak;
    bool _disposed;

    public SoundBuffer Buffer { get; } = new();
    public string Name => _device.FriendlyName;

    /// <param name="to">Speakers to play on <paramref name="delay"/> later, or null to only fill <see cref="Buffer"/>.</param>
    public SoundRoute(Action<string> log, string muteFile, bool mute, string? to = null, TimeSpan delay = default)
    {
        _log = log; _muteFile = muteFile;
        using var all = new MMDeviceEnumerator();
        _device = all.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (to == _device.ID) throw new InvalidOperationException("Those speakers are the ones Windows is already using. Pick a different pair.");
        _id = _device.ID;
        _capture = new WasapiLoopbackCapture(_device);
        _in = new BufferedWaveProvider(_capture.WaveFormat, TimeSpan.FromSeconds(1)) { DiscardOnBufferOverflow = true, ReadFully = false };
        ISampleProvider s = _in.ToSampleProvider();
        if (s.WaveFormat.Channels == 1) s = new MonoToStereoSampleProvider(s);
        else if (s.WaveFormat.Channels > 2) s = new MultiplexingSampleProvider([s], 2);     // front left and right
        if (s.WaveFormat.SampleRate != 48000) s = new WdlResamplingSampleProvider(s, 48000);
        _pcm = new SampleToWaveProvider16(s);
        if (to != null)
        {
            _late = new BufferedWaveProvider(new WaveFormat(48000, 16, 2), delay + TimeSpan.FromSeconds(3)) { DiscardOnBufferOverflow = true };
            _late.AddSamples(new byte[(int)(delay.TotalSeconds * 48000) * 4], 0, (int)(delay.TotalSeconds * 48000) * 4);
            _out = new WasapiOut(all.GetDevice(to), AudioClientShareMode.Shared, true, 60);
            _out.Init(_late);
        }
        _capture.DataAvailable += OnData;
        // Windows gives no sound data at all while nothing plays. Playing silence keeps it
        // coming, so the delay to the other speakers stays exact.
        _silence = new WasapiOut(_device, AudioClientShareMode.Shared, true, 100);
        _silence.Init(new SilenceProvider(new WaveFormat(48000, 16, 2)));
        _silence.Play();
        _capture.StartRecording();
        _out?.Play();
        using var volume = new SpeakerVolume(_id);
        _wasMuted = volume.Muted;
        if (mute && !_wasMuted)
        {
            File.WriteAllText(_muteFile, _device.ID);       // so a crash can't leave the computer silent
            volume.Muted = true;
            _watch = new Timer(_ => CheckMute(), null, 1000, 500);
        }
        log($"Sound: recording {Name}{(mute ? ", muted here" : "")}");
    }

    void OnData(object? _, WaveInEventArgs e)
    {
        if (_disposed || e.BytesRecorded == 0) return;
        _in.AddSamples(e.Buffer, 0, e.BytesRecorded);
        int n;
        while ((n = _pcm.Read(_block, 0, _block.Length)) > 0)
        {
            int peak = 0;
            for (int i = 0; i + 1 < n; i += 16) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(_block, i)));
            _peak = Math.Max(_peak, peak / 32768f);
            Buffer.Write(_block.AsSpan(0, n));
            _late?.AddSamples(_block, 0, n);
        }
    }

    /// <summary>With some sound cards, muting also silences the recording. Then an app is
    /// playing but nothing arrives here: unmute, or the TV would be silent too.</summary>
    void CheckMute()
    {
        try
        {
            float heard = _peak; _peak = 0;
            bool playing = SpeakerVolume.OthersPlaying(_id);
            _silentWhilePlaying = playing && heard < 0.0005f ? _silentWhilePlaying + 1 : 0;
            if (_silentWhilePlaying < 4) return;
            _watch?.Dispose();
            Restore();
            _log("Sound: this sound card can't record while muted, so sound plays here as well");
        }
        catch (Exception e) { _watch?.Dispose(); _log($"Sound: can't tell whether apps are playing ({e}). If the TV stays silent, unmute this PC."); }
    }

    void Restore()
    {
        if (_wasMuted) return;
        try { using (var v = new SpeakerVolume(_id)) v.Muted = false; File.Delete(_muteFile); }
        catch (Exception e) { _log($"Sound: couldn't unmute: {e.Message}"); }
    }

    /// <summary>Puts the sound back if the last run ended while the speakers were muted.</summary>
    public static void Recover(string muteFile, Action<string> log)
    {
        if (!File.Exists(muteFile)) return;
        try
        {
            using var v = new SpeakerVolume(File.ReadAllText(muteFile));
            v.Muted = false;
            log("Sound: unmuted the speakers left muted last time");
            File.Delete(muteFile);
        }
        catch (Exception e) { log($"Sound: {e.Message}"); }
    }

    /// <summary>Every connected speaker, headphone or Bluetooth device except the one in use.</summary>
    public static List<Speaker> Others()
    {
        try
        {
            using var all = new MMDeviceEnumerator();
            string used = all.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) ? all.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID : "";
            return [.. all.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Where(d => d.ID != used).Select(d => new Speaker(d.ID, d.FriendlyName))];
        }
        catch (Exception) { return []; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watch?.Dispose();
        foreach (var stop in new Action[] { () => _capture.StopRecording(), () => _out?.Stop(), () => _silence?.Stop(), () => _capture.Dispose(), () => _out?.Dispose(), () => _silence?.Dispose() })
            try { stop(); } catch (Exception e) { _log($"Sound: {e.Message}"); }
        Restore();
    }
}
