namespace Gruby.Core.Games;

/// <summary>
/// How Gruby picks his move from the engine's candidates, so games feel like Gruby playing and not a machine:
/// at lower levels he weighs what's visible at a glance more than what only deep calculation shows, likes natural moves
/// (recapturing, castling, developing, rescuing an attacked piece, checks if he's in an aggressive mood), and keeps
/// every pick within a level-based limit of how much worse than the best move it may be.
/// </summary>
public static class GrubyStyle
{
    public static readonly string[] Levels = { "beginner", "casual", "club", "strong", "max" };
    public static readonly string[] Styles = { "balanced", "aggressive", "solid" };

    /// <summary>Per level: how much the deep score counts vs. the at-a-glance one, the randomness (cp), the most a pick
    /// may lose vs. the best move (cp), and the engine's thinking time.</summary>
    public sealed record LevelSpec(double DeepWeight, double Temperature, int MaxLoss, int ThinkMs);

    public static LevelSpec Spec(string level) => level switch
    {
        "beginner" => new(0.30, 160, 450, 300),
        "casual" => new(0.55, 80, 220, 500),
        "club" => new(0.75, 40, 110, 900),
        "strong" => new(0.90, 15, 45, 1800),
        _ => new(1.0, 0, 0, 3000), // max: the best move, every time
    };

    public sealed record Candidate(ChessPosition.Move Move, int Deep, int Glance);

    public sealed record Pick(ChessPosition.Move Move, int Deep, int LossCp, string Idea, int CandidatesConsidered);

    public static Pick Choose(ChessPosition pos, IReadOnlyList<Candidate> candidates, string level, string style,
        ChessPosition.Move? opponentLast, Random rnd)
    {
        if (candidates.Count == 0) throw new ArgumentException("No candidates.");
        var spec = Spec(level);
        int best = candidates.Max(c => c.Deep);
        bool winningMate = best > ChessEngine.Mate - 1000;
        // never walk into a forced mate if anything avoids it; with a mate on the board, strong players take it
        var pool = candidates.Where(c => c.Deep > -ChessEngine.Mate + 1000).ToList();
        if (pool.Count == 0) pool = candidates.ToList();
        if (winningMate && level is "club" or "strong" or "max") pool = pool.Where(c => c.Deep == best).ToList();
        if (spec.Temperature <= 0)
        {
            var top = pool.OrderByDescending(c => c.Deep).First();
            return new Pick(top.Move, top.Deep, 0, Idea(pos, top.Move, opponentLast), pool.Count);
        }
        int limit = winningMate ? 400 : spec.MaxLoss;
        pool = pool.Where(c => best - c.Deep <= limit || c.Deep == best).ToList();
        if (winningMate) pool = pool.Where(c => c.Deep > 300).DefaultIfEmpty(pool.First(c => c.Deep == best)).ToList();

        var utilities = pool.Select(c =>
        {
            double deep = Math.Clamp(c.Deep, -3000, 3000), glance = Math.Clamp(c.Glance, -3000, 3000);
            return spec.DeepWeight * deep + (1 - spec.DeepWeight) * glance + Natural(pos, c.Move, opponentLast, style);
        }).ToList();
        double top2 = utilities.Max();
        var weights = utilities.Select(u => Math.Exp((u - top2) / spec.Temperature)).ToList();
        double r = rnd.NextDouble() * weights.Sum();
        int idx = 0;
        for (; idx < weights.Count - 1; idx++) { r -= weights[idx]; if (r <= 0) break; }
        var pick = pool[idx];
        return new Pick(pick.Move, pick.Deep, best - pick.Deep, Idea(pos, pick.Move, opponentLast), pool.Count);
    }

