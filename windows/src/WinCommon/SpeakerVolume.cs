using System.Runtime.InteropServices;

namespace WinCommon;

/// <summary>Volume and mute of a speaker (the default one unless an id is given).</summary>
/// <remarks>Calls Windows through its function tables. With .NET's COM wrappers this and NAudio get each
/// other's wrapper of the same object, and casts fail. This way it also works from any thread.</remarks>
public sealed unsafe class SpeakerVolume : IDisposable
{
    readonly nint _v;
    readonly nint _cb;
    bool _gone;
    public string Id { get; }

    public SpeakerVolume(string? id = null, Action<float, bool>? changed = null)
    {
        nint dev = Device(id);
        try { Id = IdOf(dev); _v = Activate(dev, new("5CDF2C82-841E-4546-9722-0CF74078229A")); }
        finally { Marshal.Release(dev); }
        if (changed == null) return;
        _cb = Marshal.GetComInterfaceForObject(new Callback(changed), typeof(IAudioEndpointVolumeCallback));
        Check(((delegate* unmanaged<nint, nint, int>)F(_v, 3))(_v, _cb));
    }

    public static string? DefaultId()
    {
        try { nint d = Device(null); try { return IdOf(d); } finally { Marshal.Release(d); } }
        catch (COMException) { return null; }
    }

    public bool Muted
    {
        get { int m; Check(((delegate* unmanaged<nint, int*, int>)F(_v, 15))(_v, &m)); return m != 0; }
        set { var g = Guid.Empty; Check(((delegate* unmanaged<nint, int, Guid*, int>)F(_v, 14))(_v, value ? 1 : 0, &g)); }
    }
    public float Level
    {
        get { float l; Check(((delegate* unmanaged<nint, float*, int>)F(_v, 9))(_v, &l)); return l; }
        set { var g = Guid.Empty; Check(((delegate* unmanaged<nint, float, Guid*, int>)F(_v, 7))(_v, Math.Clamp(value, 0, 1), &g)); }
    }

    /// <summary>Whether a program other than this one is making sound on that speaker.</summary>
    public static bool OthersPlaying(string id)
    {
        nint dev = Device(id), manager = 0, list = 0;
        try
        {
            manager = Activate(dev, new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"));
            Check(((delegate* unmanaged<nint, nint*, int>)F(manager, 5))(manager, &list));
            int n; Check(((delegate* unmanaged<nint, int*, int>)F(list, 3))(list, &n));
            for (int i = 0; i < n; i++)
            {
                nint s = 0, control = 0, meter = 0;
                try
                {
                    Check(((delegate* unmanaged<nint, int, nint*, int>)F(list, 4))(list, i, &s));
                    Check(Marshal.QueryInterface(s, new Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), out control));
                    uint pid = 0; ((delegate* unmanaged<nint, uint*, int>)F(control, 14))(control, &pid);
                    Check(Marshal.QueryInterface(s, new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), out meter));
                    float peak; Check(((delegate* unmanaged<nint, float*, int>)F(meter, 3))(meter, &peak));
                    if (pid != Environment.ProcessId && peak > 0.01f) return true;
                }
                finally { Free(meter); Free(control); Free(s); }
            }
            return false;
        }
        finally { Free(list); Free(manager); Free(dev); }
    }

    public void Dispose()
    {
        if (_gone) return; _gone = true;
        if (_cb != 0) { ((delegate* unmanaged<nint, nint, int>)F(_v, 4))(_v, _cb); Free(_cb); }
        Free(_v);
    }

    static void* F(nint o, int n) => (*(void***)o)[n];
    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    static void Free(nint o) { if (o != 0) Marshal.Release(o); }

    static nint Device(string? id)
    {
        Check(CoCreateInstance(new("BCDE0395-E52F-467C-8E3D-C4579291692E"), 0, 23, new("A95664D2-9614-4F35-A746-DE8DB63617E6"), out nint all));
        try
        {
            nint dev;
            if (id == null) Check(((delegate* unmanaged<nint, int, int, nint*, int>)F(all, 4))(all, 0, 1, &dev));
            else fixed (char* p = id) Check(((delegate* unmanaged<nint, char*, nint*, int>)F(all, 5))(all, p, &dev));
            return dev;
        }
        finally { Marshal.Release(all); }
    }
    static nint Activate(nint dev, Guid iid) { nint o; Check(((delegate* unmanaged<nint, Guid*, int, nint, nint*, int>)F(dev, 3))(dev, &iid, 23, 0, &o)); return o; }
    static string IdOf(nint dev) { nint s; Check(((delegate* unmanaged<nint, nint*, int>)F(dev, 5))(dev, &s)); try { return Marshal.PtrToStringUni(s)!; } finally { Marshal.FreeCoTaskMem(s); } }

    [DllImport("ole32")] static extern int CoCreateInstance(in Guid cls, nint outer, int context, in Guid iid, out nint o);

    [ComVisible(true)]
    sealed class Callback(Action<float, bool> run) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(nint data)
        {
            // AUDIO_VOLUME_NOTIFICATION_DATA: GUID context (16), BOOL muted, float volume, …
            var muted = *(int*)(data + 16) != 0; var level = *(float*)(data + 20);
            try { run(level, muted); } catch (Exception e) { AppHost.Log($"volume: {e.Message}"); }
            return 0;
        }
    }
}

[ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioEndpointVolumeCallback { [PreserveSig] int OnNotify(nint data); }
