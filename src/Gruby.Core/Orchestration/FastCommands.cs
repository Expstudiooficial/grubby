using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gruby.Core.Orchestration;

public enum FastKind { Stop, Media, Volume, Open }

/// <summary>A command recognised on this PC from what the user just said, done at once without waiting for the cloud
/// model. <see cref="Tool"/>/<see cref="Args"/> is the same tool call the model would make (null for Stop).
/// <see cref="Rest"/> is what followed it ("open Spotify <b>and play something</b>"), left to the model.</summary>
public sealed record FastCommand(FastKind Kind, string? Tool, JsonObject? Args, string Done, string? Rest);

/// <summary>
/// Parses short English voice commands into tool calls. Deliberately strict: the whole utterance (or the first part of
/// "X and Y") must be a command, or nothing happens and the cloud model handles it as usual. Only actions that never
/// move the cursor are allowed: open an app/site, media keys, volume, stop.
/// </summary>
public static class FastCommands
{
    // Whisper hears "Gruby" as all sorts of things.
    private static readonly HashSet<string> NameVariants = new(StringComparer.Ordinal)
    {
        "gruby", "grubby", "groupie", "groupy", "groovy", "grooby", "groobie", "grubi", "gruvy", "gruby's", "grubbies",
        "ruby", "rubi", "rooby", "booby", "gooby", "goofy", "grumpy", "gravy", "grub", "grubs", "grabby", "grovy", "grubbie",
        "grouping", "groupies", "groovie", "grubbs", "gruber",
    };
    // …and other "gr + vowel + b/p/v…" words in the name's place ("Grouping open Spotify"). Only stripped when what follows is a command.
    private static readonly Regex NameLike = new(@"^gr[aeiouy]{1,3}[bpv][a-z']{0,5}$", RegexOptions.Compiled);
    private static bool IsName(string w) => NameVariants.Contains(w) || NameLike.IsMatch(w);
    private static readonly string[] LeadingFillers =
    {
        "hey", "hi", "hello", "ok", "okay", "yo", "um", "uh", "so", "alright", "all right", "now", "and",
        "please", "can you", "could you", "would you", "will you", "can u", "just", "go ahead and", "quickly", "i want you to",
    };
    private static readonly string[] TrailingFillers =
    {
        "please", "thanks", "thank you", "now", "right now", "for me", "real quick", "quickly", "again", "already",
    };

    private static readonly HashSet<string> StopPhrases = new(StringComparer.Ordinal)
    {
        "stop", "stop it", "stop that", "stop talking", "stop stop", "be quiet", "quiet", "shut up", "cancel", "cancel that",
        "cancel it", "never mind", "nevermind", "that's enough", "thats enough", "enough", "hold on", "wait wait",
    };

    /// <summary>Common sites by spoken name (opened in the default browser).</summary>
    private static readonly Dictionary<string, (string Url, string Name)> Sites = new(StringComparer.Ordinal)
    {
        ["youtube"] = ("https://www.youtube.com", "YouTube"), ["you tube"] = ("https://www.youtube.com", "YouTube"),
        ["youtube music"] = ("https://music.youtube.com", "YouTube Music"),
        ["google"] = ("https://www.google.com", "Google"), ["gmail"] = ("https://mail.google.com", "Gmail"),
        ["google maps"] = ("https://maps.google.com", "Google Maps"), ["google drive"] = ("https://drive.google.com", "Google Drive"),
        ["netflix"] = ("https://www.netflix.com", "Netflix"), ["twitch"] = ("https://www.twitch.tv", "Twitch"),
        ["github"] = ("https://github.com", "GitHub"), ["git hub"] = ("https://github.com", "GitHub"),
        ["reddit"] = ("https://www.reddit.com", "Reddit"), ["wikipedia"] = ("https://www.wikipedia.org", "Wikipedia"),
        ["chatgpt"] = ("https://chatgpt.com", "ChatGPT"), ["chat gpt"] = ("https://chatgpt.com", "ChatGPT"),
        ["twitter"] = ("https://x.com", "X"), ["facebook"] = ("https://www.facebook.com", "Facebook"),
        ["instagram"] = ("https://www.instagram.com", "Instagram"), ["amazon"] = ("https://www.amazon.com", "Amazon"),
        ["linkedin"] = ("https://www.linkedin.com", "LinkedIn"), ["tiktok"] = ("https://www.tiktok.com", "TikTok"),
        ["tik tok"] = ("https://www.tiktok.com", "TikTok"),
    };

