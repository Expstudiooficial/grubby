namespace Gruby.Core.Games;

/// <summary>
/// A small, complete chess engine (legal moves incl. castling, en passant, promotion; alpha-beta search). Plays a decent
/// club-level game in about a second, all on this PC, so Gruby can play whole games without asking the AI every move.
/// Squares: 0 = a1 … 7 = h1, 56 = a8 … 63 = h8. Pieces: +white / −black, 1 pawn 2 knight 3 bishop 4 rook 5 queen 6 king.
/// </summary>
public sealed class ChessPosition
{
    public int[] Sq = new int[64];
    public bool WhiteToMove = true;
    public int Castle = 15; // 1 K, 2 Q, 4 k, 8 q
    public int Ep = -1;
    public int HalfMoves;
    public int FullMoves = 1;

    public const string StartFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

    public ChessPosition Clone() => new()
    { Sq = (int[])Sq.Clone(), WhiteToMove = WhiteToMove, Castle = Castle, Ep = Ep, HalfMoves = HalfMoves, FullMoves = FullMoves };

    public static ChessPosition FromFen(string fen)
    {
        var p = new ChessPosition();
        var parts = fen.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1) throw new FormatException("Empty FEN.");
        var ranks = parts[0].Split('/');
        if (ranks.Length != 8) throw new FormatException("A FEN needs 8 ranks.");
        for (int r = 0; r < 8; r++)
        {
            int file = 0;
            foreach (var c in ranks[r])
            {
                if (char.IsDigit(c)) { file += c - '0'; continue; }
                int t = "pnbrqk".IndexOf(char.ToLowerInvariant(c)) + 1;
                if (t == 0 || file > 7) throw new FormatException($"Bad FEN piece '{c}'.");
                p.Sq[(7 - r) * 8 + file++] = char.IsUpper(c) ? t : -t;
            }
            if (file != 8) throw new FormatException("A FEN rank must have 8 squares.");
        }
        p.WhiteToMove = parts.Length < 2 || parts[1] != "b";
        p.Castle = 0;
        if (parts.Length > 2)
            foreach (var c in parts[2]) p.Castle |= c switch { 'K' => 1, 'Q' => 2, 'k' => 4, 'q' => 8, _ => 0 };
        p.Ep = parts.Length > 3 && parts[3] != "-" ? Square(parts[3]) : -1;
        if (parts.Length > 4 && int.TryParse(parts[4], out var h)) p.HalfMoves = h;
        if (parts.Length > 5 && int.TryParse(parts[5], out var f)) p.FullMoves = f;
        if (p.Sq.Count(x => x == 6) != 1 || p.Sq.Count(x => x == -6) != 1) throw new FormatException("Each side needs exactly one king.");
        return p;
    }

    public string ToFen()
    {
        var sb = new System.Text.StringBuilder();
        for (int r = 7; r >= 0; r--)
        {
            int empty = 0;
            for (int f = 0; f < 8; f++)
            {
                int v = Sq[r * 8 + f];
                if (v == 0) { empty++; continue; }
                if (empty > 0) { sb.Append(empty); empty = 0; }
                char c = " pnbrqk"[Math.Abs(v)];
                sb.Append(v > 0 ? char.ToUpperInvariant(c) : c);
            }
            if (empty > 0) sb.Append(empty);
            if (r > 0) sb.Append('/');
        }
        string cs = (Castle & 1) != 0 ? "K" : ""; cs += (Castle & 2) != 0 ? "Q" : ""; cs += (Castle & 4) != 0 ? "k" : ""; cs += (Castle & 8) != 0 ? "q" : "";
        return $"{sb} {(WhiteToMove ? "w" : "b")} {(cs.Length == 0 ? "-" : cs)} {(Ep < 0 ? "-" : Name(Ep))} {HalfMoves} {FullMoves}";
    }

    public static string Name(int sq) => $"{(char)('a' + sq % 8)}{sq / 8 + 1}";
    public static int Square(string name) => name.Length == 2 && name[0] is >= 'a' and <= 'h' && name[1] is >= '1' and <= '8'
        ? (name[1] - '1') * 8 + (name[0] - 'a') : throw new FormatException($"'{name}' isn't a square.");

    // ------------------------------------------------------------------ moves

    public readonly record struct Move(int From, int To, int Promo = 0)
    {
        public override string ToString() => Name(From) + Name(To) + (Promo == 0 ? "" : " nbrq"[Promo - 1].ToString());
    }

    private static readonly int[] KnightD = { 17, 15, 10, 6, -6, -10, -15, -17 };
    private static readonly int[] KingD = { 1, -1, 8, -8, 9, 7, -7, -9 };
    private static readonly int[] RookD = { 1, -1, 8, -8 };
    private static readonly int[] BishopD = { 9, 7, -7, -9 };

    private static bool Step(int from, int to) => to is >= 0 and < 64 && Math.Abs(from % 8 - to % 8) <= 2;

    public bool Attacked(int sq, bool byWhite)
    {
        int s = byWhite ? 1 : -1;
        // pawns
        int pr = byWhite ? -1 : 1;
        foreach (int df in new[] { -1, 1 })
        {
            int f = sq % 8 + df, r = sq / 8 + pr;
            if (f is >= 0 and < 8 && r is >= 0 and < 8 && Sq[r * 8 + f] == s) return true;
        }
        foreach (var d in KnightD) { int t = sq + d; if (t is >= 0 and < 64 && Math.Abs(sq % 8 - t % 8) <= 2 && Sq[t] == 2 * s) return true; }
        foreach (var d in KingD) { int t = sq + d; if (t is >= 0 and < 64 && Math.Abs(sq % 8 - t % 8) <= 1 && Sq[t] == 6 * s) return true; }
        foreach (var d in RookD)
            for (int t = sq + d, prev = sq; t is >= 0 and < 64 && Math.Abs(prev % 8 - t % 8) <= 1; prev = t, t += d)
            {
                if (Sq[t] == 0) continue;
                if (Sq[t] == 4 * s || Sq[t] == 5 * s) return true;
                break;
            }
        foreach (var d in BishopD)
            for (int t = sq + d, prev = sq; t is >= 0 and < 64 && Math.Abs(prev % 8 - t % 8) == 1; prev = t, t += d)
            {
                if (Sq[t] == 0) continue;
                if (Sq[t] == 3 * s || Sq[t] == 5 * s) return true;
                break;
            }
        return false;
    }

    public bool InCheck(bool white) => Attacked(Array.IndexOf(Sq, white ? 6 : -6), !white);

    public List<Move> PseudoMoves(bool capturesOnly = false)
    {
        var list = new List<Move>(48);
        int s = WhiteToMove ? 1 : -1;
        for (int from = 0; from < 64; from++)
        {
            int v = Sq[from] * s;
            if (v <= 0) continue;
            switch (v)
            {
                case 1:
                {
                    int dir = 8 * s, to = from + dir, lastRank = WhiteToMove ? 7 : 0, startRank = WhiteToMove ? 1 : 6;
                    void AddPawn(int t)
                    {
                        if (t / 8 == lastRank) for (int pr = 5; pr >= 2; pr--) list.Add(new Move(from, t, pr));
                        else list.Add(new Move(from, t));
                    }
                    if (!capturesOnly && to is >= 0 and < 64 && Sq[to] == 0)
                    {
                        AddPawn(to);
                        if (from / 8 == startRank && Sq[to + dir] == 0) list.Add(new Move(from, to + dir));
                    }
                    else if (capturesOnly && to is >= 0 and < 64 && Sq[to] == 0 && to / 8 == lastRank) list.Add(new Move(from, to, 5));
                    foreach (int df in new[] { -1, 1 })
                    {
                        int f = from % 8 + df;
                        if (f is < 0 or > 7) continue;
                        int t = from + dir + df;
                        if (t is < 0 or > 63) continue;
                        if (Sq[t] * s < 0 || t == Ep) AddPawn(t);
                    }
                    break;
                }
                case 2: foreach (var d in KnightD) { int t = from + d; if (Step(from, t) && Sq[t] * s <= 0 && (!capturesOnly || Sq[t] != 0)) list.Add(new Move(from, t)); } break;
                case 6:
                {
                    foreach (var d in KingD) { int t = from + d; if (t is >= 0 and < 64 && Math.Abs(from % 8 - t % 8) <= 1 && Sq[t] * s <= 0 && (!capturesOnly || Sq[t] != 0)) list.Add(new Move(from, t)); }
                    if (capturesOnly) break;
                    int home = WhiteToMove ? 4 : 60;
                    if (from == home && !Attacked(home, !WhiteToMove))
                    {
                        int k = WhiteToMove ? 1 : 4, q = WhiteToMove ? 2 : 8;
                        if ((Castle & k) != 0 && Sq[home + 1] == 0 && Sq[home + 2] == 0 && Sq[home + 3] == 4 * s && !Attacked(home + 1, !WhiteToMove) && !Attacked(home + 2, !WhiteToMove))
                            list.Add(new Move(home, home + 2));
                        if ((Castle & q) != 0 && Sq[home - 1] == 0 && Sq[home - 2] == 0 && Sq[home - 3] == 0 && Sq[home - 4] == 4 * s && !Attacked(home - 1, !WhiteToMove) && !Attacked(home - 2, !WhiteToMove))
                            list.Add(new Move(home, home - 2));
                    }
                    break;
                }
                default:
                {
                    var dirs = v == 3 ? BishopD : v == 4 ? RookD : KingD;
                    foreach (var d in dirs)
                    {
                        bool diag = d is 9 or 7 or -7 or -9;
                        for (int t = from + d, prev = from; t is >= 0 and < 64 && Math.Abs(prev % 8 - t % 8) == (diag ? 1 : Math.Abs(d) == 1 ? 1 : 0); prev = t, t += d)
                        {
                            if (Sq[t] * s > 0) break;
                            if (!capturesOnly || Sq[t] != 0) list.Add(new Move(from, t));
                            if (Sq[t] != 0) break;
                        }
                    }
                    break;
                }
            }
        }
        return list;
    }

    public List<Move> LegalMoves()
    {
        var res = new List<Move>();
        foreach (var m in PseudoMoves())
        {
            var c = Clone();
            c.Make(m);
            if (!c.InCheck(WhiteToMove)) res.Add(m);
        }
        return res;
    }

    /// <summary>Squares whose contents change with this move (from, to, the castling rook, an en-passant victim).</summary>
    public int[] ChangedSquares(Move m)
    {
        int v = Math.Abs(Sq[m.From]);
        if (v == 6 && Math.Abs(m.To - m.From) == 2)
        {
            bool kingSide = m.To > m.From;
            return new[] { m.From, m.To, kingSide ? m.From + 3 : m.From - 4, kingSide ? m.From + 1 : m.From - 1 };
        }
        if (v == 1 && m.To == Ep && m.From % 8 != m.To % 8) return new[] { m.From, m.To, m.To - (WhiteToMove ? 8 : -8) };
        return new[] { m.From, m.To };
    }

    public void Make(Move m)
    {
        int s = WhiteToMove ? 1 : -1;
        int piece = Sq[m.From], kind = Math.Abs(piece);
        bool capture = Sq[m.To] != 0;
        if (kind == 1 && m.To == Ep && m.From % 8 != m.To % 8) { Sq[m.To - 8 * s] = 0; capture = true; }
        if (kind == 6 && Math.Abs(m.To - m.From) == 2)
        {
            if (m.To > m.From) { Sq[m.From + 1] = Sq[m.From + 3]; Sq[m.From + 3] = 0; }
            else { Sq[m.From - 1] = Sq[m.From - 4]; Sq[m.From - 4] = 0; }
        }
        Sq[m.To] = m.Promo != 0 ? m.Promo * s : piece;
        Sq[m.From] = 0;
        Ep = kind == 1 && Math.Abs(m.To - m.From) == 16 ? (m.From + m.To) / 2 : -1;
        if (kind == 6) Castle &= WhiteToMove ? ~3 : ~12;
        foreach (var (sq, bit) in new[] { (0, 2), (7, 1), (56, 8), (63, 4) })
            if (m.From == sq || m.To == sq) Castle &= ~bit;
        HalfMoves = kind == 1 || capture ? 0 : HalfMoves + 1;
        if (!WhiteToMove) FullMoves++;
        WhiteToMove = !WhiteToMove;
    }

    public enum Result { Ongoing, WhiteWins, BlackWins, Draw }

    public Result Outcome()
    {
        if (LegalMoves().Count > 0)
        {
            if (HalfMoves >= 100) return Result.Draw;
            var rest = Sq.Where(x => x != 0 && Math.Abs(x) != 6).Select(Math.Abs).ToList();
            if (rest.Count == 0 || (rest.Count == 1 && rest[0] is 2 or 3)) return Result.Draw; // not enough to mate
            return Result.Ongoing;
        }
        if (!InCheck(WhiteToMove)) return Result.Draw;
        return WhiteToMove ? Result.BlackWins : Result.WhiteWins;
    }
}

