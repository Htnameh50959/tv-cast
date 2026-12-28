using SkiaSharp;

namespace TVCast.Core;

/// <summary>Where the screen's pictures come from. Pixels are BGRA with no padding between lines.</summary>
public interface IFrameSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    /// <summary>The newest picture. The array is reused by the next call.</summary>
    byte[] Grab();
}

public static class Pictures
{
    /// <summary>The biggest even size inside maxW×maxH with the same shape; never enlarges.</summary>
    public static (int W, int H) Fit(int w, int h, int maxW, int maxH)
    {
        double k = Math.Min(1.0, Math.Min((double)maxW / w, (double)maxH / h));
        return (Math.Max(2, (int)Math.Round(w * k) & ~1), Math.Max(2, (int)Math.Round(h * k) & ~1));
    }

    static SKImageInfo Info(int w, int h) => new(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);

    static readonly ParallelOptions Cores = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };

    /// <summary>Resizes a picture (bilinear, on a few cores). Big reductions are halved first,
    /// so thin lines and text don't shimmer.</summary>
    public static void Scale(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
    {
        if (sw == dw && sh == dh) { Buffer.BlockCopy(src, 0, dst, 0, sw * sh * 4); return; }
        byte[]? rented = null;
        while (sw >= dw * 2 && sh >= dh * 2)
        {
            int hw = sw / 2, hh = sh / 2;
            var half = System.Buffers.ArrayPool<byte>.Shared.Rent(hw * hh * 4);
            Halve(src, sw, half, hw, hh);
            if (rented != null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            (src, rented, sw, sh) = (half, half, hw, hh);
        }
        if (sw == dw && sh == dh) Buffer.BlockCopy(src, 0, dst, 0, dw * dh * 4);
        else Bilinear(src, sw, sh, dst, dw, dh);
        if (rented != null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
    }

    // Two colour channels are worked on at once in one integer: 0x00RR00BB and 0x00AA00GG.
    const uint Two = 0x00FF00FF;

    static unsafe void Halve(byte[] src, int sw, byte[] dst, int dw, int dh) => Parallel.For(0, dh, Cores, y =>
    {
        fixed (byte* s0 = src) fixed (byte* d0 = dst)
        {
            uint* a = (uint*)s0 + (long)y * 2 * sw, b = a + sw, d = (uint*)d0 + (long)y * dw;
            for (int x = 0; x < dw; x++, a += 2, b += 2)
            {
                uint rb = (a[0] & Two) + (a[1] & Two) + (b[0] & Two) + (b[1] & Two) + 0x00020002;
                uint ag = ((a[0] >> 8) & Two) + ((a[1] >> 8) & Two) + ((b[0] >> 8) & Two) + ((b[1] >> 8) & Two) + 0x00020002;
                d[x] = ((rb >> 2) & Two) | (((ag >> 2) & Two) << 8);
            }
        }
    });

    static unsafe void Bilinear(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
    {
        var at = new int[dw]; var part = new uint[dw];
        for (int x = 0; x < dw; x++)
        {
            double p = Math.Clamp((x + 0.5) * sw / dw - 0.5, 0, sw - 1.001);
            at[x] = (int)p; part[x] = (uint)((p - (int)p) * 256);
        }
        Parallel.For(0, dh, Cores, y =>
        {
            double p = Math.Clamp((y + 0.5) * sh / dh - 0.5, 0, sh - 1.001);
            int top = (int)p; uint v = (uint)((p - top) * 256), nv = 256 - v;
            fixed (byte* s0 = src) fixed (byte* d0 = dst) fixed (int* xs = at) fixed (uint* fs = part)
            {
                uint* a = (uint*)s0 + (long)top * sw, b = a + sw, d = (uint*)d0 + (long)y * dw;
                for (int x = 0; x < dw; x++)
                {
                    int i = xs[x]; uint f = fs[x], nf = 256 - f;
                    uint l = Mix(a[i], b[i], nv, v), r = Mix(a[i + 1], b[i + 1], nv, v);
                    d[x] = Mix(l, r, nf, f);
                }
            }
        });
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    static uint Mix(uint a, uint b, uint wa, uint wb)
    {
        uint rb = ((a & Two) * wa + (b & Two) * wb) >> 8;
        uint ag = ((a >> 8) & Two) * wa + ((b >> 8) & Two) * wb;
        return (rb & Two) | (ag & 0xFF00FF00);
    }

    /// <summary>JPEG; fullColour keeps colour at full resolution so coloured text stays sharp.</summary>
    public static unsafe byte[] Jpeg(byte[] bgra, int w, int h, int quality, bool fullColour)
    {
        fixed (byte* p = bgra)
        {
            using var pix = new SKPixmap(Info(w, h), (nint)p, w * 4);
            var o = new SKJpegEncoderOptions(quality,
                fullColour ? SKJpegEncoderDownsample.Downsample444 : SKJpegEncoderDownsample.Downsample420,
                SKJpegEncoderAlphaOption.Ignore);
            using var data = pix.Encode(o) ?? throw new IOException("JPEG encoding failed");
            return data.ToArray();
        }
    }
}
