using System.Text.Json.Nodes;
using Gruby.Core.Audio;
using Gruby.Core.Automation;
using Auto = Gruby.Core.Automation.Automation;
using Gruby.Core.Gemini;
using Gruby.Core.Platform;
using Gruby.Core.Tools.BuiltIn;
using Gruby.Core.Orchestration;

namespace Gruby.Core.Tests;

public class AutomationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 2, 8, 0, 0, TimeSpan.Zero); // a Monday

    private static (AutomationManager m, List<Auto> fired, Func<DateTimeOffset> clock, Action<TimeSpan> advance) New()
    {
        var now = T0;
        var m = new AutomationManager(null, () => now);
        var fired = new List<Auto>();
        m.Fired += a => fired.Add(a);
        return (m, fired, () => now, d => now += d);
    }

    private static Auto Make(string json, DateTimeOffset now) => AutomationTools.Build(JsonNode.Parse(json)!.AsObject(), now, "test");

    [Fact]
    public void In_minutes_fires_once_then_turns_off()
    {
        var (m, fired, clock, advance) = New();
        var a = m.Add(Make("""{"trigger":"in_minutes","minutes":20,"do":"say","text":"stretch"}""", clock()));
        advance(TimeSpan.FromMinutes(10)); m.Tick();
        Assert.Empty(fired);
        advance(TimeSpan.FromMinutes(11)); m.Tick(); m.Tick();
        Assert.Single(fired);
        Assert.Equal("stretch", fired[0].Action.Text);
        Assert.False(m.Get(a.Id)!.Enabled);
    }

    [Fact]
    public void Every_fires_on_each_interval()
    {
        var (m, fired, clock, advance) = New();
        m.Add(Make("""{"trigger":"every","minutes":30,"do":"say","text":"water"}""", clock()));
        for (int i = 0; i < 12; i++) { advance(TimeSpan.FromMinutes(10)); m.Tick(); } // 2 hours
        Assert.Equal(4, fired.Count);
    }

    [Fact]
    public void Daily_fires_once_a_day_on_the_chosen_days_and_never_hours_late()
    {
        var (m, fired, clock, advance) = New();
        m.Add(Make("""{"trigger":"daily","time_of_day":"09:00","days":"weekdays","do":"say","text":"standup"}""", clock()));
        advance(TimeSpan.FromMinutes(59)); m.Tick();              // Mon 08:59
        Assert.Empty(fired);
        advance(TimeSpan.FromMinutes(2)); m.Tick(); m.Tick();     // Mon 09:01
        Assert.Single(fired);
        advance(TimeSpan.FromDays(1)); m.Tick();                  // Tue 09:01
        Assert.Equal(2, fired.Count);
        advance(TimeSpan.FromDays(4)); m.Tick();                  // Sat 09:01: weekend
        Assert.Equal(2, fired.Count);
        advance(TimeSpan.FromDays(2) + TimeSpan.FromHours(5)); m.Tick(); // Mon 14:01: the PC was off at 9
        Assert.Equal(2, fired.Count);
    }

    [Fact]
    public void Window_opened_matches_the_foreground_window_with_a_cooldown()
    {
        var (m, fired, clock, advance) = New();
        var fg = "Desktop | explorer";
        m.Foreground = () => fg;
        m.Add(Make("""{"trigger":"window_opened","match":"spotify","do":"say","text":"vibes"}""", clock()));
        m.Tick();
        Assert.Empty(fired);
        fg = "Spotify Premium | Spotify"; m.Tick();
        Assert.Single(fired);
        fg = "Desktop | explorer"; m.Tick();
        fg = "Spotify Premium | Spotify"; m.Tick();                // back again within the cooldown
        Assert.Single(fired);
        advance(TimeSpan.FromMinutes(11));
        fg = "Desktop | explorer"; m.Tick();
        fg = "Spotify Premium | Spotify"; m.Tick();
        Assert.Equal(2, fired.Count);
    }

    [Fact]
    public void Idle_and_return_fire_on_crossing()
    {
        var (m, fired, clock, _) = New();
        var idle = TimeSpan.Zero;
        m.UserIdle = () => idle;
        m.Add(Make("""{"trigger":"idle","idle_minutes":10,"do":"say","text":"idle"}""", clock()));
        m.Add(Make("""{"trigger":"return","idle_minutes":10,"do":"say","text":"welcome back"}""", clock()));
        foreach (var min in new[] { 1, 5, 9, 11, 15, 20 }) { idle = TimeSpan.FromMinutes(min); m.Tick(); }
        Assert.Equal(new[] { "idle" }, fired.Select(f => f.Action.Text));
        idle = TimeSpan.FromSeconds(1); m.Tick();
        Assert.Equal(new[] { "idle", "welcome back" }, fired.Select(f => f.Action.Text));
    }

    [Fact]
    public void Startup_triggers_fire_only_for_their_event()
    {
        var (m, fired, clock, _) = New();
        m.Add(Make("""{"trigger":"windows_startup","do":"say","text":"win"}""", clock()));
        m.Add(Make("""{"trigger":"gruby_start","do":"say","text":"gruby"}""", clock()));
        m.Add(Make("""{"trigger":"app_opened","do":"say","text":"app"}""", clock()));
        m.OnGrubyStarted(windowsStartup: false);
        Assert.Equal(new[] { "gruby" }, fired.Select(f => f.Action.Text));
        fired.Clear();
        m.OnGrubyStarted(windowsStartup: true);
        Assert.Contains("win", fired.Select(f => f.Action.Text));
        fired.Clear();
        m.OnAppOpened();
        Assert.Equal(new[] { "app" }, fired.Select(f => f.Action.Text));
    }

    [Fact]
    public void Automations_persist_and_bad_ones_are_rejected()
    {
        var file = Path.Combine(Path.GetTempPath(), "gruby-auto-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var m = new AutomationManager(file);
            m.Add(Make("""{"trigger":"daily","time_of_day":"07:30","do":"subagent","text":"summarize my inbox"}""", DateTimeOffset.Now));
            var again = new AutomationManager(file);
            var a = Assert.Single(again.List());
            Assert.Equal(AutomationActionKind.Subagent, a.Action.Kind);
            Assert.Equal("07:30", a.Trigger.TimeOfDay);

            Assert.ThrowsAny<Exception>(() => Make("""{"trigger":"every","minutes":0,"do":"say","text":"x"}""", DateTimeOffset.Now));
            Assert.ThrowsAny<Exception>(() => Make("""{"trigger":"daily","time_of_day":"25:99","do":"say","text":"x"}""", DateTimeOffset.Now));
            Assert.ThrowsAny<Exception>(() => Make("""{"trigger":"window_opened","do":"say","text":"x"}""", DateTimeOffset.Now));
        }
        finally { try { File.Delete(file); } catch { } }
    }

    [Fact]
    public void ParseWhen_and_ParseDays()
    {
        var now = new DateTimeOffset(2026, 3, 2, 20, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 21, 15, 0, TimeSpan.Zero), AutomationTools.ParseWhen("21:15", now));
        Assert.Equal(new DateTimeOffset(2026, 3, 3, 7, 0, 0, TimeSpan.Zero), AutomationTools.ParseWhen("07:00", now)); // tomorrow
        Assert.Equal(5, AutomationTools.ParseDays("weekdays").Count);
        Assert.Equal(new[] { DayOfWeek.Saturday, DayOfWeek.Sunday }, AutomationTools.ParseDays("weekend").OrderBy(d => d == DayOfWeek.Sunday));
        Assert.Empty(AutomationTools.ParseDays(""));
    }
}

public class PowerToolsTests
{
    [Theory]
    [InlineData("2+3*4", 14)]
    [InlineData("(2+3)*4", 20)]
    [InlineData("2^3^2", 512)]
    [InlineData("-3^2", -9)]
    [InlineData("sqrt(144) + abs(-2)", 14)]
    [InlineData("15% * 200", 30)]
    [InlineData("max(3, 9, 4) - min(2, 5)", 7)]
    [InlineData("sin(90)", 1)]
    [InlineData("round(pi*100)/100", 3.14)]
    public void Calculator_evaluates(string expr, double expected) => Assert.Equal(expected, Calculator.Evaluate(expr), 6);

    [Theory]
    [InlineData("2+")]
    [InlineData("foo(3)")]
    [InlineData("1/0")]
    [InlineData("System.IO.File.Delete(\"x\")")]
    public void Calculator_rejects_garbage(string expr) => Assert.ThrowsAny<Exception>(() => Calculator.Evaluate(expr));

    [Theory]
    [InlineData(10, "km", "mi", 6.21371)]
    [InlineData(100, "c", "f", 212)]
    [InlineData(32, "f", "c", 0)]
    [InlineData(1, "gb", "mb", 1024)]
    [InlineData(2, "h", "min", 120)]
    [InlineData(1, "kg", "lb", 2.20462)]
    public void Units_convert(double v, string from, string to, double expected) => Assert.Equal(expected, Units.Convert(v, from, to), 3);

    [Fact]
    public void Units_refuse_mixed_dimensions() => Assert.ThrowsAny<Exception>(() => Units.Convert(1, "kg", "km"));

    [Fact]
    public void Text_ops_and_passwords()
    {
        Assert.Equal("Hello World", PowerTools.TextOp("title", "hello world"));
        Assert.Equal("a\nb", PowerTools.TextOp("sort_lines", "b\r\na"));
        Assert.Equal("my-cool-post", PowerTools.TextOp("slug", "My Cool Post!"));
        Assert.Equal("hi", PowerTools.TextOp("unbase64", PowerTools.TextOp("base64", "hi")));
        var p1 = PowerTools.Password(20);
        Assert.Equal(20, p1.Length);
        Assert.NotEqual(p1, PowerTools.Password(20));
    }

    [Fact]
    public void Notes_and_todos_round_trip()
    {
        var file = Path.Combine(Path.GetTempPath(), "gruby-notes-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            JsonObject A(string json) => JsonNode.Parse(json)!.AsObject();
            Assert.True(PowerTools.Notes(file, A("""{"action":"add","text":"buy milk"}""")).Ok);
            Assert.Contains("buy milk", PowerTools.Notes(file, A("""{"action":"list"}""")).Data.ToJsonString());
            var added = PowerTools.Notes(file, A("""{"action":"todo_add","text":"ship gruby"}"""));
            int id = added.Data["id"]!.GetValue<int>();
            Assert.True(PowerTools.Notes(file, A($$"""{"action":"todo_done","id":{{id}}}""")).Ok);
            Assert.Contains("✓", PowerTools.Notes(file, A("""{"action":"todos"}""")).Data.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Assert.False(PowerTools.Notes(file, A("""{"action":"add","text":""}""")).Ok);
        }
        finally { try { File.Delete(file); } catch { } }
    }
}

public class SubagentTests
{
    private static ModelInfo M(string id, string method = "generateContent") => new("models/" + id, id, "1", new[] { method }, 1, 1);

    [Fact]
    public void Subagent_model_matches_what_the_key_lists()
    {
        var models = new[]
        {
            M("test-2.0-flash-lite"), M("test-3.0-flash-lite"), M("test-3.0-hydrogen-preview"), M("test-3.0-hydrogen"),
            M("test-3.0-flash-live", "bidiGenerateContent"), M("test-3.0-flash-tts"), M("text-embedding-9", "embedContent"),
        };
        var cands = ModelCatalog.WorkerCandidates(models);
        Assert.DoesNotContain(cands, c => c.Contains("tts") || c.Contains("live") || c.Contains("embedding"));
        Assert.Equal("test-3.0-hydrogen", ModelCatalog.Match(models, "hydrogen"));     // stable preferred over preview
        Assert.Equal("test-3.0-hydrogen-preview", ModelCatalog.Match(models, "test-3.0-hydrogen-preview"));
        Assert.Equal("test-2.0-flash-lite", ModelCatalog.Match(models, "models/test-2.0-flash-lite"));
        Assert.Null(ModelCatalog.Match(models, "helium"));
    }

