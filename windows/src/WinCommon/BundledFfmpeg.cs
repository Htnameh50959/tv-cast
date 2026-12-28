using System.IO;
using System.IO.Compression;
using System.Reflection;

namespace WinCommon;

/// <summary>ffmpeg.exe travels inside the app and is unpacked the first time it's needed.</summary>
public static class BundledFfmpeg
{
    const long Size = 110590976;
    static readonly Lock Gate = new();
    public static string Path()
    {
        lock (Gate)
        {
            var path = System.IO.Path.Combine(AppHost.DataDir, "ffmpeg-9.1.exe");
            if (File.Exists(path) && new FileInfo(path).Length == Size) return path;
            var tmp = path + ".tmp";
            using (var zip = new GZipStream(Assembly.GetEntryAssembly()!.GetManifestResourceStream("ffmpeg.exe.gz")!, CompressionMode.Decompress))
            using (var file = File.Create(tmp)) zip.CopyTo(file);
            File.Move(tmp, path, true);
            return path;
        }
    }
}
