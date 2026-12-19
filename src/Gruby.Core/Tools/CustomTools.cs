using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gruby.Core.Config;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Tools.BuiltIn;

namespace Gruby.Core.Tools;

/// <summary>A tool the user made: a JSON file in the custom-tools folder (or created by asking Gruby).</summary>
public sealed class CustomToolSpec
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>open (a website or app link) | recipe (steps Gruby follows with his own tools) | command (PowerShell) | http (GET, returns text)</summary>
    public string Kind { get; set; } = "recipe";
    /// <summary>Text with {param} placeholders.</summary>
    public string Template { get; set; } = "";
    /// <summary>Parameter name → what it means.</summary>
    public Dictionary<string, string> Params { get; set; } = new();
}

public sealed class CustomToolStore
{
    public static readonly string[] Kinds = { "open", "recipe", "command", "http" };
    private static readonly Regex NameOk = new("^[a-z][a-z0-9_]{1,39}$");
    private static readonly Regex Placeholder = new(@"\{([a-zA-Z_][a-zA-Z0-9_]*)\}");
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Folder { get; }
    public CustomToolStore(string folder) { Folder = folder; }

    public IReadOnlyList<CustomToolSpec> All()
    {
        if (!Directory.Exists(Folder)) return Array.Empty<CustomToolSpec>();
        var list = new List<CustomToolSpec>();
        foreach (var f in Directory.EnumerateFiles(Folder, "*.json").OrderBy(x => x))
        {
            try
            {
                var spec = JsonSerializer.Deserialize<CustomToolSpec>(File.ReadAllText(f), Json);
                if (spec is not null && Validate(spec) is null) list.Add(spec);
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }
        return list;
    }

    public CustomToolSpec? Find(string name) => All().FirstOrDefault(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when fine, else what's wrong.</summary>
    public static string? Validate(CustomToolSpec t)
    {
        if (!NameOk.IsMatch(t.Name)) return "name must be 2-40 lowercase letters, digits or _ (starting with a letter).";
        if (!Kinds.Contains(t.Kind)) return "kind must be one of: " + string.Join(", ", Kinds) + ".";
        if (string.IsNullOrWhiteSpace(t.Template)) return "template is empty.";
        if (t.Template.Length > 4000) return "template is too long (max 4000 characters).";
        foreach (Match m in Placeholder.Matches(t.Template))
            if (!t.Params.ContainsKey(m.Groups[1].Value)) return $"template uses {{{m.Groups[1].Value}}} but params doesn't define it.";
        if (t.Kind is "open" or "http" && !t.Template.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !t.Template.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !(t.Kind == "open" && DesktopTools.AppLink(Placeholder.Replace(t.Template, "x")) is not null))
            return "an open/http template must start with https:// (or be an app link like spotify:search:{song}).";
        return null;
    }

    public string Save(CustomToolSpec t)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, t.Name + ".json");
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp"; // never leave a half-written tool behind
        File.WriteAllText(tmp, JsonSerializer.Serialize(t, Json));
        File.Move(tmp, path, true);
        return path;
    }

    public bool Delete(string name)
    {
        var path = Path.Combine(Folder, name.Trim().ToLowerInvariant() + ".json");
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    /// <summary>Fill {params}; every value goes through <paramref name="escape"/> (URL-encoding, shell quoting…).</summary>
    public static string Fill(string template, JsonObject? args, Func<string, string> escape) =>
        Placeholder.Replace(template, m => escape(args?[m.Groups[1].Value] is JsonValue v ? v.ToString() : ""));

    /// <summary>A PowerShell single-quoted string literal (no expansion, so no injection).</summary>
    public static string PsQuote(string s) => "'" + s.Replace("'", "''").Replace("\r", " ").Replace("\n", " ") + "'";

    public void WriteExample()
    {
        Directory.CreateDirectory(Folder);
        var ex = new CustomToolSpec
        {
            Name = "youtube_music", Kind = "open", Description = "Search YouTube Music for a song or artist.",
            Template = "https://music.youtube.com/search?q={query}", Params = new() { ["query"] = "Song or artist" },
        };
        if (!File.Exists(Path.Combine(Folder, ex.Name + ".json"))) Save(ex);
    }
}

/// <summary>The my_tools tool: list, run, create and delete the user's custom tools.</summary>
public static class CustomToolsTool
{
    public sealed class Deps
    {
        public required CustomToolStore Store { get; init; }
        public required DesktopContext Desktop { get; init; }
        public HttpClient? Http { get; init; }
        public required Func<GrubySettings> Settings { get; init; }
    }