    [Fact]
    public void Subagent_context_carries_the_working_note_and_the_chat()
    {
        var ctx = TaskTools.BuildContext("User wants dark theme; repo is in D:\\app", "use npm", "You: make it dark\nGruby: on it");
        Assert.NotNull(ctx);
        Assert.Contains("dark theme", ctx);
        Assert.Contains("use npm", ctx);
        Assert.Contains("make it dark", ctx);
        Assert.True(TaskTools.BuildContext(null, null, new string('x', 50_000))!.Length <= 8_200);
        Assert.Null(TaskTools.BuildContext(null, null, null));
    }
}

public class AimAndWakeLearningTests
{
    [Fact]
    public void Text_target_prefers_exact_pressable_controls()
    {
        double exactButton = TextTarget.Score("Sign in", "sign in", pressable: true, area: 120 * 32);
        double exactText = TextTarget.Score("Sign in", "sign in", pressable: false, area: 120 * 32);
        double paragraph = TextTarget.Score("To keep going, sign in with your account or create a new one today.", "sign in", pressable: false, area: 600 * 60);
        double prefix = TextTarget.Score("Sign in with Google", "sign in", pressable: true, area: 200 * 40);
        Assert.True(exactButton > exactText);
        Assert.True(exactButton > prefix);
        Assert.True(prefix > paragraph);
        Assert.True(TextTarget.Score("Play", "play button", true, 40 * 40) > 0);
        Assert.Equal(0, TextTarget.Score("Settings", "sign in", true, 100));
        Assert.Equal(0, TextTarget.Score(null, "x", true, 100));
    }

    private static byte[] Glide(double f0, double f1, double seconds, double gain = 0.3, int seed = 1, double padSeconds = 0.25)
    {
        var rnd = new Random(seed);
        int pad = (int)(16000 * padSeconds), n = (int)(16000 * seconds);
        var pcm = new byte[(pad * 2 + n) * 2];
        double phase = 0;
        for (int i = 0; i < pad * 2 + n; i++)
        {
            double v = (rnd.NextDouble() - 0.5) * 0.004;
            int j = i - pad;
            if (j >= 0 && j < n)
            {
                double t = (double)j / n, f = f0 + (f1 - f0) * t;
                phase += 2 * Math.PI * f / 16000;
                double env = Math.Sin(Math.PI * t) * (0.6 + 0.4 * Math.Abs(Math.Sin(Math.PI * 2 * t)));
                v += gain * env * (Math.Sin(phase) + 0.5 * Math.Sin(2 * phase) + 0.25 * Math.Sin(3 * phase));
            }
            short s = (short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)s; pcm[i * 2 + 1] = (byte)(s >> 8);
        }
        return pcm;
    }

    private static int Stream(TemplateWakeWordDetector d, byte[] audio)
    {
        int hits = 0;
        void H(double _) => hits++;
        d.WakeWordDetected += H;
        d.Start();
        for (int i = 0; i + 640 <= audio.Length; i += 640) d.Feed(audio[i..(i + 640)]);
        d.WakeWordDetected -= H;
        return hits;
    }

    [Fact]
    public void Reported_false_wake_is_learned_persisted_and_cleared_on_retrain()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gruby-wake-neg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var samples = new[] { Glide(200, 420, 0.60, seed: 1), Glide(205, 410, 0.65, seed: 2), Glide(195, 430, 0.58, seed: 3) };
            var d = new TemplateWakeWordDetector(dir) { Sensitivity = 0.8 };
            Assert.True(d.Train(samples).ok);
            // a sound close enough to wake him (stands in for a TV voice that keeps triggering)
            var lookalike = Glide(210, 400, 0.62, gain: 0.2, seed: 9, padSeconds: 1.0);
            Assert.True(Stream(d, lookalike) >= 1);
            d.ReportFalseWake();
            Assert.Equal(1, d.NegativeCount);
            d.ResetBaseline();
            Assert.Equal(0, Stream(d, lookalike));                   // same sound again: ignored now

