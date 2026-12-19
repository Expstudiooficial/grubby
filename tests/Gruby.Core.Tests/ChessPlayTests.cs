using Gruby.Core.Games;
using Xunit;

namespace Gruby.Core.Tests;

public class GrubyStyleTests
{
    private static ChessPosition P(string fen) => ChessPosition.FromFen(fen);
    private static ChessPosition.Move M(string uci) => new(ChessPosition.Square(uci[..2]), ChessPosition.Square(uci[2..4]));

    private static List<GrubyStyle.Candidate> Cands(ChessPosition pos, int ms = 600) =>
        ChessEngine.Analyze(pos, ms).RootScores!.Take(8).Select(x =>
        {
            var c = pos.Clone(); c.Make(x.Move);
            return new GrubyStyle.Candidate(x.Move, x.Score, -ChessEngine.AtAGlance(c));
        }).ToList();

    [Fact]
    public void Analyze_scores_every_legal_move_best_first()
    {
        var pos = P(ChessPosition.StartFen);
        var r = ChessEngine.Analyze(pos, 400);
        Assert.Equal(20, r.RootScores!.Count);
        Assert.True(r.RootScores.Zip(r.RootScores.Skip(1)).All(p => p.First.Score >= p.Second.Score));
    }

    [Fact]
    public void At_a_glance_sees_a_free_queen()
    {
        // black to move can take a hanging queen on g5: visible at a glance (captures are followed)
        var pos = P("rnbqkbnr/pppp1ppp/8/4p1Q1/8/8/PPPPPPPP/RNB1KBNR b KQkq - 0 1");
        Assert.True(ChessEngine.AtAGlance(pos) > 600);
        var take = pos.Clone(); take.Make(M("d8g5"));
        Assert.True(-ChessEngine.AtAGlance(take) > 600);
    }

    [Fact]
    public void Max_level_always_plays_the_best_move()
    {
        var pos = P("6k1/5ppp/8/8/8/8/5PPP/3R2K1 w - - 0 1");
        var c = Cands(pos);
        for (int i = 0; i < 5; i++) Assert.Equal("d1d8", GrubyStyle.Choose(pos, c, "max", "balanced", null, new Random(i)).Move.ToString());
    }

    [Fact]
    public void Lower_levels_vary_but_stay_within_their_loss_limit_and_take_a_mate_at_club()
    {
        var pos = P("r1bqkbnr/pppp1ppp/2n5/4p3/4P3/5N2/PPPP1PPP/RNBQKB1R w KQkq - 2 3");
        var c = Cands(pos);
        int best = c.Max(x => x.Deep);
        var picks = Enumerable.Range(0, 30).Select(i => GrubyStyle.Choose(pos, c, "casual", "balanced", null, new Random(i))).ToList();
        Assert.True(picks.Select(p => p.Move).Distinct().Count() >= 2, "casual Gruby should not be a single-move robot");
        Assert.All(picks, p => Assert.True(best - p.Deep <= GrubyStyle.Spec("casual").MaxLoss));

        var matePos = P("6k1/5ppp/8/8/8/8/5PPP/3R2K1 w - - 0 1");
        var mc = Cands(matePos);
        Assert.All(Enumerable.Range(0, 10), i => Assert.Equal("d1d8", GrubyStyle.Choose(matePos, mc, "club", "balanced", null, new Random(i)).Move.ToString()));
    }

    [Fact]
    public void Prefers_natural_moves_like_taking_back()
    {
        // after ...Bxc3 (black took on c3), taking back with the pawn is the natural move
        var pos = P("rnbqk1nr/pppp1ppp/8/4p3/4P3/2b5/PPPP1PPP/R1BQKBNR w KQkq - 0 4");
        var back = M("d2c3");
        Assert.True(GrubyStyle.Natural(pos, back, M("b4c3"), "balanced") >= 40);
        Assert.Equal("takes back", GrubyStyle.Idea(pos, back, M("b4c3")));
    }

    [Fact]
    public void Never_walks_into_mate_when_something_else_exists()
    {
        var pos = P(ChessPosition.StartFen);
        var c = new List<GrubyStyle.Candidate>
        {
            new(M("e2e4"), 30, 30), new(M("f2f3"), -ChessEngine.Mate + 4, 0), new(M("g2g4"), -ChessEngine.Mate + 4, 0),
        };
        Assert.All(Enumerable.Range(0, 20), i => Assert.Equal("e2e4", GrubyStyle.Choose(pos, c, "beginner", "balanced", null, new Random(i)).Move.ToString()));
    }

    [Fact]
    public void Judges_the_opponents_move_against_what_gruby_expected()
    {
        Assert.Equal("a blunder", GrubyStyle.OpponentQuality(20, 400));
        Assert.Equal("a solid move", GrubyStyle.OpponentQuality(20, 30));
        Assert.Equal("stronger than he expected", GrubyStyle.OpponentQuality(100, -50));
        Assert.Equal("winning", GrubyStyle.Mood(450));
    }

    [Fact]
    public void Describes_moves_in_words()
    {
        var pos = P("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1");
        Assert.Equal("castles kingside", ChessGame.Describe(pos, M("e1g1")));
        Assert.Equal("knight to f3", ChessGame.Describe(P(ChessPosition.StartFen), M("g1f3")));
    }

    [Fact]
    public void Game_rejects_illegal_moves_with_the_legal_options()
    {
        var g = new ChessGame(P(ChessPosition.StartFen), true, "club");
        var (m, err) = g.Parse("e2e5");
        Assert.Null(m);
        Assert.Contains("e3", err);
        Assert.NotNull(g.Parse("e2-e4").move);
    }
}