public static class ChessEngine
{
    private static readonly int[] Value = { 0, 100, 320, 330, 500, 900, 0 };

    // piece-square tables from white's view, index 0 = a8 (so a white piece on square sq uses [(7 - rank) * 8 + file])
    private static readonly int[] PawnT =
    {
         0,  0,  0,  0,  0,  0,  0,  0, 50, 50, 50, 50, 50, 50, 50, 50, 10, 10, 20, 30, 30, 20, 10, 10,  5,  5, 10, 25, 25, 10,  5,  5,
         0,  0,  0, 20, 20,  0,  0,  0,  5, -5,-10,  0,  0,-10, -5,  5,  5, 10, 10,-20,-20, 10, 10,  5,  0,  0,  0,  0,  0,  0,  0,  0,
    };
    private static readonly int[] KnightT =
    {
        -50,-40,-30,-30,-30,-30,-40,-50,-40,-20,  0,  0,  0,  0,-20,-40,-30,  0, 10, 15, 15, 10,  0,-30,-30,  5, 15, 20, 20, 15,  5,-30,
        -30,  0, 15, 20, 20, 15,  0,-30,-30,  5, 10, 15, 15, 10,  5,-30,-40,-20,  0,  5,  5,  0,-20,-40,-50,-40,-30,-30,-30,-30,-40,-50,
    };
    private static readonly int[] BishopT =
    {
        -20,-10,-10,-10,-10,-10,-10,-20,-10,  0,  0,  0,  0,  0,  0,-10,-10,  0,  5, 10, 10,  5,  0,-10,-10,  5,  5, 10, 10,  5,  5,-10,
        -10,  0, 10, 10, 10, 10,  0,-10,-10, 10, 10, 10, 10, 10, 10,-10,-10,  5,  0,  0,  0,  0,  5,-10,-20,-10,-10,-10,-10,-10,-10,-20,
    };
    private static readonly int[] RookT =
    {
         0,  0,  0,  0,  0,  0,  0,  0,  5, 10, 10, 10, 10, 10, 10,  5, -5,  0,  0,  0,  0,  0,  0, -5, -5,  0,  0,  0,  0,  0,  0, -5,
        -5,  0,  0,  0,  0,  0,  0, -5, -5,  0,  0,  0,  0,  0,  0, -5, -5,  0,  0,  0,  0,  0,  0, -5,  0,  0,  0,  5,  5,  0,  0,  0,
    };
    private static readonly int[] QueenT =
    {
        -20,-10,-10, -5, -5,-10,-10,-20,-10,  0,  0,  0,  0,  0,  0,-10,-10,  0,  5,  5,  5,  5,  0,-10, -5,  0,  5,  5,  5,  5,  0, -5,
          0,  0,  5,  5,  5,  5,  0, -5,-10,  5,  5,  5,  5,  5,  0,-10,-10,  0,  5,  0,  0,  0,  0,-10,-20,-10,-10, -5, -5,-10,-10,-20,
    };
    private static readonly int[] KingMidT =
    {
        -30,-40,-40,-50,-50,-40,-40,-30,-30,-40,-40,-50,-50,-40,-40,-30,-30,-40,-40,-50,-50,-40,-40,-30,-30,-40,-40,-50,-50,-40,-40,-30,
        -20,-30,-30,-40,-40,-30,-30,-20,-10,-20,-20,-20,-20,-20,-20,-10, 20, 20,  0,  0,  0,  0, 20, 20, 20, 30, 10,  0,  0, 10, 30, 20,
    };
    private static readonly int[] KingEndT =
    {
        -50,-40,-30,-20,-20,-30,-40,-50,-30,-20,-10,  0,  0,-10,-20,-30,-30,-10, 20, 30, 30, 20,-10,-30,-30,-10, 30, 40, 40, 30,-10,-30,
        -30,-10, 30, 40, 40, 30,-10,-30,-30,-10, 20, 30, 30, 20,-10,-30,-30,-30,  0,  0,  0,  0,-30,-30,-50,-30,-30,-30,-30,-30,-30,-50,
    };