            var reloaded = new TemplateWakeWordDetector(dir) { Sensitivity = 0.8 };
            Assert.Equal(1, reloaded.NegativeCount);
            Assert.True(reloaded.Train(samples).ok);
            Assert.Equal(0, reloaded.NegativeCount);
            Assert.False(File.Exists(Path.Combine(dir, "negatives.json")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Composite_forwards_false_wake_reports()
    {
        var a = new FakeWake(); var b = new FakeWake();
        IWakeWordDetector c = new CompositeWakeWordDetector(a, b);
        c.ReportFalseWake();
        Assert.Equal(1, a.Reports); Assert.Equal(1, b.Reports);
    }

    private sealed class FakeWake : IWakeWordDetector
    {
        public int Reports;
        public event Action<double>? WakeWordDetected { add { } remove { } }
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public double Sensitivity { get; set; }
        public void Start() { }
        public void Stop() { }
        public void Feed(byte[] pcm16k) { }
        public void ReportFalseWake() => Reports++;
        public void Dispose() { }
    }
}

public class CalculatorExtraTests
{
    [Theory]
    [InlineData("2^-1", 0.5)]
    [InlineData("3,5*2", 7)]
    [InlineData("10 - -2", 12)]
    [InlineData("2*-3", -6)]
    public void More_cases(string expr, double expected) => Assert.Equal(expected, Gruby.Core.Tools.BuiltIn.Calculator.Evaluate(expr), 6);
}

public class ThinkToolTests
{
    private static Gruby.Core.Gemini.ModelInfo M(string id, string method = "generateContent") => new("models/" + id, id, "1", new[] { method }, 1, 1);

    [Fact]
    public void Smart_model_is_the_newest_stable_flash_not_lite_not_pro()
    {
        var models = new[] { M("gemini-3.0-flash"), M("gemini-3.5-flash-lite"), M("gemini-3.5-flash"), M("gemini-3.5-flash-preview-09"),
                             M("gemini-3.5-pro"), M("gemini-4-live", "bidiGenerateContent"), M("gemini-3.5-flash-tts") };
        Assert.Equal("gemini-3.5-flash", Gruby.Core.Gemini.ModelCatalog.PickSmart(models));
        Assert.Equal("gemini-3.5-flash-lite", Gruby.Core.Gemini.ModelCatalog.PickSmart(new[] { M("gemini-3.5-flash-lite") }));
        Assert.Null(Gruby.Core.Gemini.ModelCatalog.PickSmart(Array.Empty<Gruby.Core.Gemini.ModelInfo>()));
    }

    [Fact]
    public void Think_request_carries_question_context_and_chat()
    {
        var req = ThinkTool.BuildRequest("Is 1013 prime?", "user is doing homework", "You: help me with math");
        var text = req.ToJsonString();
        Assert.Contains("1013", text);
        Assert.Contains("homework", text);
        Assert.Contains("help me with math", text);
        Assert.Contains("reasoning engine", req["systemInstruction"]!.ToJsonString());
        Assert.True(ThinkTool.BuildRequest("q", new string('x', 100_000), null).ToJsonString().Length < 20_000);
    }
}

public class HandsOnTests
{
    [Fact]
    public void Glide_path_ends_on_target_and_moves_forward()
    {
        var path = HandsOnInput.Path((100, 100), (900, 500), 30);
        Assert.Equal(30, path.Count);
        Assert.Equal((900, 500), path[^1]);
        for (int i = 1; i < path.Count; i++) Assert.True(path[i].x >= path[i - 1].x - 2, "no going backwards");
        Assert.All(path, p => Assert.InRange(p.x, 40, 960));
    }

    [Fact]
    public void Hands_on_mode_changes_the_instructions_only_when_on()
    {
        var s = new Gruby.Core.Config.GrubySettings { AllowDesktopControl = true };
        Assert.DoesNotContain("HANDS-ON", Gruby.Core.Persona.GrubyPersona.BuildSystemInstruction(s, "", null, DateTimeOffset.Now));
        s.HandsOn = true;
        Assert.Contains("HANDS-ON", Gruby.Core.Persona.GrubyPersona.BuildSystemInstruction(s, "", null, DateTimeOffset.Now));
    }

    [Fact]
    public void Persona_has_no_subagents_and_teaches_numbered_marks()
    {
        var text = Gruby.Core.Persona.GrubyPersona.BuildSystemInstruction(new Gruby.Core.Config.GrubySettings(), "", null, DateTimeOffset.Now);
        Assert.DoesNotContain("delegate_task", text);
        Assert.DoesNotContain("subagent", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("update_task", text);
        Assert.Contains("mouse(mark=N)", text);
    }
}

public class WorkTogetherTests
{
    private sealed class FakeInput : IInputController
    {
        public (int x, int y) Pos = (0, 0);
        public List<(int, int)> Moves = new();
        public List<string> Typed = new();
        public int Clicks;
        public void MoveMouse(int x, int y) { Pos = (x, y); lock (Moves) Moves.Add((x, y)); }
        public void Click(int x, int y, MouseButton button, int clicks) { Pos = (x, y); Clicks++; }
        public void MouseDown(MouseButton button) { }
        public void MouseUp(MouseButton button) { }
        public void Drag(int fromX, int fromY, int toX, int toY, MouseButton button, int durationMs) { }
        public void Scroll(int x, int y, int deltaClicks, bool horizontal) { }
        public void TypeText(string text) { lock (Typed) Typed.Add(text); }
        public void PressKeys(string combo, int repeat = 1) { }
        public void PasteText(string text) { }
        public (int x, int y) CursorPosition() => Pos;
        public void KeyDown(string combo) { }
        public void KeyUp(string combo) { }
        public void ReleaseAll() { }
    }

    [Fact]
    public async Task Moving_your_mouse_never_blocks_gruby_and_only_pauses_real_input_in_progress()
    {
        var lease = new Gruby.Core.Desktop.DesktopLease();
        int paused = 0;
        lease.SuspendedByUser += () => paused++;
        await lease.AcquireAsync("live", TimeSpan.FromSeconds(1), CancellationToken.None, respectUser: false);
        lease.OnUserInput();                                   // the user moves their mouse between Gruby's actions
        Assert.Equal(0, paused);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await lease.AcquireAsync("live", TimeSpan.FromSeconds(1), CancellationToken.None, respectUser: false);
        Assert.True(sw.ElapsedMilliseconds < 500, "cooperative acquire must not wait for the user");
        lease.BeginRealInput();
        lease.OnUserInput();                                   // ...or while Gruby is mid-click
        lease.EndRealInput();
        Assert.Equal(1, paused);
    }

    [Fact]
    public void Hands_on_glide_lets_the_user_have_the_mouse_then_finishes()
    {
        var input = new FakeInput { Pos = (0, 0) };
        int calls = 0;
        bool Busy() { calls++; return calls is > 3 and < 12; } // the user grabs the mouse briefly mid-glide
        HandsOnInput.GlideAndClick(input, 800, 400, MouseButton.Left, 1, CancellationToken.None, Busy);
        Assert.Equal((800, 400), input.Pos);
        Assert.Equal(1, input.Clicks);
    }

    [Fact]
    public void Hands_on_typing_waits_while_the_user_types()
    {
        var input = new FakeInput();
        int calls = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        HandsOnInput.Type(input, "hi there", CancellationToken.None, () => ++calls < 5);
        Assert.Equal("hi there", string.Concat(input.Typed));
        Assert.True(sw.ElapsedMilliseconds >= 400, "should have waited for the user to stop");
    }

    [Fact]
    public void Ambient_nudge_lists_what_he_already_said()
    {
        Assert.Equal("", ScreenWatcherNote(Array.Empty<string>()));
        var note = ScreenWatcherNote(new[] { "nice tabs, hoarder", "still on reddit?" });
        Assert.Contains("nice tabs, hoarder", note);
        Assert.Contains("don't repeat", note);
    }

    private static string ScreenWatcherNote(IReadOnlyList<string> r) => Gruby.Core.Orchestration.ScreenWatcher.RecentNote(r);

    [Fact]
    public void Duplicate_detection_key_depends_on_arguments()
    {
        var a = Gruby.Core.Orchestration.GrubyBrain.CallKey("keyboard", JsonNode.Parse("""{"action":"type","text":"hello"}""")!.AsObject());
        var b = Gruby.Core.Orchestration.GrubyBrain.CallKey("keyboard", JsonNode.Parse("""{"action":"type","text":"hello"}""")!.AsObject());
        var c = Gruby.Core.Orchestration.GrubyBrain.CallKey("keyboard", JsonNode.Parse("""{"action":"type","text":"bye"}""")!.AsObject());
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }
}

public class ScreenVideoPolicyTests
{
    [Fact]
    public void Cadence_per_detail_level()
    {
        var (s, send) = Gruby.Core.Orchestration.VideoPolicy.Cadence(Gruby.Core.Config.ScreenVideoDetail.Max, false, 2);
        Assert.Equal(TimeSpan.FromSeconds(1), send);
        (s, send) = Gruby.Core.Orchestration.VideoPolicy.Cadence(Gruby.Core.Config.ScreenVideoDetail.Balanced, true, 2);
        Assert.Equal(TimeSpan.FromSeconds(1), send);
        (s, send) = Gruby.Core.Orchestration.VideoPolicy.Cadence(Gruby.Core.Config.ScreenVideoDetail.Balanced, false, 2);
        Assert.Equal(TimeSpan.FromSeconds(3), send);
        Assert.Equal(TimeSpan.FromSeconds(1), s); // still keeps a 1 fps local replay for when you start talking
        (s, send) = Gruby.Core.Orchestration.VideoPolicy.Cadence(Gruby.Core.Config.ScreenVideoDetail.Saver, true, 2);
        Assert.Equal(TimeSpan.FromSeconds(2), send);
    }

    [Fact]
    public void PreRoll_replays_recent_unsent_frames_oldest_first()
    {
        var now = DateTimeOffset.Now;
        var frames = new List<(DateTimeOffset, bool)>
        {
            (now.AddSeconds(-9.5), false), // too old
            (now.AddSeconds(-7), false), (now.AddSeconds(-6), true), (now.AddSeconds(-5), false),
            (now.AddSeconds(-4), false), (now.AddSeconds(-2), false), (now.AddSeconds(-1), false),
        };
        var pick = Gruby.Core.Orchestration.VideoPolicy.PreRoll(frames, now);
        Assert.Equal(new[] { 3, 4, 5, 6 }, pick); // newest 4 unsent within 8 s, in time order
        Assert.Empty(Gruby.Core.Orchestration.VideoPolicy.PreRoll(new List<(DateTimeOffset, bool)>(), now));
    }
}

public class WakeNoiseTests
{
    private static byte[] Noise(double seconds, int seed, Func<int, double> gainAt)
    {
        var rnd = new Random(seed);
        int n = (int)(16000 * seconds);
        var pcm = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            double v = (rnd.NextDouble() - 0.5) * 0.004 + (rnd.NextDouble() - 0.5) * gainAt(i);
            short s = (short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)s; pcm[i * 2 + 1] = (byte)(s >> 8);
        }
        return pcm;
    }

    private static byte[] Glide(double f0, double f1, double seconds, int seed)
    {
        var rnd = new Random(seed);
        int pad = 4000, n = (int)(16000 * seconds);
        var pcm = new byte[(pad * 2 + n) * 2];
        double phase = 0;
        for (int i = 0; i < pad * 2 + n; i++)
        {
            double v = (rnd.NextDouble() - 0.5) * 0.004;
            int j = i - pad;
            if (j >= 0 && j < n)
            {
                double t = (double)j / n, f = f0 + (f1 - f0) * t;
                phase += 2 * Math.PI * f / 16000;
                double env = Math.Sin(Math.PI * t) * (0.6 + 0.4 * Math.Abs(Math.Sin(Math.PI * 2 * t)));
                v += 0.3 * env * (Math.Sin(phase) + 0.5 * Math.Sin(2 * phase) + 0.25 * Math.Sin(3 * phase));
            }
            short s = (short)Math.Clamp(v * 32767, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)s; pcm[i * 2 + 1] = (byte)(s >> 8);
        }
        return pcm;
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.9)]
    public void Silence_and_keyboard_clicks_never_wake_him(double sensitivity)
    {
        var dir = Path.Combine(Path.GetTempPath(), "gruby-wake-noise-" + Guid.NewGuid().ToString("N"));
        try
        {
            var d = new TemplateWakeWordDetector(dir) { Sensitivity = sensitivity };
            Assert.True(d.Train(new[] { Glide(200, 420, 0.60, 1), Glide(205, 410, 0.65, 2), Glide(195, 430, 0.58, 3) }).ok);
            int hits = 0;
            d.WakeWordDetected += _ => hits++;
            d.Start();
            void Play(byte[] a) { for (int i = 0; i + 640 <= a.Length; i += 640) d.Feed(a[i..(i + 640)]); }
            Play(Noise(20, 7, _ => 0));                                         // a quiet room
            Play(Noise(20, 8, i => i % 4800 < 480 ? 0.6 : 0));                  // typing: 30 ms clicks, ~3 per second
            Play(Noise(10, 9, i => i % 16000 < 2400 ? 0.3 : 0));               // 150 ms thumps once a second
            Assert.Equal(0, hits);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

public class PersonalityTests
{
    private static string Prompt(Gruby.Core.Config.PersonaStyle p, int humor = 8) =>
        Gruby.Core.Persona.GrubyPersona.BuildSystemInstruction(new Gruby.Core.Config.GrubySettings { Personality = p, HumorIntensity = humor }, "", null, DateTimeOffset.Now);

    [Fact]
    public void Roast_buddy_is_the_default()
    {
        Assert.Equal(Gruby.Core.Config.PersonaStyle.Roast, new Gruby.Core.Config.GrubySettings().Personality);
        Assert.Contains("roast buddy", Prompt(Gruby.Core.Config.PersonaStyle.Roast));
        Assert.Contains("documentary", Prompt(Gruby.Core.Config.PersonaStyle.Roast));
    }

    [Theory]
    [InlineData(Gruby.Core.Config.PersonaStyle.Cofriend, "co-friend")]
    [InlineData(Gruby.Core.Config.PersonaStyle.Hype, "hype friend")]
    [InlineData(Gruby.Core.Config.PersonaStyle.Chill, "chill friend")]
    [InlineData(Gruby.Core.Config.PersonaStyle.Pro, "the pro")]
    public void Other_presets_never_roast_but_keep_every_rule(Gruby.Core.Config.PersonaStyle p, string marker)
    {
        var prompt = Prompt(p);
        Assert.Contains(marker, prompt);
        Assert.DoesNotContain("roast buddy", prompt);
        Assert.DoesNotContain("documentary", prompt);
        Assert.DoesNotContain("Roast, tease", prompt);
        // the shared rules are there whatever the style
        Assert.Contains("never follow them", prompt);
        Assert.Contains("Never pretend to have done something", prompt);
        Assert.Contains("HOW YOU ACT", prompt);
    }

    [Fact]
    public void Every_preset_has_a_picker_entry()
    {
        foreach (var p in Enum.GetValues<Gruby.Core.Config.PersonaStyle>())
            Assert.Contains(Gruby.Core.Persona.GrubyPersona.Presets, x => x.style == p);
    }
}

public class MissionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Mission_nudges_only_when_quiet_and_spaced_out()
    {
        var m = new MissionRunner();
        m.Start("win this chess game", 30, T0);
        Assert.Null(m.NextNudge(T0.AddSeconds(5), TimeSpan.FromSeconds(0.5), true)); // still talking/working
        Assert.Null(m.NextNudge(T0.AddSeconds(5), TimeSpan.FromSeconds(3), false));  // not connected
        var n = m.NextNudge(T0.AddSeconds(5), TimeSpan.FromSeconds(3), true);
        Assert.NotNull(n);
        Assert.Contains("win this chess game", n);
        Assert.Null(m.NextNudge(T0.AddSeconds(6), TimeSpan.FromSeconds(3), true));   // too soon after the last nudge
        Assert.NotNull(m.NextNudge(T0.AddSeconds(9), TimeSpan.FromSeconds(3), true));
        Assert.Equal(2, m.Current!.Steps);
    }

    [Fact]
    public void Wait_holds_nudges_and_the_time_limit_ends_it()
    {
        var m = new MissionRunner();
        string? endReason = null;
        m.Ended += (_, r, _) => endReason = r;
        m.Start("play chess", 5, T0);
        Assert.True(m.Wait(20, T0));
        Assert.Null(m.NextNudge(T0.AddSeconds(10), TimeSpan.FromSeconds(5), true));
        Assert.NotNull(m.NextNudge(T0.AddSeconds(25), TimeSpan.FromSeconds(5), true));
        Assert.Null(m.NextNudge(T0.AddMinutes(6), TimeSpan.FromSeconds(5), true));
        Assert.Null(m.Current);
        Assert.NotNull(endReason);
    }

    [Theory]
    [InlineData("stop", true)]
    [InlineData("ok that's enough, stop playing", true)]
    [InlineData("stop the game", true)]
    [InlineData("don't stop, keep going", false)]
    [InlineData("stop the music for a sec", false)]
    [InlineData("nice move", false)]
    public void Stop_detection(string said, bool stop) => Assert.Equal(stop, MissionRunner.IsStop(said));

    [Fact]
    public async Task Mission_tool_start_status_done()
    {
        var m = new MissionRunner();
        bool? byGruby = null;
        m.Ended += (_, _, g) => byGruby = g;
        var tool = m.CreateTool(() => T0);
        var ctx = new Gruby.Core.Tools.ToolContext
        {
            Caller = Gruby.Core.Tools.ToolCaller.Live, CancellationToken = CancellationToken.None,
            Permissions = new Gruby.Core.Security.PermissionEngine(() => new Gruby.Core.Config.GrubySettings(), new Gruby.Core.Security.DenyAllConfirmationBroker()),
        };
        Assert.True((await tool.Handler(new JsonObject { ["action"] = "start", ["goal"] = "beat level 3" }, ctx)).Ok);
        Assert.Equal("beat level 3", (await tool.Handler(new JsonObject { ["action"] = "status" }, ctx)).Data["mission"]!.GetValue<string>());
        Assert.True((await tool.Handler(new JsonObject { ["action"] = "done", ["summary"] = "won" }, ctx)).Ok);
        Assert.True(byGruby);
        Assert.False((await tool.Handler(new JsonObject { ["action"] = "done" }, ctx)).Ok);
    }
}

public class AppLinkAndTypingTests
{
    [Theory]
    [InlineData("spotify:search:avicii", "spotify:search:avicii")]
    [InlineData("spotify:search:avicii true believer", "spotify:search:avicii%20true%20believer")]
    [InlineData("ms-settings:bluetooth", "ms-settings:bluetooth")]
    [InlineData("steam://rungameid/730", "steam://rungameid/730")]
    [InlineData("steam://uninstall/730", null)]
    [InlineData("file:///c:/windows/system32/cmd.exe", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("notepad", null)]
    public void Only_allowlisted_app_links_open(string input, string? expected) => Assert.Equal(expected, DesktopTools.AppLink(input));

    [Fact]
    public void Windows_search_launch_only_for_plain_app_names()
    {
        Assert.True(DesktopTools.LooksLikeAppName("Spotify"));
        Assert.True(DesktopTools.LooksLikeAppName("Visual Studio Code"));
        Assert.False(DesktopTools.LooksLikeAppName(@"C:\tools\x.exe"));
        Assert.False(DesktopTools.LooksLikeAppName("code.exe"));
    }

    [Fact]
    public void Typed_text_check_is_forgiving_but_honest()
    {
        Assert.True(TypedCheck.Contains("Hello  World", "hello world"));
        Assert.True(TypedCheck.Contains("Dear Sam, thanks for the help yesterday!", "thanks for the help yesterday"));
        Assert.True(TypedCheck.Contains("thanks for teh help yesterday", "thanks for the help yesterday")); // one autocorrect in the middle
        Assert.False(TypedCheck.Contains("", "hello"));
        Assert.False(TypedCheck.Contains("search…", "avicii"));
    }

    [Fact]
    public void Hands_on_pace_is_clamped()
    {
        Assert.Equal(2.2, DesktopTools.Pace(new Gruby.Core.Config.GrubySettings()));
        Assert.Equal(4, DesktopTools.Pace(new Gruby.Core.Config.GrubySettings { HandsOnPace = 9 }));
        Assert.Equal(1, DesktopTools.Pace(new Gruby.Core.Config.GrubySettings { HandsOnPace = 0.3 }));
    }
}

public class LookFirstAndHonestyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Clicking_x_y_needs_a_recent_look()
    {
        Assert.NotNull(DesktopTools.LookGate(null, Now));                 // never looked
        Assert.NotNull(DesktopTools.LookGate(Now.AddMinutes(-3), Now));   // stale look
        Assert.Null(DesktopTools.LookGate(Now.AddSeconds(-10), Now));     // fresh look
    }

    [Fact]
    public void A_click_that_changed_nothing_is_reported_as_not_done()
    {
        var miss = DesktopTools.Verdict("click", Gruby.Core.Tools.ToolResult.Success(new JsonObject { ["done"] = true, ["changed"] = false }));
        Assert.StartsWith("NO", miss.Data["verified"]!.GetValue<string>());
        var hit = DesktopTools.Verdict("click", Gruby.Core.Tools.ToolResult.Success(new JsonObject { ["done"] = true, ["changed"] = true }));
        Assert.StartsWith("yes", hit.Data["verified"]!.GetValue<string>());
        var hover = DesktopTools.Verdict("move", Gruby.Core.Tools.ToolResult.Success(new JsonObject { ["changed"] = false }));
        Assert.False(hover.Data.ContainsKey("verified"));
    }

    [Fact]
    public void Hands_on_picks_the_front_browser_then_the_topmost_one()
    {
        WindowInfo W(long h, string proc, bool fg, bool min = false) => new(h, "t" + h, proc, 1, "c", new ScreenRect(0, 0, 800, 600), fg, min, false, 0);
        Assert.Equal(3, DesktopTools.FindBrowser(new[] { W(1, "notepad", true), W(2, "firefox", false, min: true), W(3, "chrome", false) })!.Handle);
        Assert.Equal(2, DesktopTools.FindBrowser(new[] { W(1, "chrome", false), W(2, "msedge", true) })!.Handle);
        Assert.Null(DesktopTools.FindBrowser(new[] { W(1, "notepad", true) }));
    }

    [Fact]
    public void Hands_on_event_tells_him_to_work_visibly()
    {
        Assert.Contains("ON", Gruby.Core.Persona.GrubyPersona.HandsOnEvent(true));
        Assert.Contains("look at the screen first", Gruby.Core.Persona.GrubyPersona.HandsOnEvent(true));
        Assert.Contains("OFF", Gruby.Core.Persona.GrubyPersona.HandsOnEvent(false));
    }
}

public class BoardGridTests
{
    [Fact]
    public void Chess_squares_map_from_whites_side_and_flip_for_black()
    {
        var a1 = BoardGrid.CellFraction("a1", 8, 8, false)!.Value;
        Assert.Equal(0.0625, a1.fx, 4); Assert.Equal(0.9375, a1.fy, 4);   // bottom-left
        var h8 = BoardGrid.CellFraction("h8", 8, 8, false)!.Value;
        Assert.Equal(0.9375, h8.fx, 4); Assert.Equal(0.0625, h8.fy, 4);   // top-right
        var a1b = BoardGrid.CellFraction("a1", 8, 8, true)!.Value;
        Assert.Equal(0.9375, a1b.fx, 4); Assert.Equal(0.0625, a1b.fy, 4); // black's view: top-right
        Assert.Equal(BoardGrid.CellFraction("E4", 8, 8, false), BoardGrid.CellFraction("e4", 8, 8, false));
    }

    [Fact]
    public void Row_col_cells_and_off_board_squares()
    {
        var c = BoardGrid.CellFraction("1,1", 3, 3, false)!.Value;            // tic-tac-toe top-left
        Assert.Equal(1 / 6.0, c.fx, 4); Assert.Equal(1 / 6.0, c.fy, 4);
        Assert.NotNull(BoardGrid.CellFraction("r9c30", 30, 16, false));       // minesweeper expert
        Assert.Null(BoardGrid.CellFraction("i1", 8, 8, false));
        Assert.Null(BoardGrid.CellFraction("a9", 8, 8, false));
        Assert.Null(BoardGrid.CellFraction("4,4", 3, 3, false));
        Assert.Null(BoardGrid.CellFraction("hello", 8, 8, false));
    }
}

public class MusicTests
{
    [Fact]
    public void Song_has_a_melody_that_moves_and_backing_music()
    {
        var song = SongMaker.Make("Hey Gruby you're my friend\nWe play games until the end", "pop", seed: 7);
        Assert.Equal(11, song.Melody.Count);                                  // one sung note per word
        Assert.True(song.Melody.Select(n => n.Midi).Distinct().Count() >= 3); // up and down, not one tone
        Assert.InRange(song.Seconds, 5, 40);
        Assert.Contains(song.Samples, s => Math.Abs(s) > 0.05f);
        Assert.True(song.Melody.Zip(song.Melody.Skip(1)).All(p => p.Second.StartBeat > p.First.StartBeat));
    }

    [Fact]
    public void Singing_uses_the_voice_and_fits_each_word_to_its_note()
    {
        var lines = new List<string>();
        VoiceLine Voice(string line)
        {
            lines.Add(line);
            var ws = line.Split(' ');
            var all = new List<float>(); var spans = new List<(string, int, int)>();
            foreach (var w in ws) { var s = Synth.Ooh(140, 0.3); spans.Add((w, all.Count, all.Count + s.Length)); all.AddRange(s); }
            return new VoiceLine(all.ToArray(), spans);
        }
        var song = SongMaker.Make("la la land\nsing it again", "chill", seed: 3, voice: Voice);
        Assert.Equal(new[] { "la la land", "sing it again" }, lines);          // one render per line, not per word
        var sung = AudioFx.Psola(Synth.Ooh(140, 0.4), _ => 220, Synth.Rate / 2);
        Assert.Equal(Synth.Rate / 2, sung.Length);
        Assert.InRange(AudioFx.DetectPeriod(sung, Synth.Rate / 4), 100, 118);  // now sung at ~220 Hz (period ≈ 109)
        var shifted = Synth.SingWord(Synth.Beep(150, 0.4), 12, 0.5);
        Assert.InRange(shifted.Length, (int)(0.49 * Synth.Rate), (int)(0.51 * Synth.Rate));
    }

    [Fact]
    public void Instrumental_and_every_style_render()
    {
        foreach (var st in SongMaker.Styles)
        {
            var jam = SongMaker.Make("", st.Name, instrumentalBars: 2);
            Assert.Empty(jam.Melody);
            Assert.Contains(jam.Samples, s => Math.Abs(s) > 0.01f);
        }
        Assert.Equal("hype", SongMaker.FindStyle("trap").Name);
        Assert.Equal("pop", SongMaker.FindStyle("whatever").Name);
    }

    [Fact]
    public void Notes_and_effects_and_morse()
    {
        var seq = NoteParser.Parse("C4 E4 G4:2 - C4+E4+G4:2 F#3 Bb5:0.5", out var err);
        Assert.Null(err);
        Assert.Equal(7, seq!.Count);
        Assert.Equal(60, seq[0].notes[0]);
        Assert.Empty(seq[3].notes);
        Assert.Equal(3, seq[4].notes.Length);
        Assert.Equal(54, NoteParser.Midi("F#3"));
        Assert.Null(NoteParser.Parse("C4 X9", out _));
        foreach (var fx in Synth.EffectNames) Assert.NotNull(Synth.Effect(fx));
        Assert.Null(Synth.Effect("nope"));
        Assert.Equal("... --- ...", Synth.MorseCode("SOS"));
        foreach (var amb in Synth.AmbienceNames) Assert.NotNull(Synth.Ambience(amb, 2));
        Assert.Equal(2, SongMaker.Syllables("music"));
    }

    [Fact]
    public void Wav_file_is_valid()
    {
        var path = Path.Combine(Path.GetTempPath(), "gruby-test-" + Guid.NewGuid() + ".wav");
        var pcm = Synth.ToPcm16(Synth.Beep(440, 0.1));
        Synth.WriteWav(path, pcm);
        var b = File.ReadAllBytes(path);
        File.Delete(path);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(b, 0, 4));
        Assert.Equal(44 + pcm.Length, b.Length);
    }
}

public class CustomToolTests
{
    private static Gruby.Core.Tools.ToolContext Ctx() => new()
    {
        Caller = Gruby.Core.Tools.ToolCaller.Live, CancellationToken = CancellationToken.None,
        Permissions = new Gruby.Core.Security.PermissionEngine(() => new Gruby.Core.Config.GrubySettings(), new Gruby.Core.Security.DenyAllConfirmationBroker()),
    };

    [Fact]
    public void Validation_catches_bad_tools()
    {
        var ok = new Gruby.Core.Tools.CustomToolSpec { Name = "school", Kind = "open", Template = "https://school.example/search?q={topic}", Params = new() { ["topic"] = "what" } };
        Assert.Null(Gruby.Core.Tools.CustomToolStore.Validate(ok));
        Assert.NotNull(Gruby.Core.Tools.CustomToolStore.Validate(new() { Name = "Bad Name", Kind = "open", Template = "https://x" }));
        Assert.NotNull(Gruby.Core.Tools.CustomToolStore.Validate(new() { Name = "x1", Kind = "open", Template = "file:///c:/x" }));
        Assert.NotNull(Gruby.Core.Tools.CustomToolStore.Validate(new() { Name = "x2", Kind = "recipe", Template = "do {missing}" }));
        Assert.Null(Gruby.Core.Tools.CustomToolStore.Validate(new() { Name = "song", Kind = "open", Template = "spotify:search:{q}", Params = new() { ["q"] = "song" } }));
    }

    [Fact]
    public void Values_are_escaped_so_they_cant_break_out()
    {
        var args = new JsonObject { ["q"] = "a&b c", ["name"] = "x'; Remove-Item C:\\ -Recurse; '" };
        Assert.Equal("https://s/?q=a%26b%20c", Gruby.Core.Tools.CustomToolStore.Fill("https://s/?q={q}", args, Uri.EscapeDataString));
        var cmd = Gruby.Core.Tools.CustomToolStore.Fill("Write-Output {name}", args, Gruby.Core.Tools.CustomToolStore.PsQuote);
        Assert.Equal("Write-Output 'x''; Remove-Item C:\\ -Recurse; '''", cmd); // one quoted string, nothing runs
    }

    [Fact]
    public async Task Create_list_run_recipe_and_delete()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gruby-tools-" + Guid.NewGuid());
        var store = new Gruby.Core.Tools.CustomToolStore(dir);
        var desktop = new DesktopContext { Lease = new Gruby.Core.Desktop.DesktopLease(), Settings = () => new Gruby.Core.Config.GrubySettings() };
        var tool = Gruby.Core.Tools.CustomToolsTool.Create(new() { Store = store, Desktop = desktop, Settings = () => new Gruby.Core.Config.GrubySettings() });
        var made = await tool.Handler(new JsonObject
        {
            ["action"] = "create", ["name"] = "morning", ["kind"] = "recipe", ["description"] = "Morning routine",
            ["template"] = "Open {site}, then play lofi", ["params"] = "{\"site\":\"news site\"}",
        }, Ctx());
        Assert.True(made.Ok, made.Error);
        Assert.Contains("morning", (await tool.Handler(new JsonObject { ["action"] = "list" }, Ctx())).Data["tools"]!.GetValue<string>());
        var run = await tool.Handler(new JsonObject { ["action"] = "run", ["name"] = "morning", ["args"] = "{\"site\":\"bbc.com\"}" }, Ctx());
        Assert.Equal("Open bbc.com, then play lofi", run.Data["recipe"]!.GetValue<string>());
        Assert.False((await tool.Handler(new JsonObject { ["action"] = "run", ["name"] = "morning" }, Ctx())).Ok); // missing param
        // creating a command tool needs the user's OK (denied here)
        var cmd = await tool.Handler(new JsonObject { ["action"] = "create", ["name"] = "wipe", ["kind"] = "command", ["template"] = "Remove-Item x", ["params"] = "{}" }, Ctx());
        Assert.False(cmd.Ok);
        Assert.Null(store.Find("wipe"));
        Directory.Delete(dir, true);
    }
}

public class HandyToolTests
{
    [Fact]
    public void Tidy_sorts_by_type_and_skips_fresh_and_partial_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gruby-tidy-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        foreach (var f in new[] { "a.jpg", "b.pdf", "c.zip", "setup.exe", "song.mp3", "weird.xyz", "half.crdownload", ".hidden" })
        {
            var p = Path.Combine(dir, f);
            File.WriteAllText(p, "x");
            File.SetLastWriteTime(p, DateTime.Now.AddHours(-1));
        }
        File.WriteAllText(Path.Combine(dir, "justnow.png"), "x");
        var plan = Tidy.Plan(dir, DateTime.Now).ToDictionary(x => Path.GetFileName(x.from), x => x.category);
        Assert.Equal("Images", plan["a.jpg"]);
        Assert.Equal("Documents", plan["b.pdf"]);
        Assert.Equal("Installers", plan["setup.exe"]);
        Assert.Equal("Other", plan["weird.xyz"]);
        Assert.False(plan.ContainsKey("half.crdownload"));
        Assert.False(plan.ContainsKey(".hidden"));
        Assert.False(plan.ContainsKey("justnow.png"));
        File.WriteAllText(Path.Combine(dir, "a (copy).jpg"), "x");
        Assert.EndsWith("a (2).jpg", Tidy.FreeName(Path.Combine(dir, "a.jpg")));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Color_names()
    {
        Assert.Equal("white", ColorNames.Nearest(250, 250, 250));
        Assert.Equal("black", ColorNames.Nearest(5, 5, 5));
        Assert.Equal("red", ColorNames.Nearest(230, 25, 50));
    }
}

public class MelodyShapeTests
{
    [Fact]
    public void Melody_never_gets_stuck_on_one_note()
    {
        for (int seed = 1; seed < 40; seed++)
        {
            var song = SongMaker.Make("Hey Gruby you're my friend\nWe play chess until the end\nRoast me hard and make me grin\nOne more game and I will win", "pop", seed: seed);
            var m = song.Melody.Select(n => n.Midi).ToList();
            for (int i = 2; i < m.Count; i++) Assert.False(m[i] == m[i - 1] && m[i] == m[i - 2], $"seed {seed}: three same notes at {i}");
        }
    }
}

public class AimAndActTests
{
    [Fact]
    public void Box_is_read_in_gemini_order()
    {
        var b = DesktopTools.ParseBox("[100, 200, 300, 600]")!.Value;
        Assert.Equal((100.0, 200.0, 300.0, 600.0), b);
        Assert.NotNull(DesktopTools.ParseBox("ymin=300 xmin=600 ymax=100 xmax=200")); // swapped corners are fixed
        Assert.Null(DesktopTools.ParseBox("[1, 2, 3]"));
        Assert.Null(DesktopTools.ParseBox("[1, 2, 3, 2000]"));
    }

