using System.Text.Json;
using System.Text.Json.Serialization;
using Gruby.Core.Diagnostics;

namespace Gruby.Core.Automation;

/// <summary>What starts an automation.</summary>
public enum TriggerKind
{
    /// <summary>Once, at <see cref="AutomationTrigger.At"/>.</summary>
    At,
    /// <summary>Every <see cref="AutomationTrigger.EveryMinutes"/> minutes.</summary>
    Every,
    /// <summary>Every day at <see cref="AutomationTrigger.TimeOfDay"/> (HH:mm), optionally only on <see cref="AutomationTrigger.Days"/>.</summary>
    Daily,
    /// <summary>When Windows starts (Gruby launched in the background by autostart).</summary>
    WindowsStartup,
    /// <summary>Whenever Gruby starts.</summary>
    GrubyStart,
    /// <summary>When the user opens Gruby's window.</summary>
    AppOpened,
    /// <summary>When a window whose title or app name contains <see cref="AutomationTrigger.Match"/> comes to the front.</summary>
    WindowOpened,
    /// <summary>After the user has been idle for <see cref="AutomationTrigger.IdleMinutes"/> minutes.</summary>
    Idle,
    /// <summary>When the user comes back after being idle for <see cref="AutomationTrigger.IdleMinutes"/> minutes.</summary>
    Return,
    /// <summary>When something in folder <see cref="AutomationTrigger.Path"/> changes (optionally matching <see cref="AutomationTrigger.Match"/>, e.g. *.pdf).</summary>
    FileChanged,
}

/// <summary>What an automation does when it fires.</summary>
public enum AutomationActionKind
{
    /// <summary>Gruby says / shows <see cref="AutomationAction.Text"/> (spoken if he's listening, otherwise a notification).</summary>
    Say,
    /// <summary>Gruby himself carries out <see cref="AutomationAction.Text"/> as a job ("do"). The old name is kept so saved automations load.</summary>
    Subagent,
    /// <summary>Open an app, file, folder or URL (<see cref="AutomationAction.Target"/>).</summary>
    Open,
    /// <summary>Wake Gruby up and hand him <see cref="AutomationAction.Text"/> as a prompt (he talks to the user about it).</summary>
    Wake,
}

public sealed class AutomationTrigger
{
    public TriggerKind Kind { get; set; }
    public DateTimeOffset? At { get; set; }
    public int EveryMinutes { get; set; }
    public string? TimeOfDay { get; set; }
    /// <summary>For Daily: limit to these days (empty = every day).</summary>
    public List<DayOfWeek> Days { get; set; } = new();
    public string? Match { get; set; }
    public string? Path { get; set; }
    public int IdleMinutes { get; set; }
}

public sealed class AutomationAction
{
    public AutomationActionKind Kind { get; set; }
    public string? Text { get; set; }
    public string? Target { get; set; }
}

public sealed class Automation
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public AutomationTrigger Trigger { get; set; } = new();
    public AutomationAction Action { get; set; } = new();
    /// <summary>"user" or "gruby".</summary>
    public string CreatedBy { get; set; } = "user";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastRun { get; set; }
    public int RunCount { get; set; }
    /// <summary>Wait at least this long between two firings (window / file triggers), minutes.</summary>
    public int CooldownMinutes { get; set; } = 10;

    [JsonIgnore] public string TriggerText => Describe(Trigger);
    [JsonIgnore] public string ActionText => Action.Kind switch
    {
        AutomationActionKind.Say => $"say “{Action.Text}”",
        AutomationActionKind.Subagent => $"do: {Action.Text}",
        AutomationActionKind.Open => $"open {Action.Target}",
        AutomationActionKind.Wake => $"wake Gruby: {Action.Text}",
        _ => Action.Kind.ToString(),
    };

    public static string Describe(AutomationTrigger t) => t.Kind switch
    {
        TriggerKind.At => $"once at {t.At?.LocalDateTime:ddd d MMM HH:mm}",
        TriggerKind.Every => t.EveryMinutes % 60 == 0 && t.EveryMinutes >= 60 ? $"every {t.EveryMinutes / 60} h" : $"every {t.EveryMinutes} min",
        TriggerKind.Daily => $"{(t.Days.Count is 0 or 7 ? "every day" : string.Join(", ", t.Days.Select(d => d.ToString()[..3])))} at {t.TimeOfDay}",
        TriggerKind.WindowsStartup => "when Windows starts",
        TriggerKind.GrubyStart => "when Gruby starts",
        TriggerKind.AppOpened => "when you open Gruby",
        TriggerKind.WindowOpened => $"when “{t.Match}” opens",
        TriggerKind.Idle => $"after {t.IdleMinutes} min idle",
        TriggerKind.Return => $"when you're back after {t.IdleMinutes} min away",
        TriggerKind.FileChanged => $"when {t.Path}{(string.IsNullOrEmpty(t.Match) ? "" : "\\" + t.Match)} changes",
        _ => t.Kind.ToString(),
    };
}