    /// <summary>How natural a move feels to a person (centipawn-sized bonus or penalty).</summary>
    internal static double Natural(ChessPosition pos, ChessPosition.Move m, ChessPosition.Move? opponentLast, string style)
    {
        int s = pos.WhiteToMove ? 1 : -1;
        int piece = pos.Sq[m.From] * s, victim = Math.Abs(pos.Sq[m.To]);
        int[] value = { 0, 100, 320, 330, 500, 900, 0 };
        bool opening = pos.FullMoves <= 12, castled = (pos.Castle & (pos.WhiteToMove ? 3 : 12)) == 0;
        int backRank = pos.WhiteToMove ? 0 : 7;
        double bonus = 0;
        var after = pos.Clone(); after.Make(m);
        bool check = after.InCheck(after.WhiteToMove);

        if (opponentLast is { } last && m.To == last.To && victim != 0) bonus += 40;            // taking back
        else if (victim != 0 && value[victim] >= value[piece]) bonus += 15;                     // a plain good trade
        if (piece == 6 && Math.Abs(m.To - m.From) == 2) bonus += style == "solid" ? 45 : 30;    // castling
        else if (piece == 6 && !opening && !castled && pos.FullMoves < 30) bonus -= 30;          // wandering king
        if (opening && piece is 2 or 3 && m.From / 8 == backRank) bonus += 20;                   // developing
        if (pos.FullMoves <= 8 && piece == 5) bonus -= 25;                                       // early queen trips
        if (opening && piece == 1 && m.From % 8 is 0 or 7) bonus -= 15;                          // rook-pawn pushes
        bool attacked = pos.Attacked(m.From, !pos.WhiteToMove), defended = pos.Attacked(m.From, pos.WhiteToMove);
        if (piece is >= 2 and <= 5 && attacked && !defended && !after.Attacked(m.To, !pos.WhiteToMove)) bonus += 25; // saving a piece
        if (check) bonus += style == "aggressive" ? 30 : 10;
        if (style == "aggressive")
        {
            int k = Array.IndexOf(pos.Sq, -6 * s);
            if (k >= 0) bonus += 5 * (Dist(m.From, k) - Dist(m.To, k));                          // heading for the king
        }
        if (style == "solid" && victim == 0 && piece != 6 && after.Attacked(m.To, !pos.WhiteToMove) && !after.Attacked(m.To, pos.WhiteToMove))
            bonus -= 20;                                                                          // no loose pieces
        return bonus;
    }

    private static int Dist(int a, int b) => Math.Max(Math.Abs(a % 8 - b % 8), Math.Abs(a / 8 - b / 8));

    /// <summary>The point of the move in a few words, for Gruby to talk about.</summary>
    public static string Idea(ChessPosition pos, ChessPosition.Move m, ChessPosition.Move? opponentLast)
    {
        int s = pos.WhiteToMove ? 1 : -1, piece = pos.Sq[m.From] * s, victim = pos.Sq[m.To];
        var after = pos.Clone(); after.Make(m);
        if (after.LegalMoves().Count == 0 && after.InCheck(after.WhiteToMove)) return "checkmate";
        if (m.Promo != 0) return "promotes a pawn";
        if (piece == 6 && Math.Abs(m.To - m.From) == 2) return "castles to keep the king safe";
        if (after.InCheck(after.WhiteToMove)) return victim != 0 ? "takes with check" : "gives check";
        if (opponentLast is { } last && m.To == last.To && victim != 0) return "takes back";
        if (victim != 0) return "wins material or trades";
        if (piece is >= 2 and <= 5 && pos.Attacked(m.From, !pos.WhiteToMove) && !pos.Attacked(m.From, pos.WhiteToMove)) return "rescues a piece that was hanging";
        if (pos.FullMoves <= 12 && piece is 2 or 3 && m.From / 8 == (pos.WhiteToMove ? 0 : 7)) return "develops a piece";
        if (piece == 1) return "pushes a pawn";
        return "a quiet improving move";
    }

    /// <summary>How the game feels from Gruby's side, from the score of his move (centipawns, his view).</summary>
    public static string Mood(int score) => score switch
    {
        > ChessEngine.Mate - 1000 => "he sees a forced mate",
        < -ChessEngine.Mate + 1000 => "he's getting mated",
        > 300 => "winning",
        > 100 => "a bit better",
        >= -100 => "about equal",
        >= -300 => "a bit worse",
        _ => "losing",
    };

    /// <summary>How good the opponent's move was: how much it changed the score vs. what Gruby expected after his own move.</summary>
    public static string OpponentQuality(int expectedForGruby, int nowForGruby)
    {
        int swing = nowForGruby - expectedForGruby;
        return swing switch
        {
            > 250 => "a blunder",
            > 120 => "a mistake",
            > 50 => "an inaccuracy",
            < -60 => "stronger than he expected",
            _ => "a solid move",
        };
    }
}
