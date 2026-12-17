namespace Gruby.Core.Games;

/// <summary>
/// Fast local "eyes" for top-down arena games (diep.io-style): finds colorful things on a plain background around the player
/// in the middle. Runs many times a second on a tiny picture, no AI needed.
/// </summary>
public static class ArenaVision
{
    public sealed record Blob(double X, double Y, int Size, (int r, int g, int b) Color, double Distance);

    /// <summary>Saturated pixel = something in the game (shapes, enemies, bullets); grey/white = background, grid, UI text.</summary>
    public static bool Colorful(byte r, byte g, byte b) => Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 55;

    public static (int r, int g, int b) ColorAt(byte[] rgb, int w, int x, int y)
    {
        int o = (y * w + x) * 3;
        return (rgb[o], rgb[o + 1], rgb[o + 2]);
    }

    public static bool Near((int r, int g, int b) a, (int r, int g, int b) b, int tol = 45) =>
        Math.Abs(a.r - b.r) + Math.Abs(a.g - b.g) + Math.Abs(a.b - b.b) < tol * 2;

    /// <summary>The player's own color: the most common colorful color right around the center.</summary>
    public static (int r, int g, int b)? OwnColor(byte[] rgb, int w, int h)
    {
        var counts = new Dictionary<(int, int, int), int>();
        int cx = w / 2, cy = h / 2, rad = Math.Max(2, w / 40);
        for (int y = cy - rad; y <= cy + rad; y++)
            for (int x = cx - rad; x <= cx + rad; x++)
            {
                if (x < 0 || y < 0 || x >= w || y >= h) continue;
                var c = ColorAt(rgb, w, x, y);
                if (!Colorful((byte)c.r, (byte)c.g, (byte)c.b)) continue;
                var key = (c.r / 24, c.g / 24, c.b / 24);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        if (counts.Count == 0) return null;
        var best = counts.MaxBy(kv => kv.Value).Key;
        return (best.Item1 * 24 + 12, best.Item2 * 24 + 12, best.Item3 * 24 + 12);
    }

    /// <summary>
    /// Colorful blobs, nearest first, skipping the player's own color (its tank and bullets), the middle, and the screen edges
    /// where games keep their UI (score, minimap, upgrade buttons).
    /// </summary>
    public static List<Blob> Find(byte[] rgb, int w, int h, (int r, int g, int b)? own)
    {
        var seen = new bool[w * h];
        var blobs = new List<Blob>();
        int x0 = (int)(w * 0.17), x1 = (int)(w * 0.97), y0 = (int)(h * 0.07), y1 = (int)(h * 0.85);
        double cx = w / 2.0, cy = h / 2.0, self = w * 0.035;
        var stack = new Stack<int>();
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                int i = y * w + x;
                if (seen[i]) continue;
                seen[i] = true;
                var c = ColorAt(rgb, w, x, y);
                if (!Colorful((byte)c.r, (byte)c.g, (byte)c.b) || (own is { } o && Near(c, o))) continue;
                long sx = 0, sy = 0, sr = 0, sg = 0, sb = 0; int n = 0;
                stack.Push(i);
                while (stack.Count > 0)
                {
                    int j = stack.Pop(), px = j % w, py = j / w;
                    var cc = ColorAt(rgb, w, px, py);
                    sx += px; sy += py; sr += cc.r; sg += cc.g; sb += cc.b; n++;
                    foreach (var (nx, ny) in new[] { (px + 1, py), (px - 1, py), (px, py + 1), (px, py - 1) })
                    {
                        if (nx < x0 || ny < y0 || nx >= x1 || ny >= y1) continue;
                        int k = ny * w + nx;
                        if (seen[k]) continue;
                        var nc = ColorAt(rgb, w, nx, ny);
                        if (!Colorful((byte)nc.r, (byte)nc.g, (byte)nc.b) || (own is { } o2 && Near(nc, o2))) continue;
                        seen[k] = true;
                        stack.Push(k);
                    }
                }
                if (n < 3) continue; // noise / a stray bullet
                double bx = (double)sx / n, by = (double)sy / n, dist = Math.Sqrt((bx - cx) * (bx - cx) + (by - cy) * (by - cy));
                if (dist < self) continue;
                blobs.Add(new Blob(bx, by, n, ((int)(sr / n), (int)(sg / n), (int)(sb / n)), dist));
            }
        return blobs.OrderBy(b => b.Distance).ToList();
    }

    /// <summary>What to shoot: close things first, but a big thing a bit farther away beats a speck right next to us.</summary>
    public static Blob? PickTarget(List<Blob> blobs, int w) =>
        blobs.OrderBy(b => b.Distance / (w * 0.5) - Math.Min(0.3, b.Size / 400.0)).FirstOrDefault();
}