    /// <summary>Apps Windows knows by another name.</summary>
    private static readonly Dictionary<string, (string Action, string Target, string Name)> KnownApps = new(StringComparer.Ordinal)
    {
        ["settings"] = ("open", "ms-settings:", "Settings"), ["windows settings"] = ("open", "ms-settings:", "Settings"),
        ["calculator"] = ("launch", "calc", "Calculator"), ["task manager"] = ("launch", "taskmgr", "Task Manager"),
        ["file explorer"] = ("launch", "explorer", "File Explorer"), ["explorer"] = ("launch", "explorer", "File Explorer"),
        ["control panel"] = ("launch", "control", "Control Panel"), ["paint"] = ("launch", "mspaint", "Paint"),
        ["notepad"] = ("launch", "notepad", "Notepad"), ["note pad"] = ("launch", "notepad", "Notepad"),
    };

    /// <summary>Words that make "open …" depend on what's on screen or in the chat: the model decides those.</summary>
    private static readonly HashSet<string> ContextWords = new(StringComparer.Ordinal)
    {
        "it", "this", "that", "these", "those", "them", "a", "an", "my", "your", "our", "his", "her", "their", "new", "another",
        "some", "next", "last", "first", "second", "tab", "tabs", "window", "windows", "file", "files", "folder", "link", "page",
        "document", "doc", "email", "mail", "message", "chat", "door", "up", "one", "same", "other", "game", "project", "song",
        "video", "picture", "photo", "image", "website", "site", "app", "program", "something", "anything", "everything",
    };

    private static readonly Dictionary<string, int> NumberWords = new(StringComparer.Ordinal)
    {
        ["zero"] = 0, ["ten"] = 10, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60,
        ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90, ["hundred"] = 100, ["a hundred"] = 100, ["one hundred"] = 100,
        ["max"] = 100, ["maximum"] = 100, ["full"] = 100, ["half"] = 50,
    };

    private const string MediaNoun = @"(?:music|song|track|video|playback|spotify|youtube|audio|podcast|it|this)";

    public static FastCommand? Parse(string? transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return null;
        var sentences = SplitSentences(transcript);
        if (sentences.Count == 0) return null;
        var first = Clean(sentences[0]);
        string? restSentences = sentences.Count > 1 ? string.Join(". ", sentences.Skip(1)) : null;
        if (first.Length == 0 || first.Length > 80) return null;

        // "X and Y" / "X then Y": the first part can be done now, the rest goes to the model.
        string head = first;
        string? rest = null;
        var m = Regex.Match(first, @"^(.+?)\s+(?:and then|and|then|after that)\s+(.+)$");
        if (m.Success && Match(m.Groups[1].Value) is not null) { head = m.Groups[1].Value; rest = m.Groups[2].Value; }
        var cmd = Match(head);
        if (cmd is null) return null;
        rest = Join(rest, restSentences);
        if (cmd.Kind == FastKind.Stop && rest is not null) return null; // "stop and …" is a correction: the model handles it
        return cmd with { Rest = rest };
    }

    private static string? Join(string? a, string? b) =>
        string.IsNullOrWhiteSpace(a) ? (string.IsNullOrWhiteSpace(b) ? null : b.Trim()) : string.IsNullOrWhiteSpace(b) ? a.Trim() : a.Trim() + ". " + b.Trim();

    /// <summary>Sentences, without the immediate repeats Whisper sometimes adds ("Pause the music. Pause the music").</summary>
    internal static List<string> SplitSentences(string text)
    {
        var parts = Regex.Split(text.Trim(), @"(?<=[.!?])\s+|[!?]+$")
            .Select(s => s.Trim().TrimEnd('.', '!', '?').Trim()).Where(s => s.Length > 0).ToList();
        var outList = new List<string>();
        foreach (var p in parts)
        {
            var c = Clean(p);
            // an exact or cut-off repeat of an earlier sentence ("Pause the music. Pause the") is Whisper's echo, not new words
            if (outList.Any(o => Clean(o) is var oc && (oc == c || (c.Length >= 3 && oc.StartsWith(c, StringComparison.Ordinal))))) continue;
            outList.Add(p);
        }
        return outList;
    }

