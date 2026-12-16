namespace Gruby.Core.Imaging;

/// <summary>
/// Cheap change detection on tiny grayscale thumbnails. Used to skip sending unchanged screenshots
/// (token/latency/privacy saving) and to verify that an input action actually did something.
/// </summary>
public static class FrameDiff
{
    public const int ThumbW = 64;
    public const int ThumbH = 36;

    /// <summary>Mean absolute difference in 0..255.</summary>
    public static double MeanAbsDiff(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 255;
        long sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    /// <summary>Fraction of pixels that changed by more than <paramref name="pixelThreshold"/>.</summary>
    public static double ChangedFraction(byte[] a, byte[] b, int pixelThreshold = 18)
    {
        if (a.Length != b.Length || a.Length == 0) return 1;
        int n = 0;
        for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > pixelThreshold) n++;
        return (double)n / a.Length;
    }

    /// <summary>
    /// True when the change is meaningful: any noticeable block of pixels (≥0.3% of the thumbnail, i.e. a few
    /// thumbnail pixels such as a new dialog or typed text) or a global brightness shift.
    /// </summary>
    public static bool Changed(byte[] a, byte[] b) => ChangedFraction(a, b) >= 0.003 || MeanAbsDiff(a, b) > 2.0;

    /// <summary>Box-filter downscale of an 8-bit grayscale image.</summary>
    public static byte[] Downscale(byte[] gray, int w, int h, int tw, int th)
    {
        var o = new byte[tw * th];
        for (int ty = 0; ty < th; ty++)
        {
            int y0 = ty * h / th, y1 = Math.Max(y0 + 1, (ty + 1) * h / th);
            for (int tx = 0; tx < tw; tx++)
            {
                int x0 = tx * w / tw, x1 = Math.Max(x0 + 1, (tx + 1) * w / tw);
                long sum = 0; int cnt = 0;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++) { sum += gray[y * w + x]; cnt++; }
                o[ty * tw + tx] = (byte)(sum / Math.Max(1, cnt));
            }
        }
        return o;
    }
}
