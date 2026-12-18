using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using static Gruby.Windows.Native.Win32;

namespace Gruby.Windows.Screen;

/// <summary>
/// GDI screen capture (BitBlt with CAPTUREBLT). Windows marked WDA_EXCLUDEFROMCAPTURE (Gruby's own overlay)
/// are omitted by Windows itself; privacy-excluded windows are blacked out before encoding.
/// </summary>
public sealed class GdiScreenCapture : IScreenCapture
{
    public IReadOnlyList<MonitorInfo> Monitors()
    {
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi))
            {
                double scale = 1.0;
                try { if (GetDpiForMonitor(h, 0, out var dx, out _) == 0) scale = dx / 96.0; } catch { }
                list.Add(new MonitorInfo(list.Count, mi.szDevice, ToRect(mi.rcMonitor), ToRect(mi.rcWork), (mi.dwFlags & 1) != 0, scale));
            }
            return true;
        }, IntPtr.Zero);
        // primary first, then left-to-right
        var ordered = list.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y).ToList();
        return ordered.Select((m, i) => m with { Index = i }).ToList();
    }

    private static ScreenRect ToRect(RECT r) => new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

    public CapturedImage Capture(CaptureTarget target, int monitorIndex, ScreenRect? region, int maxWidth, int jpegQuality, IReadOnlyList<ScreenRect> redactions)
    {
        var mons = Monitors();
        ScreenRect rect;
        string desc;
        switch (target)
        {
            case CaptureTarget.Region when region is { } rg:
                rect = rg; desc = "region"; break;
            case CaptureTarget.Monitor:
                var m = monitorIndex < mons.Count ? mons[monitorIndex] : mons[0];
                rect = m.Bounds; desc = $"monitor {m.Index}{(m.IsPrimary ? " (primary)" : "")}"; break;
            case CaptureTarget.AllMonitors:
                var (vx, vy, vw, vh) = VirtualScreen();
                rect = new ScreenRect(vx, vy, vw, vh); desc = $"all {mons.Count} monitors"; break;
            default:
                var fg = GetForegroundWindow();
                var fr = FrameBounds(fg);
                rect = ToRect(fr);
                var title = WindowText(fg);
                // clip to the virtual screen; fall back to the monitor if the window is degenerate
                var (ax, ay, aw, ah) = VirtualScreen();
                rect = rect.Intersect(new ScreenRect(ax, ay, aw, ah));
                if (rect.Width < 50 || rect.Height < 50)
                {
                    var mm = mons.FirstOrDefault(x => x.IsPrimary) ?? mons[0];
                    rect = mm.Bounds; desc = "primary monitor (no usable active window)";
                }
                else desc = $"active window \"{title}\"";
                break;
        }

        using var full = CaptureBitmap(rect);
        using (var g = Graphics.FromImage(full))
        {
            foreach (var red in redactions)
            {
                var ir = red.Intersect(rect);
                if (ir.IsEmpty) continue;
                g.FillRectangle(Brushes.Black, ir.X - rect.X, ir.Y - rect.Y, ir.Width, ir.Height);
                using var f = new Font("Segoe UI", 14, FontStyle.Bold);
                g.DrawString("[private]", f, Brushes.Gray, ir.X - rect.X + 8, ir.Y - rect.Y + 8);
            }
        }
        Bitmap output = full;
        Bitmap? scaled = null;
        if (rect.Width > maxWidth)
        {
            var h = (int)Math.Round(rect.Height * (double)maxWidth / rect.Width);
            scaled = new Bitmap(maxWidth, Math.Max(1, h), PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(full, 0, 0, scaled.Width, scaled.Height);
            output = scaled;
        }
        try
        {
            var jpeg = EncodeJpeg(output, jpegQuality);
            return new CapturedImage(jpeg, output.Width, output.Height, rect, desc);
        }
        finally { scaled?.Dispose(); }
    }

    // ------------------------------------------------------------------ numbered marks ("set of marks")

    private static readonly Color[] MarkColors =
    {
        Color.FromArgb(230, 25, 75), Color.FromArgb(0, 130, 200), Color.FromArgb(60, 160, 60), Color.FromArgb(245, 130, 48),
        Color.FromArgb(145, 30, 180), Color.FromArgb(0, 150, 150), Color.FromArgb(200, 40, 160), Color.FromArgb(120, 90, 30),
    };

    public byte[]? DrawMarks(CapturedImage img, IReadOnlyList<Gruby.Core.Imaging.ScreenMark> marks, int jpegQuality)
    {
        try
        {
            using var ms = new MemoryStream(img.Jpeg);
            using var src = new Bitmap(ms);
            using var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
            double sx = (double)img.Width / Math.Max(1, img.SourceRect.Width), sy = (double)img.Height / Math.Max(1, img.SourceRect.Height);
            using (var g = Graphics.FromImage(bmp))
            {
                g.DrawImage(src, 0, 0, src.Width, src.Height);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                float fontPx = Math.Clamp(img.Width / 95f, 10f, 15f);
                using var font = new Font("Segoe UI", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
                var taken = new List<RectangleF>();
                foreach (var m in marks)
                {
                    var c = MarkColors[(m.Number - 1) % MarkColors.Length];
                    var r = new RectangleF((float)((m.Box.X - img.SourceRect.X) * sx), (float)((m.Box.Y - img.SourceRect.Y) * sy),
                                           Math.Max(3f, (float)(m.Box.Width * sx)), Math.Max(3f, (float)(m.Box.Height * sy)));
                    using (var pen = new Pen(Color.FromArgb(210, c), 1.6f)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                    var text = m.Number.ToString();
                    var size = g.MeasureString(text, font);
                    float tw = size.Width - 2, th = fontPx + 3;
                    // the tag sits just above the box's top-left corner; inside it if there's no room; nudged so tags don't cover each other
                    var tag = new RectangleF(r.X, r.Y - th, tw, th);
                    if (tag.Y < 0) tag.Y = r.Y;
                    for (int i = 0; i < 4 && taken.Any(t => t.IntersectsWith(tag)); i++) tag.X += tw + 1;
                    if (tag.Right > bmp.Width) tag.X = Math.Max(0, bmp.Width - tw);
                    taken.Add(tag);
                    using (var bg = new SolidBrush(c)) g.FillRectangle(bg, tag);
                    g.DrawString(text, font, Brushes.White, tag.X - 1, tag.Y + 0.5f);
                }
            }
            return EncodeJpeg(bmp, Math.Max(jpegQuality, 75));
        }
        catch (Exception ex)
        {
            Log.Warn("capture", "Couldn't draw marks: " + ex.Message);
            return null;
        }
    }

    // ------------------------------------------------------------------ windows behind other windows

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    private const uint PW_RENDERFULLCONTENT = 2;

    /// <summary>Capture one window's own content with PrintWindow, so it works even when the user's windows cover it.</summary>
    public CapturedImage CaptureWindow(long handle, int maxWidth, int jpegQuality)
    {
        var h = new IntPtr(handle);
        using var full = PrintWindowBitmap(h, out var frame);
        Bitmap output = full;
        Bitmap? scaled = null;
        if (full.Width > maxWidth)
        {
            var hh = (int)Math.Round(full.Height * (double)maxWidth / full.Width);
            scaled = new Bitmap(maxWidth, Math.Max(1, hh), PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(full, 0, 0, scaled.Width, scaled.Height);
            output = scaled;
        }
        try { return new CapturedImage(EncodeJpeg(output, jpegQuality), output.Width, output.Height, frame, $"window \"{WindowText(h)}\" (its own pixels, even if covered)"); }
        finally { scaled?.Dispose(); }
    }

    public byte[] WindowThumbnail(long handle, ScreenRect bounds, int width, int height)
    {
        try
        {
            using var full = PrintWindowBitmap(new IntPtr(handle), out _);
            using var small = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(full, 0, 0, width, height);
            }
            var gray = new byte[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    var c = small.GetPixel(x, y);
                    gray[y * width + x] = (byte)((c.R * 77 + c.G * 150 + c.B * 29) >> 8);
                }
            return gray;
        }
        catch { return Thumbnail(bounds, width, height); }
    }

    private static Bitmap PrintWindowBitmap(IntPtr h, out ScreenRect frame)
    {
        if (IsIconic(h))
        {
            // A minimized window has no pixels: restore it quietly at the BOTTOM of the stack, without activating it.
            ShowWindow(h, 4 /* SW_SHOWNOACTIVATE */);
            SetWindowPos(h, new IntPtr(1) /* HWND_BOTTOM */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            Thread.Sleep(250);
        }
        GetWindowRect(h, out var wr);
        var fr = FrameBounds(h);
        int ww = Math.Max(1, wr.Right - wr.Left), wh = Math.Max(1, wr.Bottom - wr.Top);
        using var whole = new Bitmap(ww, wh, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(whole))
        {
            var hdc = g.GetHdc();
            try { PrintWindow(h, hdc, PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(hdc); }
        }
        // Crop the invisible resize borders/shadow so pixels line up with the window's visible frame.
        var crop = new Rectangle(Math.Max(0, fr.Left - wr.Left), Math.Max(0, fr.Top - wr.Top),
            Math.Max(1, Math.Min(ww, fr.Right - fr.Left)), Math.Max(1, Math.Min(wh, fr.Bottom - fr.Top)));
        crop.Intersect(new Rectangle(0, 0, ww, wh));
        frame = new ScreenRect(fr.Left, fr.Top, crop.Width, crop.Height);
        return whole.Clone(crop, PixelFormat.Format24bppRgb);
    }

    public static Bitmap CaptureBitmap(ScreenRect rect)
    {
        var bmp = new Bitmap(Math.Max(1, rect.Width), Math.Max(1, rect.Height), PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        var hdcDest = g.GetHdc();
        var hdcSrc = GetDC(IntPtr.Zero);
        try { BitBlt(hdcDest, 0, 0, rect.Width, rect.Height, hdcSrc, rect.X, rect.Y, SRCCOPY | CAPTUREBLT); }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdcSrc);
            g.ReleaseHdc(hdcDest);
        }
        return bmp;
    }

    public static byte[] EncodeJpeg(Bitmap bmp, int quality)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
        using var ms = new MemoryStream();
        bmp.Save(ms, codec, ep);
        return ms.ToArray();
    }

    /// <summary>StretchBlt (HALFTONE) straight into a tiny bitmap, then grayscale. ~1 ms.</summary>
    /// <summary>Small RGB picture of a screen rectangle (3 bytes per pixel, r g b), for fast local game vision.</summary>
    public byte[] ColorThumbnail(ScreenRect rect, int width, int height)
    {
        if (rect.IsEmpty) return new byte[width * height * 3];
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var hbmp = CreateCompatibleBitmap(screenDc, width, height);
        var old = SelectObject(memDc, hbmp);
        try
        {
            SetStretchBltMode(memDc, HALFTONE);
            StretchBlt(memDc, 0, 0, width, height, screenDc, rect.X, rect.Y, rect.Width, rect.Height, SRCCOPY);
            SelectObject(memDc, old);
            using var bmp = Image.FromHbitmap(hbmp);
            using var bmp24 = bmp.Clone(new Rectangle(0, 0, width, height), PixelFormat.Format24bppRgb);
            var data = bmp24.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var rgb = new byte[width * height * 3];
                var row = new byte[data.Stride];
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                    for (int x = 0; x < width; x++)
                    {
                        int o = (y * width + x) * 3;
                        rgb[o] = row[x * 3 + 2]; rgb[o + 1] = row[x * 3 + 1]; rgb[o + 2] = row[x * 3];
                    }
                }
                return rgb;
            }
            finally { bmp24.UnlockBits(data); }
        }
        finally
        {
            DeleteObject(hbmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public byte[] Thumbnail(ScreenRect rect, int width, int height)
    {
        if (rect.IsEmpty) return new byte[width * height];
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var hbmp = CreateCompatibleBitmap(screenDc, width, height);
        var old = SelectObject(memDc, hbmp);
        try
        {
            SetStretchBltMode(memDc, HALFTONE);
            StretchBlt(memDc, 0, 0, width, height, screenDc, rect.X, rect.Y, rect.Width, rect.Height, SRCCOPY | CAPTUREBLT);
            SelectObject(memDc, old);
            using var bmp = Image.FromHbitmap(hbmp);
            using var bmp24 = bmp.Clone(new Rectangle(0, 0, width, height), PixelFormat.Format24bppRgb);
            var data = bmp24.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var gray = new byte[width * height];
                var row = new byte[data.Stride];
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, data.Stride);
                    for (int x = 0; x < width; x++)
                    {
                        int b = row[x * 3], gch = row[x * 3 + 1], r = row[x * 3 + 2];
                        gray[y * width + x] = (byte)((r * 77 + gch * 150 + b * 29) >> 8);
                    }
                }
                return gray;
            }
            finally { bmp24.UnlockBits(data); }
        }
        finally
        {
            DeleteObject(hbmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>On-device OCR via Windows.Media.Ocr (no network).</summary>
    public async Task<string?> RecognizeTextAsync(ScreenRect rect, CancellationToken ct)
    {
        try
        {
            var engine = global::Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null) return null;
            using var bmp = CaptureBitmap(rect);
            Bitmap src = bmp;
            Bitmap? scaled = null;
            var max = (int)global::Windows.Media.Ocr.OcrEngine.MaxImageDimension;
            if (bmp.Width > max || bmp.Height > max)
            {
                var s = Math.Min((double)max / bmp.Width, (double)max / bmp.Height);
                scaled = new Bitmap(bmp, (int)(bmp.Width * s), (int)(bmp.Height * s));
                src = scaled;
            }
            byte[] png;
            using (var ms = new MemoryStream()) { src.Save(ms, ImageFormat.Png); png = ms.ToArray(); }
            scaled?.Dispose();

            using var ras = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new global::Windows.Storage.Streams.DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync().AsTask(ct);
                await writer.FlushAsync().AsTask(ct);
                writer.DetachStream();
            }
            ras.Seek(0);
            var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras).AsTask(ct);
            using var soft = await decoder.GetSoftwareBitmapAsync().AsTask(ct);
            var result = await engine.RecognizeAsync(soft).AsTask(ct);
            return string.Join("\n", result.Lines.Select(l => l.Text));
        }
        catch (Exception ex)
        {
            Log.Warn("ocr", "OCR failed: " + ex.Message);
            return null;
        }
    }
}
