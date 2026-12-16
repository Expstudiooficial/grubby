using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gruby.Core.Security;
using Gruby.Core.Storage;

namespace Gruby.Core.Memory;

public sealed record MemoryItem(long Id, string Kind, string Content, string Tags, string Status, string Source,
    DateTimeOffset Created, DateTimeOffset Updated, DateTimeOffset? LastUsed, int UseCount);

public sealed record Episode(long Id, string SessionId, DateTimeOffset Started, DateTimeOffset Ended, string Title, string Summary);

public sealed record TranscriptLine(long Id, string SessionId, DateTimeOffset Time, string Role, string Text);

/// <summary>
/// Long-term (memories), episodic (episodes) and conversation history (transcript) storage.
/// Short-term and working memory live in the running session/task objects.
/// </summary>
public sealed class MemoryStore
{
    public static readonly string[] Kinds = { "preference", "fact", "person", "project", "routine", "note" };
    private readonly GrubyDatabase _db;
    public event Action? Changed;

    public MemoryStore(GrubyDatabase db) => _db = db;

    // ------------------------------------------------------------------ long-term memories

    /// <summary>Stores a memory. Refuses credentials. Returns the new id, or throws ArgumentException.</summary>
    public long Add(string kind, string content, string tags = "", string source = "conversation", bool approved = true)
    {
        content = (content ?? "").Trim();
        if (content.Length == 0) throw new ArgumentException("Memory content is empty.");
        if (content.Length > 2000) throw new ArgumentException("Memory too long (max 2000 chars). Summarize it first.");
        if (SecretRedactor.ContainsSecret(content))
            throw new ArgumentException("That looks like a password, key or token. Gruby never stores credentials in memory.");
        if (!Kinds.Contains(kind)) kind = "note";

        // de-duplicate exact repeats
        var existing = _db.Scalar("SELECT id FROM memories WHERE lower(content) = lower($c) LIMIT 1;", ("$c", content));
        if (existing is long id)
        {
            _db.Exec("UPDATE memories SET updated=$u, status=CASE WHEN $a=1 THEN 'approved' ELSE status END WHERE id=$id;",
                ("$u", GrubyDatabase.Now()), ("$a", approved ? 1 : 0), ("$id", id));
            Changed?.Invoke();
            return id;
        }
        var now = GrubyDatabase.Now();
        var newId = _db.InsertReturningId(
            "INSERT INTO memories(kind, content, tags, status, source, created, updated) VALUES ($k,$c,$t,$s,$src,$n,$n)",
            ("$k", kind), ("$c", content), ("$t", tags ?? ""), ("$s", approved ? "approved" : "pending"), ("$src", source), ("$n", now));
        Changed?.Invoke();
        return newId;
    }

    public bool Update(long id, string? content = null, string? kind = null, string? tags = null)
    {
        if (content is not null && SecretRedactor.ContainsSecret(content))
            throw new ArgumentException("Gruby never stores credentials in memory.");
        var n = _db.Exec("""
            UPDATE memories SET content=COALESCE($c, content), kind=COALESCE($k, kind), tags=COALESCE($t, tags), updated=$u WHERE id=$id;
            """, ("$c", content), ("$k", kind), ("$t", tags), ("$u", GrubyDatabase.Now()), ("$id", id));
        Changed?.Invoke();
        return n > 0;
    }

    public bool Approve(long id)
    {
        var n = _db.Exec("UPDATE memories SET status='approved', updated=$u WHERE id=$id;", ("$u", GrubyDatabase.Now()), ("$id", id));
        Changed?.Invoke();
        return n > 0;
    }

    public bool Delete(long id)
    {
        var n = _db.Exec("DELETE FROM memories WHERE id=$id;", ("$id", id));
        Changed?.Invoke();
        return n > 0;
    }

    /// <summary>Delete memories that match a query (used by the "forget" tool). Returns deleted items.</summary>
    public List<MemoryItem> Forget(string query, int max = 5)
    {
        var hits = Search(query, max, includePending: true);
        foreach (var h in hits) _db.Exec("DELETE FROM memories WHERE id=$id;", ("$id", h.Id));
        if (hits.Count > 0) Changed?.Invoke();
        return hits;
    }

