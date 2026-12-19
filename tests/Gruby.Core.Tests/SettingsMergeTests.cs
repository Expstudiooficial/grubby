using Gruby.Core.Config;
using Xunit;

namespace Gruby.Core.Tests;

public class SettingsMergeTests
{
    [Fact]
    public void Save_keeps_changes_made_elsewhere_while_the_form_was_open()
    {
        var current = new GrubySettings();
        var baseline = current.Clone();
        var edited = current.Clone();

        // Someone else (Tools page, tray, a tool) changes the singer after the form opened.
        current.SingVoice = current.SingVoice == "robot" ? "gruby" : "robot";
        var changedElsewhere = current.SingVoice;
        // The user edits a different field in the form.
        edited.BrainThinking = "high";

        int n = SettingsMerge.ApplyChanges(baseline, edited, current);

        Assert.Equal(1, n);
        Assert.Equal("high", current.BrainThinking);
        Assert.Equal(changedElsewhere, current.SingVoice);
    }

    [Fact]
    public void Nothing_edited_means_nothing_copied()
    {
        var current = new GrubySettings();
        var baseline = current.Clone();
        Assert.Equal(0, SettingsMerge.ApplyChanges(baseline, current.Clone(), current));
    }

    [Fact]
    public void List_edits_are_copied()
    {
        var current = new GrubySettings();
        var baseline = current.Clone();
        var edited = current.Clone();
        edited.DisabledTools = new() { "music" };
        SettingsMerge.ApplyChanges(baseline, edited, current);
        Assert.Contains("music", current.DisabledTools);
    }
}