    /// <summary>Static score from the side to move's view (centipawns).</summary>
    public static int Evaluate(ChessPosition p)
    {
        int score = 0, majors = 0;
        foreach (var v in p.Sq) if (Math.Abs(v) is 2 or 3 or 4 or 5) majors += Value[Math.Abs(v)];
        bool endgame = majors <= 2600;
        for (int sq = 0; sq < 64; sq++)
        {
            int v = p.Sq[sq];
            if (v == 0) continue;
            int kind = Math.Abs(v), file = sq % 8, rank = sq / 8;
            int idx = v > 0 ? (7 - rank) * 8 + file : rank * 8 + file;
            int ps = kind switch
            {
                1 => PawnT[idx], 2 => KnightT[idx], 3 => BishopT[idx], 4 => RookT[idx], 5 => QueenT[idx],
                _ => endgame ? KingEndT[idx] : KingMidT[idx],
            };
            score += Math.Sign(v) * (Value[kind] + ps);
        }
        return p.WhiteToMove ? score : -score;
    }

    private const int Mate = 100_000;

    /// <summary>Best move within <paramref name="maxDepth"/> plies or the time budget (iterative deepening). Null if no legal move.</summary>
    public static ChessPosition.Move? BestMove(ChessPosition p, int maxDepth = 4, int timeMs = 1500, Random? rnd = null)
    {
        var moves = p.LegalMoves();
        if (moves.Count == 0) return null;
        if (moves.Count == 1) return moves[0];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        rnd ??= new Random();
        // a little variety: shuffle equal moves
        moves = moves.OrderBy(_ => rnd.Next()).ToList();
        ChessPosition.Move best = moves[0];
        for (int depth = 1; depth <= maxDepth; depth++)
        {
            int alpha = -Mate * 2, beta = Mate * 2;
            ChessPosition.Move bestNow = best;
            int bestScore = int.MinValue;
            bool timedOut = false;
            foreach (var m in Order(p, moves, best))
            {
                var c = p.Clone(); c.Make(m);
                int score = -Search(c, depth - 1, -beta, -alpha, 1, sw, timeMs * 3, ref timedOut);
                if (timedOut) break;
                if (score > bestScore) { bestScore = score; bestNow = m; }
                if (score > alpha) alpha = score;
            }
            if (timedOut) break;
            best = bestNow;
            if (bestScore > Mate / 2 || sw.ElapsedMilliseconds > timeMs) break;
        }
        return best;
    }

