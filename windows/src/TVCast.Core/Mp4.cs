using System.Buffers.Binary;
using System.Text;

namespace TVCast.Core;

/// <summary>The few MP4 box helpers the live stream needs.</summary>
public static class Mp4
{
    public readonly record struct Box(string Kind, int Start, int BodyStart, int End);

    public static IEnumerable<Box> Boxes(byte[] b, int start, int end)
    {
        int i = start;
        while (i + 8 <= end)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
            if (size < 8 || i + size > end) yield break;
            yield return new Box(Encoding.ASCII.GetString(b, i + 4, 4), i, i + 8, i + size);
            i += size;
        }
    }

    static int Find(byte[] b, string kind) => b.AsSpan().IndexOf(Encoding.ASCII.GetBytes(kind));
    static uint U32(byte[] b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));

    static void Write(MemoryStream o, string kind, byte[] body)
    {
        Span<byte> h = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(h, (uint)body.Length + 8);
        Encoding.ASCII.GetBytes(kind, h[4..]);
        o.Write(h); o.Write(body);
    }

    /// <summary>Removes the fragment-duration box so the browser treats it as a live stream.</summary>
    public static byte[] StripMehd(byte[] init)
    {
        var o = new MemoryStream();
        foreach (var x in Boxes(init, 0, init.Length))
        {
            if (x.Kind != "moov") { o.Write(init, x.Start, x.End - x.Start); continue; }
            var moov = new MemoryStream();
            foreach (var y in Boxes(init, x.BodyStart, x.End))
            {
                if (y.Kind != "mvex") { moov.Write(init, y.Start, y.End - y.Start); continue; }
                var mvex = new MemoryStream();
                foreach (var z in Boxes(init, y.BodyStart, y.End))
                    if (z.Kind != "mehd") mvex.Write(init, z.Start, z.End - z.Start);
                Write(moov, "mvex", mvex.ToArray());
            }
            Write(o, "moov", moov.ToArray());
        }
        return o.ToArray();
    }

    public static string CodecString(byte[] init)
    {
        int j = Find(init, "avcC");
        return j < 0 ? "avc1.640028" : "avc1." + Convert.ToHexString(init, j + 5, 3);
    }

    public static uint TimeScale(byte[] init)
    {
        int j = Find(init, "mdhd");
        return j < 0 ? 0 : U32(init, j + 8 + (init[j + 4] == 1 ? 16 : 8));
    }

    public static ulong? FragmentTime(byte[] moof)
    {
        int j = Find(moof, "tfdt");
        if (j < 0) return null;
        return moof[j + 4] == 1 ? BinaryPrimitives.ReadUInt64BigEndian(moof.AsSpan(j + 8)) : U32(moof, j + 8);
    }

    static int Flags(byte[] b, int body) => (b[body + 1] << 16) | (b[body + 2] << 8) | b[body + 3];

    /// <summary>True if the first sample in this moof is a keyframe.</summary>
    public static bool FragmentIsKey(byte[] moof)
    {
        static bool Sync(uint flags) => ((flags >> 16) & 1) == 0;
        foreach (var traf in Boxes(moof, 8, moof.Length))
        {
            if (traf.Kind != "traf") continue;
            uint? def = null;
            foreach (var x in Boxes(moof, traf.BodyStart, traf.End))
            {
                if (x.Kind == "tfhd")
                {
                    int f = Flags(moof, x.BodyStart), p = x.BodyStart + 8;
                    if ((f & 0x1) != 0) p += 8;
                    if ((f & 0x2) != 0) p += 4;
                    if ((f & 0x8) != 0) p += 4;
                    if ((f & 0x10) != 0) p += 4;
                    if ((f & 0x20) != 0) def = U32(moof, p);
                }
                else if (x.Kind == "trun")
                {
                    int f = Flags(moof, x.BodyStart), p = x.BodyStart + 8;
                    if ((f & 0x1) != 0) p += 4;
                    if ((f & 0x4) != 0) return Sync(U32(moof, p));
                    if ((f & 0x400) != 0)
                    {
                        if ((f & 0x100) != 0) p += 4;
                        if ((f & 0x200) != 0) p += 4;
                        return Sync(U32(moof, p));
                    }
                }
            }
            if (def is uint d) return Sync(d);
        }
        return true;
    }
}

/// <summary>Splits a fragmented MP4 byte stream into its start segment and one block per fragment.</summary>
public sealed class FragmentReader(Action<byte[]> onInit, Action<byte[], byte[]> onFragment)
{
    byte[] _buf = new byte[1 << 20];
    int _len;
    byte[] _ftyp = [];
    byte[]? _moof;

    public void Feed(ReadOnlySpan<byte> data)
    {
        if (_len + data.Length > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + data.Length));
        data.CopyTo(_buf.AsSpan(_len));
        _len += data.Length;
        int at = 0;
        while (_len - at >= 8)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(_buf.AsSpan(at));
            if (size < 8 || _len - at < size) break;
            var kind = Encoding.ASCII.GetString(_buf, at + 4, 4);
            var box = _buf.AsSpan(at, size).ToArray();
            at += size;
            switch (kind)
            {
                case "ftyp": _ftyp = box; break;
                case "moov": onInit(Mp4.StripMehd([.. _ftyp, .. box])); break;
                case "moof": _moof = box; break;
                case "mdat" when _moof is { } m: _moof = null; onFragment(m, [.. m, .. box]); break;
            }
        }
        if (at > 0) { _buf.AsSpan(at, _len - at).CopyTo(_buf); _len -= at; }
    }
}