    public static ToolDefinition Create(Deps p) => new()
    {
        Name = "my_tools",
        Description =
            "The user's own custom tools. action: list (see them) | run (name + args) | create (make a new one when the user asks: name, " +
            "description, kind, template with {param} placeholders, params as JSON {\"param\":\"meaning\"}) | delete (name). Kinds: open " +
            "(a website or app link, e.g. https://site.com/search?q={q}), recipe (steps you follow with your own tools, e.g. 'Open Spotify, " +
            "search {song}, play it, set volume to 40'), command (a PowerShell command; needs terminal permission), http (GET a URL and read " +
            "the text). When the user asks for something one of their tools does, run it.",
        Parameters = Schema.Object()
            .Str("action", "list|run|create|delete", required: true, enumValues: new[] { "list", "run", "create", "delete" })
            .Str("name", "Tool name (lowercase_with_underscores).")
            .Str("args", "For run: JSON object of params, e.g. {\"q\":\"cats\"}.")
            .Str("description", "For create.").Str("kind", "For create.", enumValues: CustomToolStore.Kinds)
            .Str("template", "For create.").Str("params", "For create: JSON object param → meaning.").Build(),
        Audience = ToolAudience.Live,
        BaseRisk = RiskLevel.Safe,
        Timeout = TimeSpan.FromSeconds(75),
        Handler = (a, ctx) => Run(p, a, ctx),
    };

    private static JsonObject? ParseObject(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return new JsonObject();
        try { return JsonNode.Parse(s) as JsonObject; } catch (JsonException) { return null; }
    }

    private static async Task<ToolResult> Run(Deps p, JsonObject a, ToolContext ctx)
    {
        var store = p.Store;
        switch (a.Str("action"))
        {
            case "list":
            {
                var all = store.All();
                return ToolResult.Success(new JsonObject
                {
                    ["tools"] = all.Count == 0 ? "(none yet)" : string.Join("\n", all.Select(t =>
                        $"{t.Name} [{t.Kind}]: {t.Description}" + (t.Params.Count > 0 ? $" (params: {string.Join(", ", t.Params.Keys)})" : ""))),
                    ["folder"] = store.Folder,
                });
            }
            case "delete":
            {
                var name = a.Str("name");
                if (store.Find(name) is null) return ToolResult.Fail("No custom tool called " + name);
                if (await ctx.RequireAsync("my_tools", RiskLevel.Low, $"Delete custom tool {name}") is { } denied) return denied;
                store.Delete(name);
                return ToolResult.Success("Deleted " + name);
            }
            case "create":
            {
                var prm = ParseObject(a.StrOrNull("params"));
                if (prm is null) return ToolResult.Fail("params must be a JSON object like {\"q\":\"search text\"}.");
                var spec = new CustomToolSpec
                {
                    Name = a.Str("name").Trim().ToLowerInvariant(), Description = a.Str("description").Trim(), Kind = a.Str("kind", "recipe"),
                    Template = a.Str("template").Trim(), Params = prm.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? ""),
                };
                if (CustomToolStore.Validate(spec) is { } problem) return ToolResult.Fail(problem);
                // A command tool can run anything later, so the user approves it now, with the exact command shown.
                var risk = spec.Kind == "command" ? RiskLevel.High : RiskLevel.Low;
                if (await ctx.RequireAsync("my_tools", risk, $"Create custom tool '{spec.Name}' ({spec.Kind}): {spec.Template}") is { } denied) return denied;
                var path = store.Save(spec);
                return ToolResult.Success(new JsonObject { ["created"] = spec.Name, ["file"] = path, ["note"] = "It's ready: run it with my_tools(action=run)." });
            }
            default:
            {
                var tool = store.Find(a.Str("name"));
                if (tool is null) return ToolResult.Fail($"No custom tool called '{a.Str("name")}'. Use action=list.");
                var args = ParseObject(a.StrOrNull("args"));
                if (args is null) return ToolResult.Fail("args must be a JSON object.");
                foreach (var k in tool.Params.Keys)
                    if (!args.ContainsKey(k)) return ToolResult.Fail($"Missing '{k}' ({tool.Params[k]}).");
                return tool.Kind switch
                {
                    "open" => Open(p, tool, args),
                    "http" => await HttpGet(p, tool, args, ctx),
                    "command" => await Command(p, tool, args, ctx),
                    _ => ToolResult.Success(new JsonObject
                    {
                        ["recipe"] = CustomToolStore.Fill(tool.Template, args, v => v),
                        ["note"] = "These are the user's own steps: do them now with your tools, one by one, checking the screen as you go.",
                    }),
                };
            }
        }
    }