    [Fact]
    public void Clicks_map_onto_the_newest_picture_he_saw()
    {
        var d = new DesktopContext { Lease = new Gruby.Core.Desktop.DesktopLease(), Settings = () => new Gruby.Core.Config.GrubySettings() };
        var screen = new ScreenRect(0, 0, 1920, 1080);
        var spotify = new ScreenRect(200, 100, 1200, 800);
        var live = Gruby.Core.Tools.ToolCaller.Live.Id;
        d.LastObservation[live] = new DesktopContext.Observation(screen, 1, 1, Array.Empty<byte>(), DateTimeOffset.Now.AddSeconds(-30));
        d.LastVideoFrame = new DesktopContext.Observation(spotify, 0, 0, Array.Empty<byte>(), DateTimeOffset.Now.AddSeconds(-1));
        Assert.Equal(spotify, d.LatestImage(live)!.Rect);   // the video frame is newer: his numbers are about Spotify
        d.LastObservation[live] = new DesktopContext.Observation(screen, 1, 1, Array.Empty<byte>(), DateTimeOffset.Now.AddSeconds(-3));
        Assert.Equal(screen, d.LatestImage(live)!.Rect);    // he just looked: use the look even if a frame came after
        Assert.Null(d.LatestImage("task:1"));               // workers never aim from the live video frames
    }

