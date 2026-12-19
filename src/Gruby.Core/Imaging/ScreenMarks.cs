using Gruby.Core.Platform;

namespace Gruby.Core.Imaging;

/// <summary>A numbered thing on screen Gruby can click: its exact box (screen px) and what it is.</summary>
public sealed record ScreenMark(int Number, ScreenRect Box, string Label, string Kind, int? ElementId = null)
{
    public int CenterX => Box.X + Box.Width / 2;
    public int CenterY => Box.Y + Box.Height / 2;
}

/// <summary>
/// "Set of marks": every button, link, field, toggle, tab, icon and text label in a picture gets a number, so the model
/// picks a number instead of estimating coordinates (which is where clicks miss). Boxes come from accessibility (exact)
/// plus a local pixel detector for whatever accessibility doesn't expose (web canvases, games, custom-drawn apps).
/// </summary>
public static class ScreenMarks
{
    /// <summary>Control types that are worth clicking/typing into.</summary>
    private static readonly HashSet<string> Interactive = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Hyperlink", "Edit", "ComboBox", "CheckBox", "RadioButton", "TabItem", "MenuItem", "ListItem", "TreeItem",
        "Slider", "Spinner", "SplitButton", "DataItem", "MenuBarItem", "Thumb", "ScrollBar", "HeaderItem", "Image",
    };

    public const int MaxMarks = 90;

    /// <summary>
    /// Merge accessibility elements and detected boxes into numbered marks inside <paramref name="area"/> (screen px),
    /// numbered in reading order (top to bottom, left to right).
    /// </summary>
    public static List<ScreenMark> Build(ScreenRect area, IEnumerable<UiElementInfo> elements, IEnumerable<ScreenRect> detected, int max = MaxMarks)
    {
        var picked = new List<(ScreenRect box, string label, string kind, int? id)>();
        long areaPx = Math.Max(1L, (long)area.Width * area.Height);
        foreach (var e in elements)
        {
            var b = e.Bounds.Intersect(area);
            if (b.IsEmpty || b.Width < 5 || b.Height < 5) continue;
            if (!(e.CanInvoke || Interactive.Contains(e.ControlType))) continue;
            if ((long)b.Width * b.Height > areaPx * 0.35) continue; // whole panes/documents aren't a "thing to click"
            if (e.ControlType.Equals("Image", StringComparison.OrdinalIgnoreCase) && !e.CanInvoke && string.IsNullOrWhiteSpace(e.Name)) continue;
            // the same control often appears twice (a list item and the link inside it): keep the smaller, more precise one
            int dup = picked.FindIndex(p => Overlap(p.box, b) > 0.8);
            var label = (e.Name ?? "").Trim();
            if (dup >= 0)
            {
                var p = picked[dup];
                if ((long)b.Width * b.Height < (long)p.box.Width * p.box.Height)
                    picked[dup] = (b, label.Length > 0 ? label : p.label, Short(e.ControlType), e.Id);
                continue;
            }
            picked.Add((b, label, Short(e.ControlType), e.Id));
        }
        int fromUia = picked.Count;
        // detected boxes fill in what accessibility didn't give us (skip ones that sit on an element we already have)
        foreach (var raw in detected.OrderByDescending(r => (long)r.Width * r.Height))
        {
            var b = raw.Intersect(area);
            if (b.IsEmpty || b.Width < 6 || b.Height < 6) continue;
            int cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
            bool covered = false;
            for (int i = 0; i < picked.Count && !covered; i++)
            {
                var p = picked[i].box;
                covered = Overlap(p, b) > 0.35 || (p.Contains(cx, cy) && (i < fromUia || (long)p.Width * p.Height <= (long)b.Width * b.Height * 4));
            }
            if (!covered) picked.Add((b, "", "spot", null));
        }
        // too many: keep accessibility ones first, then the bigger detected ones
        if (picked.Count > max) picked = picked.Take(Math.Min(fromUia, max)).Concat(picked.Skip(fromUia).Take(Math.Max(0, max - fromUia))).ToList();
        // reading order: rows (by center, with a tolerance), then left to right
        int rowH = Math.Max(8, area.Height / 60);
        var ordered = picked.OrderBy(p => (p.box.Y + p.box.Height / 2) / rowH).ThenBy(p => p.box.X).ToList();
        var marks = new List<ScreenMark>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
            marks.Add(new ScreenMark(i + 1, ordered[i].box, ordered[i].label, ordered[i].kind, ordered[i].id));
        return marks;
    }

    /// <summary>
    /// Stable numbers: a mark that is the same thing as one in the previous look (same kind and label, same place) keeps
    /// its number; new things get numbers that were never used in this window, so an old number can't land on a new thing.
    /// Falls back to plain reading order when numbers would pass <paramref name="maxNumber"/>.
    /// </summary>
    public static List<ScreenMark> Renumber(List<ScreenMark> fresh, IReadOnlyCollection<ScreenMark> previous, int maxNumber = 999)
    {
        if (previous.Count == 0 || fresh.Count == 0) return fresh;
        var used = new HashSet<int>();
        var numbers = new int[fresh.Count];
        for (int i = 0; i < fresh.Count; i++)
        {
            var f = fresh[i];
            ScreenMark? best = null;
            double bestScore = 0;
            foreach (var p in previous)
            {
                if (used.Contains(p.Number) || p.Kind != f.Kind || !string.Equals(p.Label, f.Label, StringComparison.OrdinalIgnoreCase)) continue;
                double ov = Overlap(p.Box, f.Box);
                double sizeRatio = (double)Math.Min(Area(p.Box), Area(f.Box)) / Math.Max(1L, Math.Max(Area(p.Box), Area(f.Box)));
                double need = f.Label.Length > 0 ? 0.6 : 0.8; // unlabeled spots must sit in nearly the same place
                if (ov >= need && sizeRatio >= 0.5 && ov + sizeRatio > bestScore) { best = p; bestScore = ov + sizeRatio; }
            }
            if (best is not null) { numbers[i] = best.Number; used.Add(best.Number); }
        }
        int next = previous.Max(p => p.Number) + 1;
        for (int i = 0; i < fresh.Count; i++)
        {
            if (numbers[i] != 0) continue;
            while (used.Contains(next)) next++;
            numbers[i] = next; used.Add(next);
        }
        if (numbers.Max() > maxNumber) return fresh;
        return fresh.Select((m, i) => m with { Number = numbers[i] }).ToList();
    }

    /// <summary>
    /// Did the picture under <paramref name="box"/> change between two grayscale captures of <paramref name="area"/>?
    /// Used right before clicking a mark: if its spot looks different now, the number may point at something else.
    /// </summary>
    public static bool SpotChanged(byte[] before, byte[] after, int w, int h, ScreenRect area, ScreenRect box)
    {
        if (w <= 0 || h <= 0 || before.Length != w * h || after.Length != w * h || area.Width <= 0 || area.Height <= 0) return true;
        int x0 = Math.Clamp((int)((long)(box.X - area.X) * w / area.Width) - 1, 0, w - 1);
        int y0 = Math.Clamp((int)((long)(box.Y - area.Y) * h / area.Height) - 1, 0, h - 1);
        int x1 = Math.Clamp((int)Math.Ceiling((double)(box.Right - area.X) * w / area.Width) + 1, x0 + 1, w);
        int y1 = Math.Clamp((int)Math.Ceiling((double)(box.Bottom - area.Y) * h / area.Height) + 1, y0 + 1, h);
        long sum = 0; int big = 0, n = 0;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int d = Math.Abs(before[y * w + x] - after[y * w + x]);
                sum += d; n++;
                if (d > 48) big++;
            }
        if (n == 0) return false;
        // a hover tint or caret blink stays under these; a different button, text or scrolled content doesn't
        return (double)sum / n > 18 || (double)big / n > 0.1;
    }

    private static long Area(ScreenRect r) => (long)r.Width * r.Height;

    /// <summary>Intersection over the smaller box (1 = one is inside the other).</summary>
    public static double Overlap(ScreenRect a, ScreenRect b)
    {
        var i = a.Intersect(b);
        if (i.IsEmpty) return 0;
        long small = Math.Max(1L, Math.Min((long)a.Width * a.Height, (long)b.Width * b.Height));
        return (double)i.Width * i.Height / small;
    }

    private static string Short(string controlType) => controlType switch
    {
        "Hyperlink" => "link",
        "Edit" => "field",
        "ComboBox" => "dropdown",
        "CheckBox" => "checkbox",
        "RadioButton" => "radio",
        "TabItem" => "tab",
        "MenuItem" or "MenuBarItem" => "menu",
        "ListItem" or "DataItem" or "TreeItem" => "item",
        "SplitButton" => "button",
        _ => controlType.ToLowerInvariant(),
    };

    // ------------------------------------------------------------------ local detector

    /// <summary>
    /// Finds things that look clickable in a grayscale picture (<paramref name="w"/>×<paramref name="h"/>, one byte per pixel):
    /// words and text labels, icons, buttons, thumbnails and fields. Edges are found, nearby edges are joined (so the letters
    /// of a word, or an icon's strokes, become one blob), and each blob's bounding box is one candidate. Returned in picture px.
    /// </summary>
    public static List<ScreenRect> Detect(byte[] gray, int w, int h)
    {
        var result = new List<ScreenRect>();
        if (w < 16 || h < 16 || gray.Length < w * h) return result;
        // 1) edges: strong local contrast
        var edge = new bool[w * h];
        int threshold = EdgeThreshold(gray, w, h);
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int i = y * w + x;
                int gx = gray[i + 1] - gray[i - 1], gy = gray[i + w] - gray[i - w];
                edge[i] = Math.Abs(gx) + Math.Abs(gy) > threshold;
            }
        // 2) join: letters of a word / parts of an icon (horizontal gaps up to ~1% of the width, vertical up to 1 px)
        int gapX = Math.Max(2, w / 110), gapY = 1;
        var joined = Dilate(edge, w, h, gapX, gapY);
        // 3) blobs
        var seen = new bool[w * h];
        var stack = new Stack<int>();
        for (int start = 0; start < joined.Length; start++)
        {
            if (!joined[start] || seen[start]) continue;
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1, count = 0;
            stack.Push(start); seen[start] = true;
            while (stack.Count > 0)
            {
                int i = stack.Pop();
                int x = i % w, y = i / w;
                count++;
                if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (x > 0 && joined[i - 1] && !seen[i - 1]) { seen[i - 1] = true; stack.Push(i - 1); }
                if (x < w - 1 && joined[i + 1] && !seen[i + 1]) { seen[i + 1] = true; stack.Push(i + 1); }
                if (y > 0 && joined[i - w] && !seen[i - w]) { seen[i - w] = true; stack.Push(i - w); }
                if (y < h - 1 && joined[i + w] && !seen[i + w]) { seen[i + w] = true; stack.Push(i + w); }
            }
            int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
            // too small = noise; too big = a whole panel/picture area, not one thing
            if (bw < 4 || bh < 4) continue;
            if (bw > w * 0.5 || bh > h * 0.3) continue;
            if ((long)bw * bh > (long)w * h / 12) continue;
            if (bh > bw * 6) continue; // thin vertical lines (separators, scrollbars)
            if (bw > bh * 40) continue; // thin horizontal rules
            result.Add(new ScreenRect(x0, y0, bw, bh));
        }
        return MergeClose(result, gapX);
    }

    /// <summary>Scale detected picture-px boxes to screen px of <paramref name="source"/>.</summary>
    public static List<ScreenRect> ToScreen(IEnumerable<ScreenRect> boxes, int picW, int picH, ScreenRect source)
    {
        double sx = (double)source.Width / Math.Max(1, picW), sy = (double)source.Height / Math.Max(1, picH);
        return boxes.Select(b => new ScreenRect(
            source.X + (int)Math.Floor(b.X * sx), source.Y + (int)Math.Floor(b.Y * sy),
            Math.Max(1, (int)Math.Ceiling(b.Width * sx)), Math.Max(1, (int)Math.Ceiling(b.Height * sy)))).ToList();
    }

    private static int EdgeThreshold(byte[] g, int w, int h)
    {
        // adapt to the picture: low-contrast dark themes need a lower threshold than bright, crisp pages
        long sum = 0; int n = 0;
        for (int y = 1; y < h - 1; y += 2)
            for (int x = 1; x < w - 1; x += 2)
            {
                int i = y * w + x;
                sum += Math.Abs(g[i + 1] - g[i - 1]) + Math.Abs(g[i + w] - g[i - w]); n++;
            }
        double mean = n == 0 ? 0 : (double)sum / n;
        return (int)Math.Clamp(mean * 2.5 + 18, 24, 60);
    }

    private static bool[] Dilate(bool[] src, int w, int h, int rx, int ry)
    {
        // a pixel stays filled only if an edge is within rx on BOTH sides (joins letters, doesn't grow blobs outward)
        var both = new bool[w * h];
        for (int y = 0; y < h; y++)
        {
            int prev = -100000;
            var left = new int[w];
            for (int x = 0; x < w; x++) { if (src[y * w + x]) prev = x; left[x] = prev; }
            int next = 100000;
            for (int x = w - 1; x >= 0; x--)
            {
                if (src[y * w + x]) next = x;
                both[y * w + x] = src[y * w + x] || (x - left[x] <= rx && next - x <= rx);
            }
        }
        if (ry <= 0) return both;
        var o = new bool[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool v = false;
                for (int k = -ry; k <= ry && !v; k++) { int yy = y + k; if (yy >= 0 && yy < h) v = both[yy * w + x]; }
                o[y * w + x] = v;
            }
        return o;
    }

    private static List<ScreenRect> MergeClose(List<ScreenRect> boxes, int gap)
    {
        bool merged = true;
        while (merged)
        {
            merged = false;
            for (int i = 0; i < boxes.Count && !merged; i++)
                for (int j = i + 1; j < boxes.Count && !merged; j++)
                {
                    var a = boxes[i]; var b = boxes[j];
                    var grown = new ScreenRect(a.X - gap, a.Y, a.Width + 2 * gap, a.Height);
                    bool sameLine = Math.Abs((a.Y + a.Height / 2) - (b.Y + b.Height / 2)) <= Math.Max(2, Math.Min(a.Height, b.Height) / 3)
                                    && Math.Abs(a.Height - b.Height) <= Math.Max(3, Math.Max(a.Height, b.Height) / 2);
                    if ((sameLine && !grown.Intersect(b).IsEmpty) || Overlap(a, b) > 0.5)
                    {
                        int x0 = Math.Min(a.X, b.X), y0 = Math.Min(a.Y, b.Y);
                        int x1 = Math.Max(a.X + a.Width, b.X + b.Width), y1 = Math.Max(a.Y + a.Height, b.Y + b.Height);
                        boxes[i] = new ScreenRect(x0, y0, x1 - x0, y1 - y0);
                        boxes.RemoveAt(j);
                        merged = true;
                    }
                }
        }
        return boxes;
    }
}
