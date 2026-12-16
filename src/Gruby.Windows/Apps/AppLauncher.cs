using System.Diagnostics;
using Gruby.Core.Diagnostics;
using Gruby.Core.Platform;
using Gruby.Core.Tools.BuiltIn;

namespace Gruby.Windows.Apps;

/// <summary>
/// Finds and launches applications: Start Menu shortcuts (desktop apps), Store/UWP apps (Get-StartApps, cached once
/// in the background), App Paths aliases (e.g. "chrome", "excel"), plus a few built-in aliases.
/// </summary>
public sealed class AppLauncher : IAppLauncher
{
    private List<InstalledApp> _apps = new();
    private DateTime _indexed = DateTime.MinValue;
    private readonly object _lock = new();
    private Task? _uwpTask;

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = "notepad.exe", ["calculator"] = "calc.exe", ["calc"] = "calc.exe", ["paint"] = "mspaint.exe",
        ["command prompt"] = "cmd.exe", ["cmd"] = "cmd.exe", ["powershell"] = "powershell.exe", ["terminal"] = "wt.exe",
        ["windows terminal"] = "wt.exe", ["file explorer"] = "explorer.exe", ["explorer"] = "explorer.exe", ["files"] = "explorer.exe",
        ["settings"] = "ms-settings:", ["task manager"] = "taskmgr.exe", ["control panel"] = "control.exe",
        ["snipping tool"] = "ms-screenclip:", ["store"] = "ms-windows-store:", ["microsoft store"] = "ms-windows-store:",
    };

    private void EnsureIndex()
    {
        lock (_lock)
        {
            if (DateTime.Now - _indexed < TimeSpan.FromMinutes(10) && _apps.Count > 0) return;
            var list = new List<InstalledApp>();
            foreach (var root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            })
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                    {
                        var ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is not (".lnk" or ".url" or ".appref-ms")) continue;
                        var name = Path.GetFileNameWithoutExtension(f);
                        if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || name.Contains("readme", StringComparison.OrdinalIgnoreCase)) continue;
                        list.Add(new InstalledApp(name, f, "start menu"));
                    }
                }
                catch { }
            }
            lock (_uwp) list.AddRange(_uwp);
            _apps = list.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            _indexed = DateTime.Now;
        }
        _uwpTask ??= Task.Run(LoadUwpApps);
    }

    private readonly List<InstalledApp> _uwp = new();

    private async Task LoadUwpApps()
    {
        try
        {
            var r = await TerminalTool.RunAsync("Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }", "powershell",
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), TimeSpan.FromSeconds(30), CancellationToken.None);
            var apps = r.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('|'))
                .Select(l => l.Split('|', 2)).Where(p => p[1].Contains('!'))
                .Select(p => new InstalledApp(p[0], "shell:AppsFolder\\" + p[1], "store app")).ToList();
            lock (_uwp) { _uwp.Clear(); _uwp.AddRange(apps); }
            lock (_lock) _indexed = DateTime.MinValue; // re-merge on next query
            Log.Info("apps", $"Indexed {apps.Count} Store apps");
        }
        catch (Exception ex) { Log.Warn("apps", "Store app index failed: " + ex.Message); }
    }

    public void WarmUp() => Task.Run(EnsureIndex);

    public IReadOnlyList<InstalledApp> FindApps(string query, int max = 10)
    {
        EnsureIndex();
        var q = query.Trim();
        List<InstalledApp> apps;
        lock (_lock) apps = _apps.ToList();
        return apps
            .Select(a => (a, score: Score(a.Name, q)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.a.Name.Length)
            .Take(max).Select(x => x.a).ToList();
    }

    internal static int Score(string name, string q)
    {
        if (name.Equals(q, StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 80;
        if (name.Contains(q, StringComparison.OrdinalIgnoreCase)) return 60;
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words.All(w => name.Contains(w, StringComparison.OrdinalIgnoreCase))) return 50;
        // initials, e.g. "vs code" ~ "Visual Studio Code"
        var initials = new string(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToLowerInvariant(w[0])).ToArray());
        if (q.Replace(" ", "").Length >= 2 && initials.StartsWith(q.Replace(" ", "").ToLowerInvariant())) return 30;
        return 0;
    }

    public async Task<(bool ok, string message, int? pid)> LaunchAsync(string nameOrPath, string? arguments, CancellationToken ct)
    {
        string target;
        string label = nameOrPath;
        if (File.Exists(nameOrPath) || nameOrPath.Contains(":\\") || nameOrPath.Contains("://") || nameOrPath.EndsWith(":"))
            target = nameOrPath;
        else if (Aliases.TryGetValue(nameOrPath.Trim(), out var alias))
            target = alias;
        else
        {
            var best = FindApps(nameOrPath, 1).FirstOrDefault();
            if (best is not null) { target = best.LaunchTarget; label = best.Name; }
            else target = nameOrPath; // let ShellExecute try App Paths (e.g. "chrome", "winword")
        }

        try
        {
            var psi = new ProcessStartInfo { UseShellExecute = true };
            if (target.StartsWith("shell:AppsFolder", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = "explorer.exe";
                psi.Arguments = target;
            }
            else
            {
                psi.FileName = target;
                if (!string.IsNullOrEmpty(arguments)) psi.Arguments = arguments;
            }
            var p = Process.Start(psi);
            int? pid = null;
            try { pid = p?.Id; } catch { }
            await Task.Delay(800, ct);
            return (true, label, pid);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            var suggestions = FindApps(nameOrPath.Split(' ')[0], 5).Select(a => a.Name).ToList();
            return (false, $"Couldn't find or start '{nameOrPath}' ({ex.Message}).{(suggestions.Count > 0 ? " Similar: " + string.Join(", ", suggestions) : "")}", null);
        }
    }

    public bool OpenWithDefault(string pathOrUrl)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = pathOrUrl, UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("apps", $"Open failed: {ex.Message}");
            return false;
        }
    }
}
