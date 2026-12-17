using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Platform;
using Gruby.Core.Security;

namespace Gruby.Core.Tools.BuiltIn;

/// <summary>Color picker, weather and folder tidy-up.</summary>
public static class HandyTools
{
    public sealed class Deps
    {
        public required DesktopContext Desktop { get; init; }
        public IPcExtras? Extras { get; init; }
        public HttpClient? Http { get; init; }
        public required Func<GrubySettings> Settings { get; init; }
    }

    public static IEnumerable<ToolDefinition> Create(Deps p)
    {
        var d = p.Desktop;

        yield return new ToolDefinition
        {
            Name = "color_pick",
            Description = "The exact color of a spot on screen (hex, RGB and a color name): under the user's mouse by default, or at x,y from your last look. " +
                          "For designers, \"what color is this\", matching colors.",
            Parameters = Schema.Object().Num("x", "0-1000 in your last look", min: 0, max: 1000).Num("y", "0-1000 in your last look", min: 0, max: 1000).Build(),
            IsEnabled = () => p.Extras is not null,
            Handler = (a, ctx) =>
            {
                (int x, int y) pt;
                if (a.ContainsKey("x") && a.ContainsKey("y"))
                {
                    if (!d.LastObservation.TryGetValue(ctx.Caller.Id, out var obs)) return Task.FromResult(ToolResult.Fail("Look first, then give x,y."));
                    pt = DesktopTools.Map(obs.Rect, a.Num("x"), a.Num("y"));
                }
                else if (d.Input is not null) pt = d.Input.CursorPosition();
                else return Task.FromResult(ToolResult.Fail("Give x,y from a look."));
                if (p.Extras!.PixelAt(pt.x, pt.y) is not { } c) return Task.FromResult(ToolResult.Fail("Couldn't read the screen there."));
                return Task.FromResult(ToolResult.Success(new JsonObject
                {
                    ["hex"] = $"#{c.r:X2}{c.g:X2}{c.b:X2}", ["rgb"] = $"{c.r}, {c.g}, {c.b}", ["name"] = ColorNames.Nearest(c.r, c.g, c.b),
                    ["where"] = a.ContainsKey("x") ? "at your point" : "under the user's mouse",
                }));
            },
        };

        yield return new ToolDefinition
        {
            Name = "weather",
            Description = "Current weather and today's forecast for a place (free Open-Meteo service, no key). Give a city/town name.",
            Parameters = Schema.Object().Str("place", "City or town, e.g. 'Bratislava' or 'Austin, Texas'.", required: true).Build(),
            IsEnabled = () => p.Http is not null && p.Settings().AllowNetworkFetch,
            Timeout = TimeSpan.FromSeconds(20),
            Handler = async (a, ctx) =>
            {
                var place = a.Str("place").Trim();
                if (place.Length == 0) return ToolResult.Fail("Which place?");
                var name = place.Split(',')[0].Trim();
                try
                {
                    var geo = JsonNode.Parse(await p.Http!.GetStringAsync(
                        $"https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name={Uri.EscapeDataString(name)}", ctx.CancellationToken));
                    if (geo?["results"]?[0] is not JsonObject loc) return ToolResult.Fail($"Couldn't find a place called '{place}'.");
                    double lat = loc["latitude"]!.GetValue<double>(), lon = loc["longitude"]!.GetValue<double>();
                    var url = "https://api.open-meteo.com/v1/forecast?latitude=" + lat.ToString(CultureInfo.InvariantCulture) +
                              "&longitude=" + lon.ToString(CultureInfo.InvariantCulture) +
                              "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m,relative_humidity_2m" +
                              "&daily=temperature_2m_max,temperature_2m_min,precipitation_probability_max,weather_code&forecast_days=2&timezone=auto";
                    var w = JsonNode.Parse(await p.Http.GetStringAsync(url, ctx.CancellationToken));
                    var cur = w?["current"];
                    var day = w?["daily"];
                    if (cur is null) return ToolResult.Fail("The weather service didn't answer properly.");
                    string Num(JsonNode? n) => n is null ? "?" : Math.Round(n.GetValue<double>()).ToString(CultureInfo.InvariantCulture);
                    var o = new JsonObject
                    {
                        ["place"] = $"{loc["name"]}, {loc["country"]}",
                        ["now"] = $"{Describe(cur["weather_code"])}, {Num(cur["temperature_2m"])}°C (feels {Num(cur["apparent_temperature"])}°C), wind {Num(cur["wind_speed_10m"])} km/h, humidity {Num(cur["relative_humidity_2m"])}%",
                    };
                    if (day is not null)
                    {
                        o["today"] = $"{Describe(day["weather_code"]?[0])}, {Num(day["temperature_2m_min"]?[0])} to {Num(day["temperature_2m_max"]?[0])}°C, rain chance {Num(day["precipitation_probability_max"]?[0])}%";
                        o["tomorrow"] = $"{Describe(day["weather_code"]?[1])}, {Num(day["temperature_2m_min"]?[1])} to {Num(day["temperature_2m_max"]?[1])}°C, rain chance {Num(day["precipitation_probability_max"]?[1])}%";
                    }
                    o["source"] = "Open-Meteo";
                    return ToolResult.Success(o);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TaskCanceledException)
                {
                    return ToolResult.Fail("Couldn't get the weather right now (" + ex.GetType().Name + ").");
                }
            },
        };

        yield return new ToolDefinition
        {
            Name = "tidy_folder",
            Description = "Organize a messy folder (Downloads by default) into subfolders by type: Images, Videos, Music, Documents, Archives, " +
                          "Installers, Code, Other. action: preview (what would move; always do this first and tell the user) | apply (moves files; " +
                          "nothing is deleted or overwritten) | undo (puts everything back from the last tidy).",
            Parameters = Schema.Object()
                .Str("action", "preview|apply|undo", required: true, enumValues: new[] { "preview", "apply", "undo" })
                .Str("path", "Folder (default: Downloads).").Build(),
            BaseRisk = RiskLevel.Low,
            Timeout = TimeSpan.FromSeconds(60),
            Handler = async (a, ctx) =>
            {
                var folder = a.StrOrNull("path") is { Length: > 0 } given ? PathGuard.Normalize(given)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (!Directory.Exists(folder)) return ToolResult.Fail("Folder not found: " + folder);
                if (PathGuard.IsSystemLocation(folder) || PathGuard.IsSensitive(folder)) return ToolResult.Fail("That's a system or sensitive folder: not touching it.");
                var undoFile = Path.Combine(folder, ".gruby-tidy-undo.json");
                switch (a.Str("action"))
                {
                    case "undo":
                    {
                        if (!File.Exists(undoFile)) return ToolResult.Fail("Nothing to undo in that folder.");
                        if (await ctx.RequireAsync("tidy_folder", RiskLevel.Medium, $"Move files back in {folder}") is { } denied) return denied;
                        var moves = JsonSerializer.Deserialize<List<string[]>>(await File.ReadAllTextAsync(undoFile, ctx.CancellationToken)) ?? new();
                        int back = 0;
                        foreach (var m in moves)
                            if (m.Length == 2 && File.Exists(m[1]) && !File.Exists(m[0])) { File.Move(m[1], m[0]); back++; }
                        File.Delete(undoFile);
                        return ToolResult.Success(new JsonObject { ["moved_back"] = back });
                    }
                    default:
                    {
                        var plan = Tidy.Plan(folder, DateTime.Now);
                        var summary = new JsonObject();
                        foreach (var g in plan.GroupBy(x => x.category)) summary[g.Key] = g.Count();
                        if (a.Str("action") == "preview")
                            return ToolResult.Success(new JsonObject
                            {
                                ["folder"] = folder, ["files_to_move"] = plan.Count, ["by_folder"] = summary,
                                ["examples"] = string.Join(", ", plan.Take(8).Select(x => Path.GetFileName(x.from) + " → " + x.category)),
                                ["next"] = plan.Count == 0 ? "Nothing to tidy." : "Tell the user and ask before apply.",
                            });
                        if (plan.Count == 0) return ToolResult.Success("Nothing to tidy.");
                        if (await ctx.RequireAsync("tidy_folder", RiskLevel.Medium, $"Move {plan.Count} files in {folder} into type folders") is { } denied) return denied;
                        var done = new List<string[]>();
                        foreach (var (from, category) in plan)
                        {
                            var dir = Path.Combine(folder, category);
                            Directory.CreateDirectory(dir);
                            var to = Tidy.FreeName(Path.Combine(dir, Path.GetFileName(from)));
                            try { File.Move(from, to); done.Add(new[] { from, to }); } catch (IOException) { } // in use: skip
                        }
                        await File.WriteAllTextAsync(undoFile, JsonSerializer.Serialize(done), ctx.CancellationToken);
                        return ToolResult.Success(new JsonObject { ["moved"] = done.Count, ["by_folder"] = summary, ["undo"] = "tidy_folder(action=undo) puts them back." });
                    }
                }
            },
        };
    }

