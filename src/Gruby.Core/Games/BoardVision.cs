namespace Gruby.Core.Games;

/// <summary>
/// What a chess board on screen looks like, square by square, from a small grayscale capture of the playing area.
/// Gruby knows the real position (he tracks every move), so he only needs to tell "piece" from "empty" per square:
/// a piece has edges (high spread), an empty square is flat even when highlighted. The threshold is learned from a
/// position he knows, and a move is read as the one legal move that explains what changed.
/// </summary>
public sealed class BoardSnapshot
{
    public const int Cell = 24, Size = Cell * 8;
    private const int Margin = 5;   // skip the square's edges: coordinate letters and highlight borders live there
    private const int Inner = Cell - 2 * Margin;

    /// <summary>Per chess square (0 = a1 … 63 = h8): standard deviation of the inner pixels.</summary>
    public double[] Spread { get; } = new double[64];
    /// <summary>Per chess square: the inner pixels, for "did this square's picture change".</summary>
    public byte[][] Pixels { get; } = new byte[64][];

    /// <summary><paramref name="gray"/> is Size×Size, top-left = the board's top-left corner as seen on screen.</summary>
    public static BoardSnapshot FromGray(byte[] gray, bool flipped)
    {
        if (gray.Length != Size * Size) throw new ArgumentException($"Board capture must be {Size}x{Size}.");
        var s = new BoardSnapshot();
        for (int sq = 0; sq < 64; sq++)
        {
            int file = sq % 8, rank = sq / 8;
            int col = flipped ? 7 - file : file, row = flipped ? rank : 7 - rank;
            var px = new byte[Inner * Inner];
            double sum = 0, sum2 = 0;
            for (int y = 0; y < Inner; y++)
                for (int x = 0; x < Inner; x++)
                {
                    byte v = gray[(row * Cell + Margin + y) * Size + col * Cell + Margin + x];
                    px[y * Inner + x] = v; sum += v; sum2 += v * v;
                }
            int n = px.Length;
            double mean = sum / n;
            s.Spread[sq] = Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
            s.Pixels[sq] = px;
        }
        return s;
    }

    /// <summary>Mean absolute pixel difference of one square between two snapshots (0-255).</summary>
    public double Diff(BoardSnapshot other, int sq)
    {
        var a = Pixels[sq]; var b = other.Pixels[sq];
        long d = 0;
        for (int i = 0; i < a.Length; i++) d += Math.Abs(a[i] - b[i]);
        return (double)d / a.Length;
    }

    /// <summary>Box-average resample of a gray rectangle (sx,sy,sw,sh inside a w×h picture) to Size×Size.</summary>
    public static byte[] Crop(byte[] gray, int w, int h, int sx, int sy, int sw, int sh)
    {
        var outp = new byte[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int x0 = sx + x * sw / Size, x1 = Math.Max(x0 + 1, sx + (x + 1) * sw / Size);
                int y0 = sy + y * sh / Size, y1 = Math.Max(y0 + 1, sy + (y + 1) * sh / Size);
                long sum = 0; int n = 0;
                for (int yy = Math.Max(0, y0); yy < Math.Min(h, y1); yy++)
                    for (int xx = Math.Max(0, x0); xx < Math.Min(w, x1); xx++) { sum += gray[yy * w + xx]; n++; }
                outp[y * Size + x] = (byte)(n == 0 ? 0 : sum / n);
            }
        return outp;
    }
}

public static class BoardVision
{
    public static bool[] Occupancy(ChessPosition p) => p.Sq.Select(v => v != 0).ToArray();
    public static bool[] Occupancy(BoardSnapshot s, double threshold) => s.Spread.Select(v => v > threshold).ToArray();

    /// <summary>
    /// Learns the piece/empty threshold from a snapshot of a known position. Returns the threshold and how many squares it
    /// still gets wrong (0 = perfect; more than 2 means the board corners are off or the position isn't what we think).
    /// </summary>
    public static (double threshold, int errors) Calibrate(BoardSnapshot s, bool[] occupied)
    {
        var values = s.Spread.Distinct().OrderBy(v => v).ToList();
        double bestT = 0; int bestErr = int.MaxValue; double bestGap = -1;
        for (int i = 0; i + 1 < values.Count; i++)
        {
            double t = (values[i] + values[i + 1]) / 2;
            int err = 0;
            for (int sq = 0; sq < 64; sq++) if ((s.Spread[sq] > t) != occupied[sq]) err++;
            double gap = values[i + 1] - values[i];
            if (err < bestErr || (err == bestErr && gap > bestGap)) { bestErr = err; bestT = t; bestGap = gap; }
        }
        return (bestT, bestErr == int.MaxValue ? 64 : bestErr);
    }

    public sealed record Reading(ChessPosition.Move? Move, bool Waiting, string Note, IReadOnlyList<ChessPosition.Move> Candidates);

    /// <summary>
    /// Which legal move did the side to move in <paramref name="pos"/> just play, judging by the board now
    /// (<paramref name="after"/>) against the board when it was their turn (<paramref name="before"/>)?
    /// Waiting = the board still shows <paramref name="pos"/>.
    /// </summary>
    public static Reading DetectMove(ChessPosition pos, BoardSnapshot before, BoardSnapshot after, double threshold)
    {
        var occ = Occupancy(after, threshold);
        var now = Occupancy(pos);
        int stillMism = Enumerable.Range(0, 64).Count(sq => occ[sq] != now[sq]);
        if (stillMism == 0) return new Reading(null, true, "The board still shows the same position.", Array.Empty<ChessPosition.Move>());
        var diff = Enumerable.Range(0, 64).Select(sq => before.Diff(after, sq)).ToArray();
        var scored = new List<(ChessPosition.Move m, int mism, double look)>();
        foreach (var m in pos.LegalMoves())
        {
            var c = pos.Clone(); c.Make(m);
            int mism = 0;
            for (int sq = 0; sq < 64; sq++) if ((c.Sq[sq] != 0) != occ[sq]) mism++;
            double look = pos.ChangedSquares(m).Sum(sq => diff[sq]);
            scored.Add((m, mism, look));
        }
        if (scored.Count == 0) return new Reading(null, false, "There are no legal moves: the game is over.", Array.Empty<ChessPosition.Move>());
        // promotions to different pieces look the same here: keep one per from/to, preferring the queen
        var byMove = scored.GroupBy(x => (x.m.From, x.m.To)).Select(g => g.OrderByDescending(x => x.m.Promo == 5).First())
            .OrderBy(x => x.mism).ThenByDescending(x => x.look).ToList();
        var best = byMove[0];
        var cands = byMove.TakeWhile(x => x.mism <= best.mism + 1).Take(4).Select(x => x.m).ToList();
        if (best.mism > 1 || best.mism >= stillMism)
            return new Reading(null, false, $"What changed on the board doesn't match one legal move ({stillMism} squares differ). " +
                                            "Something may be covering the board, or a move is still animating.", cands);
        if (byMove.Count > 1)
        {
            var second = byMove[1];
            bool clear = second.mism > best.mism || best.look > second.look * 1.3 + 6;
            if (!clear) return new Reading(null, false, "Two moves fit what I see.", cands);
        }
        return new Reading(best.m, false, best.mism == 0 ? "Read cleanly." : "Read with one unclear square.", cands);
    }
}
