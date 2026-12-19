using Gruby.Core.Games;
using Xunit;

namespace Gruby.Core.Tests;

/// <summary>Perft: counts every legal move sequence; the numbers are the standard published ones, so any move-generation
/// bug (castling, en passant, promotion, pins) shows up as a wrong count.</summary>
public class ChessPerftTests
{
    private static long Perft(ChessPosition p, int depth)
    {
        if (depth == 0) return 1;
        long n = 0;
        foreach (var m in p.LegalMoves())
        {
            var c = p.Clone(); c.Make(m);
            n += Perft(c, depth - 1);
        }
        return n;
    }

    [Theory]
    [InlineData(ChessPosition.StartFen, 3, 8902)]
    [InlineData("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1", 3, 97862)]
    [InlineData("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - - 0 1", 4, 43238)]
    [InlineData("r3k2r/Pppp1ppp/1b3nbN/nP6/BBP1P3/q4N2/Pp1P2PP/R2Q1RK1 w kq - 0 1", 3, 9467)]
    [InlineData("rnbq1k1r/pp1Pbppp/2p5/8/2B5/8/PPP1NnPP/RNBQK2R w KQ - 1 8", 3, 62379)]
    public void Move_generation_matches_the_published_perft_counts(string fen, int depth, long expected) =>
        Assert.Equal(expected, Perft(ChessPosition.FromFen(fen), depth));
}

public class ChessEngineStrengthTests
{
    [Theory]
    [InlineData("6k1/5ppp/8/8/8/8/5PPP/3R2K1 w - - 0 1", "d1d8")]                                  // back-rank mate
    [InlineData("r1bqkb1r/pppp1ppp/2n2n2/4p2Q/2B1P3/8/PPPP1PPP/RNB1K1NR w KQkq - 4 4", "h5f7")]     // scholar's mate
    [InlineData("rnb1kbnr/pppp1ppp/8/4p1q1/3P4/8/PPP1PPPP/RNBQKBNR w KQkq - 0 3", "c1g5")]          // free queen
    public void Finds_the_obvious_best_move(string fen, string expected)
    {
        var r = ChessEngine.Think(ChessPosition.FromFen(fen), 1500, rnd: new Random(1));
        Assert.Equal(expected, r.Best!.Value.ToString());
    }

    [Fact]
    public void Sees_mate_and_reports_it()
    {
        var r = ChessEngine.Think(ChessPosition.FromFen("6k1/5ppp/8/8/8/8/5PPP/3R2K1 w - - 0 1"), 1000);
        Assert.Equal(1, r.MateInMoves);
    }

    [Fact]
    public void Keeps_to_its_time_budget_and_searches_deeper_than_the_old_engine()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = ChessEngine.Think(ChessPosition.FromFen("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1"), 800);
        Assert.True(sw.ElapsedMilliseconds < 2500, $"took {sw.ElapsedMilliseconds} ms");
        Assert.True(r.Depth >= 4, $"depth {r.Depth}");
    }

    [Fact]
    public void Easy_level_varies_its_moves()
    {
        var pos = ChessPosition.FromFen(ChessPosition.StartFen);
        var picks = Enumerable.Range(0, 6).Select(i => ChessEngine.Think(pos, 200, 3, noiseCp: 60, rnd: new Random(i)).Best!.Value.ToString()).ToHashSet();
        Assert.True(picks.Count >= 2);
    }

    [Fact]
    public void Avoids_a_repetition_draw_when_winning()
    {
        // White is a queen up; the position after Qd1-d2 was already seen twice in the game: the engine must not choose it.
        var pos = ChessPosition.FromFen("7k/8/8/8/8/8/8/3QK3 w - - 0 1");
        var after = pos.Clone(); after.Make(new ChessPosition.Move(ChessPosition.Square("d1"), ChessPosition.Square("d2")));
        var r = ChessEngine.Think(pos, 500, history: new[] { ChessEngine.Hash(after) });
        Assert.NotEqual("d1d2", r.Best!.Value.ToString());
    }
}
