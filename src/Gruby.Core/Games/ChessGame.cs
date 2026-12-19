namespace Gruby.Core.Games;

/// <summary>One game Gruby is playing: the real position (every move applied and checked for legality), the moves so far,
/// the positions seen (for repetition draws) and what the board looked like the last time it was known.</summary>
public sealed class ChessGame : IDisposable
{
    public ChessPosition Position { get; private set; }
    public bool GrubyIsWhite { get; }
    public string Level { get; }
    /// <summary>balanced | aggressive | solid: Gruby's mood for this game.</summary>
    public string Style { get; init; } = "balanced";
    /// <summary>The score Gruby expected (his view) after his last move: the opponent's reply is judged against it.</summary>
    public int? ExpectedEval { get; set; }
    public ChessPosition.Move? LastOpponentMove { get; set; }
    public List<string> Moves { get; } = new();
    public List<ulong> Seen { get; } = new();
    public BoardSnapshot? Baseline { get; set; }
    public double Threshold { get; set; }
    public bool Vision { get; set; }
    public UciEngine? Engine { get; set; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;

    public ChessGame(ChessPosition start, bool grubyIsWhite, string level)
    {
        Position = start; GrubyIsWhite = grubyIsWhite; Level = level;
        Seen.Add(ChessEngine.Hash(start));
    }

    public bool GrubysTurn => Position.WhiteToMove == GrubyIsWhite;

    /// <summary>Parses "e2e4", "e7e8q", "e2-e4" or "e2 e4" and returns the legal move it names, or why not.</summary>
    public (ChessPosition.Move? move, string? error) Parse(string text)
    {
        var t = new string((text ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (t.Length is < 4 or > 5) return (null, $"'{text}' isn't a move like e2e4 (or e7e8q for a promotion).");
        int from, to;
        try { from = ChessPosition.Square(t[..2]); to = ChessPosition.Square(t[2..4]); }
        catch (FormatException) { return (null, $"'{text}' isn't a move like e2e4."); }
        int promo = t.Length == 5 ? "nbrq".IndexOf(t[4]) + 2 : 0;
        if (t.Length == 5 && promo < 2) return (null, "Promotion piece must be q, r, b or n.");
        var legal = Position.LegalMoves();
        var hit = legal.Where(m => m.From == from && m.To == to && (promo == 0 ? true : m.Promo == promo))
            .OrderByDescending(m => m.Promo == 5).FirstOrDefault();
        if (hit.From == hit.To)
        {
            var fromHere = legal.Where(m => m.From == from).Select(m => ChessPosition.Name(m.To)).Distinct().ToList();
            return (null, fromHere.Count == 0
                ? $"{text} isn't legal here: there's no piece on {ChessPosition.Name(from)} that can move."
                : $"{text} isn't legal here. From {ChessPosition.Name(from)} the legal squares are: {string.Join(", ", fromHere)}.");
        }
        return (hit, null);
    }

    public void Apply(ChessPosition.Move m)
    {
        if (!Position.LegalMoves().Contains(m)) throw new InvalidOperationException($"{m} isn't legal in {Position.ToFen()}.");
        var next = Position.Clone(); next.Make(m);
        Position = next;
        Moves.Add(m.ToString());
        Seen.Add(ChessEngine.Hash(next));
    }

    /// <summary>Threefold repetition (or the 50-move rule / no material) on top of checkmate and stalemate.</summary>
    public ChessPosition.Result Outcome()
    {
        var r = Position.Outcome();
        if (r != ChessPosition.Result.Ongoing) return r;
        var h = ChessEngine.Hash(Position);
        return Seen.Count(x => x == h) >= 3 ? ChessPosition.Result.Draw : r;
    }

    public string OutcomeText() => Outcome() switch
    {
        ChessPosition.Result.WhiteWins => GrubyIsWhite ? "checkmate: Gruby won" : "checkmate: the opponent won",
        ChessPosition.Result.BlackWins => GrubyIsWhite ? "checkmate: the opponent won" : "checkmate: Gruby won",
        ChessPosition.Result.Draw => Position.LegalMoves().Count == 0 ? "stalemate: draw" : "draw",
        _ => Position.InCheck(Position.WhiteToMove) ? "check" : "",
    };

    /// <summary>A move in words for speaking: "knight to f3", "pawn takes d5", "castles kingside", "queen takes e7, check".</summary>
    public static string Describe(ChessPosition before, ChessPosition.Move m)
    {
        string[] names = { "", "pawn", "knight", "bishop", "rook", "queen", "king" };
        int kind = Math.Abs(before.Sq[m.From]);
        string text;
        if (kind == 6 && Math.Abs(m.To - m.From) == 2) text = m.To > m.From ? "castles kingside" : "castles queenside";
        else
        {
            bool capture = before.Sq[m.To] != 0 || (kind == 1 && m.From % 8 != m.To % 8);
            text = $"{names[kind]} {(capture ? "takes" : "to")} {ChessPosition.Name(m.To)}";
            if (m.Promo != 0) text += $", promotes to a {names[m.Promo]}";
        }
        var after = before.Clone(); after.Make(m);
        var res = after.Outcome();
        if (res is ChessPosition.Result.WhiteWins or ChessPosition.Result.BlackWins) text += ", checkmate";
        else if (after.InCheck(after.WhiteToMove)) text += ", check";
        return text;
    }

    public void Dispose() { Engine?.Dispose(); Engine = null; }
}
