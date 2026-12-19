using System.Text.Json.Nodes;
using Gruby.Core.Config;
using Gruby.Core.Desktop;
using Gruby.Core.Orchestration;
using Gruby.Core.Platform;
using Gruby.Core.Security;
using Gruby.Core.Tools;
using Gruby.Core.Tools.BuiltIn;
using Xunit;

namespace Gruby.Core.Tests;

public class FastCommandsTests
{
    private static FastCommand Must(string heard)
    {
        var c = FastCommands.Parse(heard);
        Assert.True(c is not null, $"expected a command for \"{heard}\"");
        return c!;
    }

    private static string? Arg(FastCommand c, string key) => c.Args?[key]?.ToString();

    // The first three are exactly what Whisper tiny wrote for synthetic speech in the dev sandbox.
    [Theory]
    [InlineData("Groupie Open Spotify")]
    [InlineData("Gruby, open Spotify.")]
    [InlineData("Hey Gruby, launch Spotify please.")]
    [InlineData("okay open spotify for me")]
    [InlineData("Grouping Open Spotify")]
    [InlineData("Groupie opens Spotify.")]
    public void Open_an_app_by_name(string heard)
    {
        var c = Must(heard);
        Assert.Equal(FastKind.Open, c.Kind);
        Assert.Equal("app", c.Tool);
        Assert.Equal("launch", Arg(c, "action"));
        Assert.Equal("Spotify", Arg(c, "name"));
        Assert.Null(c.Rest);
    }

    [Theory]
    [InlineData("Open YouTube.", "https://www.youtube.com")]
    [InlineData("go to github dot com", "https://github.com")]
    [InlineData("open reddit.com", "https://reddit.com")]
    [InlineData("Gruby open gmail", "https://mail.google.com")]
    public void Open_a_site(string heard, string url)
    {
        var c = Must(heard);
        Assert.Equal("open", Arg(c, "action"));
        Assert.Equal(url, Arg(c, "name"));
    }

    [Fact]
    public void Settings_opens_through_its_windows_link() => Assert.Equal("ms-settings:", Arg(Must("open settings"), "name"));

    [Theory]
    [InlineData("Pause the music. Pause the music", "play_pause")] // Whisper's repeat
    [InlineData("Pause the music. Pause the", "play_pause")]
    [InlineData("pause", "play_pause")]
    [InlineData("resume the song", "play_pause")]
    [InlineData("play", "play_pause")]
    [InlineData("stop the music", "play_pause")]
    [InlineData("Next song.", "next_track")]
    [InlineData("skip this song", "next_track")]
    [InlineData("previous track", "previous_track")]
    [InlineData("go back a song", "previous_track")]
    [InlineData("Turn the volume up.", "volume_up")]
    [InlineData("louder please", "volume_up")]
    [InlineData("turn it down", "volume_down")]
    [InlineData("mute", "mute")]
    [InlineData("unmute the sound", "unmute")]
    public void Media_and_volume(string heard, string action)
    {
        var c = Must(heard);
        Assert.Null(c.Rest);
        Assert.Equal("system", c.Tool);
        Assert.Equal(action, Arg(c, "action"));
    }

    [Theory]
    [InlineData("set the volume to 30 percent", 30)]
    [InlineData("volume 75", 75)]
    [InlineData("volume fifty", 50)]
    [InlineData("turn the volume to twenty five", 25)]
    [InlineData("volume to 40%", 40)]
    public void Volume_level(string heard, int level)
    {
        var c = Must(heard);
        Assert.Equal("volume", Arg(c, "action"));
        Assert.Equal(level, c.Args!["level"]!.GetValue<int>());
    }

    [Fact]
    public void First_part_now_the_rest_to_the_model()
    {
        var c = Must("Open YouTube and play some lofi");
        Assert.Equal("https://www.youtube.com", Arg(c, "name"));
        Assert.Equal("play some lofi", c.Rest);

        var d = Must("Gruby, open Spotify. Play something by Avicii.");
        Assert.Equal("Spotify", Arg(d, "name"));
        Assert.Equal("Play something by Avicii", d.Rest);
    }

    [Theory]
    [InlineData("Stop.")]
    [InlineData("stop talking")]
    [InlineData("never mind")]
    [InlineData("Gruby stop")]
    public void Stop(string heard) => Assert.Equal(FastKind.Stop, Must(heard).Kind);

    // Anything that depends on context, needs choosing, or isn't a whole command is left to the model.
    [Theory]
    [InlineData("")]
    [InlineData("Thank you.")]
    [InlineData("open the file I sent you")]
    [InlineData("open a new tab")]
    [InlineData("open it")]
    [InlineData("open my email")]
    [InlineData("open that game we played yesterday and the other one")]
    [InlineData("play some music")]
    [InlineData("play music")]
    [InlineData("don't stop")]
    [InlineData("I think we should stop")]
    [InlineData("stop and open chrome instead")]
    [InlineData("go to the settings page")]
    [InlineData("start the timer")]
    [InlineData("run the tests")]
    [InlineData("what's the weather like")]
    [InlineData("open spotify's settings")]
    [InlineData("set the volume to 300")]
    // what Whisper tiny made of Slovak commands with language=en: must not trigger anything
    [InlineData("There's a problem")]
    [InlineData("post it on the bus")]
    [InlineData("I'll share the recipe.")]
    [InlineData("Blobby, and your support TV")]
    [InlineData("great job")]
    [InlineData("grab the red one")]
    public void Not_a_quick_command(string heard) => Assert.Null(FastCommands.Parse(heard));

