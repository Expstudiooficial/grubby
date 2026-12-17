using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gruby.Core.Platform;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>
/// Everyday PC helpers: pc_info (system/battery/disks/network/processes/wifi/recent files), utility (calculator, units,
/// time zones, dates, random, passwords, text tools), pc_control (brightness, theme, settings pages, screenshots, wallpaper,
/// window tiling, web/YouTube/maps search, selected text, notifications…) and notes (quick notes + to-do list).
/// </summary>
public static class PowerTools
{
    public sealed class Deps
    {
        public required DesktopContext Desktop { get; init; }
        public IPcExtras? Extras { get; init; }
        public required string NotesFile { get; init; }
        public Action<string>? Notify { get; init; }
    }

    public static IEnumerable<ToolDefinition> Create(Deps p)
    {
        var d = p.Desktop;
        yield return new ToolDefinition
        {
            Name = "pc_info",
            Description = "Facts about this PC. action: system (OS, CPU, RAM, uptime) | battery | disks | network | processes (top by memory/CPU) | wifi (nearby networks) | recent_files.",
            Parameters = Schema.Object()
                .Str("action", "system|battery|disks|network|processes|wifi|recent_files", required: true,
                    enumValues: new[] { "system", "battery", "disks", "network", "processes", "wifi", "recent_files" }).Build(),
            Handler = (a, ctx) => Task.Run(() => PcInfo(p, a.Str("action")), ctx.CancellationToken),
        };

        yield return new ToolDefinition
        {
            Name = "utility",
            Description =
                "Quick exact answers (don't do math or conversions in your head). action: calc (expr, e.g. \"(12.5*3)^2 + sqrt(16)\") | " +
                "convert (value, from, to: length, mass, temperature, data, time, speed, volume, area) | time_in (place: city or time zone) | " +
                "days_until (date) | add_days (days, optional date) | random (min,max) | dice (sides,count) | coin | pick (items, comma separated) | " +
                "password (length) | uuid | text (op: upper|lower|title|count|sort_lines|unique_lines|reverse|trim|slug|base64|unbase64|urlencode|urldecode; " +
                "text, or the clipboard when empty; to_clipboard=true writes the result back).",
            Parameters = Schema.Object()
                .Str("action", "calc|convert|time_in|days_until|add_days|random|dice|coin|pick|password|uuid|text", required: true,
                    enumValues: new[] { "calc", "convert", "time_in", "days_until", "add_days", "random", "dice", "coin", "pick", "password", "uuid", "text" })
                .Str("expr", "For calc.").Num("value", "For convert.").Str("from", "Unit.").Str("to", "Unit.")
                .Str("place", "City or time zone.").Str("date", "yyyy-MM-dd.").Int("days", "For add_days.")
                .Num("min", "random").Num("max", "random").Int("sides", "dice", min: 2, max: 1000).Int("count", "dice", min: 1, max: 100)
                .Str("items", "pick: comma separated.").Int("length", "password", min: 8, max: 128)
                .Str("op", "text op.").Str("text", "Text (default: clipboard).").Bool("to_clipboard", "Write the result to the clipboard.").Build(),
            Handler = (a, ctx) => Task.FromResult(Utility(d, a)),
        };

        yield return new ToolDefinition
        {
            Name = "pc_control",
            Description =
                "PC controls. action: brightness (level 0-100) | dark_mode | light_mode | settings (page: display, sound, bluetooth, wifi, network, apps, " +
                "notifications, power, battery, update, privacy, mouse, keyboard, background, colors, storage, about, datetime, language, nightlight, focus) | " +
                "screenshot_file (saves to Pictures\\Gruby) | monitor_off | wallpaper (path) | show_desktop | tile (window + window2 side by side) | " +
                "web_search / youtube / maps (query: opens results in the browser) | notify (text: Windows notification) | " +
                "selected_text (copies what the user has selected) | kill_process (name; asks first) | empty_recycle_bin (asks first).",
            Parameters = Schema.Object()
                .Str("action", "Action", required: true, enumValues: new[] { "brightness", "dark_mode", "light_mode", "settings", "screenshot_file", "monitor_off",
                    "wallpaper", "show_desktop", "tile", "web_search", "youtube", "maps", "notify", "selected_text", "kill_process", "empty_recycle_bin" })
                .Int("level", "brightness", min: 0, max: 100).Str("page", "settings page").Str("path", "wallpaper image")
                .Str("window", "tile: first window (title/app)").Str("window2", "tile: second window")
                .Str("query", "search text").Str("text", "notify text").Str("name", "process name").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(30),
            Handler = (a, ctx) => PcControlAsync(p, a, ctx),
        };

        yield return new ToolDefinition
        {
            Name = "notes",
            Description = "The user's quick notes and to-do list (stored on this PC). action: add (text) | list | todo_add (text) | todos | todo_done (id) | todo_clear_done.",
            Parameters = Schema.Object()
                .Str("action", "add|list|todo_add|todos|todo_done|todo_clear_done", required: true,
                    enumValues: new[] { "add", "list", "todo_add", "todos", "todo_done", "todo_clear_done" })
                .Str("text", "Note / to-do text.").Int("id", "To-do id.").Build(),
            Handler = (a, ctx) => Task.FromResult(Notes(p.NotesFile, a)),
        };
    }