    /// <summary>Lower-case, no punctuation (dots inside words kept for "github.com"), no name or politeness around it.</summary>
    internal static string Clean(string s)
    {
        s = s.ToLowerInvariant().Replace('’', '\'').Replace(" dot com", ".com").Replace(" dot ", ".");
        s = Regex.Replace(s, @"[^\p{L}\p{N}'.%\s-]", " ");
        s = Regex.Replace(s, @"\.(?!\w)|(?<!\w)\.", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        for (bool changed = true; changed;)
        {
            changed = false;
            var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 1 && IsName(words[0])) { s = string.Join(' ', words.Skip(1)); changed = true; continue; }
            if (words.Length > 1 && IsName(words[^1])) { s = string.Join(' ', words.Take(words.Length - 1)); changed = true; continue; }
            foreach (var f in LeadingFillers)
                if (s.StartsWith(f + " ", StringComparison.Ordinal)) { s = s[(f.Length + 1)..]; changed = true; break; }
            if (changed) continue;
            foreach (var f in TrailingFillers)
                if (s.EndsWith(" " + f, StringComparison.Ordinal)) { s = s[..^(f.Length + 1)]; changed = true; break; }
        }
        return s.Trim();
    }

    private static FastCommand? Match(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return null;
        if (StopPhrases.Contains(s)) return new FastCommand(FastKind.Stop, null, null, "stopped", null);

        // ---- media
        // "play music" / "play something" may need choosing what to play: that's the model's call.
        if (Regex.IsMatch(s, $@"^(?:pause|unpause|resume)(?: (?:the|this|my))?(?: {MediaNoun})?$")
            || s is "play" or "continue playing" or "keep playing" or "resume playing")
            return Sys("play_pause", s.StartsWith("pause", StringComparison.Ordinal) ? "paused the media" : "pressed play");
        if (Regex.IsMatch(s, $@"^stop (?:the |this |my )?(?:music|song|track|video|playback|spotify|podcast)$"))
            return Sys("play_pause", "paused the media");
        if (Regex.IsMatch(s, @"^(?:next|skip|play the next|go to the next|skip to the next)(?: (?:the|this))?(?: (?:song|track|one|video|it))?$"))
            return Sys("next_track", "skipped to the next track");
        if (Regex.IsMatch(s, @"^(?:previous|play the previous|go to the previous)(?: (?:song|track|one|video))?$")
            || Regex.IsMatch(s, @"^(?:last|go back(?: a| one)?|back)(?: (?:song|track))$"))
            return Sys("previous_track", "went back a track");

        // ---- volume
        if (Regex.IsMatch(s, @"^(?:volume up|turn (?:it|the volume|the music|the sound) up|turn up (?:the )?(?:volume|music|sound)|louder|make it louder|raise (?:the )?volume|increase (?:the )?volume|crank it up|pump it up)$"))
            return Sys("volume_up", "turned the volume up");
        if (Regex.IsMatch(s, @"^(?:volume down|turn (?:it|the volume|the music|the sound) down|turn down (?:the )?(?:volume|music|sound)|quieter|make it quieter|lower (?:the )?volume|decrease (?:the )?volume|softer)$"))
            return Sys("volume_down", "turned the volume down");
        if (Regex.IsMatch(s, @"^mute(?: (?:it|the sound|the volume|the audio|the music|the pc|the computer|everything|sound|audio))?$"))
            return Sys("mute", "muted the sound");
        if (Regex.IsMatch(s, @"^unmute(?: (?:it|the sound|the volume|the audio|the music|the pc|the computer|sound|audio))?$"))
            return Sys("unmute", "unmuted the sound");
        var vol = Regex.Match(s, @"^(?:(?:set|turn|put|change) (?:the )?)?volume (?:to |at )?(.+?)(?: ?percent| ?%)?$");
        if (!vol.Success) vol = Regex.Match(s, @"^(?:set|turn|put|change) (?:the volume|it) (?:to|at) (.+?)(?: ?percent| ?%)?$");
        if (vol.Success && Level(vol.Groups[1].Value) is { } level)
        {
            var a = new JsonObject { ["action"] = "volume", ["level"] = level };
            return new FastCommand(FastKind.Volume, "system", a, $"set the volume to {level}%", null);
        }

        // ---- open an app or site
        var open = Regex.Match(s, @"^(?:open up|open|opens|launch|launches|fire up|go to|bring up)\s+(.+)$");
        if (open.Success) return OpenTarget(open.Groups[1].Value, goTo: s.StartsWith("go to", StringComparison.Ordinal));
        return null;
    }