/// <summary>
/// Runs the user's (and Gruby's) automations: scheduled, recurring, startup, window, idle and file triggers.
/// Persisted as JSON. Evaluation is driven by <see cref="Tick"/> (a timer in production, called directly in tests).
/// </summary>
public sealed class AutomationManager : IDisposable
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    public const int MaxAutomations = 200;

    private readonly string? _file;
    private readonly object _lock = new();
    private readonly List<Automation> _items = new();
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new();
    private readonly Func<DateTimeOffset> _now;
    private Timer? _timer;
    private int _counter;
    private string? _lastForeground;
    private bool _wasIdle;
    private TimeSpan _lastIdle;

    /// <summary>Foreground window "title | process" (null = unknown). Set by the host.</summary>
    public Func<string?>? Foreground { get; set; }
    /// <summary>How long the user hasn't touched mouse/keyboard. Set by the host.</summary>
    public Func<TimeSpan>? UserIdle { get; set; }

    /// <summary>Raised (on a background thread) when an automation fires.</summary>
    public event Action<Automation>? Fired;
    public event Action? Changed;

    public AutomationManager(string? file, Func<DateTimeOffset>? now = null)
    {
        _file = file;
        _now = now ?? (() => DateTimeOffset.Now);
        Load();
    }

    public void Start()
    {
        _timer ??= new Timer(_ => { try { Tick(); } catch (Exception ex) { Log.Error("automation", "Tick failed", ex); } }, null,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        RefreshWatchers();
    }

    public IReadOnlyList<Automation> List() { lock (_lock) return _items.Select(Clone).ToList(); }
    public Automation? Get(string id) { lock (_lock) return _items.FirstOrDefault(a => a.Id == id) is { } a ? Clone(a) : null; }

    public Automation Add(Automation a)
    {
        Validate(a);
        lock (_lock)
        {
            if (_items.Count >= MaxAutomations) throw new InvalidOperationException($"Too many automations (max {MaxAutomations}). Delete some first.");
            a.Id = "a" + (++_counter);
            a.Created = _now();
            _items.Add(a);
        }
        Save();
        RefreshWatchers();
        Changed?.Invoke();
        Log.Info("automation", $"Added {a.Id} “{a.Name}”: {a.TriggerText} → {a.ActionText} (by {a.CreatedBy})");
        return Clone(a);
    }

    public bool Remove(string id)
    {
        bool ok;
        lock (_lock) ok = _items.RemoveAll(a => a.Id == id) > 0;
        if (ok) { Save(); RefreshWatchers(); Changed?.Invoke(); }
        return ok;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        bool ok;
        lock (_lock)
        {
            var a = _items.FirstOrDefault(x => x.Id == id);
            ok = a is not null;
            if (a is not null) a.Enabled = enabled;
        }
        if (ok) { Save(); RefreshWatchers(); Changed?.Invoke(); }
        return ok;
    }

    /// <summary>Fire an automation right now (user pressed "Run now" or asked Gruby).</summary>
    public bool RunNow(string id)
    {
        Automation? a;
        lock (_lock) a = _items.FirstOrDefault(x => x.Id == id);
        if (a is null) return false;
        Fire(a);
        return true;
    }

    public static void Validate(Automation a)
    {
        if (string.IsNullOrWhiteSpace(a.Name)) a.Name = a.Action.Text is { Length: > 0 } t ? (t.Length > 40 ? t[..40] + "…" : t) : "Automation";
        var t2 = a.Trigger;
        switch (t2.Kind)
        {
            case TriggerKind.At when t2.At is null: throw new ArgumentException("Trigger 'at' needs a time.");
            case TriggerKind.Every when t2.EveryMinutes < 1: throw new ArgumentException("Trigger 'every' needs minutes ≥ 1.");
            case TriggerKind.Daily when !TryTime(t2.TimeOfDay, out _): throw new ArgumentException("Trigger 'daily' needs time_of_day as HH:mm.");
            case TriggerKind.WindowOpened when string.IsNullOrWhiteSpace(t2.Match): throw new ArgumentException("Trigger 'window_opened' needs match (window title or app name).");
            case TriggerKind.Idle or TriggerKind.Return when t2.IdleMinutes < 1: throw new ArgumentException("Idle triggers need idle_minutes ≥ 1.");
            case TriggerKind.FileChanged when string.IsNullOrWhiteSpace(t2.Path): throw new ArgumentException("Trigger 'file_changed' needs a folder path.");
        }
        switch (a.Action.Kind)
        {
            case AutomationActionKind.Open when string.IsNullOrWhiteSpace(a.Action.Target): throw new ArgumentException("Action 'open' needs a target.");
            case AutomationActionKind.Say or AutomationActionKind.Subagent or AutomationActionKind.Wake when string.IsNullOrWhiteSpace(a.Action.Text):
                throw new ArgumentException("This action needs text (what to say / do).");
        }
    }

    private static bool TryTime(string? s, out TimeOnly t) => TimeOnly.TryParse(s ?? "", System.Globalization.CultureInfo.InvariantCulture, out t);

    // ------------------------------------------------------------------ events from the host

    public void OnGrubyStarted(bool windowsStartup)
    {
        foreach (var a in Snapshot(a => a.Trigger.Kind == TriggerKind.GrubyStart || (windowsStartup && a.Trigger.Kind == TriggerKind.WindowsStartup)))
            Fire(a);
    }

    public void OnAppOpened()
    {
        foreach (var a in Snapshot(a => a.Trigger.Kind == TriggerKind.AppOpened && CooledDown(a, TimeSpan.FromMinutes(Math.Max(1, a.CooldownMinutes)))))
            Fire(a);
    }

    // ------------------------------------------------------------------ evaluation

    /// <summary>Checks all time, window and idle triggers. Called every few seconds.</summary>
    public void Tick()
    {
        var now = _now();
        foreach (var a in Snapshot(_ => true))
        {
            var t = a.Trigger;
            bool due = t.Kind switch
            {
                TriggerKind.At => t.At <= now && a.RunCount == 0,
                TriggerKind.Every => (a.LastRun ?? a.Created) + TimeSpan.FromMinutes(t.EveryMinutes) <= now,
                TriggerKind.Daily => DailyDue(a, now),
                _ => false,
            };
            if (due) Fire(a);
        }

        // window came to the front
        var fg = Foreground?.Invoke();
        if (fg is not null && fg != _lastForeground)
        {
            _lastForeground = fg;
            foreach (var a in Snapshot(a => a.Trigger.Kind == TriggerKind.WindowOpened &&
                                            fg.Contains(a.Trigger.Match!, StringComparison.OrdinalIgnoreCase) &&
                                            CooledDown(a, TimeSpan.FromMinutes(Math.Max(1, a.CooldownMinutes)))))
                Fire(a);
        }

        // idle / return
        if (UserIdle is not null)
        {
            var idle = UserIdle();
            foreach (var a in Snapshot(a => a.Trigger.Kind == TriggerKind.Idle))
            {
                var need = TimeSpan.FromMinutes(a.Trigger.IdleMinutes);
                // once per idle stretch: fire when crossing the threshold
                if (idle >= need && _lastIdle < need) Fire(a);
            }
            if (_wasIdle && idle < TimeSpan.FromSeconds(5))
            {
                foreach (var a in Snapshot(a => a.Trigger.Kind == TriggerKind.Return && _lastIdle >= TimeSpan.FromMinutes(a.Trigger.IdleMinutes)))
                    Fire(a);
            }
            _wasIdle = idle >= TimeSpan.FromMinutes(1);
            _lastIdle = idle;
        }
    }

    private bool DailyDue(Automation a, DateTimeOffset now)
    {
        if (!TryTime(a.Trigger.TimeOfDay, out var tod)) return false;
        if (a.Trigger.Days.Count > 0 && !a.Trigger.Days.Contains(now.DayOfWeek)) return false;
        var todayAt = new DateTimeOffset(now.Date + tod.ToTimeSpan(), now.Offset);
        if (now < todayAt) return false;
        if (now - todayAt > TimeSpan.FromHours(2)) return false; // PC was off at that time: don't fire hours late
        return a.LastRun is null || a.LastRun < todayAt;
    }

    private bool CooledDown(Automation a, TimeSpan cooldown) => a.LastRun is null || _now() - a.LastRun >= cooldown;

    private List<Automation> Snapshot(Func<Automation, bool> pick)
    {
        lock (_lock) return _items.Where(a => a.Enabled && pick(a)).ToList();
    }

    private void Fire(Automation a)
    {
        lock (_lock)
        {
            a.LastRun = _now();
            a.RunCount++;
            if (a.Trigger.Kind == TriggerKind.At) a.Enabled = false; // one-shot: done
        }
        Save();
        Log.Info("automation", $"Firing {a.Id} “{a.Name}” ({a.TriggerText})");
        try { Fired?.Invoke(Clone(a)); } catch (Exception ex) { Log.Error("automation", "Handler failed", ex); }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ files

    private void RefreshWatchers()
    {
        if (_timer is null) return; // only when started
        var wanted = Snapshot(a => a.Trigger.Kind == TriggerKind.FileChanged).ToDictionary(a => a.Id);
        lock (_watchers)
        {
            foreach (var id in _watchers.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
            {
                _watchers[id].Dispose();
                _watchers.Remove(id);
            }
            foreach (var (id, a) in wanted)
            {
                if (_watchers.ContainsKey(id)) continue;
                var path = Environment.ExpandEnvironmentVariables(a.Trigger.Path!);
                if (!Directory.Exists(path)) { Log.Warn("automation", $"{id}: folder not found: {path}"); continue; }
                try
                {
                    var w = new FileSystemWatcher(path, string.IsNullOrWhiteSpace(a.Trigger.Match) ? "*" : a.Trigger.Match!)
                    { IncludeSubdirectories = false, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite, EnableRaisingEvents = true };
                    void OnChange(object? _, FileSystemEventArgs e)
                    {
                        var cur = Get(id);
                        if (cur is null || !cur.Enabled || !CooledDown(cur, TimeSpan.FromMinutes(Math.Max(1, cur.CooldownMinutes)))) return;
                        Automation? live;
                        lock (_lock) live = _items.FirstOrDefault(x => x.Id == id);
                        if (live is not null) Fire(live);
                    }
                    w.Created += OnChange; w.Changed += OnChange; w.Renamed += (s, e) => OnChange(s, e);
                    _watchers[id] = w;
                }
                catch (Exception ex) { Log.Warn("automation", $"{id}: can't watch {path}: {ex.Message}"); }
            }
        }
    }

    // ------------------------------------------------------------------ persistence

    private void Load()
    {
        if (_file is null || !File.Exists(_file)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<Automation>>(File.ReadAllText(_file), Json) ?? new();
            lock (_lock)
            {
                _items.AddRange(list);
                _counter = list.Select(a => a.Id.StartsWith('a') && int.TryParse(a.Id[1..], out var n) ? n : 0).DefaultIfEmpty(0).Max();
            }
        }
        catch (Exception ex) { Log.Warn("automation", "Couldn't read automations: " + ex.Message); }
    }

    private readonly object _saveLock = new();

    private void Save()
    {
        if (_file is null) return;
        try
        {
            lock (_saveLock) // the timer thread and the UI can save at once: one writer at a time, newest snapshot wins
            {
                string json;
                lock (_lock) json = JsonSerializer.Serialize(_items, Json);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_file)!);
                var tmp = _file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                File.WriteAllText(tmp, json);
                for (int attempt = 1; ; attempt++)
                {
                    try { File.Move(tmp, _file, true); break; }
                    catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(60 * attempt); }
                }
            }
        }
        catch (Exception ex) { Log.Warn("automation", "Couldn't save automations: " + ex.Message); }
    }

    private static Automation Clone(Automation a) => JsonSerializer.Deserialize<Automation>(JsonSerializer.Serialize(a, Json), Json)!;

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_watchers) { foreach (var w in _watchers.Values) w.Dispose(); _watchers.Clear(); }
    }
}