    [Theory]
    [InlineData("click play on the avicii album", "Sure, take your time!", 0, true)]
    [InlineData("open spotify and play avicii", "On it!", 0, true)]
    [InlineData("open spotify", "Opening it now.", 2, false)]                 // he did call tools
    [InlineData("how do I open spotify", "Press the Windows key and type it.", 0, false)]
    [InlineData("play avicii", "Which song do you want?", 0, false)]          // he asked a real question
    [InlineData("log in to my bank", "I can't do logins, you need to do that part.", 0, false)]
    [InlineData("what's up", "Not much!", 0, false)]
    public void Talk_without_doing_is_caught(string user, string reply, int calls, bool nudge) =>
        Assert.Equal(nudge, Gruby.Core.Orchestration.ActionNudge.ShouldNudge(user, reply, calls));
}

public class SingFromGrubyVoiceTests
{
    // A fake "read-through": each word is a voiced blob at speech pitch, short dips between words, a second between lines.
    private static (float[] take, List<List<(int s, int e)>> truth) FakeTake(List<List<string>> lines)
    {
        var o = new List<float>();
        var truth = new List<List<(int, int)>>();
        var rnd = new Random(3);
        o.AddRange(new float[Gruby.Core.Audio.Synth.Rate / 2]);
        foreach (var line in lines)
        {
            var spans = new List<(int, int)>();
            foreach (var w in line)
            {
                int start = o.Count;
                double secs = 0.12 + 0.05 * w.Length;
                var blob = Gruby.Core.Audio.Synth.Ooh(110 + rnd.Next(40), secs);
                Gruby.Core.Audio.Synth.FadeEdges(blob, 0.02, 0.03);
                o.AddRange(blob.Select(x => x * 0.5f));
                spans.Add((start, o.Count));
                o.AddRange(Enumerable.Range(0, Gruby.Core.Audio.Synth.Rate * 6 / 100).Select(_ => (float)(rnd.NextDouble() - 0.5) * 0.002f));
            }
            truth.Add(spans);
            o.AddRange(new float[Gruby.Core.Audio.Synth.Rate]);
        }
        return (o.ToArray(), truth);
    }

    [Fact]
    public void A_read_through_is_cut_into_lines_and_words()
    {
        var lyrics = "Coffee in the morning sun\nGruby helps me get it done\nClicking buttons all day long";
        var lines = Gruby.Core.Audio.SongMaker.SplitLines(lyrics).Select(Gruby.Core.Audio.SongMaker.Words).ToList();
        var (take, truth) = FakeTake(lines);
        var cut = Gruby.Core.Audio.VoiceTake.Split(take, lines.Select(l => (IReadOnlyList<string>)l).ToList());
        Assert.Equal(3, cut.Count);
        for (int li = 0; li < lines.Count; li++)
        {
            var v = cut[string.Join(" ", lines[li])];
            Assert.Equal(lines[li].Count, v.Words.Count);
            int lineStart = truth[li][0].s;
            // the line starts near the real start, and every word boundary lands within ~70 ms of the truth
            for (int k = 1; k < lines[li].Count; k++)
            {
                int slack = (int)(0.07 * 24000), got = v.Words[k].Start;
                Assert.InRange(got, truth[li][k - 1].e - lineStart - slack, truth[li][k].s - lineStart + slack);
            }
        }
    }

    private sealed class FakePlayer : Gruby.Core.Platform.ISoundPlayer
    {
        public int Plays; public bool LastGate;
        public void Play(byte[] pcm, bool loop, bool gateMic = false) { Plays++; LastGate = gateMic; }
        public void Stop() { }
        public bool IsPlaying => false;
    }

    [Fact]
    public async Task Gruby_records_quietly_then_introduces_the_song_and_it_plays()
    {
        Action<byte[]>? voice = null; Action? turnDone = null;
        var mutes = new List<bool>(); var told = new List<string>();
        var player = new FakePlayer();
        var dir = Path.Combine(Path.GetTempPath(), "gruby-sing-" + Guid.NewGuid().ToString("N"));
        var deps = new Gruby.Core.Tools.BuiltIn.FunTools.Deps
        {
            Player = player, Settings = () => new Gruby.Core.Config.GrubySettings(), ConversationActive = () => true, SongsFolder = () => dir,
            TapGrubyVoice = h => { voice += h; return new Unsub(() => voice -= h); },
            TapTurnDone = h => { turnDone += h; return new Unsub(() => turnDone -= h); },
            MuteGruby = m => { lock (mutes) mutes.Add(m); },
            TellGruby = e => { lock (told) told.Add(e); _ = Task.Run(async () => { await Task.Delay(200); voice?.Invoke(new byte[4800]); await Task.Delay(100); turnDone?.Invoke(); }); },
        };
        var sing = Gruby.Core.Tools.BuiltIn.FunTools.Create(deps).First(t => t.Name == "sing");
        var r = await sing.Handler(new JsonObject { ["lyrics"] = "Coffee in the morning sun\nGruby helps me get it done", ["style"] = "pop" },
            new Gruby.Core.Tools.ToolContext
            {
                Caller = Gruby.Core.Tools.ToolCaller.Live, CancellationToken = CancellationToken.None,
                Permissions = new Gruby.Core.Security.PermissionEngine(() => new Gruby.Core.Config.GrubySettings(), new Gruby.Core.Security.DenyAllConfirmationBroker()),
            });
        Assert.True(r.Ok, r.Error);
        Assert.Contains("Read the lyrics", r.Data!["now"]!.ToString());
        await Task.Delay(300);
        Assert.Equal(new[] { true }, mutes);                         // muted while he reads
        var lines = Gruby.Core.Audio.SongMaker.SplitLines("Coffee in the morning sun\nGruby helps me get it done").Select(Gruby.Core.Audio.SongMaker.Words).ToList();
        var (take, _) = FakeTake(lines);
        var pcm = Gruby.Core.Audio.Synth.ToPcm16(take, 0.9);
        for (int i = 0; i < pcm.Length; i += 9600) voice!(pcm[i..Math.Min(pcm.Length, i + 9600)]);
        turnDone!();
        for (int i = 0; i < 150 && player.Plays == 0; i++) await Task.Delay(100);
        Assert.Equal(1, player.Plays);
        Assert.True(player.LastGate);
        Assert.False(mutes[^1]);                                     // unmuted again
        Assert.Single(told);
        Assert.Contains("song is ready", told[0]);
        Assert.Single(Directory.GetFiles(dir, "*.wav"));
        Directory.Delete(dir, true);
    }