    private static FastCommand Sys(string action, string done)
    {
        var kind = action.StartsWith("volume", StringComparison.Ordinal) || action is "mute" or "unmute" ? FastKind.Volume : FastKind.Media;
        return new FastCommand(kind, "system", new JsonObject { ["action"] = action }, done, null);
    }

    private static int? Level(string t)
    {
        t = t.Trim();
        if (int.TryParse(t, out var n)) return n is >= 0 and <= 100 ? n : null;
        if (NumberWords.TryGetValue(t, out var w)) return w;
        var two = Regex.Match(t, @"^(twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)[ -](one|two|three|four|five|six|seven|eight|nine)$");
        if (two.Success)
        {
            int ones = Array.IndexOf(new[] { "", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine" }, two.Groups[2].Value);
            return NumberWords[two.Groups[1].Value] + ones;
        }
        return null;
    }

    private static FastCommand? OpenTarget(string target, bool goTo)
    {
        target = target.Trim();
        if (target.StartsWith("the ", StringComparison.Ordinal)) target = target[4..];
        if (target.Length is 0 or > 40) return null;
        if (Sites.TryGetValue(target, out var site))
            return new FastCommand(FastKind.Open, "app", new JsonObject { ["action"] = "open", ["name"] = site.Url }, "opened " + site.Name, null);
        if (Regex.IsMatch(target, @"^[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z]{2,}$")) // "github.com"
            return new FastCommand(FastKind.Open, "app", new JsonObject { ["action"] = "open", ["name"] = "https://" + target }, "opened " + target, null);
        if (goTo) return null; // "go to the settings page" etc. depends on the screen
        if (KnownApps.TryGetValue(target, out var known))
            return new FastCommand(FastKind.Open, "app", new JsonObject { ["action"] = known.Action, ["name"] = known.Target }, "opened " + known.Name, null);
        var words = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 3 || words.Any(ContextWords.Contains)) return null;
        if (!Regex.IsMatch(target, @"^[\p{L}\p{N}][\p{L}\p{N}' +-]*$")) return null;
        if (target.Contains('\'')) return null; // "open spotify's settings" etc.
        var name = string.Join(' ', words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return new FastCommand(FastKind.Open, "app", new JsonObject { ["action"] = "launch", ["name"] = name }, "opened " + name, null);
    }

    // ===================================================================== matching the model's own call

    /// <summary>A short key for "what this tool call does", so the model's call can be matched to the one already done
    /// here: app launch/open by target (case, .exe, https://www. and trailing slashes ignored), system by action
    /// (play_pause/next/previous/volume/mute), media keys pressed through the keyboard tool count as the same.</summary>
    public static string? EffectKey(string tool, JsonObject? args)
    {
        var action = args?["action"]?.ToString() ?? "";
        switch (tool)
        {
            case "app" when action is "launch" or "open":
                var n = args?["name"]?.ToString();
                return string.IsNullOrWhiteSpace(n) ? null : "app:" + Target(n);
            case "system" when action is "play_pause" or "next_track" or "previous_track" or "stop_media" or "volume_up" or "volume_down" or "mute" or "unmute" or "volume":
                return "system:" + (action == "stop_media" ? "play_pause" : action is "volume" ? "volume" : action);
            case "keyboard":
                var key = (args?["key"] ?? args?["keys"] ?? args?["text"])?.ToString()?.ToLowerInvariant().Replace("_", "").Replace(" ", "") ?? "";
                return key switch
                {
                    "playpause" or "mediaplaypause" or "mediaplay" or "mediapause" => "system:play_pause",
                    "nexttrack" or "medianexttrack" or "medianext" => "system:next_track",
                    "prevtrack" or "previoustrack" or "mediaprevtrack" or "mediaprevioustrack" or "mediaprev" => "system:previous_track",
                    "volumeup" => "system:volume_up",
                    "volumedown" => "system:volume_down",
                    "volumemute" => "system:mute",
                    _ => null,
                };
            default:
                return null;
        }
    }

    internal static string Target(string name)
    {
        var t = name.Trim().ToLowerInvariant();
        t = Regex.Replace(t, @"^https?://", "");
        t = Regex.Replace(t, @"^www\.", "");
        t = t.TrimEnd('/');
        if (t.EndsWith(".exe", StringComparison.Ordinal)) t = t[..^4];
        t = Regex.Replace(t, @"\.(com|org|net|tv|io)$", "");
        if (t.EndsWith(':')) t = t[..^1];                    // "spotify:" → "spotify"
        t = Regex.Replace(t, @"[\s_-]+", "");
        return t switch { "mail.google" => "gmail", "x" => "twitter", "calc" => "calculator", "mssettings" => "settings", _ => t };
    }
}

/// <summary>What the fast path already did, so the model's matching call (made a moment later for the same words) returns
/// "already done" instead of doing it twice: play/pause twice would undo it, opening twice opens two windows. Works in
/// both orders: a model call that arrives while the local one is still running waits for it, and a local command the
/// model already carried out is skipped.</summary>
public sealed class FastLedger
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(20);
    private sealed class Entry
    {
        public DateTimeOffset At;
        public string Done = "";
        public bool Taken;
        public readonly TaskCompletionSource<JsonObject?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly Dictionary<string, Entry> _local = new();
    private readonly Dictionary<string, DateTimeOffset> _byModel = new();
    private readonly Func<DateTimeOffset> _now;

    public FastLedger(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.Now);

    /// <summary>Claim an action before doing it locally. False when the model already did the same thing just now.</summary>
    public bool TryBegin(string tool, JsonObject? args, string done)
    {
        if (FastCommands.EffectKey(tool, args) is not { } key) return true;
        lock (_local)
        {
            Prune();
            if (_byModel.TryGetValue(key, out var t) && _now() - t < Window) return false;
            _local[key] = new Entry { At = _now(), Done = done };
            return true;
        }
    }

    /// <summary>The local action finished: its result, or null when it failed (then the model's own call runs normally).</summary>
    public void Complete(string tool, JsonObject? args, JsonObject? result)
    {
        if (FastCommands.EffectKey(tool, args) is not { } key) return;
        Entry? e;
        lock (_local)
        {
            _local.TryGetValue(key, out e);
            if (result is null && e is not null) _local.Remove(key);
        }
        e?.Result.TrySetResult(result);
    }

    /// <summary>The model's call matches a local action from the last <see cref="Window"/>: consume it (one match per
    /// local action, so a later "skip again" really skips again) and return the answer for the model. Null: run it.</summary>
    public async Task<JsonObject?> TakeMatchAsync(string tool, JsonObject? args)
    {
        if (FastCommands.EffectKey(tool, args) is not { } key) return null;
        Entry? e;
        lock (_local)
        {
            Prune();
            if (!_local.TryGetValue(key, out e) || e.Taken) { _byModel[key] = _now(); return null; }
            e.Taken = true; // the entry stays until its result is in, so Complete can still find it
        }
        JsonObject? result;
        try { result = await e.Result.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
        catch (TimeoutException) { result = null; }
        lock (_local)
        {
            if (_local.TryGetValue(key, out var cur) && ReferenceEquals(cur, e)) _local.Remove(key);
            if (result is null) _byModel[key] = _now();
        }
        if (result is null) return null;
        var r = (JsonObject)result.DeepClone();
        r["done_locally"] = true;
        r["note"] = $"Already done a moment ago on this PC ({e.Done}) from what the user said; it was NOT done again. " +
                    "Just confirm it in a few words and carry on with anything else they asked.";
        return r;
    }

    private void Prune()
    {
        foreach (var k in _local.Where(kv => _now() - kv.Value.At > Window).Select(kv => kv.Key).ToList()) _local.Remove(k);
        foreach (var k in _byModel.Where(kv => _now() - kv.Value > Window).Select(kv => kv.Key).ToList()) _byModel.Remove(k);
    }
}