    [Theory]
    [InlineData("app", "launch", "Spotify", "app", "launch", "spotify.exe")]
    [InlineData("app", "launch", "Spotify", "app", "open", "spotify:")]
    [InlineData("app", "open", "https://www.youtube.com", "app", "open", "youtube.com/")]
    [InlineData("app", "open", "ms-settings:", "app", "launch", "Settings")]
    public void Model_calls_for_the_same_thing_match(string t1, string a1, string n1, string t2, string a2, string n2) =>
        Assert.Equal(FastCommands.EffectKey(t1, new JsonObject { ["action"] = a1, ["name"] = n1 }),
                     FastCommands.EffectKey(t2, new JsonObject { ["action"] = a2, ["name"] = n2 }));

    [Fact]
    public void Media_keys_through_the_keyboard_tool_match_too()
    {
        Assert.Equal("system:play_pause", FastCommands.EffectKey("keyboard", new JsonObject { ["action"] = "press", ["key"] = "MEDIA_PLAY_PAUSE" }));
        Assert.Equal("system:play_pause", FastCommands.EffectKey("system", new JsonObject { ["action"] = "stop_media" }));
        Assert.Null(FastCommands.EffectKey("keyboard", new JsonObject { ["action"] = "type", ["text"] = "hello" }));
        Assert.NotEqual(FastCommands.EffectKey("app", new JsonObject { ["action"] = "launch", ["name"] = "Spotify" }),
                        FastCommands.EffectKey("app", new JsonObject { ["action"] = "launch", ["name"] = "Discord" }));
    }

    // ===================================================================== ledger

    private static JsonObject Sys(string action) => new() { ["action"] = action };

    [Fact]
    public async Task Model_call_after_the_local_one_is_not_done_twice()
    {
        var l = new FastLedger();
        Assert.True(l.TryBegin("system", Sys("play_pause"), "paused the media"));
        l.Complete("system", Sys("play_pause"), new JsonObject { ["ok"] = true });

        var r = await l.TakeMatchAsync("system", Sys("play_pause"));
        Assert.NotNull(r);
        Assert.True(r!["done_locally"]!.GetValue<bool>());
        Assert.Contains("NOT done again", r["note"]!.ToString());
        Assert.Null(await l.TakeMatchAsync("system", Sys("play_pause"))); // one match per local action
    }

    [Fact]
    public async Task Model_call_while_the_local_one_runs_waits_for_it()
    {
        var l = new FastLedger();
        var args = new JsonObject { ["action"] = "launch", ["name"] = "Spotify" };
        Assert.True(l.TryBegin("app", args, "opened Spotify"));
        var waiting = l.TakeMatchAsync("app", new JsonObject { ["action"] = "launch", ["name"] = "spotify" });
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        l.Complete("app", args, new JsonObject { ["launched"] = "Spotify" });
        var r = await waiting;
        Assert.Equal("Spotify", r!["launched"]!.ToString());
    }

    [Fact]
    public async Task Failed_local_attempt_lets_the_model_do_it()
    {
        var l = new FastLedger();
        Assert.True(l.TryBegin("app", new JsonObject { ["action"] = "launch", ["name"] = "Spot If I" }, "opened Spot If I"));
        var waiting = l.TakeMatchAsync("app", new JsonObject { ["action"] = "launch", ["name"] = "Spot If I" });
        l.Complete("app", new JsonObject { ["action"] = "launch", ["name"] = "Spot If I" }, null);
        Assert.Null(await waiting);
    }

    [Fact]
    public async Task Local_command_is_skipped_when_the_model_already_did_it()
    {
        var l = new FastLedger();
        Assert.Null(await l.TakeMatchAsync("system", Sys("next_track"))); // the model was faster and ran it
        Assert.False(l.TryBegin("system", Sys("next_track"), "skipped"));
    }

    [Fact]
    public async Task Old_local_actions_expire()
    {
        var now = DateTimeOffset.Now;
        var l = new FastLedger(() => now);
        l.TryBegin("system", Sys("volume_up"), "turned the volume up");
        l.Complete("system", Sys("volume_up"), new JsonObject());
        now += FastLedger.Window + TimeSpan.FromSeconds(1);
        Assert.Null(await l.TakeMatchAsync("system", Sys("volume_up")));
    }

    // ===================================================================== the fast caller never shows off

    private sealed class FakeApps : IAppLauncher
    {
        public readonly List<string> Launched = new(), Opened = new();
        public IReadOnlyList<InstalledApp> FindApps(string query, int max = 10) => Array.Empty<InstalledApp>();
        public Task<(bool ok, string message, int? pid)> LaunchAsync(string nameOrPath, string? arguments, CancellationToken ct)
        { Launched.Add(nameOrPath); return Task.FromResult((true, nameOrPath, (int?)42)); }
        public bool OpenWithDefault(string pathOrUrl) { Opened.Add(pathOrUrl); return true; }
    }

    [Fact]
    public async Task Fast_path_opens_directly_even_in_hands_on_mode()
    {
        var apps = new FakeApps();
        var settings = new GrubySettings { HandsOn = true };
        var d = new DesktopContext { Apps = apps, Lease = new DesktopLease(), Settings = () => settings };
        var app = DesktopTools.Create(d).Single(t => t.Name == "app");
        var ctx = new ToolContext
        {
            Caller = ToolCaller.Fast, CancellationToken = CancellationToken.None,
            Permissions = new PermissionEngine(() => settings, new DenyAllConfirmationBroker()),
        };
        var open = Must("open youtube");
        var r1 = await app.Handler(open.Args!, ctx);
        var r2 = await app.Handler(Must("open spotify").Args!, ctx);
        Assert.True(r1.Ok, r1.Error);
        Assert.True(r2.Ok, r2.Error);
        Assert.Equal(new[] { "https://www.youtube.com" }, apps.Opened);
        Assert.Equal(new[] { "Spotify" }, apps.Launched);
    }
}
