using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gruby.Core.Diagnostics;
using Gruby.Core.Storage;

namespace Gruby.Core.Tasks;

public enum AgentTaskStatus { Queued, Running, WaitingForUser, Completed, Failed, Cancelled, Interrupted }

public enum TaskPriority { Low = 0, Normal = 1, High = 2 }

public sealed class TaskProgressEntry
{
    public DateTimeOffset Time { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>A delegated unit of work. Persisted as JSON so it survives restarts.</summary>
public sealed class AgentTask
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string? Context { get; set; }
    public string? WorkingDirectory { get; set; }
    public TaskPriority Priority { get; set; } = TaskPriority.Normal;
    public bool NeedsDesktop { get; set; }
    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Queued;
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public List<TaskProgressEntry> Progress { get; set; } = new();
    public List<string> PendingInstructions { get; set; } = new();
    public string? Question { get; set; }
    public string? ResultSummary { get; set; }
    public string? Verification { get; set; }
    public List<string> ChangedFiles { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>Unused (no token limit on tasks any more); kept so older saved tasks still load.</summary>
    public long TokenBudget { get; set; }
    public long TokensUsed { get; set; }
    public int Steps { get; set; }
    public string? Model { get; set; }
    /// <summary>The chat this subagent was started from (its card shows up there).</summary>
    public string? ChatId { get; set; }
    /// <summary>"subagent" (started from the conversation) or "automation" (started by an automation).</summary>
    public string Origin { get; set; } = "subagent";
    /// <summary>Short notes the worker leaves so an interrupted task can be resumed.</summary>
    public string? Checkpoint { get; set; }

    [JsonIgnore] public bool IsTerminal => Status is AgentTaskStatus.Completed or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled;
    [JsonIgnore] public TimeSpan? Duration => Started is null ? null : (Finished ?? DateTimeOffset.Now) - Started.Value;

    public AgentTask Snapshot() => JsonSerializer.Deserialize<AgentTask>(JsonSerializer.Serialize(this, TaskManager.Json), TaskManager.Json)!;
}

public sealed record TaskOutcome(bool Success, string Summary, string? Verification, IReadOnlyList<string> ChangedFiles, string? Error = null);

/// <summary>Handle the running worker uses to talk to the manager (progress, questions, live instructions).</summary>
public sealed class TaskRunContext
{
    private readonly TaskManager _manager;
    public AgentTask Task { get; }
    public CancellationToken CancellationToken { get; }

    internal TaskRunContext(TaskManager manager, AgentTask task, CancellationToken ct)
    {
        _manager = manager;
        Task = task;
        CancellationToken = ct;
    }

    public void ReportProgress(string message) => _manager.AddProgress(Task.Id, message);
    public void AddTokens(long tokens) => _manager.AddTokens(Task.Id, tokens);
    public void SetCheckpoint(string checkpoint) => _manager.Mutate(Task.Id, t => t.Checkpoint = checkpoint);
    public void IncrementStep() => _manager.Mutate(Task.Id, t => t.Steps++);

    /// <summary>Takes any instructions Gruby (Live) added while the task was running.</summary>
    public List<string> DrainInstructions() => _manager.DrainInstructions(Task.Id);

    /// <summary>Pauses the task until the user answers through Gruby (update_task) or the timeout elapses.</summary>
    public Task<string?> AskUserAsync(string question, TimeSpan timeout) => _manager.AskUserAsync(Task.Id, question, timeout, CancellationToken);
}

public delegate Task<TaskOutcome> TaskRunner(TaskRunContext ctx);

public sealed class TaskManager : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    private readonly GrubyDatabase? _db;
    private readonly ConcurrentDictionary<string, AgentTask> _tasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _questions = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lock = new();
    private TaskRunner? _runner;
    private Func<int> _maxConcurrent;
    private Task? _scheduler;
    private int _counter;

    /// <summary>Raised with a snapshot whenever a task changes.</summary>
    public event Action<AgentTask>? TaskChanged;

    public TaskManager(GrubyDatabase? db, Func<int> maxConcurrent)
    {
        _db = db;
        _maxConcurrent = maxConcurrent;
        LoadPersisted();
    }

    private void LoadPersisted()
    {
        if (_db is null) return;
        foreach (var json in _db.Query("SELECT json FROM tasks ORDER BY created", r => r.GetString(0)))
        {
            try
            {
                var t = JsonSerializer.Deserialize<AgentTask>(json, Json);
                if (t is null) continue;
                // Anything that was in flight when Gruby stopped is marked Interrupted (resumable).
                if (t.Status is AgentTaskStatus.Running or AgentTaskStatus.WaitingForUser or AgentTaskStatus.Queued)
                {
                    t.Status = AgentTaskStatus.Interrupted;
                    t.Progress.Add(new TaskProgressEntry { Time = DateTimeOffset.Now, Message = "Gruby restarted while this task was active." });
                }
                _tasks[t.Id] = t;
                var n = ParseCounter(t.Id);
                if (n > _counter) _counter = n;
            }
            catch (Exception ex) { Log.Warn("tasks", "Skipping unreadable task row: " + ex.Message); }
        }
        foreach (var t in _tasks.Values) Persist(t);
    }

    private static int ParseCounter(string id) => id.StartsWith("t") && int.TryParse(id[1..], out var n) ? n : 0;

    public void Start(TaskRunner runner)
    {
        _runner = runner;
        _scheduler ??= Task.Run(SchedulerLoopAsync);
    }

    public AgentTask Create(string title, string instructions, string? context = null, string? workingDirectory = null,
        TaskPriority priority = TaskPriority.Normal, bool needsDesktop = false, long tokenBudget = 0, string? chatId = null, string origin = "subagent")
    {
        var t = new AgentTask
        {
            Id = "t" + Interlocked.Increment(ref _counter),
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled task" : title.Trim(),
            Instructions = instructions,
            Context = context,
            WorkingDirectory = workingDirectory,
            Priority = priority,
            NeedsDesktop = needsDesktop,
            TokenBudget = tokenBudget,
            ChatId = chatId,
            Origin = origin,
        };
        _tasks[t.Id] = t;
        Changed(t);
        _signal.Release();
        return t.Snapshot();
    }

    public AgentTask? Get(string id) => _tasks.TryGetValue(id, out var t) ? t.Snapshot() : null;

    public IReadOnlyList<AgentTask> List(bool includeFinished = true) =>
        _tasks.Values.Where(t => includeFinished || !t.IsTerminal).OrderByDescending(t => t.Created).Select(t => t.Snapshot()).ToList();

    public IReadOnlyList<AgentTask> Active() =>
        _tasks.Values.Where(t => t.Status is AgentTaskStatus.Running or AgentTaskStatus.Queued or AgentTaskStatus.WaitingForUser)
            .OrderBy(t => t.Created).Select(t => t.Snapshot()).ToList();

    public bool Cancel(string id, string reason = "cancelled")
    {
        if (!_tasks.TryGetValue(id, out var t) || t.IsTerminal) return false;
        if (_running.TryGetValue(id, out var cts)) { try { cts.Cancel(); } catch { } }
        if (_questions.TryRemove(id, out var q)) q.TrySetResult(null);
        Mutate(id, x =>
        {
            x.Status = AgentTaskStatus.Cancelled;
            x.Finished = DateTimeOffset.Now;
            x.Error = reason;
        });
        return true;
    }

    public int CancelAll(string reason)
    {
        int n = 0;
        foreach (var t in _tasks.Values.Where(t => !t.IsTerminal && t.Status != AgentTaskStatus.Interrupted).ToList())
            if (Cancel(t.Id, reason)) n++;
        return n;
    }

    /// <summary>Adds an instruction for a running task, or answers its pending question.</summary>
    public bool AddInstruction(string id, string instruction)
    {
        if (!_tasks.TryGetValue(id, out var t) || t.IsTerminal) return false;
        if (_questions.TryRemove(id, out var q))
        {
            Mutate(id, x => { x.Status = AgentTaskStatus.Running; x.Question = null; });
            AddProgress(id, "User answered: " + Truncate(instruction, 200));
            q.TrySetResult(instruction);
            return true;
        }
        Mutate(id, x => x.PendingInstructions.Add(instruction));
        AddProgress(id, "New instruction from Gruby: " + Truncate(instruction, 200));
        return true;
    }

    /// <summary>Re-queue an interrupted or failed task (keeps its progress/checkpoint so the worker can continue).</summary>
    public bool Resume(string id)
    {
        if (!_tasks.TryGetValue(id, out var t)) return false;
        if (t.Status is not (AgentTaskStatus.Interrupted or AgentTaskStatus.Failed)) return false;
        Mutate(id, x => { x.Status = AgentTaskStatus.Queued; x.Error = null; x.Finished = null; });
        _signal.Release();
        return true;
    }

    internal List<string> DrainInstructions(string id)
    {
        var list = new List<string>();
        Mutate(id, x => { list.AddRange(x.PendingInstructions); x.PendingInstructions.Clear(); }, notify: false);
        return list;
    }

    internal async Task<string?> AskUserAsync(string id, string question, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _questions[id] = tcs;
        Mutate(id, x => { x.Status = AgentTaskStatus.WaitingForUser; x.Question = question; });
        using var reg = ct.Register(() => tcs.TrySetCanceled());
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        _questions.TryRemove(id, out _);
        if (done != tcs.Task)
        {
            Mutate(id, x => { x.Status = AgentTaskStatus.Running; x.Question = null; });
            return null;
        }
        return await tcs.Task.ConfigureAwait(false);
    }

    internal void AddProgress(string id, string message)
    {
        Mutate(id, x =>
        {
            // Collapse repeats ("✓ Edited app.py" ×3) instead of flooding the timeline.
            var last = x.Progress.Count > 0 ? x.Progress[^1] : null;
            var bare = System.Text.RegularExpressions.Regex.Replace(last?.Message ?? "", @" \(×\d+\)$", "");
            if (last is not null && bare == message)
            {
                var m = System.Text.RegularExpressions.Regex.Match(last.Message, @"\(×(\d+)\)$");
                last.Message = message + $" (×{(m.Success ? int.Parse(m.Groups[1].Value) + 1 : 2)})";
                last.Time = DateTimeOffset.Now;
                return;
            }
            x.Progress.Add(new TaskProgressEntry { Time = DateTimeOffset.Now, Message = message });
            if (x.Progress.Count > 200) x.Progress.RemoveRange(0, x.Progress.Count - 200);
        });
    }

    internal void AddTokens(string id, long tokens) => Mutate(id, x => x.TokensUsed += tokens, notify: false);

    internal void Mutate(string id, Action<AgentTask> change, bool notify = true)
    {
        if (!_tasks.TryGetValue(id, out var t)) return;
        lock (t) change(t);
        if (notify) Changed(t); else Persist(t);
    }

    private void Changed(AgentTask t)
    {
        Persist(t);
        AgentTask snap;
        lock (t) snap = t.Snapshot();
        try { TaskChanged?.Invoke(snap); } catch (Exception ex) { Log.Error("tasks", "TaskChanged handler failed", ex); }
    }

    private void Persist(AgentTask t)
    {
        if (_db is null) return;
        string json;
        lock (t) json = JsonSerializer.Serialize(t, Json);
        _db.Exec("INSERT INTO tasks(id, status, created, updated, json) VALUES ($i,$s,$c,$u,$j) ON CONFLICT(id) DO UPDATE SET status=$s, updated=$u, json=$j;",
            ("$i", t.Id), ("$s", t.Status.ToString()), ("$c", t.Created.ToString("o")), ("$u", GrubyDatabase.Now()), ("$j", json));
    }

    public void DeleteFinished()
    {
        foreach (var t in _tasks.Values.Where(x => x.IsTerminal).ToList())
        {
            _tasks.TryRemove(t.Id, out _);
            _db?.Exec("DELETE FROM tasks WHERE id=$i", ("$i", t.Id));
        }
    }

    private async Task SchedulerLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(TimeSpan.FromSeconds(2), _shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (_runner is null) continue;

            while (_running.Count < Math.Max(1, _maxConcurrent()))
            {
                AgentTask? next;
                lock (_lock)
                {
                    next = _tasks.Values
                        .Where(t => t.Status == AgentTaskStatus.Queued && !_running.ContainsKey(t.Id))
                        .OrderByDescending(t => t.Priority).ThenBy(t => t.Created)
                        .FirstOrDefault();
                    if (next is null) break;
                    var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                    _running[next.Id] = cts;
                    Mutate(next.Id, x => { x.Status = AgentTaskStatus.Running; x.Started ??= DateTimeOffset.Now; });
                    _ = Task.Run(() => RunOneAsync(next.Id, cts));
                }
            }
        }
    }