    public MemoryItem? Get(long id) =>
        _db.Query("SELECT * FROM memories WHERE id=$id", Map, ("$id", id)).FirstOrDefault();

    public List<MemoryItem> All(bool includePending = true) =>
        _db.Query("SELECT * FROM memories " + (includePending ? "" : "WHERE status='approved' ") + "ORDER BY updated DESC", Map);

    public List<MemoryItem> Pending() => _db.Query("SELECT * FROM memories WHERE status='pending' ORDER BY created DESC", Map);

    public List<MemoryItem> Search(string query, int limit = 8, bool includePending = false)
    {
        var fts = ToFtsQuery(query);
        List<MemoryItem> results = new();
        if (fts.Length > 0)
        {
            results = _db.Query($"""
                SELECT m.* FROM memories_fts f JOIN memories m ON m.id = f.rowid
                WHERE memories_fts MATCH $q {(includePending ? "" : "AND m.status='approved'")}
                ORDER BY bm25(memories_fts) LIMIT $l
                """, Map, ("$q", fts), ("$l", limit));
        }
        if (results.Count == 0 && query.Trim().Length > 0)
        {
            results = _db.Query($"SELECT * FROM memories WHERE content LIKE $q {(includePending ? "" : "AND status='approved'")} ORDER BY updated DESC LIMIT $l",
                Map, ("$q", "%" + query.Trim() + "%"), ("$l", limit));
        }
        foreach (var r in results)
            _db.Exec("UPDATE memories SET last_used=$n, use_count=use_count+1 WHERE id=$id;", ("$n", GrubyDatabase.Now()), ("$id", r.Id));
        return results;
    }

    /// <summary>Compact selection for the system instruction: preferences/people/projects first, most used/recent.</summary>
    public List<MemoryItem> ForPrompt(int limit = 25) =>
        _db.Query("""
            SELECT * FROM memories WHERE status='approved'
            ORDER BY CASE kind WHEN 'preference' THEN 0 WHEN 'person' THEN 1 WHEN 'project' THEN 2 WHEN 'routine' THEN 3 ELSE 4 END,
                     use_count DESC, updated DESC
            LIMIT $l
            """, Map, ("$l", limit));

    public string ExportJson()
    {
        var root = new JsonObject
        {
            ["exported"] = DateTimeOffset.Now.ToString("o"),
            ["memories"] = new JsonArray(All().Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id, ["kind"] = m.Kind, ["content"] = m.Content, ["tags"] = m.Tags, ["status"] = m.Status,
                ["source"] = m.Source, ["created"] = m.Created.ToString("o"), ["updated"] = m.Updated.ToString("o"),
            }).ToArray()),
            ["episodes"] = new JsonArray(RecentEpisodes(10_000).Select(e => (JsonNode)new JsonObject
            {
                ["id"] = e.Id, ["started"] = e.Started.ToString("o"), ["ended"] = e.Ended.ToString("o"), ["title"] = e.Title, ["summary"] = e.Summary,
            }).ToArray()),
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public void DeleteEverything()
    {
        _db.Exec("DELETE FROM memories; DELETE FROM episodes; DELETE FROM transcript;");
        Changed?.Invoke();
    }

