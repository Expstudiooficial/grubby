using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Gruby.Core.Diagnostics;
using Gruby.Core.Gemini.Live;
using Gruby.Core.Security;

namespace Gruby.Core.Tools;

[Flags]
public enum ToolAudience
{
    None = 0,
    /// <summary>Gemini Live (Gruby himself).</summary>
    Live = 1,
    /// <summary>Flash-Lite worker agent.</summary>
    Worker = 2,
    Both = Live | Worker,
}

/// <summary>Who is calling: "live", or "task:&lt;id&gt;" for a worker.</summary>
public sealed record ToolCaller(string Id, ToolAudience Audience)
{
    public static readonly ToolCaller Live = new("live", ToolAudience.Live);
    /// <summary>Gruby's local fast path (a command recognised on this PC, done before the model answers). Same tools and
    /// safety checks as Live, but never the slow hands-on show (no typing into Windows search, no cursor).</summary>
    public static readonly ToolCaller Fast = new("fast", ToolAudience.Live);
    public bool IsFast => Id == "fast";
    public static ToolCaller Task(string taskId) => new("task:" + taskId, ToolAudience.Worker);
    public bool IsWorker => Audience == ToolAudience.Worker;
}

public sealed class ToolResult
{
    public bool Ok { get; init; }
    public JsonObject Data { get; init; } = new();
    public string? Error { get; init; }
    public List<ImageData> Images { get; init; } = new();

    public static ToolResult Success(JsonObject? data = null, params ImageData[] images) =>
        new() { Ok = true, Data = data ?? new JsonObject(), Images = images.ToList() };

    public static ToolResult Success(string message) =>
        new() { Ok = true, Data = new JsonObject { ["result"] = message } };

    public static ToolResult Fail(string error, JsonObject? data = null) =>
        new() { Ok = false, Error = error, Data = data ?? new JsonObject() };

    /// <summary>The JSON object returned to the model as FunctionResponse.response.</summary>
    public JsonObject ToResponseJson()
    {
        var o = (JsonObject)Data.DeepClone();
        if (!Ok)
        {
            o["error"] = Error ?? "failed";
            o["ok"] = false;
        }
        else if (!o.ContainsKey("ok")) o["ok"] = true;
        return o;
    }
}

public sealed class ToolContext
{
    public required ToolCaller Caller { get; init; }
    public required CancellationToken CancellationToken { get; init; }
    public required PermissionEngine Permissions { get; init; }
    public string? WorkingDirectory { get; init; }
    /// <summary>Progress messages (shown in the overlay / task log).</summary>
    public Action<string>? Progress { get; init; }

    /// <summary>Ask permission for a concrete operation. Returns null when allowed, otherwise a failure result.</summary>
    public async Task<ToolResult?> RequireAsync(string toolName, RiskLevel risk, string summary, string? grantKey = null)
    {
        var d = await Permissions.AuthorizeAsync(toolName, risk, summary, Caller.Id, grantKey, CancellationToken).ConfigureAwait(false);
        return d.Allowed ? null : ToolResult.Fail($"Not permitted: {d.Reason}. Operation: {summary}");
    }
}

public delegate Task<ToolResult> ToolHandler(JsonObject args, ToolContext ctx);

public sealed class ToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public JsonObject Parameters { get; init; } = Schema.Object().Build();
    public ToolAudience Audience { get; init; } = ToolAudience.Both;
    /// <summary>Static baseline risk. Handlers can request extra confirmation for dynamic risks.</summary>
    public RiskLevel BaseRisk { get; init; } = RiskLevel.Safe;
    /// <summary>Live API behaviour: false = BLOCKING (model waits), true = NON_BLOCKING (conversation continues).</summary>
    public bool NonBlockingOnLive { get; init; }
    /// <summary>How the Live model should treat the (async) response: INTERRUPT, WHEN_IDLE or SILENT.</summary>
    public string? LiveScheduling { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public required ToolHandler Handler { get; init; }
    /// <summary>Optional settings gate (e.g. terminal disabled).</summary>
    public Func<bool>? IsEnabled { get; init; }

    public JsonObject ToFunctionDeclaration(bool forLive)
    {
        var d = new JsonObject
        {
            ["name"] = Name,
            ["description"] = Description,
        };
        if (Parameters["properties"] is JsonObject props && props.Count > 0) d["parameters"] = Parameters.DeepClone();
        if (forLive) d["behavior"] = NonBlockingOnLive ? "NON_BLOCKING" : "BLOCKING";
        return d;
    }
}