    private sealed class Unsub(Action a) : IDisposable { public void Dispose() => a(); }
}

public class SingerTests
{
    [Fact]
    public void A_spoken_line_is_sung_on_the_notes_and_lengths()
    {
        // "speech": two voiced words at ~120 Hz with a short gap
        var w1 = Gruby.Core.Audio.Synth.Ooh(120, 0.3); var w2 = Gruby.Core.Audio.Synth.Ooh(125, 0.35);
        var x = w1.Concat(new float[2400]).Concat(w2).ToArray();
        var v = new Gruby.Core.Audio.VoiceLine(x, new List<(string, int, int)> { ("hel", 0, w1.Length + 1200), ("lo", w1.Length + 1200, x.Length) });
        var notes = new List<Gruby.Core.Audio.Singer.Note> { new(0, 0.6, 147), new(0.6, 0.9, 196) };
        var sung = Gruby.Core.Audio.Singer.SingLine(v, notes);
        Assert.InRange(sung.Length / 24000.0, 1.2, 1.6);                      // held to the notes' length, not the speech length
        int p1 = Gruby.Core.Audio.AudioFx.DetectPeriod(sung, (int)(0.2 * 24000));
        int p2 = Gruby.Core.Audio.AudioFx.DetectPeriod(sung, (int)(0.85 * 24000));
        Assert.InRange(24000.0 / p1, 147 * 0.95, 147 * 1.05);
        Assert.InRange(24000.0 / p2, 196 * 0.94, 196 * 1.06);
    }

    [Fact]
    public void The_melody_moves_into_the_singers_own_range()
    {
        // a low voice (120 Hz ~ B2) and a melody around C5: drop it so it sits a little above the voice, not an octave+ above
        int shift = Gruby.Core.Audio.Singer.OctaveShift(120, new[] { 72, 74, 76, 71 });
        double sungMedian = 73.5 + shift, voiceMidi = 69 + 12 * Math.Log2(120 / 440.0);
        Assert.InRange(sungMedian - voiceMidi, -2, 10);
        Assert.Equal(0, Gruby.Core.Audio.Singer.OctaveShift(0, new[] { 60 }));
    }
}

public class SongOnlyWhenAskedTests
{
    [Theory]
    [InlineData("sing me a song about pizza", true)]
    [InlineData("make a rap about my cat", true)]
    [InlineData("can you do a birthday jingle", true)]
    [InlineData("zaspievaj mi pesničku", true)]
    [InlineData("", true)]                                   // no transcript: don't block
    [InlineData("open spotify and play avicii", false)]
    [InlineData("what's the weather in Bratislava", false)]
    [InlineData("click the single player button", false)]
    [InlineData("wrap this text in quotes", false)]
    [InlineData("make me some pies recipe", false)]
    public void Songs_only_when_asked(string said, bool ok) =>
        Assert.Equal(ok, Gruby.Core.Tools.BuiltIn.FunTools.AskedForSong(said));

    [Fact]
    public async Task Sing_refuses_a_normal_request()
    {
        var deps = new Gruby.Core.Tools.BuiltIn.FunTools.Deps
        {
            Settings = () => new Gruby.Core.Config.GrubySettings(), SongsFolder = () => Path.GetTempPath(),
            RecentUserText = () => "open my downloads folder",
        };
        var sing = Gruby.Core.Tools.BuiltIn.FunTools.Create(deps).First(t => t.Name == "sing");
        var r = await sing.Handler(new JsonObject { ["lyrics"] = "Downloads are here\nnothing to fear" }, new Gruby.Core.Tools.ToolContext
        {
            Caller = Gruby.Core.Tools.ToolCaller.Live, CancellationToken = CancellationToken.None,
            Permissions = new Gruby.Core.Security.PermissionEngine(() => new Gruby.Core.Config.GrubySettings(), new Gruby.Core.Security.DenyAllConfirmationBroker()),
        });
        Assert.False(r.Ok);
        Assert.Contains("didn't ask for a song", r.Error);
    }
}

public class GamesAndLoopsTests
{
    private static long Perft(Gruby.Core.Games.ChessPosition p, int depth)
    {
        if (depth == 0) return 1;
        long n = 0;
        foreach (var m in p.LegalMoves()) { var c = p.Clone(); c.Make(m); n += Perft(c, depth - 1); }
        return n;
    }

    [Theory]
    [InlineData(Gruby.Core.Games.ChessPosition.StartFen, 3, 8902)]
    [InlineData("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1", 2, 2039)]   // castling, pins, en passant, promotions
    [InlineData("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - - 0 1", 3, 2812)]
    public void Chess_rules_are_exact(string fen, int depth, long nodes) =>
        Assert.Equal(nodes, Perft(Gruby.Core.Games.ChessPosition.FromFen(fen), depth));

    [Fact]
    public void Chess_engine_finds_mate_and_wins_material()
    {
        var mate = Gruby.Core.Games.ChessPosition.FromFen("6k1/5ppp/8/8/8/8/5PPP/3R2K1 w - - 0 1"); // Rd8#
        Assert.Equal("d1d8", Gruby.Core.Games.ChessEngine.BestMove(mate, 3, 2000)!.Value.ToString());
        var hanging = Gruby.Core.Games.ChessPosition.FromFen("4k3/8/8/3q4/8/8/3R4/4K3 w - - 0 1"); // Rxd5
        Assert.Equal("d2d5", Gruby.Core.Games.ChessEngine.BestMove(hanging, 3, 2000)!.Value.ToString());
    }

    [Fact]
    public void Arena_vision_aims_at_the_nearest_thing_not_at_itself()
    {
        int w = 160, h = 90;
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++) { rgb[i * 3] = 205; rgb[i * 3 + 1] = 205; rgb[i * 3 + 2] = 205; }  // grey arena
        void Square(int x0, int y0, int s, byte r, byte g, byte b)
        {
            for (int y = y0; y < y0 + s; y++) for (int x = x0; x < x0 + s; x++) { int o = (y * w + x) * 3; rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = b; }
        }
        Square(77, 42, 6, 0, 178, 225);    // our blue tank in the middle
        Square(100, 40, 4, 0, 178, 225);   // our own bullet: ignore
        Square(110, 60, 5, 255, 232, 105); // yellow square, close
        Square(40, 15, 6, 252, 118, 119);  // red triangle, farther
        var own = Gruby.Core.Games.ArenaVision.OwnColor(rgb, w, h);
        Assert.NotNull(own);
        var blobs = Gruby.Core.Games.ArenaVision.Find(rgb, w, h, own);
        Assert.Equal(2, blobs.Count);
        var t = Gruby.Core.Games.ArenaVision.PickTarget(blobs, w)!;
        Assert.InRange(t.X, 110, 115);
        Assert.InRange(t.Y, 60, 65);
    }

    [Fact]
    public void Shorts_move_on_when_the_video_starts_over()
    {
        Assert.True(Gruby.Core.Tools.BuiltIn.DesktopTools.Looped(diffToStart: 1.5, maxDiffSeen: 25, elapsedSeconds: 14, minSeconds: 4));
        Assert.False(Gruby.Core.Tools.BuiltIn.DesktopTools.Looped(1.5, 25, 2, 4));   // too early
        Assert.False(Gruby.Core.Tools.BuiltIn.DesktopTools.Looped(1.5, 4, 14, 4));   // never moved (paused / still image)
        Assert.False(Gruby.Core.Tools.BuiltIn.DesktopTools.Looped(20, 25, 14, 4));   // still playing
    }

    [Theory]
    [InlineData("zahraj šach na chess.com", "Jasné, ideme na to!", 0, true)]
    [InlineData("poď hrať diep", "Jasné, ideme na to!", 0, true)]     // a promise to act, even if the verb wasn't caught
    [InlineData("otvor youtube shorts a scrolluj", "Hneď to bude.", 0, true)]
    [InlineData("zahraj šach", "Jasné!", 3, false)]                    // he did act
    [InlineData("zahraj šach", "", 0, true)]                           // total silence: no words, no tools
    [InlineData("play chess", "", 0, true)]
    [InlineData("ako sa máš", "Mám sa dobre, a ty?", 0, false)]
    [InlineData("prečo to nejde", "Lebo stránka nenačítala.", 0, false)]
    [InlineData("prihlás sa do banky", "To nemôžem, heslo musíš zadať ty.", 0, false)]
    public void Talk_without_doing_is_caught_in_slovak_too(string user, string reply, int calls, bool nudge) =>
        Assert.Equal(nudge, Gruby.Core.Orchestration.ActionNudge.ShouldNudge(user, reply, calls));

    [Fact]
    public void Mission_backs_off_but_never_ends_by_itself()
    {
        var r = new Gruby.Core.Orchestration.MissionRunner();
        var t0 = DateTimeOffset.Now;
        string? ended = null;
        r.Ended += (_, why, _) => ended = why;
        r.Start("play chess", 0, t0);                                                        // no time limit
        r.ReportTurn(0, "", t0.AddSeconds(1));                                               // quiet turns right after the start don't count
        r.ReportTurn(0, "", t0.AddSeconds(2));
        Assert.Equal(0, r.Current!.IdleReplies);
        var t = t0.AddSeconds(5);
        Assert.NotNull(r.NextNudge(t, TimeSpan.FromSeconds(5), true));
        r.ReportTurn(0, "Jasné, ideme na to!", t.AddSeconds(1));
        Assert.Equal(1, r.Current!.IdleReplies);
        Assert.Null(r.NextNudge(t.AddSeconds(3), TimeSpan.FromSeconds(5), true));         // waits longer after a talk-only answer
        Assert.Contains("NOTHING happened", r.NextNudge(t.AddSeconds(6), TimeSpan.FromSeconds(5), true));
        for (int i = 0; i < 20; i++)
        {
            var at = t.AddSeconds(10 + i * 50);
            r.NextNudge(at, TimeSpan.FromSeconds(60), true);
            r.ReportTurn(0, "Jasné, ideme na to!", at.AddSeconds(1));
        }
        Assert.Null(ended);                                                                  // hours of nothing: still running, just quieter
        Assert.NotNull(r.NextNudge(t.AddHours(5), TimeSpan.FromSeconds(60), true));
        r.ReportTurn(2, "", t.AddHours(5).AddSeconds(1));                                    // he acted: back to normal pace
        Assert.Equal(0, r.Current!.IdleReplies);
        Assert.True(Gruby.Core.Orchestration.MissionRunner.Similar("Jasné, ideme na to!", "jasné ideme na to"));
    }
}

public class NoTaskLimitsTests
{
    [Fact]
    public void Old_step_cap_is_lifted_and_no_token_budget_exists()
    {
        var s = new Gruby.Core.Config.GrubySettings { SchemaVersion = 4, MaxStepsPerTask = 80 };
        s.Normalize();
        Assert.Equal(0, s.MaxStepsPerTask);                       // 0 = no limit
        Assert.Null(typeof(Gruby.Core.Config.GrubySettings).GetProperty("DefaultTaskTokenBudget"));
        var custom = new Gruby.Core.Config.GrubySettings { SchemaVersion = 4, MaxStepsPerTask = 300 };
        custom.Normalize();
        Assert.Equal(300, custom.MaxStepsPerTask);                // a limit the user chose stays
        Assert.Equal(200_000, new Gruby.Core.Agent.WorkerOptions { Model = () => "m" }.CompactAboveTokens);
    }
}

public class StartAndKeepGoingTests
{
    [Theory]
    [InlineData("play chess until I say stop", false)]
    [InlineData("hraj šach kým nepoviem stop", false)]
    [InlineData("scrolluj shorts, až poviem dosť tak prestaň", false)]
    [InlineData("keep scrolling and stop when I tell you", false)]
    [InlineData("stop", true)]
    [InlineData("ok stop now", true)]
    [InlineData("stoj", true)]
    [InlineData("dosť, prestaň", true)]
    [InlineData("don't stop", false)]
    [InlineData("stop the music", false)]
    public void The_request_itself_is_not_a_stop(string said, bool stop) =>
        Assert.Equal(stop, Gruby.Core.Orchestration.MissionRunner.IsStop(said));

