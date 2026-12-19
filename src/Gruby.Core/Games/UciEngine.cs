using System.Diagnostics;
using Gruby.Core.Diagnostics;

namespace Gruby.Core.Games;

/// <summary>
/// A UCI chess engine the user installed (Stockfish or any other): far stronger than the built-in one. Gruby never
/// downloads one; he uses the path from Settings, or finds stockfish in the usual places.
/// </summary>
public sealed class UciEngine : IDisposable
{
    private readonly Process? _proc;
    private readonly TextWriter _in;
    private readonly TextReader _out;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public string Name { get; private set; } = "UCI engine";

    internal UciEngine(TextWriter input, TextReader output, Process? proc = null) { _in = input; _out = output; _proc = proc; }

    /// <summary>The configured engine, else stockfish from the Gruby engines folder, Program Files or PATH. Null if none.</summary>
    public static string? Find(string? configured, string? grubyDataDir)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured.Trim()) ? configured.Trim() : null;
        var names = OperatingSystem.IsWindows() ? new[] { "stockfish.exe" } : new[] { "stockfish" };
        var dirs = new List<string>();
        if (grubyDataDir is not null) dirs.Add(Path.Combine(grubyDataDir, "engines"));
        foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (!string.IsNullOrEmpty(pf)) dirs.Add(Path.Combine(pf, "Stockfish"));
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        foreach (var dir in dirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var n in names) if (File.Exists(Path.Combine(dir, n))) return Path.Combine(dir, n);
                // engines folders often hold versioned builds: stockfish-windows-x86-64-avx2.exe
                if (!dir.Contains("engines", StringComparison.OrdinalIgnoreCase) && !dir.EndsWith("Stockfish", StringComparison.OrdinalIgnoreCase)) continue;
                var hit = Directory.EnumerateFiles(dir, "stockfish*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => !OperatingSystem.IsWindows() || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                if (hit is not null) return hit;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public static async Task<UciEngine?> StartAsync(string path, CancellationToken ct)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo(path)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            });
            if (p is null) return null;
            var e = new UciEngine(p.StandardInput, p.StandardOutput, p);
            if (await e.InitAsync(ct).ConfigureAwait(false)) return e;
            e.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        { Log.Warn("chess", "Couldn't start the chess engine: " + ex.Message); }
        return null;
    }

    internal async Task<bool> InitAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await SendAsync("uci").ConfigureAwait(false);
            while (await _out.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("id name ", StringComparison.Ordinal)) Name = line[8..].Trim();
                if (line.Trim() == "uciok") break;
            }
            await SendAsync("isready").ConfigureAwait(false);
            while (await _out.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line) if (line.Trim() == "readyok") return true;
        }
        catch (OperationCanceledException) { }
        return false;
    }

    public sealed record EngineMove(string Uci, int? ScoreCp, int? MateIn, int Depth);

    /// <summary>The engine's top <paramref name="lines"/> moves for <paramref name="fen"/>, best first, each with its score
    /// (side to move). Full strength: Gruby does the choosing.</summary>
    public async Task<IReadOnlyList<EngineMove>> AnalyzeAsync(string fen, int moveTimeMs, int lines, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var byLine = new SortedDictionary<int, EngineMove>();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(moveTimeMs + 5000));
            await SendAsync($"setoption name MultiPV value {Math.Clamp(lines, 1, 12)}").ConfigureAwait(false);
            await SendAsync("position fen " + fen).ConfigureAwait(false);
            await SendAsync($"go movetime {Math.Max(50, moveTimeMs)}").ConfigureAwait(false);
            while (await _out.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
            {
                var t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (t.Length == 0) continue;
                if (t[0] == "bestmove")
                {
                    if (byLine.Count == 0 && t.Length > 1 && t[1] != "(none)") byLine[1] = new EngineMove(t[1], null, null, 0);
                    break;
                }
                if (t[0] != "info") continue;
                int multipv = 1, depth = 0; int? cp = null, mate = null; string? first = null;
                for (int i = 1; i < t.Length; i++)
                {
                    if (t[i] == "multipv" && i + 1 < t.Length && int.TryParse(t[i + 1], out var mp)) multipv = mp;
                    else if (t[i] == "depth" && i + 1 < t.Length && int.TryParse(t[i + 1], out var dd)) depth = dd;
                    else if (t[i] == "score" && i + 2 < t.Length)
                    {
                        if (t[i + 1] == "cp" && int.TryParse(t[i + 2], out var c)) cp = c;
                        else if (t[i + 1] == "mate" && int.TryParse(t[i + 2], out var m)) mate = m;
                    }
                    else if (t[i] == "pv" && i + 1 < t.Length) { first = t[i + 1]; break; }
                }
                if (first is not null && (cp is not null || mate is not null)) byLine[multipv] = new EngineMove(first, cp, mate, depth);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { await SendAsync("stop").ConfigureAwait(false); } catch (IOException) { }
        }
        finally { _gate.Release(); }
        return byLine.Values.ToList();
    }

    /// <summary>Centipawns for a line, with mates as big numbers (same scale as the built-in engine).</summary>
    public static int Centipawns(EngineMove m) => m.MateIn is { } mate
        ? Math.Sign(mate) * (ChessEngine.Mate - 2 * Math.Abs(mate)) : m.ScoreCp ?? 0;

    private async Task SendAsync(string cmd) { await _in.WriteLineAsync(cmd).ConfigureAwait(false); await _in.FlushAsync().ConfigureAwait(false); }

    public void Dispose()
    {
        try { _in.WriteLine("quit"); _in.Flush(); } catch { }
        try { if (_proc is { HasExited: false }) { if (!_proc.WaitForExit(500)) _proc.Kill(); } } catch { }
        _proc?.Dispose();
    }
}
