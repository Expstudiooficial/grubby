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

    private static readonly int[] PassedBonus = { 0, 5, 10, 20, 35, 60, 100, 0 };

    /// <summary>Static score from the side to move's view (centipawns).</summary>
    public static int Evaluate(ChessPosition p)
    {
        int score = 0, majors = 0, wb = 0, bb = 0;
        Span<int> wPawnFiles = stackalloc int[8], bPawnFiles = stackalloc int[8];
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
            if (v == 3) wb++; else if (v == -3) bb++;
            else if (v == 1) wPawnFiles[file]++; else if (v == -1) bPawnFiles[file]++;
        }
        if (wb >= 2) score += 30;
        if (bb >= 2) score -= 30;
        for (int f = 0; f < 8; f++)
        {
            if (wPawnFiles[f] > 1) score -= 12 * (wPawnFiles[f] - 1);
            if (bPawnFiles[f] > 1) score += 12 * (bPawnFiles[f] - 1);
        }
        // passed pawns: no enemy pawn ahead on this or a neighbouring file
        for (int sq = 0; sq < 64; sq++)
        {
            int v = p.Sq[sq];
            if (Math.Abs(v) != 1) continue;
            int file = sq % 8, rank = sq / 8;
            bool passed = true;
            for (int df = -1; df <= 1 && passed; df++)
            {
                int f = file + df;
                if (f is < 0 or > 7) continue;
                if (v > 0) { for (int r = rank + 1; r < 8; r++) if (p.Sq[r * 8 + f] == -1) { passed = false; break; } }
                else { for (int r = rank - 1; r >= 0; r--) if (p.Sq[r * 8 + f] == 1) { passed = false; break; } }
            }
            if (passed) score += v > 0 ? PassedBonus[rank] * (endgame ? 2 : 1) : -PassedBonus[7 - rank] * (endgame ? 2 : 1);
        }
        return p.WhiteToMove ? score : -score;
    }

    public const int Mate = 100_000;

    /// <summary>Best move within <paramref name="maxDepth"/> plies or the time budget. Null if no legal move.</summary>
    public static ChessPosition.Move? BestMove(ChessPosition p, int maxDepth = 4, int timeMs = 1500, Random? rnd = null) =>
        Think(p, timeMs, maxDepth, rnd: rnd).Best;

    /// <summary>
    /// Iterative-deepening alpha-beta (PVS) with a transposition table, killer/history move ordering, check extensions,
    /// null-move pruning, late-move reductions and quiescence. <paramref name="history"/> = hashes of earlier positions in the
    /// game, so it sees repetition draws. <paramref name="noiseCp"/> &gt; 0 picks randomly among moves within that many
    /// centipawns of the best (an easier opponent).
    /// </summary>
    public static SearchResult Think(ChessPosition p, int timeMs, int maxDepth = 64, IEnumerable<ulong>? history = null, int noiseCp = 0, Random? rnd = null)
        => new Searcher(timeMs, history, rnd ?? new Random()).Run(p, Math.Clamp(maxDepth, 1, 64), noiseCp, allExact: noiseCp > 0);

    /// <summary>Every legal move with an exact score (centipawns, side to move), best first: the candidates a player
    /// chooses from. Slower than <see cref="Think"/> because no move is cut short.</summary>
    public static SearchResult Analyze(ChessPosition p, int timeMs, IEnumerable<ulong>? history = null, int maxDepth = 64)
        => new Searcher(timeMs, history, new Random(0)).Run(p, Math.Clamp(maxDepth, 1, 64), 0, allExact: true);

    /// <summary>What the position looks like "at a glance": only captures are followed (score for the side to move).
    /// Moves that only look good deep down score badly here: those are the ones people tend to miss.</summary>
    public static int AtAGlance(ChessPosition p) => new Searcher(200, null, new Random(0)).Glance(p);

    // ------------------------------------------------------------------ hashing

    private static readonly ulong[] ZPiece = new ulong[13 * 64];
    private static readonly ulong[] ZCastle = new ulong[16];
    private static readonly ulong[] ZEp = new ulong[8];
    private static readonly ulong ZSide;

    static ChessEngine()
    {
        ulong x = 0x9E3779B97F4A7C15UL;
        ulong Next() { x += 0x9E3779B97F4A7C15UL; ulong z = x; z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL; z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL; return z ^ (z >> 31); }
        for (int i = 0; i < ZPiece.Length; i++) ZPiece[i] = Next();
        for (int i = 0; i < 16; i++) ZCastle[i] = Next();
        for (int i = 0; i < 8; i++) ZEp[i] = Next();
        ZSide = Next();
    }

    /// <summary>Zobrist hash of the position (pieces, side to move, castling rights, en-passant file).</summary>
    public static ulong Hash(ChessPosition p)
    {
        ulong h = p.WhiteToMove ? 0 : ZSide;
        for (int sq = 0; sq < 64; sq++) if (p.Sq[sq] != 0) h ^= ZPiece[(p.Sq[sq] + 6) * 64 + sq];
        h ^= ZCastle[p.Castle & 15];
        if (p.Ep >= 0) h ^= ZEp[p.Ep % 8];
        return h;
    }

    // ------------------------------------------------------------------ search

    private sealed class Searcher
    {
        private const int Inf = 1_000_000, TtBits = 18;
        private readonly ulong[] _ttKey = new ulong[1 << TtBits];
        private readonly int[] _ttScore = new int[1 << TtBits], _ttMove = new int[1 << TtBits];
        private readonly short[] _ttDepth = new short[1 << TtBits];
        private readonly byte[] _ttFlag = new byte[1 << TtBits]; // 1 exact, 2 lower bound, 3 upper bound
        private readonly int[,] _killers = new int[128, 2];
        private readonly int[] _historyScore = new int[64 * 64];
        private readonly ulong[] _path = new ulong[256];
        private int _pathLen;
        private readonly HashSet<ulong> _game;
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private readonly int _timeMs;
        private readonly Random _rnd;
        private long _nodes;
        private bool _stop;

        public Searcher(int timeMs, IEnumerable<ulong>? history, Random rnd)
        { _timeMs = Math.Max(20, timeMs); _game = history is null ? new() : new(history); _rnd = rnd; }

        private static int Pack(ChessPosition.Move m) => m.From | m.To << 6 | m.Promo << 12;
        private static ChessPosition.Move Unpack(int v) => new(v & 63, (v >> 6) & 63, v >> 12);

        public int Glance(ChessPosition p) => Quiesce(p, -Inf, Inf, 0);

        public SearchResult Run(ChessPosition p, int maxDepth, int noiseCp, bool allExact)
        {
            var root = p.LegalMoves();
            if (root.Count == 0) return new SearchResult(null, p.InCheck(p.WhiteToMove) ? -Mate : 0, 0, 0, Array.Empty<ChessPosition.Move>());
            if (allExact) noiseCp = Math.Max(noiseCp, 0);
            root = root.OrderBy(_ => _rnd.Next()).ToList(); // variety between equal moves
            if (root.Count == 1 && !allExact) return new SearchResult(root[0], Evaluate(p), 0, 1, root);
            ulong rootHash = Hash(p);
            var scores = new Dictionary<ChessPosition.Move, int>();
            var lastScores = new Dictionary<ChessPosition.Move, int>();
            ChessPosition.Move best = root[0];
            int bestScore = 0, depthDone = 0;
            for (int depth = 1; depth <= maxDepth; depth++)
            {
                int alpha = -Inf, beta = Inf, bestNowScore = -Inf;
                var bestNow = best;
                scores.Clear();
                var ordered = root.OrderByDescending(m => m == best ? int.MaxValue : lastScores.TryGetValue(m, out var sc) ? sc : int.MinValue + 1).ToList();
                _path[0] = rootHash; _pathLen = 1;
                bool first = true;
                foreach (var m in ordered)
                {
                    var c = p.Clone(); c.Make(m);
                    int sc;
                    if (first || allExact) sc = -Negamax(c, depth - 1, allExact ? -Inf : -beta, allExact ? Inf : -alpha, 1);
                    else
                    {
                        sc = -Negamax(c, depth - 1, -alpha - 1, -alpha, 1);
                        if (!_stop && sc > alpha) sc = -Negamax(c, depth - 1, -beta, -alpha, 1);
                    }
                    if (_stop) break;
                    first = false;
                    scores[m] = sc;
                    if (sc > bestNowScore) { bestNowScore = sc; bestNow = m; }
                    if (sc > alpha) alpha = sc;
                }
                if (_stop && depth > 1) break; // keep the last fully searched depth
                best = bestNow; bestScore = bestNowScore; depthDone = depth;
                lastScores = new Dictionary<ChessPosition.Move, int>(scores);
                if (_stop || Math.Abs(bestScore) > Mate - 1000 || _sw.ElapsedMilliseconds > _timeMs / 2) break;
            }
            if (noiseCp > 0 && lastScores.Count > 1)
            {
                var ok = lastScores.Where(kv => kv.Value >= bestScore - noiseCp).Select(kv => kv.Key).ToList();
                best = ok[_rnd.Next(ok.Count)];
                bestScore = lastScores[best];
            }
            var ranked = allExact ? lastScores.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList() : null;
            return new SearchResult(best, bestScore, depthDone, _nodes, PrincipalLine(p, best)) { RootScores = ranked };
        }

        private List<ChessPosition.Move> PrincipalLine(ChessPosition p, ChessPosition.Move first)
        {
            var line = new List<ChessPosition.Move> { first };
            var c = p.Clone(); c.Make(first);
            var seen = new HashSet<ulong>();
            for (int i = 0; i < 8; i++)
            {
                ulong h = Hash(c);
                if (!seen.Add(h)) break;
                int idx = (int)(h & ((1 << TtBits) - 1));
                if (_ttKey[idx] != h || _ttMove[idx] == 0) break;
                var m = Unpack(_ttMove[idx]);
                if (!c.LegalMoves().Contains(m)) break;
                line.Add(m); c.Make(m);
            }
            return line;
        }

        private bool TimeUp()
        {
            if ((++_nodes & 1023) == 0 && _sw.ElapsedMilliseconds > _timeMs) _stop = true;
            return _stop;
        }

        private bool IsRepeat(ulong h)
        {
            for (int i = _pathLen - 1; i >= 0; i--) if (_path[i] == h) return true;
            return _game.Contains(h);
        }

        private static bool HasPieces(ChessPosition p)
        {
            int s = p.WhiteToMove ? 1 : -1;
            foreach (var v in p.Sq) if (v * s is 2 or 3 or 4 or 5) return true;
            return false;
        }

        private int Score(ChessPosition p, ChessPosition.Move m, int ttMove, int ply)
        {
            int packed = Pack(m);
            if (packed == ttMove) return 10_000_000;
            int victim = p.Sq[m.To];
            if (victim != 0) return 1_000_000 + 10 * Value[Math.Abs(victim)] - Value[Math.Abs(p.Sq[m.From])] / 10;
            if (m.Promo != 0) return 900_000 + m.Promo;
            if (ply < 128 && _killers[ply, 0] == packed) return 800_000;
            if (ply < 128 && _killers[ply, 1] == packed) return 700_000;
            return _historyScore[m.From * 64 + m.To];
        }

        private int Negamax(ChessPosition p, int depth, int alpha, int beta, int ply)
        {
            if (TimeUp()) return 0;
            ulong h = Hash(p);
            if (p.HalfMoves >= 100 || IsRepeat(h)) return 0;
            if (ply >= 120) return Evaluate(p);
            bool inCheck = p.InCheck(p.WhiteToMove);
            if (inCheck) depth++;
            if (depth <= 0) return Quiesce(p, alpha, beta, ply);

            int idx = (int)(h & ((1 << TtBits) - 1));
            int ttMove = 0;
            if (_ttKey[idx] == h)
            {
                ttMove = _ttMove[idx];
                if (_ttDepth[idx] >= depth)
                {
                    int t = FromTt(_ttScore[idx], ply);
                    if (_ttFlag[idx] == 1 || (_ttFlag[idx] == 2 && t >= beta) || (_ttFlag[idx] == 3 && t <= alpha)) return t;
                }
            }

            _path[_pathLen++] = h;
            try
            {
                // null move: if passing still keeps us above beta, this line is too good for the opponent to allow
                if (!inCheck && depth >= 3 && beta < Mate - 1000 && HasPieces(p))
                {
                    var n = p.Clone(); n.WhiteToMove = !n.WhiteToMove; n.Ep = -1;
                    int ns = -Negamax(n, depth - 3, -beta, -beta + 1, ply + 1);
                    if (_stop) return 0;
                    if (ns >= beta) return beta;
                }

                var moves = p.PseudoMoves();
                var keyed = moves.Select(m => (m, k: Score(p, m, ttMove, ply))).OrderByDescending(x => x.k).ToList();
                int legal = 0, best = -Inf, alpha0 = alpha, bestMove = 0;
                foreach (var (m, k) in keyed)
                {
                    var c = p.Clone(); c.Make(m);
                    if (c.InCheck(p.WhiteToMove)) continue;
                    legal++;
                    bool quiet = p.Sq[m.To] == 0 && m.Promo == 0;
                    int sc;
                    if (legal == 1) sc = -Negamax(c, depth - 1, -beta, -alpha, ply + 1);
                    else
                    {
                        int reduce = depth >= 3 && legal > 4 && quiet && !inCheck && k < 700_000 ? 1 + (legal > 12 ? 1 : 0) : 0;
                        sc = -Negamax(c, depth - 1 - reduce, -alpha - 1, -alpha, ply + 1);
                        if (!_stop && sc > alpha && reduce > 0) sc = -Negamax(c, depth - 1, -alpha - 1, -alpha, ply + 1);
                        if (!_stop && sc > alpha && sc < beta) sc = -Negamax(c, depth - 1, -beta, -alpha, ply + 1);
                    }
                    if (_stop) return 0;
                    if (sc > best) { best = sc; bestMove = Pack(m); }
                    if (sc > alpha) alpha = sc;
                    if (alpha >= beta)
                    {
                        if (quiet && ply < 128)
                        {
                            if (_killers[ply, 0] != bestMove) { _killers[ply, 1] = _killers[ply, 0]; _killers[ply, 0] = bestMove; }
                            _historyScore[m.From * 64 + m.To] = Math.Min(600_000, _historyScore[m.From * 64 + m.To] + depth * depth);
                        }
                        break;
                    }
                }
                if (legal == 0) return inCheck ? -Mate + ply : 0;
                _ttKey[idx] = h; _ttDepth[idx] = (short)depth; _ttMove[idx] = bestMove;
                _ttScore[idx] = ToTt(best, ply);
                _ttFlag[idx] = (byte)(best <= alpha0 ? 3 : best >= beta ? 2 : 1);
                return best;
            }
            finally { _pathLen--; }
        }

        private int Quiesce(ChessPosition p, int alpha, int beta, int ply)
        {
            if (TimeUp()) return 0;
            int stand = Evaluate(p);
            if (stand >= beta) return stand;
            if (stand > alpha) alpha = stand;
            if (ply >= 120) return alpha;
            foreach (var m in p.PseudoMoves(capturesOnly: true)
                         .OrderByDescending(m => 10 * Value[Math.Abs(p.Sq[m.To])] - Value[Math.Abs(p.Sq[m.From])] / 10 + m.Promo * 100))
            {
                if (m.Promo == 0 && stand + Value[Math.Abs(p.Sq[m.To])] + 200 < alpha) continue; // can't catch up even by winning it
                var c = p.Clone(); c.Make(m);
                if (c.InCheck(p.WhiteToMove)) continue;
                int sc = -Quiesce(c, -beta, -alpha, ply + 1);
                if (_stop) return 0;
                if (sc >= beta) return sc;
                if (sc > alpha) alpha = sc;
            }
            return alpha;
        }

        private static int ToTt(int s, int ply) => s > Mate - 1000 ? s + ply : s < -Mate + 1000 ? s - ply : s;
        private static int FromTt(int s, int ply) => s > Mate - 1000 ? s - ply : s < -Mate + 1000 ? s + ply : s;
    }
}

/// <summary>What the search found: the move, its score (centipawns, side to move; ±Mate−n = mate in n plies), how deep.</summary>
public sealed record SearchResult(ChessPosition.Move? Best, int Score, int Depth, long Nodes, IReadOnlyList<ChessPosition.Move> Pv)
{
    /// <summary>From <see cref="ChessEngine.Analyze"/>: every root move with its exact score, best first.</summary>
    public IReadOnlyList<(ChessPosition.Move Move, int Score)>? RootScores { get; init; }
    public int? MateInMoves => Math.Abs(Score) > ChessEngine.Mate - 1000 ? Math.Sign(Score) * ((ChessEngine.Mate - Math.Abs(Score) + 1) / 2) : null;
}