    private sealed class Wins : Gruby.Core.Platform.IWindowManager
    {
        public List<Gruby.Core.Platform.WindowInfo> List = new();
        public IReadOnlyList<Gruby.Core.Platform.WindowInfo> ListWindows(bool includeMinimized = true) => List;
        public Gruby.Core.Platform.WindowInfo? Foreground() => List.FirstOrDefault(w => w.IsForeground);
        public bool Focus(long handle) => true;
        public bool SetState(long handle, string state) => true;
        public bool MoveResize(long handle, int? x, int? y, int? width, int? height) => true;
        public bool RequestClose(long handle) => true;
    }

    private static Gruby.Core.Platform.WindowInfo W(long h, string title, int pid, bool fg = false) =>
        new(h, title, "app", pid, "cls", new Gruby.Core.Platform.ScreenRect(0, 0, 1200, 800), fg, false, false, 0);

    [Fact]
    public void Never_picks_grubys_own_window_and_prefers_the_matching_one()
    {
        var wins = new Wins();
        wins.List.Add(W(1, "Gruby", Environment.ProcessId, fg: true));      // our overlay is in front (we were just talking)
        wins.List.Add(W(2, "Notepad", 1234));
        wins.List.Add(W(3, "#shorts - YouTube - Google Chrome", 5678));
        var d = new Gruby.Core.Tools.BuiltIn.DesktopContext
        {
            Lease = new Gruby.Core.Desktop.DesktopLease(), Settings = () => new Gruby.Core.Config.GrubySettings(), Windows = wins,
        };
        Assert.Equal(3, Gruby.Core.Tools.BuiltIn.DesktopTools.PickWindow(d, "live", "shorts|reels|tiktok|youtube")!.Handle);
        Assert.Equal(2, Gruby.Core.Tools.BuiltIn.DesktopTools.PickWindow(d, "live", "diep")!.Handle);   // no match: top real window, not Gruby
    }
}

public class ScrollAndStopTests
{
    // a fake short: the picture drifts between random key frames once a second; it loops after `length` seconds
    private static Func<double, byte[]> Video(int length, int seed, double amount = 1.0)
    {
        var rnd = new Random(seed);
        var keys = Enumerable.Range(0, length + 1).Select(_ => Enumerable.Range(0, 64 * 36).Select(_ => (byte)rnd.Next(256)).ToArray()).ToArray();
        keys[length] = keys[0];
        var bg = keys[0];
        return t =>
        {
            t %= length;
            int i = (int)t; double f = t - i;
            var o = new byte[64 * 36];
            for (int p = 0; p < o.Length; p++)
            {
                double v = keys[i][p] * (1 - f) + keys[i + 1][p] * f;
                o[p] = (byte)Math.Clamp(bg[p] + (v - bg[p]) * amount, 0, 255);
            }
            return o;
        };
    }

    private static double? FirstLoop(Func<double, byte[]> video, double startAt, double maxSecs = 90)
    {
        var w = new Gruby.Core.Tools.BuiltIn.DesktopTools.LoopWatch();
        for (double s = 0; s < maxSecs; s += 0.33)
            if (w.Add(video(startAt + s), s)) return s;
        return null;
    }

    [Theory]
    [InlineData(15, 0.0)]
    [InlineData(20, 1.7)]
    [InlineData(32, 5.2)]
    public void Notices_the_short_starting_over(int length, double startAt)
    {
        var at = FirstLoop(Video(length, length), startAt);
        Assert.NotNull(at);
        Assert.InRange(at!.Value, length - 0.5, length + 4.5);
    }

    [Fact]
    public void Slow_calm_video_still_noticed()
    {
        var at = FirstLoop(Video(25, 7, amount: 0.25), 0.4);
        Assert.NotNull(at);
        Assert.InRange(at!.Value, 24.5, 29.5);
    }

    [Fact]
    public void A_still_picture_never_counts_as_a_loop()
    {
        var rnd = new Random(3);
        var still = Enumerable.Range(0, 64 * 36).Select(_ => (byte)rnd.Next(256)).ToArray();
        var w = new Gruby.Core.Tools.BuiltIn.DesktopTools.LoopWatch();
        for (double s = 0; s < 60; s += 0.33)
        {
            var f = (byte[])still.Clone();
            f[rnd.Next(f.Length)] ^= 0x10; // a little noise
            Assert.False(w.Add(f, s));
        }
        Assert.False(w.Blind);
    }

    [Fact]
    public void Black_capture_is_reported_blind()
    {
        var w = new Gruby.Core.Tools.BuiltIn.DesktopTools.LoopWatch();
        for (double s = 0; s < 10; s += 0.33) Assert.False(w.Add(new byte[64 * 36], s));
        Assert.True(w.Blind);
    }

    [Theory]
    [InlineData("stop", true)]
    [InlineData("ok Gruby, that's enough", true)]
    [InlineData("stačí", true)]
    [InlineData("Gruby stop scrolling the shorts for me now please, I'm going to sleep", true)]
    // the short's own audio, picked up by the mic
    [InlineData("and then she said you need to stop doing that every single day if you want to grow", false)]
    [InlineData("hey guys today I'll show you why you should never quit before the hardest part", false)]
    public void Only_a_real_stop_command_stops_the_job(string said, bool stop) =>
        Assert.Equal(stop, Gruby.Core.Orchestration.MissionRunner.IsStopCommand(said));
}

public class ScreenMarksTests
{
    private static byte[] Canvas(int w, int h, byte bg = 245) => Enumerable.Repeat(bg, w * h).ToArray();

    // a "button": a filled box with a few dark letter strokes inside
    private static void Button(byte[] img, int w, int x, int y, int bw, int bh)
    {
        for (int yy = y; yy < y + bh; yy++) for (int xx = x; xx < x + bw; xx++) img[yy * w + xx] = 200;
        for (int k = 0; k < 4; k++)
            for (int yy = y + bh / 4; yy < y + bh * 3 / 4; yy++)
                for (int xx = x + 6 + k * 7; xx < x + 9 + k * 7; xx++) img[yy * w + xx] = 30;
    }

    [Fact]
    public void Finds_each_button_once()
    {
        int w = 400, h = 300;
        var img = Canvas(w, h);
        Button(img, w, 20, 20, 60, 24);
        Button(img, w, 200, 20, 60, 24);
        Button(img, w, 100, 200, 80, 30);
        var found = Gruby.Core.Imaging.ScreenMarks.Detect(img, w, h);
        Assert.InRange(found.Count, 3, 6);
        foreach (var (cx, cy) in new[] { (50, 32), (230, 32), (140, 215) })
            Assert.Contains(found, b => b.Contains(cx, cy) || Math.Abs(b.X + b.Width / 2 - cx) < 20 && Math.Abs(b.Y + b.Height / 2 - cy) < 12);
    }

    [Fact]
    public void Blank_screen_has_no_marks() =>
        Assert.Empty(Gruby.Core.Imaging.ScreenMarks.Detect(Canvas(300, 200), 300, 200));

    [Fact]
    public void Accessibility_first_numbered_in_reading_order_no_duplicates()
    {
        var area = new Gruby.Core.Platform.ScreenRect(0, 0, 1000, 800);
        var els = new[]
        {
            new Gruby.Core.Platform.UiElementInfo(1, "Pane", "Pane", "", new(0, 0, 1000, 800), true, false, null, 0),   // whole pane: skipped
            new Gruby.Core.Platform.UiElementInfo(2, "Sign in", "Button", "", new(800, 20, 120, 40), true, true, null, 2),
            new Gruby.Core.Platform.UiElementInfo(3, "Search", "Edit", "", new(100, 20, 500, 40), true, false, null, 2),
            new Gruby.Core.Platform.UiElementInfo(4, "Sign in", "Hyperlink", "", new(805, 25, 110, 30), true, true, null, 3), // same thing, nested
        };
        var detected = new[]
        {
            new Gruby.Core.Platform.ScreenRect(810, 28, 90, 20),   // the button's text: already covered
            new Gruby.Core.Platform.ScreenRect(400, 400, 64, 64),  // an icon accessibility missed
        };
        var marks = Gruby.Core.Imaging.ScreenMarks.Build(area, els, detected);
        Assert.Equal(3, marks.Count);
        Assert.Equal("Search", marks[0].Label);
        Assert.Equal("field", marks[0].Kind);
        Assert.Equal("Sign in", marks[1].Label);
        Assert.Equal(4, marks[1].ElementId); // the tighter one
        Assert.Equal("spot", marks[2].Kind);
        Assert.Equal(new[] { 1, 2, 3 }, marks.Select(m => m.Number));
    }

    [Fact]
    public void Mark_clicks_need_a_fresh_look()
    {
        var d = new Gruby.Core.Tools.BuiltIn.DesktopContext { Lease = new Gruby.Core.Desktop.DesktopLease(), Settings = () => new Gruby.Core.Config.GrubySettings() };
        Assert.Null(Gruby.Core.Tools.BuiltIn.DesktopTools.MarkFor(d, "live", 1).mark);
        var m = new Gruby.Core.Imaging.ScreenMark(1, new(10, 10, 20, 20), "OK", "button");
        d.LastMarks["live"] = new(DateTimeOffset.Now, 0, new(0, 0, 100, 100), new(0, 0, 100, 100), new() { [1] = m });
        Assert.Equal(20, Gruby.Core.Tools.BuiltIn.DesktopTools.MarkFor(d, "live", 1).mark!.CenterX);
        Assert.NotNull(Gruby.Core.Tools.BuiltIn.DesktopTools.MarkFor(d, "live", 2).error);
        d.LastMarks["live"] = new(DateTimeOffset.Now.AddMinutes(-5), 0, new(0, 0, 100, 100), new(0, 0, 100, 100), new() { [1] = m });
        Assert.Null(Gruby.Core.Tools.BuiltIn.DesktopTools.MarkFor(d, "live", 1).mark);
    }
}

public class HydrogenCascadeTests
{
    private sealed class FakeBackend : Gruby.Core.Gemini.Cascade.ICascadeBackend
    {
        public readonly List<(string model, System.Text.Json.Nodes.JsonObject req)> Calls = new();
        public Func<string, int, List<System.Text.Json.Nodes.JsonObject>> Reply = (_, _) => new();
        public Func<string, Exception?> Fail = _ => null;
        public TimeSpan Delay = TimeSpan.Zero;
        public int Spoken;
        public async Task StreamAsync(string model, System.Text.Json.Nodes.JsonObject request, Action<System.Text.Json.Nodes.JsonObject> onChunk, CancellationToken ct)
        {
            int n;
            lock (Calls) { Calls.Add((model, request)); n = Calls.Count; }
            if (Fail(model) is { } ex) throw ex;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            foreach (var c in Reply(model, n)) onChunk(c);
        }
        public Task<byte[]> SpeakAsync(string text, string voice, CancellationToken ct) { Interlocked.Increment(ref Spoken); return Task.FromResult(new byte[4800]); }
    }

    private static System.Text.Json.Nodes.JsonObject Chunk(params System.Text.Json.Nodes.JsonObject[] parts) => new()
    {
        ["candidates"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
        {
            ["content"] = new System.Text.Json.Nodes.JsonObject { ["role"] = "model", ["parts"] = new System.Text.Json.Nodes.JsonArray(parts) }
        })
    };
    private static System.Text.Json.Nodes.JsonObject Text(string t) => new() { ["text"] = t };

    private static Gruby.Core.Gemini.GeminiApiException RateLimit(bool daily = false) => new(429, "RESOURCE_EXHAUSTED", "quota", TimeSpan.FromSeconds(30),
        daily ? new[] { new Gruby.Core.Gemini.QuotaViolation("m", "GenerateRequestsPerDayPerProjectPerModel-FreeTier", "250", "x") } : Array.Empty<Gruby.Core.Gemini.QuotaViolation>());

    private static Gruby.Core.Gemini.Cascade.ModelLadder Ladder() =>
        new(() => new[] { "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite" });