public class BoardVisionTests
{
    /// <summary>A fake screen board: checkered squares, pieces as outlined discs, coordinate specks in the corners, optional highlights.</summary>
    private static byte[] Render(ChessPosition pos, bool flipped, params string[] highlight)
    {
        int n = BoardSnapshot.Size, c = BoardSnapshot.Cell;
        var img = new byte[n * n];
        var hi = highlight.Select(ChessPosition.Square).ToHashSet();
        for (int sq = 0; sq < 64; sq++)
        {
            int file = sq % 8, rank = sq / 8, col = flipped ? 7 - file : file, row = flipped ? rank : 7 - rank;
            byte bg = (byte)((file + rank) % 2 == 1 ? 205 : 140);
            if (hi.Contains(sq)) bg = (byte)Math.Min(255, bg + 25);
            for (int y = 0; y < c; y++)
                for (int x = 0; x < c; x++)
                {
                    byte v = bg;
                    if ((col == 0 && x < 3 && y < 3) || (row == 7 && x > c - 4 && y > c - 4)) v = 60; // coordinate specks
                    int v0 = pos.Sq[sq];
                    if (v0 != 0)
                    {
                        double dx = x - c / 2 + 0.5, dy = y - c / 2 + 0.5, r = Math.Sqrt(dx * dx + dy * dy);
                        int kind = Math.Abs(v0);
                        if (r < 4 + kind * 0.5) v = (byte)(v0 > 0 ? 235 : 45);
                        else if (r < 5.5 + kind * 0.5) v = (byte)(v0 > 0 ? 30 : 190);
                    }
                    img[(row * c + y) * n + col * c + x] = v;
                }
        }
        return img;
    }

    private static ChessPosition After(ChessPosition p, string uci)
    {
        var g = new ChessGame(p, true, "club");
        var m = g.Parse(uci).move!.Value;
        var c = p.Clone(); c.Make(m); return c;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Learns_the_board_and_reads_a_move(bool flipped)
    {
        var pos = ChessPosition.FromFen(ChessPosition.StartFen);
        var before = BoardSnapshot.FromGray(Render(pos, flipped), flipped);
        var (t, errors) = BoardVision.Calibrate(before, BoardVision.Occupancy(pos));
        Assert.Equal(0, errors);
        var now = BoardSnapshot.FromGray(Render(After(pos, "e2e4"), flipped, "e2", "e4"), flipped);
        var r = BoardVision.DetectMove(pos, before, now, t);
        Assert.Equal("e2e4", r.Move?.ToString());
    }

    [Fact]
    public void Waits_while_nothing_moved_even_with_highlights()
    {
        var pos = ChessPosition.FromFen("rnbqkbnr/pppppppp/8/8/4P3/8/PPPP1PPP/RNBQKBNR b KQkq - 0 1");
        var before = BoardSnapshot.FromGray(Render(pos, false, "e2", "e4"), false);
        var (t, _) = BoardVision.Calibrate(before, BoardVision.Occupancy(pos));
        var same = BoardSnapshot.FromGray(Render(pos, false), false); // highlight gone, nothing moved
        Assert.True(BoardVision.DetectMove(pos, before, same, t).Waiting);
    }

    [Fact]
    public void Tells_apart_two_captures_by_the_same_piece()
    {
        var pos = ChessPosition.FromFen("4k3/p7/8/8/R6p/8/8/4K3 w - - 0 1");
        var before = BoardSnapshot.FromGray(Render(pos, false), false);
        var (t, _) = BoardVision.Calibrate(before, BoardVision.Occupancy(pos));
        var now = BoardSnapshot.FromGray(Render(After(pos, "a4a7"), false, "a4", "a7"), false);
        Assert.Equal("a4a7", BoardVision.DetectMove(pos, before, now, t).Move?.ToString());
    }

    [Fact]
    public void Reads_castling()
    {
        var pos = ChessPosition.FromFen("r3k2r/pppppppp/8/8/8/8/PPPPPPPP/R3K2R w KQkq - 0 1");
        var before = BoardSnapshot.FromGray(Render(pos, false), false);
        var (t, _) = BoardVision.Calibrate(before, BoardVision.Occupancy(pos));
        var now = BoardSnapshot.FromGray(Render(After(pos, "e1g1"), false, "e1", "g1"), false);
        Assert.Equal("e1g1", BoardVision.DetectMove(pos, before, now, t).Move?.ToString());
    }
}

public class UciEngineTests
{
    [Fact]
    public async Task Reads_the_engines_top_lines()
    {
        var script = string.Join('\n',
            "id name FakeFish 1", "uciok", "readyok",
            "info depth 10 multipv 1 score cp 35 nodes 1 pv e2e4 e7e5",
            "info depth 10 multipv 2 score cp 20 nodes 1 pv d2d4 d7d5",
            "info depth 12 multipv 1 score cp 40 nodes 1 pv e2e4 c7c5",
            "info depth 12 multipv 2 score mate -3 nodes 1 pv f2f3 e7e5",
            "bestmove e2e4 ponder c7c5") + "\n";
        var input = new StringWriter();
        var e = new UciEngine(input, new StringReader(script));
        Assert.True(await e.InitAsync(default));
        Assert.Equal("FakeFish 1", e.Name);
        var lines = await e.AnalyzeAsync(ChessPosition.StartFen, 100, 2, default);
        Assert.Equal(new[] { "e2e4", "f2f3" }, lines.Select(l => l.Uci));
        Assert.Equal(40, UciEngine.Centipawns(lines[0]));
        Assert.True(UciEngine.Centipawns(lines[1]) < -ChessEngine.Mate + 1000);
        Assert.Contains("setoption name MultiPV value 2", input.ToString());
        Assert.Contains("go movetime 100", input.ToString());
    }
}
