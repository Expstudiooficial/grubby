using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Gruby.Core.Config;
using ThemeMode = Gruby.Core.Config.ThemeMode;
using Gruby.Core.Diagnostics;
using Gruby.Core.Memory;
using Gruby.Core.Orchestration;
using Gruby.Core.Persona;
using Gruby.Core.Security;
using Gruby.Core.Tasks;

namespace Gruby.App.Ui;

public partial class DashboardWindow : Window
{
    private readonly GrubyHost _host;
    private readonly Action _onSettingsSaved;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private GrubySettings _edit;
    private bool _loadingChats;
    private bool _chatDirty;

    public DashboardWindow(GrubyHost host, Action onSettingsSaved)
    {
        _host = host;
        _onSettingsSaved = onSettingsSaved;
        _edit = host.Settings.Current.Clone();
        InitializeComponent();
        MemKind.ItemsSource = MemoryStore.Kinds;
        MemKind.SelectedIndex = 0;

        host.Brain.StateChanged += _ => Ui(UpdateHeader);
        host.Brain.TurnCompleted += () => Ui(LoadChat);
        host.Brain.ChatChanged += _ => Ui(LoadChats);
        host.Memory.Changed += () => Ui(() => { if (MemoryTab.IsSelected) LoadMemories(); });
        host.Tasks.TaskChanged += t => Ui(() =>
        {
            if (TasksTab.IsSelected) LoadTasks();
            if (ChatTab.IsSelected && t.ChatId == _host.Brain.ConversationId) _chatDirty = true;
        });
        host.Automations.Changed += () => Ui(() => { if (TasksTab.IsSelected) LoadAutomations(); });
        Log.EntryWritten += e => Ui(() =>
        {
            if (!ActivityTab.IsSelected) return;
            LogList.Items.Add($"{e.Time:HH:mm:ss} {e.Level,-5} [{e.Category}] {e.Message}");
            while (LogList.Items.Count > 500) LogList.Items.RemoveAt(0);
        });
        Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs) { SyncNav(); RefreshSelected(); } };
        StateChanged += (_, _) =>
        {
            // WindowChrome lets a maximized window spill past the screen edge; pad it back in.
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };
        _refresh.Tick += (_, _) =>
        {
            UpdateHeader();
            if (UsageTab.IsSelected) LoadUsage();
            if (_chatDirty && ChatTab.IsSelected) { _chatDirty = false; LoadChat(); } // subagent progress, at most every 2 s
        };
        _refresh.Start();
        Loaded += (_, _) => { LoadChats(); BuildSettings(); UpdateHeader(); InitAutomationForm(); };
        SourceInitialized += (_, _) => Gruby.Windows.Windowing.WindowStyles.ExcludeFromCapture(new System.Windows.Interop.WindowInteropHelper(this).Handle);
    }

    private void Ui(Action a) { if (Dispatcher.CheckAccess()) a(); else Dispatcher.BeginInvoke(a); }

    // ================================================================ chrome & navigation

    private void Min_Click(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Max_Click(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object s, RoutedEventArgs e) => Close();

    private (RadioButton Nav, TabItem Tab)[] Pages => new[]
    {
        (NavChat, ChatTab), (NavTasks, TasksTab), (NavMemory, MemoryTab), (NavTools, ToolsTab), (NavUsage, UsageTab), (NavActivity, ActivityTab), (NavSettings, SettingsTab),
    };

    private void Nav_Checked(object s, RoutedEventArgs e)
    {
        if (Tabs is null) return; // fires during InitializeComponent
        foreach (var (nav, tab) in Pages) if (ReferenceEquals(nav, s)) tab.IsSelected = true;
    }

    private void SyncNav()
    {
        foreach (var (nav, tab) in Pages)
            if (tab.IsSelected)
            {
                if (nav.IsChecked != true) nav.IsChecked = true;
                HeaderTitle.Text = (string)tab.Header;
            }
    }

    private System.Windows.Media.Animation.Storyboard? _pulse;

    private void SetStatus(Brush color, bool pulse)
    {
        StatusDot.Fill = color; StatusPulse.Fill = color;
        if (pulse == (_pulse is not null)) return;
        if (!pulse) { _pulse!.Stop(); _pulse = null; StatusPulse.Opacity = 0.35; StatusPulseScale.ScaleX = StatusPulseScale.ScaleY = 1; return; }
        if (_host.Settings.Current.ReducedMotion) return;
        var sb = new System.Windows.Media.Animation.Storyboard { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
        void Add(DependencyObject target, string path, double from, double to)
        {
            var a = new System.Windows.Media.Animation.DoubleAnimation(from, to, TimeSpan.FromSeconds(1.4))
            { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } };
            System.Windows.Media.Animation.Storyboard.SetTarget(a, target);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(a, new PropertyPath(path));
            sb.Children.Add(a);
        }
        Add(StatusPulse, "Opacity", 0.6, 0);
        Add(StatusPulse, "(UIElement.RenderTransform).(ScaleTransform.ScaleX)", 0.6, 2.2);
        Add(StatusPulse, "(UIElement.RenderTransform).(ScaleTransform.ScaleY)", 0.6, 2.2);
        sb.Begin(this, true);
        _pulse = sb;
    }

    public void ShowTab(string? which)
    {
        if (which is null) return;
        if (which.StartsWith("tasks")) { TasksTab.IsSelected = true; var id = which.Contains(':') ? which[(which.IndexOf(':') + 1)..] : null;
            LoadTasks(); LoadAutomations(); if (id is not null) TaskGrid.SelectedItem = TaskGrid.Items.Cast<AgentTask>().FirstOrDefault(t => t.Id == id); }
        else if (which == "settings") SettingsTab.IsSelected = true;
        else if (which == "tools") ToolsTab.IsSelected = true;
        else if (which == "chat") ChatTab.IsSelected = true;
    }

    private void RefreshSelected()
    {
        if (ChatTab.IsSelected) LoadChat();
        else if (TasksTab.IsSelected) { LoadTasks(); LoadAutomations(); }
        else if (MemoryTab.IsSelected) LoadMemories();
        else if (ToolsTab.IsSelected) BuildTools();
        else if (UsageTab.IsSelected) LoadUsage();
        else if (ActivityTab.IsSelected) LoadActivity();
    }

    private void UpdateHeader()
    {
        var (key, src) = _host.GetApiKeyWithSource();
        var openAi = _host.Settings.Current.Provider == AiProvider.OpenAI;
        if (openAi) { key = _host.GetOpenAiKey(); }
        var b = _host.Brain;
        HeaderStatus.Text = openAi
            ? $"{(key is null ? "no OpenAI key yet" : "OpenAI")} · live {_host.Settings.Current.OpenAiLiveModel} · brain {_host.Settings.Current.OpenAiBrainModel}"
            : $"{(key is null ? "no API key yet" : "key: " + src)} · live {_host.ResolvedLiveModel ?? _host.Settings.Current.LiveModel} · worker {_host.ResolveWorkerModel()}";
        var running = _host.Tasks.Active().Count;
        if (key is null)
        {
            StatusText.Text = "Needs an API key"; StatusSub.Text = openAi ? "Settings → AI provider → OpenAI key" : "Settings → Gemini API key";
            SetStatus((Brush)FindResource("Warn"), false);
        }
        else if (b.IsActive)
        {
            StatusText.Text = "In a conversation";
            StatusSub.Text = running > 0 ? $"{running} background task{(running == 1 ? "" : "s")} running" : "say “Gruby, stop listening” to end";
            SetStatus((Brush)FindResource("Accent"), true);
        }
        else if (b.MicMuted)
        {
            StatusText.Text = "Microphone muted"; StatusSub.Text = "unmute from the tray icon";
            SetStatus((Brush)FindResource("Muted"), false);
        }
        else
        {
            StatusText.Text = "Listening for “Hey Gruby”";
            StatusSub.Text = running > 0 ? $"{running} background task{(running == 1 ? "" : "s")} running" : "nothing is sent until then";
            SetStatus((Brush)FindResource("Ok"), running > 0);
        }
        TalkLabel.Text = b.IsActive ? "End conversation" : "Talk to Gruby";
    }

    private void Talk_Click(object s, RoutedEventArgs e)
    {
        if (_host.Brain.IsActive) _ = _host.Brain.DeactivateAsync("dashboard"); else _ = _host.Brain.ActivateAsync("dashboard");
    }

    private void Emergency_Click(object s, RoutedEventArgs e) => _host.KillSwitch.Trigger("dashboard button");

    // ================================================================ chat

    private sealed record ChatItem(string Id, string Display);
    private sealed record ChatBubble(string Meta, string Text, Brush Bubble, Brush Outline, Brush TextBrush, HorizontalAlignment Align, Visibility AvatarVis,
        string? Detail = null)
    {
        public Visibility DetailVis => string.IsNullOrEmpty(Detail) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LoadChats()
    {
        _loadingChats = true;
        try
        {
            _host.Memory.EnsureChat(_host.Brain.ConversationId);
            var chats = _host.Memory.ListChats();
            ChatPicker.ItemsSource = chats.Select(c => new ChatItem(c.Id, $"{c.Title} ({c.Lines})")).ToList();
            ChatPicker.SelectedItem = ((List<ChatItem>)ChatPicker.ItemsSource).FirstOrDefault(c => c.Id == _host.Brain.ConversationId);
            ChatPicker.Visibility = chats.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _loadingChats = false; }
        LoadChat();
    }

    private void LoadChat()
    {
        var id = _host.Brain.ConversationId;
        var chat = _host.Memory.GetChat(id);
        ChatTitle.Text = chat?.Title ?? "Gruby";
        ChatHint.Text = _host.Settings.Current.ChatMode == ChatMode.OneChat
            ? "One ongoing conversation: every “Hey Gruby” continues right here."
            : "A new chat starts each time you wake Gruby (change in Settings → Conversation).";
        ChatSummary.Text = string.IsNullOrWhiteSpace(chat?.Summary) ? "(nothing summarized yet)" : chat!.Summary;
        var userBg = (Brush)FindResource("AccentSoft");
        var grubyBg = (Brush)FindResource("Card");
        var line = (Brush)FindResource("Line");
        var fg = (Brush)FindResource("Fg");
        var lines = _host.Memory.LastLines(id, 400);
        var items = lines.Select(l => (l.Time, l.Role == "user"
            ? new ChatBubble($"You · {l.Time.LocalDateTime:ddd d MMM HH:mm}", l.Text, userBg, Brushes.Transparent, fg, HorizontalAlignment.Right, Visibility.Collapsed)
            : new ChatBubble($"Gruby · {l.Time.LocalDateTime:ddd d MMM HH:mm}", l.Text, grubyBg, line, fg, HorizontalAlignment.Left, Visibility.Visible))).ToList();
        // Subagents live in the chat they were started from: one card each, updated as they work.
        var since = lines.Count > 0 ? lines[0].Time : DateTimeOffset.MinValue;
        var agentBg = (Brush)FindResource("AccentSoft");
        var accent = (Brush)FindResource("Accent");
        foreach (var t in _host.Tasks.List().Where(t => t.ChatId == id && t.Created >= since))
            items.Add((t.Created, new ChatBubble(
                $"🤖 Subagent · {StatusWord(t.Status)} · {t.Steps} steps · {t.Model}",
                t.Title + (t.Question is not null ? "\n❓ " + t.Question : t.ResultSummary is not null ? "\n" + Clip(t.ResultSummary, 600) : t.Error is not null ? "\n⚠ " + Clip(t.Error, 300) : ""),
                agentBg, accent, fg, HorizontalAlignment.Left, Visibility.Visible,
                string.Join("\n", t.Progress.TakeLast(t.Status is AgentTaskStatus.Running or AgentTaskStatus.Queued ? 4 : 2).Select(p => $"{p.Time.LocalDateTime:HH:mm:ss}  {Clip(p.Message, 140)}")))));
        ChatList.ItemsSource = items.OrderBy(x => x.Item1).Select(x => x.Item2).ToList();
        if (ChatList.Items.Count > 0) ChatList.ScrollIntoView(ChatList.Items[^1]);
    }

    private async void ChatPicker_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (_loadingChats || ChatPicker.SelectedItem is not ChatItem c || c.Id == _host.Brain.ConversationId) return;
        _host.Settings.Update(x => x.ActiveChatId = c.Id);
        await _host.Brain.SwitchChatAsync(c.Id);
        LoadChat();
    }

    private async void NewChat_Click(object s, RoutedEventArgs e)
    {
        var id = GrubyBrain.NewChatId();
        _host.Memory.EnsureChat(id);
        _host.Settings.Update(x => x.ActiveChatId = id);
        await _host.Brain.SwitchChatAsync(id);
        LoadChats();
    }

    private void ExportChat_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "gruby-chat.txt", Filter = "Text|*.txt" };
        if (dlg.ShowDialog(this) != true) return;
        File.WriteAllLines(dlg.FileName, _host.Memory.Transcript(_host.Brain.ConversationId)
            .Select(l => $"[{l.Time.LocalDateTime:yyyy-MM-dd HH:mm}] {(l.Role == "user" ? "You" : "Gruby")}: {l.Text}"));
    }

    private async void ClearChat_Click(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Delete this chat's history and summary? Long-term memories stay (manage them in Memory).",
                "Clear chat", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        var id = _host.Brain.ConversationId;
        _host.Memory.DeleteChat(id);
        await _host.Brain.SwitchChatAsync(id);
        LoadChats();
    }

    private void ChatInput_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { SendChat_Click(s, e); e.Handled = true; } }

    private void SendChat_Click(object s, RoutedEventArgs e)
    {
        var t = ChatInput.Text.Trim();
        if (t.Length == 0) return;
        ChatInput.Clear();
        _ = _host.Brain.SendTextAsync(t);
    }

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static string StatusWord(AgentTaskStatus s) => s switch
    {
        AgentTaskStatus.Queued => "queued",
        AgentTaskStatus.Running => "working…",
        AgentTaskStatus.WaitingForUser => "needs you",
        AgentTaskStatus.Completed => "done ✓",
        AgentTaskStatus.Failed => "failed",
        _ => s.ToString().ToLowerInvariant(),
    };

    // ================================================================ automations

    private static readonly (string Label, string Trigger, string Hint)[] TriggerChoices =
    {
        ("In … minutes", "in_minutes", "20"),
        ("At a time", "at", "18:30"),
        ("Every … minutes", "every", "60"),
        ("Daily at", "daily", "09:00"),
        ("When Windows starts", "windows_startup", ""),
        ("When Gruby starts", "gruby_start", ""),
        ("When I open this app", "app_opened", ""),
        ("When a window opens", "window_opened", "app or title"),
        ("When I'm idle (min)", "idle", "15"),
        ("When I come back (min away)", "return", "10"),
        ("When a file changes", "file_changed", @"C:\path"),
    };
    /// <summary>A few of the Kokoro v1.0 speakers (ids from the sherpa-onnx voice list).</summary>
    private static readonly (string name, int id)[] NeuralVoices =
    {
        ("Puck (male, US)", 18), ("Michael (male, US)", 16), ("Adam (male, US)", 11), ("Fenrir (male, US)", 14), ("Onyx (male, US)", 17),
        ("George (male, UK)", 26), ("Heart (female, US)", 3), ("Bella (female, US)", 2), ("Nova (female, US)", 7), ("Emma (female, UK)", 21),
    };
    private static readonly (string Label, string Do)[] ActionChoices =
    {
        ("Gruby says / reminds", "say"), ("Gruby does a job", "do"), ("Open app / file / URL", "open"), ("Wake Gruby to talk", "wake"),
    };

    private void InitAutomationForm()
    {
        AutoTrigger.ItemsSource = TriggerChoices.Select(t => t.Label).ToList();
        AutoAction.ItemsSource = ActionChoices.Select(a => a.Label).ToList();
        AutoTrigger.SelectedIndex = 0;
        AutoAction.SelectedIndex = 0;
    }

    private void AutoTrigger_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (AutoTrigger.SelectedIndex < 0) return;
        var c = TriggerChoices[AutoTrigger.SelectedIndex];
        AutoValue.IsEnabled = c.Hint.Length > 0;
        AutoValue.Text = c.Hint.Length > 0 && char.IsDigit(c.Hint[0]) ? c.Hint : "";
        AutoValue.ToolTip = c.Hint.Length > 0 ? c.Hint : "(not needed)";
    }

    private void LoadAutomations()
    {
        var list = _host.Automations.List().OrderByDescending(a => a.Enabled).ThenBy(a => a.Created).ToList();
        AutoList.ItemsSource = list;
        AutoCount.Text = list.Count == 0 ? "none yet" : $"{list.Count(a => a.Enabled)} on · {list.Count} total";
    }

    private void AutoAdd_Click(object s, RoutedEventArgs e)
    {
        if (AutoTrigger.SelectedIndex < 0 || AutoAction.SelectedIndex < 0) return;
        var trig = TriggerChoices[AutoTrigger.SelectedIndex];
        var act = ActionChoices[AutoAction.SelectedIndex];
        var v = AutoValue.Text.Trim();
        var text = AutoText.Text.Trim();
        var a = new System.Text.Json.Nodes.JsonObject { ["trigger"] = trig.Trigger, ["do"] = act.Do };
        switch (trig.Trigger)
        {
            case "in_minutes" or "every": if (double.TryParse(v, out var m)) a["minutes"] = m; break;
            case "at": a["at"] = v; break;
            case "daily": a["time_of_day"] = v; break;
            case "window_opened": a["match"] = v; break;
            case "idle" or "return": if (int.TryParse(v, out var im)) a["idle_minutes"] = im; break;
            case "file_changed": a["path"] = v; break;
        }
        if (act.Do == "open") a["target"] = text; else a["text"] = text;
        a["name"] = text.Length == 0 ? trig.Label : (text.Length > 50 ? text[..50] + "…" : text);
        try
        {
            var auto = Gruby.Core.Tools.BuiltIn.AutomationTools.Build(a, DateTimeOffset.Now, "you");
            _host.Automations.Add(auto);
            AutoText.Clear();
            AutoStatus.Text = $"Added: {auto.TriggerText} → {auto.ActionText}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            AutoStatus.Text = "⚠ " + ex.Message;
        }
        LoadAutomations();
    }

    private static string? IdOf(object sender) => (sender as FrameworkElement)?.Tag as string;
    private void AutoToggle_Click(object s, RoutedEventArgs e) { if (IdOf(s) is { } id) _host.Automations.SetEnabled(id, (s as CheckBox)?.IsChecked == true); LoadAutomations(); }
    private void AutoRun_Click(object s, RoutedEventArgs e) { if (IdOf(s) is { } id) { _host.Automations.RunNow(id); AutoStatus.Text = "Ran it."; } LoadAutomations(); }
    private void AutoDelete_Click(object s, RoutedEventArgs e) { if (IdOf(s) is { } id) _host.Automations.Remove(id); LoadAutomations(); }

    // ================================================================ tasks

    private void LoadTasks()
    {
        var sel = (TaskGrid.SelectedItem as AgentTask)?.Id;
        var list = _host.Tasks.List().OrderByDescending(t => t.Created).ToList();
        TaskGrid.ItemsSource = list;
        if (sel is not null) TaskGrid.SelectedItem = list.FirstOrDefault(t => t.Id == sel);
        ShowTask();
    }

    private void TaskGrid_SelectionChanged(object s, SelectionChangedEventArgs e) => ShowTask();

    private void ShowTask()
    {
        if (TaskGrid.SelectedItem is not AgentTask t) { TaskDetail.Text = "Select a task."; return; }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{t.Id} · {t.Title}\nStatus: {t.Status} · priority {t.Priority} · model {t.Model}\nSteps {t.Steps} · tokens used {t.TokensUsed:N0}");
        if (t.Question is not null) sb.AppendLine($"\n❓ QUESTION: {t.Question}");
        sb.AppendLine($"\nINSTRUCTIONS\n{t.Instructions}");
        if (t.ResultSummary is not null) sb.AppendLine($"\nRESULT\n{t.ResultSummary}");
        if (t.Verification is not null) sb.AppendLine($"\nVERIFICATION\n{t.Verification}");
        if (t.ChangedFiles.Count > 0) sb.AppendLine("\nCHANGED FILES\n" + string.Join("\n", t.ChangedFiles));
        if (t.Error is not null) sb.AppendLine($"\nERROR\n{t.Error}");
        sb.AppendLine("\nPROGRESS");
        foreach (var p in t.Progress.TakeLast(60)) sb.AppendLine($"{p.Time.LocalDateTime:HH:mm:ss}  {p.Message}");
        TaskDetail.Text = sb.ToString();
    }

    private void NewTask_Click(object s, RoutedEventArgs e)
    {
        var text = NewTaskInput.Text.Trim();
        if (text.Length == 0) return;
        NewTaskInput.Clear();
        _host.Tasks.Create(text.Length > 60 ? text[..60] + "…" : text, text, workingDirectory: _host.Paths.DefaultWorkspace,
            chatId: _host.Brain.ConversationId);
        LoadTasks();
    }

    private void TaskInstruct_Click(object s, RoutedEventArgs e)
    {
        if (TaskGrid.SelectedItem is not AgentTask t || TaskInstructInput.Text.Trim().Length == 0) return;
        _host.Tasks.AddInstruction(t.Id, TaskInstructInput.Text.Trim());
        TaskInstructInput.Clear();
    }

    private void TaskCancel_Click(object s, RoutedEventArgs e) { if (TaskGrid.SelectedItem is AgentTask t) _host.Tasks.Cancel(t.Id, "cancelled from dashboard"); }
    private void TaskResume_Click(object s, RoutedEventArgs e) { if (TaskGrid.SelectedItem is AgentTask t) _host.Tasks.Resume(t.Id); }

    // ================================================================ memory

    private void LoadMemories()
    {
        var q = MemSearch.Text.Trim();
        MemGrid.ItemsSource = q.Length == 0 ? _host.Memory.All() : _host.Memory.Search(q, 100, includePending: true);
    }

    private void MemSearch_TextChanged(object s, TextChangedEventArgs e) => LoadMemories();

    private IEnumerable<MemoryItem> SelectedMems => MemGrid.SelectedItems.Cast<MemoryItem>().ToList();

    private void MemGrid_SelectionChanged(object s, SelectionChangedEventArgs e)
    {
        if (MemGrid.SelectedItem is not MemoryItem m) return;
        MemContent.Text = m.Content; MemKind.SelectedItem = m.Kind; MemTags.Text = m.Tags;
    }

    private void MemSave_Click(object s, RoutedEventArgs e)
    {
        var content = MemContent.Text.Trim();
        if (content.Length == 0) return;
        var kind = MemKind.SelectedItem as string ?? "note";
        try
        {
            if (MemGrid.SelectedItem is MemoryItem m && MemGrid.SelectedItems.Count == 1) _host.Memory.Update(m.Id, content, kind, MemTags.Text.Trim());
            else _host.Memory.Add(kind, content, MemTags.Text.Trim(), source: "user");
            MemContent.Clear(); MemTags.Clear(); MemGrid.SelectedItem = null;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Gruby"); }
        LoadMemories();
    }

    private void MemApprove_Click(object s, RoutedEventArgs e) { foreach (var m in SelectedMems) _host.Memory.Approve(m.Id); LoadMemories(); }
    private void MemDelete_Click(object s, RoutedEventArgs e) { foreach (var m in SelectedMems) _host.Memory.Delete(m.Id); LoadMemories(); }

    private void MemExport_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "gruby-memory.json", Filter = "JSON|*.json" };
        if (dlg.ShowDialog(this) == true) File.WriteAllText(dlg.FileName, _host.Memory.ExportJson());
    }

    private void MemDeleteAll_Click(object s, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Delete ALL memories, conversation summaries and chat history? This cannot be undone.", "Delete everything",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _host.Memory.DeleteEverything();
        LoadMemories(); LoadChats();
    }

    // ================================================================ usage & activity

    private void LoadUsage()
    {
        UsageGrid.ItemsSource = _host.Usage.Snapshot();
        MetricsGrid.ItemsSource = Metrics.Summaries();
        LedgerText.Text = string.Join("\n", _host.Ledger.Snapshot().Select(kv => $"{kv.Key,-36} {kv.Value.count,6} msgs  {kv.Value.bytes,12:N0} bytes"));
        var s = _host.Settings.Current;
        TpmBars.Items.Clear();
        void Bar(string model, int budget)
        {
            var used = _host.Usage.InputTokensLastMinute(model);
            var pb = new ProgressBar { Height = 10, Maximum = Math.Max(1, budget), Value = Math.Min(used, budget), Margin = new Thickness(0, 2, 0, 8) };
            TpmBars.Items.Add(new TextBlock { Text = $"{model}: {used:N0} / {(budget > 0 ? budget.ToString("N0") : "no guard")} input tokens in the last 60 s" });
            TpmBars.Items.Add(pb);
        }
        Bar(_host.ResolvedLiveModel ?? s.LiveModel, s.LiveTokensPerMinute);
        Bar(_host.ResolveWorkerModel(), s.WorkerTokensPerMinute);
    }

    private sealed record AuditRow(string Time, string Caller, string Tool, string Ok, string Detail, double Ms);

    private void LoadActivity()
    {
        AuditGrid.ItemsSource = _host.Database.Query(
            "SELECT ts, caller, tool, args, ok, error, duration_ms FROM tool_audit ORDER BY id DESC LIMIT 300",
            r => new AuditRow(DateTimeOffset.Parse(r.GetString(0)).LocalDateTime.ToString("dd MMM HH:mm:ss"), r.GetString(1), r.GetString(2),
                r.GetInt32(4) == 1 ? "✓" : "✗", r.IsDBNull(5) ? r.GetString(3) : r.GetString(5) + " · " + r.GetString(3), r.GetDouble(6)));
        LogList.Items.Clear();
        foreach (var e in Log.Snapshot().TakeLast(300)) LogList.Items.Add($"{e.Time:HH:mm:ss} {e.Level,-5} [{e.Category}] {e.Message}");
    }

    private void OpenLogs_Click(object s, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", Path.GetDirectoryName(_host.Paths.LogFile)!) { UseShellExecute = true }); } catch { }
    }

    // ================================================================ settings (form built in code)

    private readonly List<Action> _apply = new();
    private PasswordBox? _keyBox;

    /// <summary>The settings as they were when this form was built: Save writes only what differs from it, so changes made
    /// meanwhile elsewhere (Tools page, overlay, tray, wake training, Gruby's own tools) are never reverted.</summary>
    private GrubySettings? _editBase;

    private void BuildSettings()
    {
        _edit = _host.Settings.Current.Clone();
        _editBase = _host.Settings.Current.Clone();
        _apply.Clear();
        Panel p = SettingsPanel;
        p.Children.Clear();
        var e = _edit;

        p = Section("Gemini API key");
        var (_, src) = _host.GetApiKeyWithSource();
        Hint(p, src switch
        {
            ApiKeySource.UserSettings => "Using your own key (encrypted with Windows DPAPI for your account).",
            ApiKeySource.Environment => "Using the GEMINI_API_KEY environment variable.",
            ApiKeySource.Embedded => "Using the key built into this copy of Gruby. Paste your own to override it.",
            _ => "No key yet. Get a free one at aistudio.google.com → Get API key.",
        });
        var keyRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var validate = new Button { Content = "Save & test key" };
        var clear = new Button { Content = "Remove my key", Margin = new Thickness(0) };
        DockPanel.SetDock(clear, Dock.Right); DockPanel.SetDock(validate, Dock.Right);
        _keyBox = new PasswordBox { Margin = new Thickness(0, 0, 6, 0) };
        keyRow.Children.Add(clear); keyRow.Children.Add(validate); keyRow.Children.Add(_keyBox);
        p.Children.Add(keyRow);
        validate.Click += async (_, _) =>
        {
            var k = _keyBox.Password.Trim();
            if (k.Length == 0) return;
            SettingsStatus.Text = "Testing key…";
            var (ok, msg) = await _host.ValidateKeyAsync(k, CancellationToken.None);
            if (ok) { _host.SetUserApiKey(k); _keyBox.Clear(); _ = _host.DetectModelsAsync(); }
            SettingsStatus.Text = msg;
        };
        clear.Click += (_, _) => { _host.SetUserApiKey(null); SettingsStatus.Text = "Your key was removed."; BuildSettings(); };

        p = Section("AI provider");
        Hint(p, "Gemini is the default. OpenAI uses your own OpenAI key: GPT-Live does the talking and hands real work " +
                "(clicks, apps, looking at the screen) to a smarter backend model. OpenAI bills that key: GPT-Live is about " +
                "$0.05 per active minute plus the backend's tokens. Nothing changes unless you pick OpenAI here.");
        Combo(p, "Talk with", new[] { "Gemini", "OpenAI" }, e.Provider.ToString(), v => e.Provider = v == "OpenAI" ? AiProvider.OpenAI : AiProvider.Gemini);
        Combo(p, "OpenAI voice model", new[] { "gpt-live-1.2" }, e.OpenAiLiveModel, v => e.OpenAiLiveModel = v, editable: true);
        Combo(p, "OpenAI brain (does the work)", new[] { "gpt-6.1-terra", "gpt-6.3-astra" }, e.OpenAiBrainModel, v => e.OpenAiBrainModel = v, editable: true);
        Combo(p, "OpenAI voice", new[] { "marin", "willow", "stone", "halo", "quartz", "pearl", "beacon", "cinder" }, e.OpenAiVoice, v => e.OpenAiVoice = v, editable: true);
        Combo(p, "How fast he jumps in", new[] { "high", "medium", "low" }, e.OpenAiSpeechEagerness, v => e.OpenAiSpeechEagerness = v);
        Hint(p, _host.GetOpenAiKey() is null ? "No OpenAI key yet (platform.openai.com → API keys)." : "OpenAI key saved (encrypted with Windows DPAPI).");
        var oaRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var oaTest = new Button { Content = "Save & test key" };
        var oaClear = new Button { Content = "Remove", Margin = new Thickness(0) };
        DockPanel.SetDock(oaClear, Dock.Right); DockPanel.SetDock(oaTest, Dock.Right);
        var oaBox = new PasswordBox { Margin = new Thickness(0, 0, 6, 0) };
        oaRow.Children.Add(oaClear); oaRow.Children.Add(oaTest); oaRow.Children.Add(oaBox);
        p.Children.Add(oaRow);
        oaTest.Click += async (_, _) =>
        {
            var k = oaBox.Password.Trim();
            if (k.Length == 0) return;
            SettingsStatus.Text = "Testing OpenAI key (free check, no tokens)…";
            var (ok, msg) = await _host.ValidateOpenAiKeyAsync(k, CancellationToken.None);
            if (ok) { _host.SetUserOpenAiKey(k); oaBox.Clear(); }
            SettingsStatus.Text = msg;
        };
        oaClear.Click += (_, _) => { _host.SetUserOpenAiKey(null); SettingsStatus.Text = "Your OpenAI key was removed."; BuildSettings(); };

        p = Section("Chess");
        Hint(p, "Gruby plays chess as himself: an engine lists the good moves, he picks one in his own style and level and talks about " +
                "it. Install Stockfish (free) for stronger suggestions: he finds it in Program Files\\Stockfish or on PATH, or put its path here.");
        Text(p, "Stockfish path (optional)", e.ChessEnginePath, v => e.ChessEnginePath = v.Trim());

        p = Section("Startup");
        Check(p, "Start Gruby automatically when Windows starts (quietly in the background, listening for “Hey Gruby”)", e.StartWithWindows, v => e.StartWithWindows = v);
        Hint(p, "Things that should happen at startup (a morning briefing, opening apps…) go on the Automations page.");

        p = Section("Brain & voice");
        Hint(p, "Gruby thinks with Gemini 4 Hydrogen and watches your screen with every turn. If a model runs out of free quota he " +
                "steps down to the next one in the list, and Gemini Live is the last resort. Same key, no extra cost.");
        Combo(p, "Engine", new[] { "Cascade", "Live" }, e.Brain.ToString(), v => e.Brain = v == "Live" ? Gruby.Core.Config.BrainMode.Live : Gruby.Core.Config.BrainMode.Cascade);
        Text(p, "Brain models, best first (comma separated)", string.Join(", ", e.BrainModels), v => e.BrainModels = v.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList());
        var thinking = new[] { ("Auto (fast, thinks harder when a step fails)", "auto"), ("Fast", "low"), ("Balanced", "medium"), ("Deep", "high"), ("Deepest (Hydrogen)", "xhigh") };
        Combo(p, "Thinking", thinking.Select(t => t.Item1).ToArray(), thinking.FirstOrDefault(t => t.Item2 == e.BrainThinking).Item1 ?? thinking[0].Item1,
            v => e.BrainThinking = thinking.FirstOrDefault(t => t.Item1 == v).Item2 ?? "auto");
        Hint(p, _host.ActiveBrainModel is { } active ? $"Right now Gruby thinks with: {active}" : "The brain starts when you talk to Gruby.");
        var voices = new[] { ("Auto (Gemini voice, offline when it fails)", Gruby.Core.Config.VoiceOutputMode.Auto), ("Gemini voice first, always", Gruby.Core.Config.VoiceOutputMode.CloudPreferred),
                             ("Offline voice first", Gruby.Core.Config.VoiceOutputMode.OfflinePreferred), ("Offline voice only (no voice quota)", Gruby.Core.Config.VoiceOutputMode.OfflineOnly) };
        Combo(p, "Voice", voices.Select(x => x.Item1).ToArray(), voices.First(x => x.Item2 == e.EffectiveVoiceOutput).Item1,
            v => { e.VoiceOutput = voices.First(x => x.Item1 == v).Item2; e.CloudVoice = e.VoiceOutput != Gruby.Core.Config.VoiceOutputMode.OfflineOnly; });
        foreach (var (kind, label) in new[] { ("turn", "Last turn"), ("voice", "Last voice switch") })
            if (_host.Diagnostics.TryGetValue(kind, out var d)) Hint(p, $"{label}: {d}");
        Check(p, "Download the offline neural voice in the background (about 130 MB, once)", e.NeuralVoiceAutoInstall, v => e.NeuralVoiceAutoInstall = v);
        Combo(p, "Offline voice", NeuralVoices.Select(x => x.name).ToArray(), NeuralVoices.FirstOrDefault(x => x.id == e.NeuralVoiceSpeaker).name ?? "Puck (male, US)",
            v => e.NeuralVoiceSpeaker = NeuralVoices.FirstOrDefault(x => x.name == v).id);
        Slider(p, "Offline voice speed", 0.6, 1.6, e.NeuralVoiceSpeed, v => e.NeuralVoiceSpeed = (float)Math.Round(v, 2));

        p = Section("Thinking hard");
        var candidates = Gruby.Core.Gemini.ModelCatalog.WorkerCandidates(_host.AvailableModels);
        Hint(p, $"Gemini Live (the last-resort engine) is {_host.ResolvedLiveModel ?? e.LiveModel}. For hard questions " +
                "(math, code, plans, “why” questions) he can ask a stronger reasoning model first. Each use is one extra request on your key.");
        Check(p, "Let Gruby think hard on tricky questions (smarter answers, a second or two slower)", e.ThinkHard, v => e.ThinkHard = v);
        Slider(p, "…longest he may think (seconds)", 8, 60, e.ThinkMaxSeconds, v => e.ThinkMaxSeconds = (int)Math.Round(v));
        Combo(p, "Reasoning model", new[] { "auto" }.Concat(candidates).ToArray(), e.SmartModel, v => e.SmartModel = v, editable: true);
        Hint(p, _host.AvailableModels.Count == 0 ? "“auto” = the newest Flash model your key has."
            : $"Right now: {_host.ResolveSmartModel()}");

        p = Section("Voice & personality");
        Hint(p, "Same Gruby, same skills, different vibe. Changes apply from the next conversation.");
        var presets = GrubyPersona.Presets;
        Combo(p, "Personality", presets.Select(x => x.label).ToArray(), presets.First(x => x.style == e.Personality).label,
            v => e.Personality = presets.First(x => x.label == v).style);
        Combo(p, "Voice", new[] { "Puck", "Charon", "Kore", "Fenrir", "Aoede", "Leda", "Orus", "Zephyr", "Callirrhoe", "Autonoe", "Enceladus", "Iapetus",
            "Umbriel", "Algieba", "Despina", "Erinome", "Algenib", "Rasalgethi", "Laomedeia", "Achernar", "Alnilam", "Schedar", "Gacrux",
            "Pulcherrima", "Achird", "Zubenelgenubi", "Vindemiatrix", "Sadachbia", "Sadaltager", "Sulafat" }, e.Voice, v => e.Voice = v, editable: true);
        Slider(p, "Humor", 0, 10, e.HumorIntensity, v => e.HumorIntensity = (int)Math.Round(v));
        Slider(p, "Volume of songs, music & sound effects", 0, 100, e.MusicVolume, v => e.MusicVolume = (int)Math.Round(v));
        Combo(p, "Profanity", Enum.GetNames<ProfanityLevel>(), e.Profanity.ToString(), v => e.Profanity = Enum.Parse<ProfanityLevel>(v));
        Text(p, "Your name (optional)", e.UserName ?? "", v => e.UserName = v.Length == 0 ? null : v);
        Text(p, "Language code (blank = follow you)", e.LanguageCode ?? "", v => e.LanguageCode = v.Length == 0 ? null : v);

        p = Section("Conversation");
        Combo(p, "Chats", new[] { "One ongoing chat (recommended)", "New chat each time" }, e.ChatMode == ChatMode.OneChat ? "One ongoing chat (recommended)" : "New chat each time",
            v => e.ChatMode = v.StartsWith("One") ? ChatMode.OneChat : ChatMode.NewChatEachTime);
        Check(p, "After “Hey Gruby”, keep listening until I say “Gruby, stop listening” (or press Stop)", e.StayListening, v => e.StayListening = v);
        Number(p, "…otherwise end after silence (s)", e.SessionIdleTimeoutSeconds, v => e.SessionIdleTimeoutSeconds = v);
        Slider(p, "Pause before Gruby answers (s): raise it if he cuts you off", 0.5, 3, e.PauseBeforeReplyMs / 1000.0, v => e.PauseBeforeReplyMs = (int)Math.Round(v * 1000));
        Check(p, "Save tokens: only send audio while I'm actually talking", e.SaveTokensWhenSilent, v => e.SaveTokensWhenSilent = v);
        Check(p, "⚡ Instant commands: “open Spotify”, “next song”, “volume up”, “stop” happen right away, heard on this PC (English, about 116 MB once)",
            e.FastCommands, v => e.FastCommands = v);
        Check(p, "Let Gruby chime in on his own (jokes, tips, questions) when it's quiet", e.ProactiveComments, v => e.ProactiveComments = v);
        Number(p, "…at most once every (s)", e.ProactiveIntervalSeconds, v => e.ProactiveIntervalSeconds = v);
        Check(p, "…and let him do small helpful things on his own (dismiss popups, skip ads…; never anything risky)", e.ProactiveActions, v => e.ProactiveActions = v);
        Check(p, "Speak up when a background task finishes", e.AnnounceTaskCompletion, v => e.AnnounceTaskCompletion = v);
        Check(p, "Keep a running summary of the chat (one small Flash-Lite call per conversation)", e.SummarizeSessions, v => e.SummarizeSessions = v);

        p = Section("Wake word & audio");
        Check(p, "Listen for “Hey Gruby” (recognized on this PC; no audio leaves it before activation)", e.WakeWordEnabled, v => e.WakeWordEnabled = v);
        var engine = App.WakeEngine;
        Hint(p, engine?.IsAvailable == true
            ? "Gruby's built-in wake engine knows your voice ✓ (Windows' recognizer also listens, if installed)."
            : "Wake word not working? Teach Gruby your voice: ~20 seconds, fully offline, works in any language or accent.");
        var train = new Button { Content = engine?.IsAvailable == true ? "Retrain / test my “Hey Gruby”" : "Teach Gruby my voice", Style = (Style)Application.Current.FindResource("AccentButton"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 6) };
        train.Click += (_, _) =>
        {
            if (engine is null) return;
            var w = new WakeTrainingWindow(_host, engine) { Owner = this };
            w.Closed += (_, _) => BuildSettings();
            w.ShowDialog();
        };
        p.Children.Add(train);
        Slider(p, "Wake sensitivity", 0, 1, e.WakeWordSensitivity, v => e.WakeWordSensitivity = v);
        Check(p, "Play a short sound when Gruby hears his name", e.WakeSound, v => e.WakeSound = v);
        var mics = _host.Platform.Microphone?.Devices() ?? Array.Empty<Gruby.Core.Platform.AudioDevice>();
        Combo(p, "Microphone", new[] { "System default" }.Concat(mics.Select(m => m.Name)).ToArray(),
            mics.FirstOrDefault(m => m.Id == e.MicrophoneDeviceId)?.Name ?? "System default", v => e.MicrophoneDeviceId = mics.FirstOrDefault(m => m.Name == v)?.Id);
        var spk = _host.Platform.Speaker?.Devices() ?? Array.Empty<Gruby.Core.Platform.AudioDevice>();
        Combo(p, "Speaker", new[] { "System default" }.Concat(spk.Select(m => m.Name)).ToArray(),
            spk.FirstOrDefault(m => m.Id == e.OutputDeviceId)?.Name ?? "System default", v => e.OutputDeviceId = spk.FirstOrDefault(m => m.Name == v)?.Id);
        Check(p, "I use headphones (turns off echo suppression for faster barge-in)", e.HeadphonesMode, v => e.HeadphonesMode = v);

        p = Section("Shortcuts");
        Text(p, "Talk hotkey", e.ActivationHotkey, v => e.ActivationHotkey = v);
        Text(p, "Emergency stop hotkey", e.EmergencyStopHotkey, v => e.EmergencyStopHotkey = v);

        p = Section("Overlay");
        Combo(p, "Theme", Enum.GetNames<ThemeMode>(), e.Theme.ToString(), v => e.Theme = Enum.Parse<ThemeMode>(v));
        Number(p, "Hide overlay after (s, 0 = never)", e.OverlayAutoHideSeconds, v => e.OverlayAutoHideSeconds = v);
        Check(p, "Click-through overlay", e.OverlayClickThrough, v => e.OverlayClickThrough = v);
        Check(p, "Reduce motion", e.ReducedMotion, v => e.ReducedMotion = v);

        p = Section("Permissions & privacy");
        Combo(p, "Auto-approve up to", new[] { "Safe", "Low", "Medium" }, e.AutoApproveUpTo.ToString(), v => e.AutoApproveUpTo = Enum.Parse<RiskLevel>(v));
        Hint(p, "High-risk actions (deleting outside the workspace, installs, sending messages…) always ask on screen.");
        Check(p, "Let Gruby look at the screen", e.ScreenObservationEnabled, v => e.ScreenObservationEnabled = v);
        Check(p, "Screen video: while Gruby listens, stream changed frames of my screen to him (or say “watch my screen”)", e.ScreenVideo, v => e.ScreenVideo = v);
        var details = new[]
        {
            "Balanced: shows him what you just did when you start talking, 1 fps while you talk (recommended)",
            "Max: 1 frame every second, all the time (like AI Studio; most tokens, up to ~15k/min)",
            "Saver: a frame every few seconds",
        };
        Combo(p, "…screen video detail", details, details[e.ScreenVideoDetail switch { ScreenVideoDetail.Max => 1, ScreenVideoDetail.Saver => 2, _ => 0 }],
            v => e.ScreenVideoDetail = v.StartsWith("Max") ? ScreenVideoDetail.Max : v.StartsWith("Saver") ? ScreenVideoDetail.Saver : ScreenVideoDetail.Balanced);
        Hint(p, "Only frames where something changed are sent (about 250 tokens each). The last few seconds are kept in memory only during a conversation, never saved.");
        Check(p, "Show Gruby's ghost cursor when he moves/clicks (your own pointer is handed right back)", e.GhostCursor, v => e.GhostCursor = v);
        Check(p, "Let Gruby control mouse & keyboard", e.AllowDesktopControl, v => e.AllowDesktopControl = v);
        Check(p, "Work in the background: Gruby clicks, scrolls and types into apps without taking over my mouse (I keep using my PC)", e.BackgroundControl, v => e.BackgroundControl = v);
        Check(p, "Hands-on mode: watch Gruby work: his own cursor glides slowly to everything he clicks and shows what he types, while you keep your own mouse and keyboard. Slower, but way cooler", e.HandsOn, v => e.HandsOn = v);
        Slider(p, "…hands-on cursor speed (1 = quick, 4 = slow and showy)", 1, 4, e.HandsOnPace, v => e.HandsOnPace = Math.Round(v, 1));
        Check(p, "Allow terminal commands", e.AllowTerminal, v => e.AllowTerminal = v);
        Check(p, "Allow fetching web pages", e.AllowNetworkFetch, v => e.AllowNetworkFetch = v);
        Text(p, "Never show these apps (process names, comma separated)", string.Join(", ", e.ExcludedProcesses),
            v => e.ExcludedProcesses = Split(v));
        Text(p, "Workspace folders (semicolon separated)", string.Join("; ", e.WorkspaceRoots), v => e.WorkspaceRoots = v.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList());

        p = Section("Token budget (free tier friendly)");
        Number(p, "Live model tokens/minute (free tier: 65,000)", e.LiveTokensPerMinute, v => e.LiveTokensPerMinute = v);
        Number(p, "Worker tokens/minute (0 = only obey server limits)", e.WorkerTokensPerMinute, v => e.WorkerTokensPerMinute = v);
        Number(p, "Live context before compression (tokens)", e.LiveContextTriggerTokens, v => e.LiveContextTriggerTokens = v);
        SettingsStatus.Text = "";
    }

    private static List<string> Split(string v) => v.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

    /// <summary>Adds a titled card to the settings page and returns the panel its rows go into.</summary>
    private Panel Section(string title)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("SectionHeader"), Margin = new Thickness(0, 0, 0, 8) });
        SettingsPanel.Children.Add(new Border { Style = (Style)Application.Current.FindResource("CardBorder"), Margin = new Thickness(0, 0, 0, 14), Child = body });
        return body;
    }
    private static void Hint(Panel p, string t) => p.Children.Add(new TextBlock { Text = t, Style = (Style)Application.Current.FindResource("Hint"), Margin = new Thickness(0, 0, 0, 4) });

    private static DockPanel Row(Panel p, string label, UIElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var l = new TextBlock { Text = label, Width = 280, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
        DockPanel.SetDock(l, Dock.Left);
        row.Children.Add(l); row.Children.Add(control);
        p.Children.Add(row);
        return row;
    }

    private void Check(Panel p, string label, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 5, 0, 5) };
        p.Children.Add(c);
        _apply.Add(() => set(c.IsChecked == true));
    }

    private void Text(Panel p, string label, string value, Action<string> set)
    {
        var t = new TextBox { Text = value };
        Row(p, label, t);
        _apply.Add(() => set(t.Text.Trim()));
    }

    private void Number(Panel p, string label, int value, Action<int> set)
    {
        var t = new TextBox { Text = value.ToString(), Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        Row(p, label, t);
        _apply.Add(() => { if (int.TryParse(t.Text.Replace(",", "").Trim(), out var v)) set(v); });
    }

    private void Combo(Panel p, string label, string[] items, string value, Action<string> set, bool editable = false)
    {
        var c = new ComboBox { ItemsSource = items, IsEditable = editable, Text = value, SelectedItem = items.Contains(value) ? value : null };
        Row(p, label, c);
        _apply.Add(() => { var v = editable ? c.Text : c.SelectedItem as string; if (!string.IsNullOrWhiteSpace(v)) set(v.Trim()); });
    }

    private void Slider(Panel p, string label, double min, double max, double value, Action<double> set)
    {
        var s = new Slider { Minimum = min, Maximum = max, Value = value, TickFrequency = (max - min) / 10, IsSnapToTickEnabled = max > 1 };
        Row(p, label, s);
        _apply.Add(() => set(s.Value));
    }

    private void SettingsSave_Click(object s, RoutedEventArgs e)
    {
        foreach (var a in _apply) a();
        var edited = _edit;
        var baseline = _editBase ?? _host.Settings.Current.Clone();
        int changed = 0;
        try
        {
            _host.Settings.Update(x => changed = SettingsMerge.ApplyChanges(baseline, edited, x));
        }
        catch (Exception ex)
        {
            Log.Error("settings", "Saving settings failed", ex);
            SettingsStatus.Text = "Couldn't save: " + ex.Message;
            return;
        }
        _onSettingsSaved();
        BuildSettings();
        SettingsStatus.Text = changed == 0 ? "Nothing changed." : $"Saved ✓ ({changed} setting{(changed == 1 ? "" : "s")})";
    }

    private void SettingsRevert_Click(object s, RoutedEventArgs e) => BuildSettings();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closing the dashboard just hides it; Gruby keeps running in the tray.
        e.Cancel = true;
        Hide();
    }
}