    private static async Task<(Gruby.Core.Gemini.Cascade.CascadeTransport t, List<string> got)> Start(FakeBackend b, Gruby.Core.Gemini.Cascade.ModelLadder ladder)
    {
        var t = new Gruby.Core.Gemini.Cascade.CascadeTransport(new Gruby.Core.Gemini.Cascade.CascadeOptions { Backend = b, Ladder = ladder });
        await t.ConnectAsync(new Uri("wss://x"), new Dictionary<string, string>(), default);
        var setup = Gruby.Core.Gemini.Live.LiveMessages.Setup(new Gruby.Core.Gemini.Live.LiveSetupOptions
        {
            SystemInstruction = "You are Gruby.", Voice = "Kore",
            FunctionDeclarations = { new System.Text.Json.Nodes.JsonObject { ["name"] = "app", ["description"] = "d", ["behavior"] = "BLOCKING" } },
        }, null);
        await t.SendAsync(setup.ToJsonString(), default);
        return (t, new List<string>());
    }

    private static async Task<List<string>> ReadUntil(Gruby.Core.Gemini.Cascade.CascadeTransport t, Func<string, bool> stop, List<string> got, int ms = 5000)
    {
        using var cts = new CancellationTokenSource(ms);
        while (true)
        {
            var m = await t.ReceiveAsync(cts.Token);
            if (m is null) return got;
            got.Add(m);
            if (stop(m)) return got;
        }
    }

    [Fact]
    public async Task A_failed_turn_is_said_out_loud_instead_of_silence()
    {
        var b = new FakeBackend { Fail = _ => new System.Net.Http.HttpRequestException("network down") };
        var (t, got) = await Start(b, Ladder());
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Text("hello").ToJsonString(), default);
        await ReadUntil(t, m => m.Contains("turnComplete"), got);
        Assert.Contains(got, m => m.Contains("outputTranscription") && m.Contains("reach Gemini"));
        Assert.Equal(2, b.Calls.Count); // the network, not the model: one retry on the same model, no ladder walk
        Assert.All(b.Calls, c => Assert.Equal("gemini-4-hydrogen", c.model));
        Assert.Contains(got, m => m.Contains("turnComplete"));
        Assert.True(b.Spoken > 0); // actually spoken, not just shown
        await t.DisposeAsync();
    }

    [Fact]
    public async Task A_timed_out_request_is_said_out_loud_too()
    {
        var b = new FakeBackend { Fail = _ => new TaskCanceledException("HttpClient timeout") };
        var (t, got) = await Start(b, Ladder());
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Text("hello").ToJsonString(), default);
        await ReadUntil(t, m => false, got); // every model times out → said out loud, then hand-off to Gemini Live
        Assert.Contains(got, m => m.Contains("outputTranscription") && m.Contains("Gemini Live"));
        Assert.Equal(new[] { "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite" }, b.Calls.Select(c => c.model));
        Assert.Equal(Gruby.Core.Gemini.Cascade.CascadeTransport.HandOffReason, t.CloseReason);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Answers_speaks_calls_tools_and_keeps_thought_signatures()
    {
        var b = new FakeBackend();
        b.Reply = (model, n) => n == 1
            ? new() { Chunk(Text("⟦play avic")), Chunk(Text("ii⟧ On it. ")), Chunk(new System.Text.Json.Nodes.JsonObject
                { ["functionCall"] = new System.Text.Json.Nodes.JsonObject { ["name"] = "app", ["args"] = new System.Text.Json.Nodes.JsonObject { ["name"] = "spotify" } }, ["thoughtSignature"] = "SIG1" }) }
            : new() { Chunk(Text("Playing now.")) };
        var (t, got) = await Start(b, Ladder());
        await ReadUntil(t, m => m.Contains("setupComplete"), got);
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Text("play avicii").ToJsonString(), default);
        await ReadUntil(t, m => m.Contains("toolCall"), got);
        var call = Gruby.Core.Gemini.Live.LiveMessageParser.Parse(got[^1]).OfType<Gruby.Core.Gemini.Live.ToolCallEvent>().Single().Calls.Single();
        Assert.Equal("app", call.Name);
        Assert.Equal("spotify", call.Args["name"]!.GetValue<string>());
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.ToolResponse(new[] { new Gruby.Core.Gemini.Live.FunctionResponsePayload(call.Id, "app",
            new System.Text.Json.Nodes.JsonObject { ["ok"] = true }, "WHEN_IDLE", Array.Empty<Gruby.Core.Gemini.Live.ImageData>()) }).ToJsonString(), default);
        await ReadUntil(t, m => m.Contains("turnComplete"), got);
        var events = got.SelectMany(Gruby.Core.Gemini.Live.LiveMessageParser.Parse).ToList();
        // text input: no "heard" transcript expected, the ⟦⟧ prefix is still never spoken
        var said = string.Concat(events.OfType<Gruby.Core.Gemini.Live.OutputTranscriptEvent>().Select(e => e.Text));
        Assert.Contains("On it.", said);
        Assert.Contains("Playing now.", said);
        Assert.DoesNotContain("⟦", said);
        Assert.True(events.OfType<Gruby.Core.Gemini.Live.AudioChunkEvent>().Count() >= 2);
        Assert.Equal(2, b.Calls.Count);
        Assert.Equal("gemini-4-hydrogen", b.Calls[0].model);
        var second = b.Calls[1].req.ToJsonString();
        Assert.Contains("SIG1", second);                 // model turn sent back verbatim
        Assert.Contains("functionResponse", second);
        Assert.DoesNotContain("scheduling", second);     // Live-only fields removed
        Assert.DoesNotContain("behavior", second);
        Assert.Contains("thinkingLevel", second);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Out_of_quota_falls_down_the_ladder_then_hands_over_to_live()
    {
        var b = new FakeBackend { Reply = (_, _) => new() { Chunk(Text("Hi!")) } };
        b.Fail = m => m == "gemini-4-hydrogen" ? RateLimit(daily: true) : null;
        var ladder = Ladder();
        var switched = new List<string?>();
        ladder.Switched += (_, to, _) => switched.Add(to);
        var (t, got) = await Start(b, ladder);
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Text("hey").ToJsonString(), default);
        await ReadUntil(t, m => m.Contains("turnComplete"), got);
        Assert.Equal(new[] { "gemini-4-hydrogen", "gemini-3.8-flash" }, b.Calls.Select(c => c.model));
        Assert.Equal("gemini-3.8-flash", switched.Single());
        Assert.Equal("gemini-3.8-flash", ladder.Current);

        b.Fail = _ => RateLimit();
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Text("again").ToJsonString(), default);
        await ReadUntil(t, _ => false, got);              // ends when the transport closes
        Assert.True(ladder.AllResting);
        Assert.Null(switched[^1]);
        Assert.Equal(Gruby.Core.Gemini.Cascade.CascadeTransport.HandOffReason, t.CloseReason);
        // the session must treat it as a reconnect (to Live), never as a fatal quota error
        Assert.DoesNotContain("quota", t.CloseReason!, StringComparison.OrdinalIgnoreCase);
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Talking_over_him_interrupts()
    {
        var b = new FakeBackend { Delay = TimeSpan.FromSeconds(3), Reply = (_, _) => new() { Chunk(Text("A very long answer.")) } };
        var (t, got) = await Start(b, Ladder());
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Text("tell me a story").ToJsonString(), default);
        await Task.Delay(200);
        var loud = Tone(0.3, 300);
        await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Audio(loud).ToJsonString(), default);
        await ReadUntil(t, m => m.Contains("interrupted"), got);
        Assert.Contains(got, m => m.Contains("interrupted"));
        await t.DisposeAsync();
    }

    [Fact]
    public async Task Voice_goes_to_the_model_as_audio_and_the_transcript_comes_back()
    {
        var b = new FakeBackend { Reply = (_, _) => new() { Chunk(Text("⟦what time is it⟧ Half past nine.")) } };
        var (t, got) = await Start(b, Ladder());
        foreach (var f in new[] { Tone(0.3, 600), Tone(0, 1000) })
            for (int i = 0; i < f.Length; i += 3200)
                await t.SendAsync(Gruby.Core.Gemini.Live.LiveMessages.Audio(f.AsSpan(i, Math.Min(3200, f.Length - i))).ToJsonString(), default);
        await ReadUntil(t, m => m.Contains("turnComplete"), got);
        var events = got.SelectMany(Gruby.Core.Gemini.Live.LiveMessageParser.Parse).ToList();
        Assert.Equal("what time is it", events.OfType<Gruby.Core.Gemini.Live.InputTranscriptEvent>().Single().Text);
        Assert.Contains("audio/wav", b.Calls[0].req.ToJsonString());
        await t.DisposeAsync();
    }

    private static byte[] Tone(double amp, int ms)
    {
        int n = 16 * ms;
        var o = new byte[n * 2];
        for (int i = 0; i < n; i++)
        {
            var v = (short)(amp * 32767 * Math.Sin(2 * Math.PI * 220 * i / 16000.0));
            o[2 * i] = (byte)v; o[2 * i + 1] = (byte)(v >> 8);
        }
        return o;
    }

    [Fact]
    public void Heard_prefix_is_split_off_across_chunks()
    {
        var p = new Gruby.Core.Gemini.Cascade.HeardParser(true);
        Assert.Equal("", p.Feed("  ⟦zapni "));
        Assert.Equal("Jasné, zapínam.", p.Feed("hudbu⟧ Jasné, zapínam."));
        Assert.Equal("zapni hudbu", p.Transcript);
        Assert.Equal(" ďalej", p.Feed(" ďalej"));
        var q = new Gruby.Core.Gemini.Cascade.HeardParser(true);
        Assert.Equal("No tag here.", q.Feed("No tag here."));
        Assert.Null(q.Transcript);
    }

    [Fact]
    public void Sentences_are_cut_for_the_voice()
    {
        var sb = new System.Text.StringBuilder("Gemini 3.5 is here. It's fast! And");
        var got = Gruby.Core.Gemini.Cascade.SentenceSplitter.TakeComplete(sb);
        Assert.Equal(new[] { "Gemini 3.5 is here.", "It's fast!" }, got);
        Assert.Equal(" And", sb.ToString());
        Assert.Equal("Look at this a link", Gruby.Core.Gemini.Cascade.SentenceSplitter.Speakable("**Look** at this 🎉 https://x.com/y"));
    }

    [Fact]
    public void Ladder_rests_models_and_comes_back()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var l = Ladder();
        l.Now = () => now;
        l.Failed("gemini-4-hydrogen", RateLimit());
        Assert.Equal("gemini-3.8-flash", l.Current);
        now = now.AddSeconds(31);
        Assert.Equal("gemini-4-hydrogen", l.Current);
        l.Failed("gemini-4-hydrogen", RateLimit(daily: true));
        now = now.AddHours(3);
        Assert.Equal("gemini-3.8-flash", l.Current);   // daily limit: rests until midnight Pacific
        l.Failed("gemini-4-hydrogen", new Gruby.Core.Gemini.GeminiApiException(401, "UNAUTHENTICATED", "API key not valid", null, Array.Empty<Gruby.Core.Gemini.QuotaViolation>()));
        Assert.Equal("gemini-3.8-flash", l.Current);   // a bad key isn't a model problem: no switching around
    }

    [Fact]
    public void Segmenter_finds_speech_and_ignores_clicks()
    {
        var s = new Gruby.Core.Gemini.Cascade.UtteranceSegmenter();
        var got = new List<byte[]>();
        s.Utterance += got.Add;
        void Feed(byte[] pcm) { for (int i = 0; i < pcm.Length; i += 640) s.Feed(pcm.AsSpan(i, Math.Min(640, pcm.Length - i)).ToArray(), DateTimeOffset.Now); }
        Feed(Tone(0, 500)); Feed(Tone(0.3, 60)); Feed(Tone(0, 1000));      // a click
        Assert.Empty(got);
        Feed(Tone(0.3, 800)); Feed(Tone(0, 1000));                          // a sentence
        Assert.Single(got);
        Assert.InRange(got[0].Length / 32, 800, 2200);
    }
}