    private async Task RunOneAsync(string id, CancellationTokenSource cts)
    {
        var task = _tasks[id];
        var ctx = new TaskRunContext(this, task, cts.Token);
        try
        {
            Log.Info("tasks", $"Task {id} started: {task.Title}");
            var outcome = await _runner!(ctx).ConfigureAwait(false);
            Mutate(id, x =>
            {
                if (x.Status == AgentTaskStatus.Cancelled) return;
                x.Status = outcome.Success ? AgentTaskStatus.Completed : AgentTaskStatus.Failed;
                x.ResultSummary = outcome.Summary;
                x.Verification = outcome.Verification;
                x.ChangedFiles = outcome.ChangedFiles.ToList();
                x.Error = outcome.Error;
                x.Finished = DateTimeOffset.Now;
            });
        }
        catch (OperationCanceledException)
        {
            Mutate(id, x =>
            {
                if (x.Status != AgentTaskStatus.Cancelled)
                {
                    x.Status = _shutdown.IsCancellationRequested ? AgentTaskStatus.Interrupted : AgentTaskStatus.Cancelled;
                    x.Error ??= "cancelled";
                }
                x.Finished = DateTimeOffset.Now;
            });
        }
        catch (Exception ex)
        {
            Log.Error("tasks", $"Task {id} crashed", ex);
            Mutate(id, x =>
            {
                x.Status = AgentTaskStatus.Failed;
                x.Error = ex.Message;
                x.Finished = DateTimeOffset.Now;
            });
        }
        finally
        {
            _running.TryRemove(id, out _);
            cts.Dispose();
            _signal.Release();
            Log.Info("tasks", $"Task {id} finished with status {_tasks[id].Status}");
        }
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    public void Dispose()
    {
        _shutdown.Cancel();
        foreach (var c in _running.Values) { try { c.Cancel(); } catch { } }
    }
}
