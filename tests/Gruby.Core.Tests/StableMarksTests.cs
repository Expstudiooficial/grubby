using Gruby.Core.Imaging;
using Gruby.Core.Platform;
using Gruby.Core.Tools.BuiltIn;
using Xunit;

namespace Gruby.Core.Tests;

public class StableMarksTests
{
    private static ScreenMark M(int n, int x, int y, string label, string kind = "button", int w = 40, int h = 20) => new(n, new ScreenRect(x, y, w, h), label, kind);

    [Fact]
    public void Same_things_keep_their_numbers_and_new_things_get_unused_ones()
    {
        var before = new List<ScreenMark> { M(1, 10, 10, "Home"), M(2, 60, 10, "Search", "field"), M(3, 110, 10, "Play") };
        // after a click: Play became Pause, a dialog button appeared, the rest moved a pixel
        var fresh = new List<ScreenMark> { M(1, 11, 10, "Home"), M(2, 61, 11, "Search", "field"), M(3, 110, 10, "Pause"), M(4, 50, 80, "OK") };
        var r = ScreenMarks.Renumber(fresh, before);
        Assert.Equal(1, r.Single(m => m.Label == "Home").Number);
        Assert.Equal(2, r.Single(m => m.Label == "Search").Number);
        Assert.DoesNotContain(r, m => m.Label == "Pause" && m.Number == 3); // an old number never lands on a different thing
        Assert.Equal(r.Count, r.Select(m => m.Number).Distinct().Count());
        Assert.All(r.Where(m => m.Label is "Pause" or "OK"), m => Assert.True(m.Number > 3));
    }

    [Fact]
    public void Renumber_falls_back_to_reading_order_when_numbers_run_out()
    {
        var before = new List<ScreenMark> { M(998, 10, 10, "A"), M(999, 60, 10, "B") };
        var fresh = new List<ScreenMark> { M(1, 300, 300, "X"), M(2, 400, 300, "Y") };
        Assert.Equal(new[] { 1, 2 }, ScreenMarks.Renumber(fresh, before).Select(m => m.Number));
    }

    private static byte[] Gray(int w, int h, byte v = 100) => Enumerable.Repeat(v, w * h).ToArray();

    [Fact]
    public void Spot_check_sees_changes_under_the_mark_only()
    {
        int w = 100, h = 50;
        var area = new ScreenRect(0, 0, 1000, 500);
        var box = new ScreenRect(100, 100, 100, 50); // picture px 10..20 x 10..15
        var before = Gray(w, h);

        var elsewhere = Gray(w, h);
        for (int y = 30; y < 45; y++) for (int x = 60; x < 90; x++) elsewhere[y * w + x] = 250;
        Assert.False(ScreenMarks.SpotChanged(before, elsewhere, w, h, area, box));

        var hover = Gray(w, h);
        for (int y = 10; y < 15; y++) for (int x = 10; x < 20; x++) hover[y * w + x] = 108; // slight tint
        Assert.False(ScreenMarks.SpotChanged(before, hover, w, h, area, box));

        var replaced = Gray(w, h);
        for (int y = 10; y < 15; y++) for (int x = 10; x < 20; x++) replaced[y * w + x] = (byte)((x + y) % 2 == 0 ? 240 : 20);
        Assert.True(ScreenMarks.SpotChanged(before, replaced, w, h, area, box));
    }

    private sealed class FakeScreen : IScreenCapture
    {
        public byte[] Next = Array.Empty<byte>();
        public IReadOnlyList<MonitorInfo> Monitors() => Array.Empty<MonitorInfo>();
        public CapturedImage Capture(CaptureTarget t, int m, ScreenRect? r, int mw, int q, IReadOnlyList<ScreenRect> red) => throw new NotSupportedException();
        public byte[] Thumbnail(ScreenRect rect, int width, int height) => Next;
        public Task<string?> RecognizeTextAsync(ScreenRect rect, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    [Fact]
    public void Mark_clicks_recheck_the_spot_and_allow_an_older_look_only_when_it_is_unchanged()
    {
        int w = 100, h = 50;
        var screen = new FakeScreen { Next = Gray(w, h) };
        var d = new DesktopContext { Lease = new Gruby.Core.Desktop.DesktopLease(), Settings = () => new Gruby.Core.Config.GrubySettings(), Screen = screen };
        var area = new ScreenRect(0, 0, 1000, 500);
        var mark = M(7, 100, 100, "Play", w: 100, h: 50);
        d.LastMarks["live"] = new(DateTimeOffset.Now.AddSeconds(-90), 0, area, area, new() { [7] = mark }, Gray(w, h), w, h);

        Assert.Equal(150, DesktopTools.MarkFor(d, "live", 7).mark!.CenterX); // 90 s old, but the spot is unchanged

        var changed = Gray(w, h);
        for (int y = 10; y < 15; y++) for (int x = 10; x < 20; x++) changed[y * w + x] = 250;
        screen.Next = changed;
        var (m, err) = DesktopTools.MarkFor(d, "live", 7);
        Assert.Null(m);
        Assert.Contains("looks different now", err);

        screen.Next = Gray(w, h);
        d.LastMarks["live"] = new(DateTimeOffset.Now.AddMinutes(-10), 0, area, area, new() { [7] = mark }, Gray(w, h), w, h);
        Assert.Null(DesktopTools.MarkFor(d, "live", 7).mark); // too old even if it looks the same
        Assert.Contains("7", DesktopTools.MarkFor(d, "live", 8).error); // lists the numbers that exist
    }
}

public class StableMarksIconTests
{
    [Fact]
    public void A_swapped_icon_in_a_button_counts_as_changed()
    {
        int w = 100, h = 50;
        var area = new ScreenRect(0, 0, 1000, 500);
        var box = new ScreenRect(100, 100, 100, 100); // picture 10..20 x 10..20 (+1 padding)
        var before = Enumerable.Repeat((byte)40, w * h).ToArray();
        var after = (byte[])before.Clone();
        for (int y = 12; y < 16; y++) for (int x = 13; x < 17; x++) after[y * w + x] = 230; // ▶ became ❚❚: ~13% of the spot
        Assert.True(ScreenMarks.SpotChanged(before, after, w, h, area, box));
    }
}