    // ================================================================== pc_info

    private static ToolResult PcInfo(Deps p, string action)
    {
        var x = p.Extras;
        switch (action)
        {
            case "battery":
                return x?.Battery() is { } b
                    ? ToolResult.Success(new JsonObject { ["percent"] = b.percent, ["charging"] = b.charging, ["minutes_left"] = b.minutesLeft })
                    : ToolResult.Success("No battery (desktop PC) or not readable.");
            case "disks":
                return ToolResult.Success(new JsonObject
                {
                    ["disks"] = new JsonArray(DriveInfo.GetDrives().Where(dr => dr.IsReady && dr.DriveType is DriveType.Fixed or DriveType.Removable).Select(dr => (JsonNode)new JsonObject
                    {
                        ["drive"] = dr.Name, ["label"] = dr.VolumeLabel, ["free_gb"] = Math.Round(dr.AvailableFreeSpace / 1e9, 1),
                        ["total_gb"] = Math.Round(dr.TotalSize / 1e9, 1), ["used_pct"] = Math.Round(100 - 100.0 * dr.AvailableFreeSpace / Math.Max(1, dr.TotalSize)),
                    }).ToArray()),
                });
            case "network":
            {
                var ifs = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .Select(n => (JsonNode)new JsonObject
                    {
                        ["name"] = n.Name, ["type"] = n.NetworkInterfaceType.ToString(),
                        ["ipv4"] = string.Join(", ", n.GetIPProperties().UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => u.Address.ToString())),
                        ["speed_mbps"] = n.Speed > 0 ? n.Speed / 1_000_000 : null,
                    }).ToArray();
                return ToolResult.Success(new JsonObject { ["online"] = NetworkInterface.GetIsNetworkAvailable(), ["interfaces"] = new JsonArray(ifs) });
            }
            case "processes":
            {
                var procs = Process.GetProcesses();
                var t0 = new Dictionary<int, TimeSpan>();
                foreach (var pr in procs) { try { t0[pr.Id] = pr.TotalProcessorTime; } catch { } }
                Thread.Sleep(400);
                var rows = new List<(string name, long mem, double cpu)>();
                foreach (var pr in procs)
                {
                    try
                    {
                        pr.Refresh();
                        double cpu = t0.TryGetValue(pr.Id, out var a0) ? (pr.TotalProcessorTime - a0).TotalMilliseconds / 400.0 / Environment.ProcessorCount * 100 : 0;
                        rows.Add((pr.ProcessName, pr.WorkingSet64, cpu));
                    }
                    catch { }
                }
                var grouped = rows.GroupBy(r => r.name).Select(g => (name: g.Key, mem: g.Sum(r => r.mem), cpu: g.Sum(r => r.cpu), n: g.Count())).ToList();
                JsonArray Top(IEnumerable<(string name, long mem, double cpu, int n)> list) => new(list.Take(8).Select(r => (JsonNode)new JsonObject
                {
                    ["name"] = r.name, ["memory_mb"] = r.mem / 1_048_576, ["cpu_pct"] = Math.Round(r.cpu, 1), ["instances"] = r.n,
                }).ToArray());
                return ToolResult.Success(new JsonObject
                {
                    ["by_memory"] = Top(grouped.OrderByDescending(r => r.mem)),
                    ["by_cpu"] = Top(grouped.OrderByDescending(r => r.cpu)),
                    ["total_processes"] = procs.Length,
                });
            }
            case "wifi":
            {
                var nets = x?.WifiNetworks() ?? Array.Empty<string>();
                return ToolResult.Success(new JsonObject { ["networks"] = new JsonArray(nets.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()) });
            }
            case "recent_files":
            {
                var files = x?.RecentFiles(20) ?? Array.Empty<string>();
                return ToolResult.Success(new JsonObject { ["recent"] = new JsonArray(files.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()) });
            }
            default:
            {
                var o = new JsonObject
                {
                    ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                    ["machine"] = Environment.MachineName,
                    ["cpu_threads"] = Environment.ProcessorCount,
                    ["uptime"] = FormatSpan(TimeSpan.FromMilliseconds(Environment.TickCount64)),
                };
                if (x?.Memory() is { } m) { o["ram_used_gb"] = Math.Round(m.used / 1e9, 1); o["ram_total_gb"] = Math.Round(m.total / 1e9, 1); }
                if (x?.Battery() is { } bat) o["battery_pct"] = bat.percent;
                return ToolResult.Success(o);
            }
        }
    }

    private static string FormatSpan(TimeSpan t) => t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min";

    // ================================================================== utility

    private static ToolResult Utility(DesktopContext d, JsonObject a)
    {
        try
        {
            switch (a.Str("action"))
            {
                case "calc":
                {
                    var v = Calculator.Evaluate(a.Str("expr"));
                    return ToolResult.Success(new JsonObject { ["result"] = Calculator.Format(v) });
                }
                case "convert":
                {
                    var r = Units.Convert(a.Num("value"), a.Str("from"), a.Str("to"));
                    return ToolResult.Success(new JsonObject { ["result"] = $"{Calculator.Format(a.Num("value"))} {a.Str("from")} = {Calculator.Format(r)} {a.Str("to")}" });
                }
                case "time_in":
                {
                    var tz = FindZone(a.Str("place"));
                    if (tz is null) return ToolResult.Fail("Unknown place/time zone. Try a big city (Tokyo, New York) or an IANA zone (Europe/Paris).");
                    var t = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, tz);
                    return ToolResult.Success(new JsonObject { ["time"] = t.ToString("dddd HH:mm"), ["zone"] = tz.DisplayName, ["offset_from_here_h"] = (t.Offset - DateTimeOffset.Now.Offset).TotalHours });
                }
                case "days_until":
                {
                    var date = DateTime.Parse(a.Str("date"), CultureInfo.InvariantCulture);
                    var days = (date.Date - DateTime.Today).Days;
                    return ToolResult.Success(new JsonObject { ["days"] = days, ["weekday"] = date.DayOfWeek.ToString() });
                }
                case "add_days":
                {
                    var from = a.StrOrNull("date") is { } ds ? DateTime.Parse(ds, CultureInfo.InvariantCulture) : DateTime.Today;
                    var r = from.AddDays(a.Int("days"));
                    return ToolResult.Success(new JsonObject { ["date"] = r.ToString("yyyy-MM-dd"), ["weekday"] = r.DayOfWeek.ToString() });
                }
                case "random":
                {
                    double min = a.Num("min", 1), max = a.Num("max", 100);
                    if (max < min) (min, max) = (max, min);
                    bool ints = min == Math.Floor(min) && max == Math.Floor(max);
                    var v = ints ? RandomNumberGenerator.GetInt32((int)min, (int)max + 1) : min + Random.Shared.NextDouble() * (max - min);
                    return ToolResult.Success(new JsonObject { ["result"] = Calculator.Format(v) });
                }
                case "dice":
                {
                    int sides = (int)a.Int("sides", 6), count = (int)a.Int("count", 1);
                    var rolls = Enumerable.Range(0, count).Select(_ => RandomNumberGenerator.GetInt32(1, sides + 1)).ToArray();
                    return ToolResult.Success(new JsonObject { ["rolls"] = string.Join(", ", rolls), ["total"] = rolls.Sum() });
                }
                case "coin": return ToolResult.Success(new JsonObject { ["result"] = RandomNumberGenerator.GetInt32(2) == 0 ? "heads" : "tails" });
                case "pick":
                {
                    var items = a.Str("items").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (items.Length == 0) return ToolResult.Fail("Give items, comma separated.");
                    return ToolResult.Success(new JsonObject { ["picked"] = items[RandomNumberGenerator.GetInt32(items.Length)] });
                }
                case "password":
                {
                    var pw = Password((int)a.Int("length", 20));
                    // Never read a password aloud or keep it in the chat: put it on the clipboard only.
                    d.Clipboard?.SetText(pw);
                    return ToolResult.Success(d.Clipboard is null
                        ? new JsonObject { ["error"] = "No clipboard available." }
                        : new JsonObject { ["result"] = $"A {pw.Length}-character password is on the clipboard. Don't read it aloud." });
                }
                case "uuid": return ToolResult.Success(new JsonObject { ["uuid"] = Guid.NewGuid().ToString() });
                case "text":
                {
                    var text = a.StrOrNull("text") ?? d.Clipboard?.GetText() ?? "";
                    var result = TextOp(a.Str("op", "count"), text);
                    if (a.Bool("to_clipboard") && d.Clipboard is not null) { d.Clipboard.SetText(result); return ToolResult.Success(new JsonObject { ["result"] = "Done; the result is on the clipboard.", ["preview"] = Clip(result, 300) }); }
                    return ToolResult.Success(new JsonObject { ["result"] = Clip(result, 4000) });
                }
                default: return ToolResult.Fail("Unknown action.");
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException or DivideByZeroException)
        {
            return ToolResult.Fail(ex.Message);
        }
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    public static string Password(int length)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_=+?";
        length = Math.Clamp(length, 8, 128);
        var sb = new StringBuilder(length);
        for (int i = 0; i < length; i++) sb.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]);
        return sb.ToString();
    }

    public static string TextOp(string op, string text) => op switch
    {
        "upper" => text.ToUpperInvariant(),
        "lower" => text.ToLowerInvariant(),
        "title" => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(text.ToLower()),
        "sort_lines" => string.Join("\n", text.Split('\n').Select(l => l.TrimEnd('\r')).OrderBy(l => l, StringComparer.CurrentCultureIgnoreCase)),
        "unique_lines" => string.Join("\n", text.Split('\n').Select(l => l.TrimEnd('\r')).Distinct()),
        "reverse" => new string(text.Reverse().ToArray()),
        "trim" => string.Join("\n", text.Split('\n').Select(l => l.Trim())).Trim(),
        "slug" => string.Join("-", System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant().Normalize(NormalizationForm.FormD), "[^a-z0-9]+").Where(w => w.Length > 0)),
        "base64" => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
        "unbase64" => Encoding.UTF8.GetString(Convert.FromBase64String(text.Trim())),
        "urlencode" => Uri.EscapeDataString(text),
        "urldecode" => Uri.UnescapeDataString(text),
        _ => $"{text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length} words, {text.Length} characters, {text.Split('\n').Length} lines",
    };

    private static readonly Dictionary<string, string> Cities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["london"] = "Europe/London", ["paris"] = "Europe/Paris", ["berlin"] = "Europe/Berlin", ["madrid"] = "Europe/Madrid", ["rome"] = "Europe/Rome",
        ["prague"] = "Europe/Prague", ["vienna"] = "Europe/Vienna", ["bratislava"] = "Europe/Bratislava", ["warsaw"] = "Europe/Warsaw", ["kyiv"] = "Europe/Kyiv",
        ["moscow"] = "Europe/Moscow", ["istanbul"] = "Europe/Istanbul", ["dubai"] = "Asia/Dubai", ["delhi"] = "Asia/Kolkata", ["mumbai"] = "Asia/Kolkata",
        ["bangkok"] = "Asia/Bangkok", ["singapore"] = "Asia/Singapore", ["beijing"] = "Asia/Shanghai", ["shanghai"] = "Asia/Shanghai", ["hong kong"] = "Asia/Hong_Kong",
        ["tokyo"] = "Asia/Tokyo", ["seoul"] = "Asia/Seoul", ["sydney"] = "Australia/Sydney", ["melbourne"] = "Australia/Melbourne", ["auckland"] = "Pacific/Auckland",
        ["new york"] = "America/New_York", ["nyc"] = "America/New_York", ["chicago"] = "America/Chicago", ["denver"] = "America/Denver",
        ["los angeles"] = "America/Los_Angeles", ["la"] = "America/Los_Angeles", ["san francisco"] = "America/Los_Angeles", ["toronto"] = "America/Toronto",
        ["mexico city"] = "America/Mexico_City", ["sao paulo"] = "America/Sao_Paulo", ["buenos aires"] = "America/Argentina/Buenos_Aires",
        ["cairo"] = "Africa/Cairo", ["johannesburg"] = "Africa/Johannesburg", ["lagos"] = "Africa/Lagos", ["nairobi"] = "Africa/Nairobi",
    };

    public static TimeZoneInfo? FindZone(string place)
    {
        place = place.Trim();
        if (place.Length == 0) return null;
        var id = Cities.TryGetValue(place, out var c) ? c : place;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
        return TimeZoneInfo.GetSystemTimeZones().FirstOrDefault(z =>
            z.Id.Contains(place.Replace(' ', '_'), StringComparison.OrdinalIgnoreCase) || z.DisplayName.Contains(place, StringComparison.OrdinalIgnoreCase));
    }

    // ================================================================== pc_control

    private static readonly HashSet<string> SettingsPages = new(StringComparer.OrdinalIgnoreCase)
    {
        "display", "sound", "bluetooth", "network", "network-wifi", "appsfeatures", "notifications", "powersleep", "batterysaver", "windowsupdate",
        "privacy", "mousetouchpad", "typing", "personalization", "personalization-background", "colors", "storagesense", "about", "dateandtime",
        "regionlanguage", "nightlight", "quiethours", "defaultapps", "yourinfo",
    };
    private static readonly Dictionary<string, string> PageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wifi"] = "network-wifi", ["apps"] = "appsfeatures", ["power"] = "powersleep", ["battery"] = "batterysaver", ["update"] = "windowsupdate",
        ["mouse"] = "mousetouchpad", ["keyboard"] = "typing", ["background"] = "personalization-background", ["wallpaper"] = "personalization-background",
        ["storage"] = "storagesense", ["datetime"] = "dateandtime", ["time"] = "dateandtime", ["language"] = "regionlanguage", ["focus"] = "quiethours",
        ["accounts"] = "yourinfo", ["night light"] = "nightlight",
    };

    /// <summary>Processes Gruby will never end: Windows itself and security software.</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm", "fontdrvhost", "registry",
        "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray", "mssense", "sgrmbroker", "gruby",
    };

    private static async Task<ToolResult> PcControlAsync(Deps p, JsonObject a, ToolContext ctx)
    {
        var d = p.Desktop;
        var x = p.Extras;
        var action = a.Str("action");
        switch (action)
        {
            case "brightness":
                if (x is null) return ToolResult.Fail("Not supported here.");
                if (!a.ContainsKey("level")) return ToolResult.Success(new JsonObject { ["brightness"] = x.GetBrightness() });
                return x.SetBrightness((int)a.Int("level")) ? ToolResult.Success($"Brightness {a.Int("level")}%.")
                    : ToolResult.Fail("This screen doesn't let Windows change brightness (common on desktop monitors: use the monitor's buttons).");
            case "dark_mode" or "light_mode":
                return x?.SetDarkMode(action == "dark_mode") == true ? ToolResult.Success(action == "dark_mode" ? "Dark mode on." : "Light mode on.") : ToolResult.Fail("Couldn't change the theme.");
            case "settings":
            {
                var page = a.Str("page", "").Trim().ToLowerInvariant();
                if (PageAliases.TryGetValue(page, out var alias)) page = alias;
                if (!SettingsPages.Contains(page)) return ToolResult.Fail("Unknown settings page. Known: " + string.Join(", ", PageAliases.Keys.Concat(SettingsPages).Distinct()));
                return d.Apps?.OpenWithDefault("ms-settings:" + page) == true ? ToolResult.Success($"Opened Settings → {page}.") : ToolResult.Fail("Couldn't open Settings.");
            }
            case "screenshot_file":
            {
                if (d.Screen is null) return ToolResult.Fail("No screen access.");
                if (!d.Settings().ScreenObservationEnabled) return ToolResult.Fail("Screen access is turned off in Gruby's settings.");
                var img = d.Screen.Capture(CaptureTarget.Monitor, 0, null, 3840, 92, d.Redactions());
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Gruby");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.jpg");
                await File.WriteAllBytesAsync(file, img.Jpeg, ctx.CancellationToken);
                return ToolResult.Success(new JsonObject { ["saved"] = file, ["note"] = "Private windows are blacked out." });
            }
            case "monitor_off": return x?.MonitorOff() == true ? ToolResult.Success("Screen off (move the mouse to wake it).") : ToolResult.Fail("Not supported.");
            case "wallpaper":
            {
                var path = Environment.ExpandEnvironmentVariables(a.Str("path"));
                if (!File.Exists(path)) return ToolResult.Fail("Image not found.");
                if (await ctx.RequireAsync("pc_control", RiskLevel.Medium, $"Change the desktop wallpaper to {Path.GetFileName(path)}") is { } denied) return denied;
                return x?.SetWallpaper(path) == true ? ToolResult.Success("Wallpaper changed.") : ToolResult.Fail("Couldn't set the wallpaper.");
            }
            case "show_desktop":
                if (d.Input is null) return ToolResult.Fail("No keyboard access.");
                d.Input.PressKeys("win+d");
                return ToolResult.Success("Toggled the desktop (same again brings the windows back).");
            case "tile":
            {
                if (d.Windows is null || d.Screen is null) return ToolResult.Fail("Window management isn't available.");
                var all = d.Windows.ListWindows(includeMinimized: true);
                WindowInfo? Find(string? t) => string.IsNullOrWhiteSpace(t) ? null : all.FirstOrDefault(w =>
                    w.Title.Contains(t, StringComparison.OrdinalIgnoreCase) || w.ProcessName.Contains(t, StringComparison.OrdinalIgnoreCase));
                var w1 = Find(a.StrOrNull("window")) ?? d.Windows.Foreground();
                var w2 = Find(a.StrOrNull("window2"));
                if (w1 is null || w2 is null || w1.Handle == w2.Handle) return ToolResult.Fail("Name two different windows (window, window2).");
                var mon = d.Screen.Monitors().FirstOrDefault(m => m.Bounds.Contains(w1.Bounds.X + w1.Bounds.Width / 2, w1.Bounds.Y + w1.Bounds.Height / 2))
                          ?? d.Screen.Monitors().FirstOrDefault();
                if (mon is null) return ToolResult.Fail("No monitor info.");
                var r = mon.Bounds;
                foreach (var w in new[] { w1, w2 }) if (w.IsMinimized || w.IsMaximized) d.Windows.SetState(w.Handle, "restore");
                d.Windows.MoveResize(w1.Handle, r.X, r.Y, r.Width / 2, r.Height);
                d.Windows.MoveResize(w2.Handle, r.X + r.Width / 2, r.Y, r.Width - r.Width / 2, r.Height);
                return ToolResult.Success(new JsonObject { ["left"] = w1.Title, ["right"] = w2.Title });
            }
            case "web_search" or "youtube" or "maps":
            {
                var q = a.Str("query").Trim();
                if (q.Length == 0) return ToolResult.Fail("query is required.");
                var url = action switch
                {
                    "youtube" => "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(q),
                    "maps" => "https://www.google.com/maps/search/" + Uri.EscapeDataString(q),
                    _ => "https://www.google.com/search?q=" + Uri.EscapeDataString(q),
                };
                if (d.Settings().HandsOn) // type it into the browser like a person (a plain web search goes straight into the address bar)
                {
                    var shown = await DesktopTools.BrowseVisiblyAsync(d, ctx, action == "web_search" ? q : url,
                        action switch { "youtube" => "YouTube: " + q, "maps" => "Maps: " + q, _ => "Searching: " + q });
                    if (shown is not null) return shown;
                }
                return d.Apps?.OpenWithDefault(url) == true ? ToolResult.Success($"Opened {action.Replace('_', ' ')} results for “{q}”.") : ToolResult.Fail("Couldn't open the browser.");
            }
            case "notify":
            {
                var text = a.Str("text").Trim();
                if (text.Length == 0) return ToolResult.Fail("text is required.");
                if (p.Notify is null) return ToolResult.Fail("Notifications aren't available.");
                p.Notify(text);
                return ToolResult.Success("Notification shown.");
            }
            case "selected_text":
            {
                if (d.Input is null || d.Clipboard is null) return ToolResult.Fail("No keyboard/clipboard access.");
                if (!d.Settings().AllowDesktopControl) return ToolResult.Fail("Mouse & keyboard control is turned off in Gruby's settings.");
                var before = d.Clipboard.GetText();
                await d.Lease.AcquireAsync(ctx.Caller.Id, TimeSpan.FromSeconds(10), ctx.CancellationToken, respectUser: false);
                try
                {
                    d.Clipboard.SetText("\u200B"); // marker: tells "nothing selected" apart from "same text"
                    d.Input.PressKeys("ctrl+c");
                    await Task.Delay(250, ctx.CancellationToken);
                    var sel = d.Clipboard.GetText();
                    if (before is not null) d.Clipboard.SetText(before);
                    if (string.IsNullOrEmpty(sel) || sel == "\u200B") return ToolResult.Fail("Nothing seems to be selected in the active window.");
                    return ToolResult.Success(new JsonObject { ["selected_text"] = Clip(SecretRedactor.Redact(sel), 8000) });
                }
                finally { d.Lease.Touch(ctx.Caller.Id); }
            }
            case "kill_process":
            {
                var name = Path.GetFileNameWithoutExtension(a.Str("name").Trim());
                if (name.Length == 0) return ToolResult.Fail("name is required.");
                if (Protected.Contains(name)) return ToolResult.Fail($"{name} is part of Windows or security software; Gruby won't end it.");
                var procs = Process.GetProcessesByName(name);
                if (procs.Length == 0) return ToolResult.Fail($"No running process named {name}.");
                if (await ctx.RequireAsync("pc_control", RiskLevel.High, $"Force-close {name} ({procs.Length} process(es)); unsaved work there is lost") is { } denied) return denied;
                int n = 0;
                foreach (var pr in procs) { try { pr.Kill(entireProcessTree: true); n++; } catch { } }
                return n > 0 ? ToolResult.Success($"Ended {n} {name} process(es).") : ToolResult.Fail("Windows didn't let me end it (it may need admin rights).");
            }
            case "empty_recycle_bin":
                if (await ctx.RequireAsync("pc_control", RiskLevel.High, "Empty the Recycle Bin (files there are gone for good)") is { } no) return no;
                return x?.EmptyRecycleBin() == true ? ToolResult.Success("Recycle Bin emptied.") : ToolResult.Fail("Couldn't empty it (maybe it's already empty).");
            default: return ToolResult.Fail("Unknown action.");
        }
    }

    // ================================================================== notes

    private sealed class NotesData
    {
        public List<Note> Notes { get; set; } = new();
        public List<Todo> Todos { get; set; } = new();
    }
    private sealed class Note { public DateTimeOffset Time { get; set; } public string Text { get; set; } = ""; }
    private sealed class Todo { public int Id { get; set; } public string Text { get; set; } = ""; public bool Done { get; set; } public DateTimeOffset Created { get; set; } }

    private static readonly object NotesLock = new();

    public static ToolResult Notes(string file, JsonObject a)
    {
        lock (NotesLock)
        {
            NotesData data;
            try { data = File.Exists(file) ? JsonSerializer.Deserialize<NotesData>(File.ReadAllText(file)) ?? new() : new(); }
            catch { data = new(); }
            var text = a.Str("text").Trim();
            ToolResult result;
            switch (a.Str("action"))
            {
                case "add":
                    if (text.Length == 0) return ToolResult.Fail("text is required.");
                    data.Notes.Add(new Note { Time = DateTimeOffset.Now, Text = text });
                    result = ToolResult.Success($"Noted ({data.Notes.Count} notes).");
                    break;
                case "list":
                    return ToolResult.Success(new JsonObject
                    {
                        ["notes"] = new JsonArray(data.Notes.TakeLast(30).Select(n => (JsonNode)JsonValue.Create($"{n.Time:d MMM HH:mm}: {n.Text}")!).ToArray()),
                    });
                case "todo_add":
                    if (text.Length == 0) return ToolResult.Fail("text is required.");
                    var id = data.Todos.Select(t => t.Id).DefaultIfEmpty(0).Max() + 1;
                    data.Todos.Add(new Todo { Id = id, Text = text, Created = DateTimeOffset.Now });
                    result = ToolResult.Success(new JsonObject { ["id"] = id, ["open"] = data.Todos.Count(t => !t.Done) });
                    break;
                case "todos":
                    return ToolResult.Success(new JsonObject
                    {
                        ["todos"] = new JsonArray(data.Todos.Select(t => (JsonNode)JsonValue.Create($"{(t.Done ? "✓" : "○")} {t.Id}. {t.Text}")!).ToArray()),
                    });
                case "todo_done":
                    var todo = data.Todos.FirstOrDefault(t => t.Id == (int)a.Int("id"));
                    if (todo is null) return ToolResult.Fail("No such to-do.");
                    todo.Done = true;
                    result = ToolResult.Success($"Done: {todo.Text}");
                    break;
                case "todo_clear_done":
                    int n = data.Todos.RemoveAll(t => t.Done);
                    result = ToolResult.Success($"Cleared {n} finished to-do(s).");
                    break;
                default: return ToolResult.Fail("Unknown action.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            return result;
        }
    }
}

/// <summary>Safe arithmetic evaluator: + - * / % ^, parentheses, unary minus, constants pi/e and common functions. No code execution.</summary>
public static class Calculator
{
    public static double Evaluate(string expr)
    {
        expr = expr.Replace("×", "*").Replace("÷", "/").Replace("**", "^");
        // "3,5" is a decimal comma (European style) unless the expression calls a function, where commas separate arguments
        if (!System.Text.RegularExpressions.Regex.IsMatch(expr, @"[A-Za-z]\s*\("))
            expr = System.Text.RegularExpressions.Regex.Replace(expr, @"(?<=\d),(?=\d)", ".");
        var p = new Parser(expr);
        var v = p.Expr();
        p.SkipWs();
        if (!p.End) throw new FormatException($"Unexpected '{p.Rest}' in the expression.");
        if (double.IsNaN(v) || double.IsInfinity(v)) throw new ArgumentException("The result isn't a finite number (division by zero?).");
        return v;
    }

    public static string Format(double v) =>
        Math.Abs(v - Math.Round(v)) < 1e-9 && Math.Abs(v) < 1e15 ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture)
        : v.ToString("0.##########", CultureInfo.InvariantCulture);

    private sealed class Parser(string s)
    {
        private int _i;
        public bool End => _i >= s.Length;
        public string Rest => s[_i..];
        public void SkipWs() { while (_i < s.Length && char.IsWhiteSpace(s[_i])) _i++; }
        private bool Eat(char c) { SkipWs(); if (_i < s.Length && s[_i] == c) { _i++; return true; } return false; }

        public double Expr()
        {
            var v = Term();
            while (true)
            {
                if (Eat('+')) v += Term();
                else if (Eat('-')) v -= Term();
                else return v;
            }
        }

        private double Term()
        {
            var v = Unary();
            while (true)
            {
                if (Eat('*')) v *= Unary();
                else if (Eat('/')) v /= Unary();
                else if (Eat('%')) v %= Unary();
                else return v;
            }
        }

        // -3^2 = -9 and 2^-1 = 0.5 (like a math teacher, not like Excel); 2^3^2 = 2^9 (right-associative)
        private double Power()
        {
            var b = Atom();
            return Eat('^') ? Math.Pow(b, Unary()) : b;
        }

        private double Unary() => Eat('-') ? -Unary() : Eat('+') ? Unary() : Power();

        private double Atom()
        {
            SkipWs();
            if (Eat('('))
            {
                var v = Expr();
                if (!Eat(')')) throw new FormatException("Missing ')'.");
                return v;
            }
            int start = _i;
            if (_i < s.Length && (char.IsDigit(s[_i]) || s[_i] == '.'))
            {
                while (_i < s.Length && (char.IsDigit(s[_i]) || s[_i] == '.')) _i++;
                if (_i < s.Length && (s[_i] == 'e' || s[_i] == 'E') && _i + 1 < s.Length && (char.IsDigit(s[_i + 1]) || s[_i + 1] is '-' or '+'))
                {
                    _i += 2;
                    while (_i < s.Length && char.IsDigit(s[_i])) _i++;
                }
                var num = double.Parse(s[start.._i], CultureInfo.InvariantCulture);
                if (Eat('%')) return num / 100; // "15%" as a value; "a % b" is handled by Term
                return num;
            }
            while (_i < s.Length && char.IsLetter(s[_i])) _i++;
            var name = s[start.._i].ToLowerInvariant();
            switch (name)
            {
                case "pi": return Math.PI;
                case "e": return Math.E;
                case "": throw new FormatException($"Unexpected '{(End ? "end" : Rest)}'.");
            }
            if (!Eat('(')) throw new FormatException($"Unknown name '{name}'.");
            var args = new List<double> { Expr() };
            while (Eat(';') || Eat(',')) args.Add(Expr());
            if (!Eat(')')) throw new FormatException("Missing ')'.");
            double arg = args[0];
            double? arg2 = args.Count > 1 ? args[1] : null;
            return name switch
            {
                "sqrt" => Math.Sqrt(arg), "abs" => Math.Abs(arg), "round" => arg2 is { } d ? Math.Round(arg, (int)d) : Math.Round(arg),
                "floor" => Math.Floor(arg), "ceil" => Math.Ceiling(arg), "ln" => Math.Log(arg), "log" => Math.Log10(arg), "exp" => Math.Exp(arg),
                "sin" => Math.Sin(arg * Math.PI / 180), "cos" => Math.Cos(arg * Math.PI / 180), "tan" => Math.Tan(arg * Math.PI / 180), // degrees
                "max" => args.Max(), "min" => args.Min(),
                _ => throw new FormatException($"Unknown function '{name}'."),
            };
        }
    }
}