    private static string Describe(JsonNode? code) => (code is null ? -1 : (int)code.GetValue<double>()) switch
    {
        0 => "clear sky", 1 => "mainly clear", 2 => "partly cloudy", 3 => "overcast", 45 or 48 => "fog",
        51 or 53 or 55 => "drizzle", 56 or 57 => "freezing drizzle", 61 => "light rain", 63 => "rain", 65 => "heavy rain",
        66 or 67 => "freezing rain", 71 => "light snow", 73 => "snow", 75 => "heavy snow", 77 => "snow grains",
        80 or 81 => "rain showers", 82 => "violent rain showers", 85 or 86 => "snow showers", 95 => "thunderstorm",
        96 or 99 => "thunderstorm with hail", _ => "unknown",
    };
}

/// <summary>Which files go where when tidying a folder.</summary>
public static class Tidy
{
    private static readonly Dictionary<string, string> ByExt = new(StringComparer.OrdinalIgnoreCase);

    static Tidy()
    {
        void Add(string cat, params string[] exts) { foreach (var e in exts) ByExt["." + e] = cat; }
        Add("Images", "jpg", "jpeg", "png", "gif", "webp", "bmp", "svg", "heic", "tif", "tiff", "ico", "psd", "avif");
        Add("Videos", "mp4", "mkv", "mov", "avi", "webm", "wmv", "flv", "m4v");
        Add("Music", "mp3", "wav", "flac", "aac", "ogg", "m4a", "wma", "mid", "midi");
        Add("Documents", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "rtf", "odt", "ods", "csv", "epub");
        Add("Archives", "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso");
        Add("Installers", "exe", "msi", "msix", "appx", "appinstaller");
        Add("Code", "py", "js", "ts", "cs", "java", "cpp", "c", "h", "html", "css", "json", "xml", "yml", "yaml", "sh", "ps1", "bat", "ipynb");
    }