    private static ToolResult Open(Deps p, CustomToolSpec t, JsonObject args)
    {
        var target = CustomToolStore.Fill(t.Template, args, Uri.EscapeDataString);
        bool web = target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        if (!web && DesktopTools.AppLink(target) is null) return ToolResult.Fail("That tool's link isn't allowed.");
        if (p.Desktop.Apps is null) return ToolResult.Fail("Can't open things here.");
        return p.Desktop.Apps.OpenWithDefault(target) ? ToolResult.Success(new JsonObject { ["opened"] = target }) : ToolResult.Fail("Windows couldn't open it.");
    }

    private static async Task<ToolResult> HttpGet(Deps p, CustomToolSpec t, JsonObject args, ToolContext ctx)
    {
        if (p.Http is null || !p.Settings().AllowNetworkFetch) return ToolResult.Fail("Fetching web pages is turned off in settings.");
        var url = CustomToolStore.Fill(t.Template, args, Uri.EscapeDataString);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var text = await p.Http.GetStringAsync(url, cts.Token);
            return ToolResult.Success(new JsonObject { ["url"] = url, ["content"] = UntrustedContent.Wrap(url, SecretRedactor.Redact(text), 6000) });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return ToolResult.Fail("Request failed: " + ex.Message); }
    }

    private static async Task<ToolResult> Command(Deps p, CustomToolSpec t, JsonObject args, ToolContext ctx)
    {
        if (!p.Settings().AllowTerminal) return ToolResult.Fail("Terminal commands are turned off in settings (Permissions & privacy).");
        var cmd = CustomToolStore.Fill(t.Template, args, CustomToolStore.PsQuote);
        if (await ctx.RequireAsync("my_tools", RiskLevel.High, $"Run custom tool '{t.Name}': {cmd}", grantKey: "custom:" + t.Name) is { } denied) return denied;
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var x in new[] { "-NoProfile", "-NonInteractive", "-Command", cmd }) psi.ArgumentList.Add(x);
        try
        {
            using var proc = Process.Start(psi)!;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { proc.Kill(true); } catch { } return ToolResult.Fail("The command took longer than 60 s and was stopped."); }
            var output = (await outTask + "\n" + await errTask).Trim();
            return ToolResult.Success(new JsonObject
            {
                ["exit_code"] = proc.ExitCode,
                ["output"] = UntrustedContent.Wrap("command output", SecretRedactor.Redact(output), 4000),
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return ToolResult.Fail("Couldn't run it: " + ex.Message); }
    }
}