    private static MemoryItem Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(r.GetOrdinal("id")), r.GetString(r.GetOrdinal("kind")), r.GetString(r.GetOrdinal("content")),
        r.GetString(r.GetOrdinal("tags")), r.GetString(r.GetOrdinal("status")), r.GetString(r.GetOrdinal("source")),
        DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created"))), DateTimeOffset.Parse(r.GetString(r.GetOrdinal("updated"))),
        r.IsDBNull(r.GetOrdinal("last_used")) ? null : DateTimeOffset.Parse(r.GetString(r.GetOrdinal("last_used"))),
        r.GetInt32(r.GetOrdinal("use_count")));

    /// <summary>Turns free text into a safe FTS5 query: quoted tokens OR-ed together, prefix match on each.</summary>
    public static string ToFtsQuery(string text)
    {
        var tokens = Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}_]{2,}")
            .Select(m => m.Value)
            .Where(t => !StopWords.Contains(t))
            .Distinct()
            .Take(12)
            .ToList();
        return string.Join(" OR ", tokens.Select(t => $"\"{t}\"*"));
    }

    private static readonly HashSet<string> StopWords = new()
    {
        "the", "and", "for", "you", "your", "are", "was", "what", "who", "how", "when", "where", "is", "it", "to", "of", "in",
        "on", "my", "me", "do", "did", "does", "that", "this", "with", "about", "remember", "know",
    };

    // ------------------------------------------------------------------ episodes

    public long AddEpisode(string sessionId, DateTimeOffset started, DateTimeOffset ended, string title, string summary)
    {
        summary = SecretRedactor.Redact(summary);
        var id = _db.InsertReturningId("INSERT INTO episodes(session_id, started, ended, title, summary) VALUES ($s,$a,$b,$t,$m)",
            ("$s", sessionId), ("$a", started.ToString("o")), ("$b", ended.ToString("o")), ("$t", title), ("$m", summary));
        Changed?.Invoke();
        return id;
    }

    public List<Episode> RecentEpisodes(int limit = 3) =>
        _db.Query("SELECT * FROM episodes ORDER BY ended DESC LIMIT $l", MapEpisode, ("$l", limit));

    public List<Episode> SearchEpisodes(string query, int limit = 5)
    {
        var fts = ToFtsQuery(query);
        if (fts.Length == 0) return RecentEpisodes(limit);
        return _db.Query("""
            SELECT e.* FROM episodes_fts f JOIN episodes e ON e.id=f.rowid WHERE episodes_fts MATCH $q ORDER BY bm25(episodes_fts) LIMIT $l
            """, MapEpisode, ("$q", fts), ("$l", limit));
    }

    public bool DeleteEpisode(long id)
    {
        var n = _db.Exec("DELETE FROM episodes WHERE id=$id;", ("$id", id));
        Changed?.Invoke();
        return n > 0;
    }

    private static Episode MapEpisode(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), DateTimeOffset.Parse(r.GetString(2)), DateTimeOffset.Parse(r.GetString(3)), r.GetString(4), r.GetString(5));

    // ------------------------------------------------------------------ transcript

    public void AppendTranscript(string sessionId, string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _db.Exec("INSERT INTO transcript(session_id, ts, role, text) VALUES ($s,$t,$r,$x)",
            ("$s", sessionId), ("$t", GrubyDatabase.Now()), ("$r", role), ("$x", SecretRedactor.Redact(text)));
    }

    public List<TranscriptLine> Transcript(string sessionId) =>
        _db.Query("SELECT * FROM transcript WHERE session_id=$s ORDER BY id", MapLine, ("$s", sessionId));

    public List<TranscriptLine> RecentTranscript(int limit = 200) =>
        _db.Query("SELECT * FROM (SELECT * FROM transcript ORDER BY id DESC LIMIT $l) ORDER BY id", MapLine, ("$l", limit));

    public void ClearTranscripts() { _db.Exec("DELETE FROM transcript;"); Changed?.Invoke(); }

    private static TranscriptLine MapLine(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), DateTimeOffset.Parse(r.GetString(2)), r.GetString(3), r.GetString(4));

    /// <summary>Renders the memory block that is placed in Gruby's system instruction at session start.</summary>
    public string BuildPromptContext(int maxMemories = 25, int episodes = 3)
    {
        var sb = new StringBuilder();
        var mems = ForPrompt(maxMemories);
        if (mems.Count > 0)
        {
            sb.AppendLine("Things you remember about the user (from your authorized memory; use naturally, don't recite):");
            foreach (var m in mems) sb.Append("- [").Append(m.Kind).Append("] ").AppendLine(m.Content);
        }
        var eps = RecentEpisodes(episodes);
        if (eps.Count > 0)
        {
            sb.AppendLine("Recent conversations (most recent first):");
            foreach (var e in eps) sb.Append("- ").Append(e.Ended.LocalDateTime.ToString("ddd d MMM HH:mm")).Append(": ").AppendLine(e.Summary);
        }
        return sb.ToString();
    }
}