    private static IEnumerable<ChessPosition.Move> Order(ChessPosition p, List<ChessPosition.Move> moves, ChessPosition.Move? first = null) =>
        moves.OrderByDescending(m => (first.HasValue && m == first.Value ? 100_000 : 0)
                                     + (p.Sq[m.To] != 0 ? 10 * Value[Math.Abs(p.Sq[m.To])] - Value[Math.Abs(p.Sq[m.From])] / 10 + 1000 : 0)
                                     + m.Promo * 100);

    private static int Search(ChessPosition p, int depth, int alpha, int beta, int ply, System.Diagnostics.Stopwatch sw, long hardMs, ref bool timedOut)
    {
        if (sw.ElapsedMilliseconds > hardMs) { timedOut = true; return 0; }
        if (depth <= 0) return Quiesce(p, alpha, beta, 0);
        bool any = false;
        foreach (var m in Order(p, p.PseudoMoves()))
        {
            var c = p.Clone(); c.Make(m);
            if (c.InCheck(p.WhiteToMove)) continue;
            any = true;
            int score = -Search(c, depth - 1, -beta, -alpha, ply + 1, sw, hardMs, ref timedOut);
            if (timedOut) return 0;
            if (score >= beta) return beta;
            if (score > alpha) alpha = score;
        }
        if (!any) return p.InCheck(p.WhiteToMove) ? -Mate + ply : 0;
        return alpha;
    }

    private static int Quiesce(ChessPosition p, int alpha, int beta, int qdepth)
    {
        int stand = Evaluate(p);
        if (stand >= beta) return beta;
        if (stand > alpha) alpha = stand;
        if (qdepth > 6) return alpha;
        foreach (var m in Order(p, p.PseudoMoves(capturesOnly: true)))
        {
            var c = p.Clone(); c.Make(m);
            if (c.InCheck(p.WhiteToMove)) continue;
            int score = -Quiesce(c, -beta, -alpha, qdepth + 1);
            if (score >= beta) return beta;
            if (score > alpha) alpha = score;
        }
        return alpha;
    }
}