public sealed record ToolAuditEntry(DateTimeOffset Time, string Caller, string Tool, string ArgsSummary, bool Ok, string? Error, double DurationMs);

public sealed class ToolRegistry
{
    private readonly ConcurrentDictionary<string, ToolDefinition> _tools = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<ToolAuditEntry> _audit = new();
    private readonly PermissionEngine _permissions;
    private readonly KillSwitch _killSwitch;
    public event Action<ToolAuditEntry>? Audited;
    public event Action<ToolCaller, string, bool>? ActivityChanged; // caller, tool, running?

    public ToolRegistry(PermissionEngine permissions, KillSwitch killSwitch)
    {
        _permissions = permissions;
        _killSwitch = killSwitch;
    }

    public PermissionEngine Permissions => _permissions;

    public void Register(ToolDefinition def)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(def.Name, "^[a-z][a-z0-9_]{1,63}$"))
            throw new ArgumentException($"Invalid tool name '{def.Name}'");
        if (!_tools.TryAdd(def.Name, def)) throw new InvalidOperationException($"Tool '{def.Name}' already registered");
    }

    public void RegisterAll(IEnumerable<ToolDefinition> defs) { foreach (var d in defs) Register(d); }

    public bool TryGet(string name, out ToolDefinition def) => _tools.TryGetValue(name, out def!);

    /// <summary>User switch per tool (the Tools page); null = everything allowed.</summary>
    public Func<string, bool>? IsAllowed { get; set; }

    /// <summary>Every registered tool, enabled or not (for the Tools page).</summary>
    public IReadOnlyList<ToolDefinition> All() => _tools.Values.OrderBy(t => t.Name).ToList();

    public IReadOnlyList<ToolDefinition> For(ToolAudience audience) =>
        _tools.Values.Where(t => (t.Audience & audience) != 0 && (t.IsEnabled?.Invoke() ?? true) && (IsAllowed?.Invoke(t.Name) ?? true))
            .OrderBy(t => t.Name).ToList();

    public List<JsonObject> Declarations(ToolAudience audience, IEnumerable<string>? exclude = null)
    {
        var ex = new HashSet<string>(exclude ?? Array.Empty<string>());
        return For(audience).Where(t => !ex.Contains(t.Name)).Select(t => t.ToFunctionDeclaration(audience == ToolAudience.Live)).ToList();
    }

    public IReadOnlyList<ToolAuditEntry> AuditLog() => _audit.ToArray();

    /// <summary>
    /// Validate, authorize (base risk), and run a tool with timeout + emergency-stop cancellation.
    /// Never throws for tool-level failures: errors become structured results the model can reason about.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(string name, JsonObject? args, ToolCaller caller, CancellationToken ct,
        string? workingDirectory = null, Action<string>? progress = null)
    {
        args ??= new JsonObject();
        var sw = Stopwatch.StartNew();
        if (!_tools.TryGetValue(name, out var def))
            return Audit(caller, name, args, ToolResult.Fail($"Unknown tool '{name}'."), sw);
        if ((def.Audience & caller.Audience) == 0)
            return Audit(caller, name, args, ToolResult.Fail($"Tool '{name}' is not available to {caller.Audience}."), sw);
        if (IsAllowed is not null && !IsAllowed(name))
            return Audit(caller, name, args, ToolResult.Fail($"The user switched the '{name}' tool off on the Tools page."), sw);
        if (def.IsEnabled is not null && !def.IsEnabled())
            return Audit(caller, name, args, ToolResult.Fail($"Tool '{name}' is disabled in Gruby's settings."), sw);

        var validation = SchemaValidator.Validate(def.Parameters, args);
        if (validation is not null)
            return Audit(caller, name, args, ToolResult.Fail("Invalid arguments: " + validation), sw);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _killSwitch.Token);
        linked.CancelAfter(def.Timeout);
        var ctx = new ToolContext
        {
            Caller = caller,
            CancellationToken = linked.Token,
            Permissions = _permissions,
            WorkingDirectory = workingDirectory,
            Progress = progress,
        };

        ToolResult result;
        try
        {
            if (def.BaseRisk > RiskLevel.Safe)
            {
                var denied = await ctx.RequireAsync(name, def.BaseRisk, $"{name} {Summarize(args)}", grantKey: $"{name}:{args.ToJsonString()}").ConfigureAwait(false);
                if (denied is not null) return Audit(caller, name, args, denied, sw);
            }
            ActivityChanged?.Invoke(caller, name, true);
            result = await def.Handler(args, ctx).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_killSwitch.Token.IsCancellationRequested || linked.IsCancellationRequested)
        {
            result = ct.IsCancellationRequested ? ToolResult.Fail("Cancelled.")
                : _killSwitch.Token.IsCancellationRequested ? ToolResult.Fail("Stopped by the user's emergency stop.")
                : ToolResult.Fail($"Timed out after {def.Timeout.TotalSeconds:0}s.");
        }
        catch (OperationCanceledException)
        {
            result = ToolResult.Fail("Cancelled.");
        }
        catch (Exception ex)
        {
            Log.Error("tools", $"Tool {name} threw", ex);
            result = ToolResult.Fail($"{ex.GetType().Name}: {SecretRedactor.Redact(ex.Message)}");
        }
        finally
        {
            ActivityChanged?.Invoke(caller, name, false);
        }
        return Audit(caller, name, args, result, sw);
    }

    private ToolResult Audit(ToolCaller caller, string name, JsonObject args, ToolResult r, Stopwatch sw)
    {
        var entry = new ToolAuditEntry(DateTimeOffset.Now, caller.Id, name, Summarize(args), r.Ok, r.Error, sw.Elapsed.TotalMilliseconds);
        _audit.Enqueue(entry);
        while (_audit.Count > 1000 && _audit.TryDequeue(out _)) { }
        Log.Info("tools", $"{caller.Id} {name} {(r.Ok ? "ok" : "FAILED: " + r.Error)} ({sw.ElapsedMilliseconds} ms)");
        try { Audited?.Invoke(entry); } catch { }
        return r;
    }

    public static string Summarize(JsonObject args, int max = 240)
    {
        var s = SecretRedactor.Redact(args.ToJsonString());
        return s.Length <= max ? s : s[..max] + "…";
    }
}