    public static string Category(string file) => ByExt.TryGetValue(Path.GetExtension(file), out var c) ? c : "Other";

    /// <summary>Top-level files only; skips hidden files, unfinished downloads and anything changed in the last 2 minutes.</summary>
    public static List<(string from, string category)> Plan(string folder, DateTime now)
    {
        var list = new List<(string, string)>();
        foreach (var f in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(f);
            if (name.StartsWith('.') || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext is ".crdownload" or ".part" or ".tmp" or ".partial" or ".download" or ".lnk") continue;
            try
            {
                var info = new FileInfo(f);
                if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                if (now - info.LastWriteTime < TimeSpan.FromMinutes(2)) continue;
            }
            catch { continue; }
            list.Add((f, Category(f)));
        }
        return list;
    }

    public static string FreeName(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!; var stem = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
        for (int i = 2; ; i++) { var p = Path.Combine(dir, $"{stem} ({i}){ext}"); if (!File.Exists(p)) return p; }
    }
}

/// <summary>Nearest friendly color name.</summary>
public static class ColorNames
{
    private static readonly (string name, int r, int g, int b)[] Table =
    {
        ("black", 0, 0, 0), ("white", 255, 255, 255), ("gray", 128, 128, 128), ("light gray", 211, 211, 211), ("dark gray", 64, 64, 64),
        ("red", 220, 20, 60), ("dark red", 139, 0, 0), ("orange", 255, 140, 0), ("yellow", 255, 215, 0), ("gold", 212, 175, 55),
        ("lime green", 50, 205, 50), ("green", 0, 128, 0), ("dark green", 0, 100, 0), ("teal", 0, 128, 128), ("cyan", 0, 200, 220),
        ("sky blue", 135, 206, 235), ("blue", 30, 90, 230), ("navy", 0, 0, 128), ("purple", 128, 0, 128), ("violet", 148, 87, 235),
        ("pink", 255, 105, 180), ("light pink", 255, 182, 193), ("magenta", 255, 0, 255), ("brown", 139, 69, 19), ("beige", 245, 245, 220),
        ("cream", 255, 253, 208), ("olive", 128, 128, 0), ("maroon", 128, 0, 0), ("coral", 255, 127, 80), ("salmon", 250, 128, 114),
        ("mint", 152, 255, 152), ("lavender", 200, 180, 240), ("tan", 210, 180, 140),
    };

    public static string Nearest(byte r, byte g, byte b) =>
        Table.OrderBy(c => 2 * Math.Pow(c.r - r, 2) + 4 * Math.Pow(c.g - g, 2) + 3 * Math.Pow(c.b - b, 2)).First().name;
}
