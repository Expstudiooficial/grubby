using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Gruby.Core.Audio;
using Gruby.Core.Tools;

namespace Gruby.App.Ui;

/// <summary>The Tools page: make songs, play sounds, switch tools on and off, manage custom tools.</summary>
public partial class DashboardWindow
{
    // Tools Gruby needs to run at all; switching them off would only break him.
    private static readonly HashSet<string> CoreTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "stop_listening", "ask_user", "report_progress", "finish_task", "update_task", "get_task_status", "cancel_task",
        "resume_task", "mission", "hands_on", "my_tools",
    };

    private CancellationTokenSource? _toolsCts;
    private TextBlock? _toolsStatus;

    private Panel ToolCard(string title, string? hint = null)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("SectionHeader"), Margin = new Thickness(0, 0, 0, 8) });
        if (hint is not null) Hint(body, hint);
        ToolsPanel.Children.Add(new Border { Style = (Style)Application.Current.FindResource("CardBorder"), Margin = new Thickness(0, 0, 0, 14), Child = body });
        return body;
    }

    private static WrapPanel Buttons(Panel p)
    {
        var w = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        p.Children.Add(w);
        return w;
    }

    private Button Btn(Panel p, string text, Func<Task> click, string style = "BaseButton")
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.FindResource(style), Margin = new Thickness(0, 0, 6, 6) };
        b.Click += async (_, _) =>
        {
            try { await click(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SetToolsStatus("⚠ " + ex.Message); }
        };
        p.Children.Add(b);
        return b;
    }

    private void SetToolsStatus(string text) { if (_toolsStatus is not null) _toolsStatus.Text = text; }

    private async Task RunTool(string name, JsonObject args, string busy)
    {
        _toolsCts?.Cancel();
        _toolsCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        SetToolsStatus(busy);
        var r = await _host.Tools.InvokeAsync(name, args, new ToolCaller("dashboard", ToolAudience.Live), _toolsCts.Token);
        if (!r.Ok) { SetToolsStatus("⚠ " + r.Error); return; }
        var d = r.Data;
        string? saved = d?["saved_to"]?.ToString() ?? d?["saving_to"]?.ToString();
        SetToolsStatus(saved is not null ? "🎵 Playing · saved to " + saved : "✓ " + (d?["status"]?.ToString() ?? "Done"));
    }

    private void BuildTools()
    {
        ToolsPanel.Children.Clear();
        var styles = SongMaker.Styles.Select(x => x.Name).ToArray();

        _toolsStatus = new TextBlock { Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap,
            Text = "Everything here also works by voice: “Gruby, sing me a song about my cat”, “play some rain sounds”, “airhorn!”." };
        ToolsPanel.Children.Add(_toolsStatus);

        // ---------------------------------------------------------------- songs
        var p = ToolCard("🎤 Make a song",
            "Write lyrics (one line per line) and pick a style. “Gruby sings it”: he records the lyrics quietly in his own voice, the song is " +
            "made in the background (you hear nothing meanwhile), then he introduces it and it plays. Saved to Music\\Gruby Songs. " +
            "“Offline voice” uses the Windows voice instead (works without a connection, but it's a robot).");
        var lyrics = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96, MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = "Coffee in the morning, sunlight on my face\nGruby on the desktop, helping me keep pace\nClicking all the buttons, singing all day long\nEvery little moment deserves a little song" };
        p.Children.Add(lyrics);
        var style = new ComboBox { ItemsSource = styles, SelectedIndex = 0, Width = 150, HorizontalAlignment = HorizontalAlignment.Left };
        Row(p, "Style", style);
        var row = Buttons(p);
        Btn(row, "🎙 Gruby sings it", async () =>
        {
            var text = lyrics.Text.Trim();
            if (text.Length == 0) { SetToolsStatus("Write some lyrics first."); return; }
            if (!_host.Brain.IsActive) await _host.Brain.ActivateAsync("dashboard");
            await _host.Brain.SendTextAsync($"Sing this as a {style.SelectedItem} song with the sing tool (voice gruby), then perform it:\n{text}");
            SetToolsStatus("Gruby is recording it and making the song. It plays in a few seconds 🎶");
        }, "AccentButton");
        Btn(row, "🤖 Offline voice", () => RunTool("sing", new JsonObject
        {
            ["lyrics"] = lyrics.Text.Trim(), ["style"] = style.SelectedItem as string ?? "pop", ["voice"] = "robot",
        }, "Making the song… (a few seconds)"));
        Btn(row, "■ Stop", () => RunTool("music", new JsonObject { ["action"] = "stop" }, "Stopping…"), "GhostButton");
        Btn(row, "📂 Songs folder", () =>
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Gruby Songs");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            return Task.CompletedTask;
        }, "GhostButton");
        var singer = new ComboBox { ItemsSource = new[] { "gruby", "robot" }, SelectedItem = _host.Settings.Current.SingVoice, ToolTip = "gruby = his real Gemini voice; robot = offline Windows voice", Width = 150, HorizontalAlignment = HorizontalAlignment.Left };
        singer.SelectionChanged += (_, _) =>
        {
            if (singer.SelectedItem is not string v) return;
            _host.Settings.Update(x => x.SingVoice = v);
            _edit.SingVoice = v;
            SetToolsStatus(v == "gruby" ? "Gruby sings songs himself from now on." : "Songs use the robot singer from now on.");
        };
        Row(p, "When you ask by voice, who sings", singer);

        // ---------------------------------------------------------------- jam
        p = ToolCard("🥁 Jam", "Instrumental backing tracks, made fresh every time.");
        row = Buttons(p);
        foreach (var s in styles)
            Btn(row, s, () => RunTool("music", new JsonObject { ["action"] = "jam", ["style"] = s, ["bars"] = 16 }, $"Making a {s} jam…"));
        Btn(row, "■ Stop", () => RunTool("music", new JsonObject { ["action"] = "stop" }, "Stopping…"), "GhostButton");

        // ---------------------------------------------------------------- soundboard
        p = ToolCard("🔊 Soundboard");
        row = Buttons(p);
        foreach (var fx in Synth.EffectNames)
            Btn(row, fx.Replace('_', ' '), () => RunTool("sound_effect", new JsonObject { ["name"] = fx }, ""));

        p = ToolCard("🌧 Ambience", "Background sound that loops for 30 minutes (or until you stop it).");
        row = Buttons(p);
        foreach (var a in Synth.AmbienceNames)
            Btn(row, a.Replace('_', ' '), () => RunTool("ambience", new JsonObject { ["action"] = "start", ["kind"] = a }, ""));
        Btn(row, "■ Stop", () => RunTool("ambience", new JsonObject { ["action"] = "stop" }, ""), "GhostButton");

        // ---------------------------------------------------------------- on/off
        p = ToolCard("🧰 Gruby's tools",
            "Untick a tool to stop Gruby using it. It's blocked straight away; he stops seeing it from the next conversation.");
        var disabled = _host.Settings.Current.DisabledTools;
        var list = new WrapPanel();
        foreach (var t in _host.Tools.All().Where(t => !CoreTools.Contains(t.Name)))
        {
            var name = t.Name;
            var desc = t.Description.Split('.', 2)[0];
            var c = new CheckBox { Content = name, IsChecked = !disabled.Contains(name, StringComparer.OrdinalIgnoreCase), Width = 190,
                Margin = new Thickness(0, 3, 8, 3), ToolTip = desc };
            c.Click += (_, _) =>
            {
                bool on = c.IsChecked == true;
                List<string> Next(List<string> cur)
                {
                    var l = cur.Where(x => !x.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (!on) l.Add(name);
                    return l;
                }
                _host.Settings.Update(x => x.DisabledTools = Next(x.DisabledTools));
                _edit.DisabledTools = Next(_edit.DisabledTools);
                SetToolsStatus(on ? $"“{name}” is on." : $"“{name}” is off.");
            };
            list.Children.Add(c);
        }
        p.Children.Add(list);

        // ---------------------------------------------------------------- custom
        p = ToolCard("✨ Custom tools",
            "Make your own: ask Gruby (“make a tool that searches my school site for {topic}”) or drop JSON files in the folder. " +
            "Kinds: open (a link with {placeholders}), recipe (steps Gruby follows), command (PowerShell, always asks you first), http (reads a URL).");
        var mine = _host.CustomTools.All();
        if (mine.Count == 0) Hint(p, "No custom tools yet.");
        foreach (var t in mine)
        {
            var r = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var del = new Button { Content = "Delete", Style = (Style)Application.Current.FindResource("DangerButton"), Margin = new Thickness(8, 0, 0, 0) };
            var tool = t;
            del.Click += (_, _) =>
            {
                if (MessageBox.Show(this, $"Delete the custom tool “{tool.Name}”?", "Gruby", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                _host.CustomTools.Delete(tool.Name);
                BuildTools();
            };
            DockPanel.SetDock(del, Dock.Right);
            r.Children.Add(del);
            r.Children.Add(new TextBlock { Text = $"{tool.Name}  ·  {tool.Kind}  ·  {tool.Description}", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            p.Children.Add(r);
        }
        row = Buttons(p);
        Btn(row, "📂 Open custom tools folder", () =>
        {
            _host.CustomTools.WriteExample();
            Process.Start(new ProcessStartInfo(_host.CustomTools.Folder) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        Btn(row, "↻ Refresh", () => { BuildTools(); return Task.CompletedTask; }, "GhostButton");
    }
}