/// <summary>Fluent builder for Gemini function-declaration schemas (OpenAPI subset).</summary>
public sealed class Schema
{
    private readonly JsonObject _props = new();
    private readonly JsonArray _required = new();

    public static Schema Object() => new();

    public Schema Str(string name, string description, bool required = false, IEnumerable<string>? enumValues = null)
    {
        var p = new JsonObject { ["type"] = "STRING", ["description"] = description };
        if (enumValues is not null) p["enum"] = new JsonArray(enumValues.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
        return Add(name, p, required);
    }

    public Schema Int(string name, string description, bool required = false, long? min = null, long? max = null)
    {
        var p = new JsonObject { ["type"] = "INTEGER", ["description"] = description };
        if (min is not null) p["minimum"] = min;
        if (max is not null) p["maximum"] = max;
        return Add(name, p, required);
    }

    public Schema Num(string name, string description, bool required = false, double? min = null, double? max = null)
    {
        var p = new JsonObject { ["type"] = "NUMBER", ["description"] = description };
        if (min is not null) p["minimum"] = min;
        if (max is not null) p["maximum"] = max;
        return Add(name, p, required);
    }

    public Schema Bool(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "BOOLEAN", ["description"] = description }, required);

    public Schema StrArray(string name, string description, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "ARRAY", ["description"] = description, ["items"] = new JsonObject { ["type"] = "STRING" } }, required);

    public Schema ObjArray(string name, string description, Schema item, bool required = false) =>
        Add(name, new JsonObject { ["type"] = "ARRAY", ["description"] = description, ["items"] = item.Build() }, required);

    private Schema Add(string name, JsonObject p, bool required)
    {
        _props[name] = p;
        if (required) _required.Add(name);
        return this;
    }

    public JsonObject Build()
    {
        var o = new JsonObject { ["type"] = "OBJECT", ["properties"] = _props.DeepClone() };
        if (_required.Count > 0) o["required"] = _required.DeepClone();
        return o;
    }
}