/// <summary>Unit conversion across common categories.</summary>
public static class Units
{
    // factor to the category's base unit
    private static readonly Dictionary<string, (string cat, double f)> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["m"] = ("len", 1), ["meter"] = ("len", 1), ["meters"] = ("len", 1), ["km"] = ("len", 1000), ["cm"] = ("len", 0.01), ["mm"] = ("len", 0.001),
        ["mi"] = ("len", 1609.344), ["mile"] = ("len", 1609.344), ["miles"] = ("len", 1609.344), ["yd"] = ("len", 0.9144), ["ft"] = ("len", 0.3048),
        ["feet"] = ("len", 0.3048), ["foot"] = ("len", 0.3048), ["in"] = ("len", 0.0254), ["inch"] = ("len", 0.0254), ["inches"] = ("len", 0.0254), ["nmi"] = ("len", 1852),
        ["kg"] = ("mass", 1), ["g"] = ("mass", 0.001), ["mg"] = ("mass", 1e-6), ["t"] = ("mass", 1000), ["lb"] = ("mass", 0.45359237), ["lbs"] = ("mass", 0.45359237),
        ["oz"] = ("mass", 0.028349523125), ["st"] = ("mass", 6.35029318),
        ["b"] = ("data", 1), ["byte"] = ("data", 1), ["kb"] = ("data", 1024), ["mb"] = ("data", 1048576), ["gb"] = ("data", 1073741824), ["tb"] = ("data", 1099511627776),
        ["bit"] = ("data", 0.125),
        ["s"] = ("time", 1), ["sec"] = ("time", 1), ["ms"] = ("time", 0.001), ["min"] = ("time", 60), ["h"] = ("time", 3600), ["hour"] = ("time", 3600), ["hours"] = ("time", 3600),
        ["day"] = ("time", 86400), ["days"] = ("time", 86400), ["week"] = ("time", 604800), ["weeks"] = ("time", 604800), ["year"] = ("time", 31557600),
        ["m/s"] = ("speed", 1), ["km/h"] = ("speed", 1 / 3.6), ["kmh"] = ("speed", 1 / 3.6), ["mph"] = ("speed", 0.44704), ["knot"] = ("speed", 0.514444), ["kn"] = ("speed", 0.514444),
        ["l"] = ("vol", 1), ["liter"] = ("vol", 1), ["ml"] = ("vol", 0.001), ["gal"] = ("vol", 3.785411784), ["cup"] = ("vol", 0.2365882365), ["floz"] = ("vol", 0.0295735295625),
        ["m3"] = ("vol", 1000),
        ["m2"] = ("area", 1), ["km2"] = ("area", 1e6), ["ha"] = ("area", 1e4), ["acre"] = ("area", 4046.8564224), ["ft2"] = ("area", 0.09290304),
    };

    public static double Convert(double v, string from, string to)
    {
        string F(string u) => u.Trim().ToLowerInvariant().Replace("°", "").Replace("degrees ", "");
        string f = F(from), t = F(to);
        var temps = new Dictionary<string, string> { ["c"] = "c", ["celsius"] = "c", ["f"] = "f", ["fahrenheit"] = "f", ["k"] = "k", ["kelvin"] = "k" };
        if (temps.TryGetValue(f, out var tf) && temps.TryGetValue(t, out var tt))
        {
            double c = tf switch { "f" => (v - 32) * 5 / 9, "k" => v - 273.15, _ => v };
            return tt switch { "f" => c * 9 / 5 + 32, "k" => c + 273.15, _ => c };
        }
        if (!Map.TryGetValue(f, out var a)) throw new ArgumentException($"Unknown unit '{from}'.");
        if (!Map.TryGetValue(t, out var b)) throw new ArgumentException($"Unknown unit '{to}'.");
        if (a.cat != b.cat) throw new ArgumentException($"Can't convert {from} to {to}.");
        return v * a.f / b.f;
    }
}