/// <summary>Strict validation of model-supplied arguments against our schema subset.</summary>
public static class SchemaValidator
{
    public static string? Validate(JsonObject schema, JsonObject args)
    {
        var props = schema["properties"] as JsonObject ?? new JsonObject();
        foreach (var req in schema["required"]?.AsArray() ?? new JsonArray())
        {
            var n = req!.GetValue<string>();
            if (!args.ContainsKey(n) || args[n] is null) return $"missing required argument '{n}'";
        }
        foreach (var (key, value) in args)
        {
            if (!props.ContainsKey(key)) return $"unknown argument '{key}'";
            if (value is null) continue;
            var err = ValidateValue(key, props[key]!.AsObject(), value);
            if (err is not null) return err;
        }
        return null;
    }

    private static string? ValidateValue(string key, JsonObject s, JsonNode value)
    {
        var type = s["type"]?.GetValue<string>();
        switch (type)
        {
            case "STRING":
                if (value is not JsonValue sv || !sv.TryGetValue<string>(out var str)) return $"'{key}' must be a string";
                if (s["enum"] is JsonArray en && !en.Any(e => e!.GetValue<string>() == str))
                    return $"'{key}' must be one of: {string.Join(", ", en.Select(e => e!.GetValue<string>()))}";
                if (str.Length > 2_000_000) return $"'{key}' is too long";
                return null;
            case "INTEGER":
            case "NUMBER":
                if (value is not JsonValue nv || !TryNumber(nv, out var d)) return $"'{key}' must be a number";
                if (type == "INTEGER" && Math.Abs(d - Math.Round(d)) > 1e-9) return $"'{key}' must be an integer";
                if (s["minimum"] is JsonValue mn && d < mn.GetValue<double>()) return $"'{key}' must be >= {mn}";
                if (s["maximum"] is JsonValue mx && d > mx.GetValue<double>()) return $"'{key}' must be <= {mx}";
                return null;
            case "BOOLEAN":
                if (value is not JsonValue bv || !bv.TryGetValue<bool>(out _)) return $"'{key}' must be true or false";
                return null;
            case "ARRAY":
                if (value is not JsonArray arr) return $"'{key}' must be an array";
                if (arr.Count > 10_000) return $"'{key}' has too many items";
                var item = s["items"] as JsonObject;
                if (item is null) return null;
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is null) return $"'{key}[{i}]' is null";
                    if (item["type"]?.GetValue<string>() == "OBJECT")
                    {
                        if (arr[i] is not JsonObject ao) return $"'{key}[{i}]' must be an object";
                        var e = Validate(item, ao);
                        if (e is not null) return $"'{key}[{i}]': {e}";
                    }
                    else
                    {
                        var e = ValidateValue($"{key}[{i}]", item, arr[i]!);
                        if (e is not null) return e;
                    }
                }
                return null;
            case "OBJECT":
                if (value is not JsonObject obj) return $"'{key}' must be an object";
                return s["properties"] is null ? null : Validate(s, obj);
            default:
                return null;
        }
    }

    private static bool TryNumber(JsonValue v, out double d)
    {
        if (v.TryGetValue(out d)) return true;
        if (v.TryGetValue<long>(out var l)) { d = l; return true; }
        if (v.TryGetValue<int>(out var i)) { d = i; return true; }
        if (v.TryGetValue<decimal>(out var m)) { d = (double)m; return true; }
        return false;
    }
}

/// <summary>Convenience readers for model arguments (already validated).</summary>
public static class Args
{
    public static string Str(this JsonObject a, string k, string def = "") =>
        a[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;
    public static string? StrOrNull(this JsonObject a, string k) =>
        a[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s) ? s : null;
    public static long Int(this JsonObject a, string k, long def = 0)
    {
        if (a[k] is not JsonValue v) return def;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d)) return (long)Math.Round(d);
        return def;
    }
    public static double Num(this JsonObject a, string k, double def = 0)
    {
        if (a[k] is not JsonValue v) return def;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var str) && double.TryParse(str, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p)) return p;
        return def;
    }
    public static bool Bool(this JsonObject a, string k, bool def = false) =>
        a[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;
    public static List<string> StrList(this JsonObject a, string k) =>
        a[k] is JsonArray arr ? arr.Where(x => x is not null).Select(x => x!.GetValue<string>()).ToList() : new List<string>();
}
