using System.Windows.Automation;
using Gruby.Core.Platform;

namespace Gruby.Windows.Automation;

/// <summary>Windows UI Automation (accessibility tree) for reliable, coordinate-free interaction.</summary>
public sealed class UiaAutomation : IUiAutomation
{
    private readonly IInputController _input;
    private readonly Dictionary<int, AutomationElement> _last = new();
    private readonly object _lock = new();

    public UiaAutomation(IInputController input) => _input = input;

    public IReadOnlyList<UiElementInfo> Inspect(long windowHandle, int maxDepth, int maxElements)
    {
        var root = AutomationElement.FromHandle(new IntPtr(windowHandle));
        var list = new List<UiElementInfo>();
        var map = new Dictionary<int, AutomationElement>();
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0 && list.Count < maxElements)
        {
            var (el, depth) = queue.Dequeue();
            AutomationElement.AutomationElementInformation info;
            try { info = el.Current; } catch { continue; }
            if (info.IsOffscreen && depth > 0) continue;
            bool interesting = depth == 0 || !string.IsNullOrWhiteSpace(info.Name) || IsActionable(info.ControlType);
            if (interesting)
            {
                var id = list.Count + 1;
                var r = info.BoundingRectangle;
                var bounds = r.IsEmpty ? default : new ScreenRect((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
                string? value = null;
                bool canInvoke = false;
                try
                {
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) value = ((ValuePattern)vp).Current.Value;
                    canInvoke = el.TryGetCurrentPattern(InvokePattern.Pattern, out _) || el.TryGetCurrentPattern(TogglePattern.Pattern, out _) ||
                                el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _) || el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out _);
                }
                catch { }
                // never expose password field contents
                if (info.IsPassword) value = value is null ? null : "[hidden]";
                list.Add(new UiElementInfo(id, info.Name ?? "", info.ControlType.ProgrammaticName.Replace("ControlType.", ""),
                    info.AutomationId ?? "", bounds, info.IsEnabled, canInvoke, value, depth));
                map[id] = el;
            }
            if (depth >= maxDepth) continue;
            try
            {
                var child = walker.GetFirstChild(el);
                int siblings = 0;
                while (child is not null && siblings < 200)
                {
                    queue.Enqueue((child, depth + 1));
                    child = walker.GetNextSibling(child);
                    siblings++;
                }
            }
            catch { }
        }
        lock (_lock)
        {
            _last.Clear();
            foreach (var (k, v) in map) _last[k] = v;
        }
        return list;
    }

    private static bool IsActionable(ControlType t) =>
        t == ControlType.Button || t == ControlType.Edit || t == ControlType.CheckBox || t == ControlType.ComboBox ||
        t == ControlType.Hyperlink || t == ControlType.ListItem || t == ControlType.MenuItem || t == ControlType.RadioButton ||
        t == ControlType.TabItem || t == ControlType.TreeItem || t == ControlType.Document || t == ControlType.SplitButton;

    private AutomationElement? Get(int id)
    {
        lock (_lock) return _last.TryGetValue(id, out var el) ? el : null;
    }

    public (bool ok, string message) Invoke(int elementId)
    {
        var el = Get(elementId);
        if (el is null) return (false, "Unknown element id; call inspect_window again.");
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { ((InvokePattern)ip).Invoke(); return (true, "invoked"); }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) { ((TogglePattern)tp).Toggle(); return (true, "toggled to " + ((TogglePattern)tp).Current.ToggleState); }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) { ((SelectionItemPattern)sp).Select(); return (true, "selected"); }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep))
            {
                var p = (ExpandCollapsePattern)ep;
                if (p.Current.ExpandCollapseState == ExpandCollapseState.Expanded) p.Collapse(); else p.Expand();
                return (true, "expanded/collapsed");
            }
            return (false, "That element can't be pressed through accessibility.");
        }
        catch (ElementNotAvailableException) { return (false, "The element no longer exists; inspect again."); }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool ok, string message) SetValue(int elementId, string value)
    {
        var el = Get(elementId);
        if (el is null) return (false, "Unknown element id; call inspect_window again.");
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) && !((ValuePattern)vp).Current.IsReadOnly)
            {
                ((ValuePattern)vp).SetValue(value);
                return (true, "value set");
            }
            return (false, "That field doesn't accept text through accessibility.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    // ------------------------------------------------------------------ point actions (work behind other windows)

    private static readonly ControlType[] Pressable =
    {
        ControlType.Button, ControlType.Hyperlink, ControlType.MenuItem, ControlType.TabItem, ControlType.ListItem, ControlType.CheckBox,
        ControlType.RadioButton, ControlType.TreeItem, ControlType.SplitButton, ControlType.DataItem,
    };

    /// <summary>Smallest element of <paramref name="window"/> containing the point. Uses FromPoint when the window is
    /// actually on top there, otherwise a bounded walk of the window's own tree (it may be covered by the user's windows).</summary>
    private static AutomationElement? ElementAt(long window, int x, int y)
    {
        var root = AutomationElement.FromHandle(new IntPtr(window));
        var pt = new System.Windows.Point(x, y);
        try
        {
            var hit = AutomationElement.FromPoint(pt);
            if (hit is not null && BelongsTo(hit, window)) return hit;
        }
        catch { }
        AutomationElement? best = null;
        double bestArea = double.MaxValue;
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement el, int depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited++ < 1500)
        {
            var (el, depth) = queue.Dequeue();
            System.Windows.Rect r;
            try { r = el.Current.BoundingRectangle; } catch { continue; }
            if (r.IsEmpty || !r.Contains(pt)) continue;
            double area = r.Width * r.Height;
            if (area < bestArea) { best = el; bestArea = area; }
            if (depth >= 25) continue;
            try
            {
                for (var c = walker.GetFirstChild(el); c is not null; c = walker.GetNextSibling(c)) queue.Enqueue((c, depth + 1));
            }
            catch { }
        }
        return best;
    }

    private static bool BelongsTo(AutomationElement el, long window)
    {
        var walker = TreeWalker.ControlViewWalker;
        try
        {
            for (var e = el; e is not null && e != AutomationElement.RootElement; e = walker.GetParent(e))
                if (e.Current.NativeWindowHandle == window) return true;
        }
        catch { }
        return false;
    }

    public bool? TextPresent(long window, string typed)
    {
        try
        {
            var root = window != 0 ? AutomationElement.FromHandle(new IntPtr(window)) : AutomationElement.FocusedElement;
            // The focused field first (that's where typing goes), then any editable field in the window.
            var candidates = new List<AutomationElement>();
            try { if (AutomationElement.FocusedElement is { } f) candidates.Add(f); } catch { }
            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<(AutomationElement el, int depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 1500)
            {
                var (el, depth) = queue.Dequeue();
                try
                {
                    var ct = el.Current.ControlType;
                    if (ct == ControlType.Edit || ct == ControlType.Document || ct == ControlType.ComboBox) candidates.Add(el);
                }
                catch { continue; }
                if (depth >= 25) continue;
                try { for (var c = walker.GetFirstChild(el); c is not null; c = walker.GetNextSibling(c)) queue.Enqueue((c, depth + 1)); } catch { }
            }
            bool anyReadable = false;
            foreach (var el in candidates.Take(60))
            {
                try
                {
                    if (el.Current.IsPassword) continue;
                    string? v = null;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) v = ((ValuePattern)vp).Current.Value;
                    if (string.IsNullOrEmpty(v) && el.TryGetCurrentPattern(TextPattern.Pattern, out var tp)) v = ((TextPattern)tp).DocumentRange.GetText(20_000);
                    if (v is null) continue;
                    anyReadable = true;
                    if (TypedCheck.Contains(v, typed)) return true;
                }
                catch { }
            }
            return anyReadable ? false : null;
        }
        catch { return null; }
    }

    public (int x, int y, string name)? FindByText(long window, string text, int nth = 1)
    {
        try
        {
            var root = window != 0 ? AutomationElement.FromHandle(new IntPtr(window)) : AutomationElement.RootElement;
            var walker = TreeWalker.ControlViewWalker;
            var hits = new List<(double score, double top, double left, int x, int y, string name)>();
            var queue = new Queue<(AutomationElement el, int depth)>();
            queue.Enqueue((root, 0));
            int visited = 0;
            while (queue.Count > 0 && visited++ < 2500)
            {
                var (el, depth) = queue.Dequeue();
                AutomationElement.AutomationElementInformation info;
                try { info = el.Current; } catch { continue; }
                if (depth > 0 && !info.IsOffscreen)
                {
                    var r = info.BoundingRectangle;
                    if (!r.IsEmpty && r.Width >= 3 && r.Height >= 3)
                    {
                        bool pressable = Pressable.Contains(info.ControlType) && info.IsEnabled;
                        double sc = TextTarget.Score(info.Name, text, pressable, r.Width * r.Height);
                        if (sc == 0 && pressable) // a button whose text lives in a child / help text
                            sc = TextTarget.Score(info.HelpText, text, true, r.Width * r.Height) * 0.8;
                        if (sc > 0) hits.Add((sc, r.Top, r.Left, (int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2), info.Name));
                    }
                }
                if (depth >= 30) continue;
                try { for (var c = walker.GetFirstChild(el); c is not null; c = walker.GetNextSibling(c)) queue.Enqueue((c, depth + 1)); }
                catch { }
            }
            if (hits.Count == 0) return null;
            double best = hits.Max(h => h.score);
            var top = hits.Where(h => h.score >= best - 5).OrderBy(h => Math.Round(h.top / 8)).ThenBy(h => h.left).ToList();
            var pick = top[Math.Clamp(nth, 1, top.Count) - 1];
            return (pick.x, pick.y, pick.name);
        }
        catch { return null; }
    }

    public (int x, int y, string name)? SnapToControl(long window, int x, int y, int radius)
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            (int x, int y, string name)? best = null;
            double bestD = double.MaxValue;
            var probes = new List<(int dx, int dy)> { (0, 0) };
            foreach (var f in new[] { 0.5, 1.0 })
                for (int k = 0; k < 8; k++)
                    probes.Add(((int)(radius * f * Math.Cos(k * Math.PI / 4)), (int)(radius * f * Math.Sin(k * Math.PI / 4))));
            foreach (var (dx, dy) in probes)
            {
                AutomationElement? el;
                try { el = AutomationElement.FromPoint(new System.Windows.Point(x + dx, y + dy)); } catch { continue; }
                if (el is null || (window != 0 && !BelongsTo(el, window))) continue;
                for (int i = 0; el is not null && i < 4; i++, el = walker.GetParent(el))
                {
                    var info = el.Current;
                    if (!Pressable.Contains(info.ControlType) || !info.IsEnabled || info.IsOffscreen) continue;
                    var r = info.BoundingRectangle;
                    if (r.IsEmpty || r.Width > 600 || r.Height > 300) break; // a big pane isn't a "button"
                    // distance from the requested point to the control's rectangle (0 = inside)
                    double ddx = Math.Max(Math.Max(r.Left - x, 0), x - r.Right), ddy = Math.Max(Math.Max(r.Top - y, 0), y - r.Bottom);
                    double dist = Math.Sqrt(ddx * ddx + ddy * ddy);
                    if (dist < bestD) { bestD = dist; best = ((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2), info.Name); }
                    break;
                }
                if (bestD == 0 && dx == 0 && dy == 0) break; // the point is already on a control
            }
            return bestD <= radius ? best : null;
        }
        catch { return null; }
    }

    public (bool ok, string message) InvokeAt(long window, int x, int y)
    {
        try
        {
            var el = ElementAt(window, x, y);
            var walker = TreeWalker.ControlViewWalker;
            var winRect = AutomationElement.FromHandle(new IntPtr(window)).Current.BoundingRectangle;
            for (int i = 0; el is not null && i < 4; i++, el = walker.GetParent(el))
            {
                var info = el.Current;
                // Only press real controls, never a whole pane/document (that would be a guess, not a click).
                if (!Pressable.Contains(info.ControlType) || !info.IsEnabled) continue;
                var r = info.BoundingRectangle;
                if (r.Width * r.Height > 0.25 * winRect.Width * winRect.Height) break;
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { ((InvokePattern)ip).Invoke(); return (true, "pressed " + info.Name); }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tp)) { ((TogglePattern)tp).Toggle(); return (true, "toggled " + info.Name); }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) { ((SelectionItemPattern)sp).Select(); return (true, "selected " + info.Name); }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ep))
                {
                    var p = (ExpandCollapsePattern)ep;
                    if (p.Current.ExpandCollapseState == ExpandCollapseState.Expanded) p.Collapse(); else p.Expand();
                    return (true, "expanded/collapsed " + info.Name);
                }
            }
            return (false, "nothing pressable there");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public (bool ok, string message) ScrollAt(long window, int x, int y, int notches, bool horizontal)
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            for (var el = ElementAt(window, x, y); el is not null; el = walker.GetParent(el))
            {
                if (!el.TryGetCurrentPattern(ScrollPattern.Pattern, out var obj)) continue;
                var sp = (ScrollPattern)obj;
                var cur = sp.Current;
                bool can = horizontal ? cur.HorizontallyScrollable : cur.VerticallyScrollable;
                if (!can) continue;
                // One wheel notch ≈ 12% of the visible area (3 notches ≈ "a bit", 8-10 ≈ a page).
                double view = horizontal ? cur.HorizontalViewSize : cur.VerticalViewSize;
                double pos = horizontal ? cur.HorizontalScrollPercent : cur.VerticalScrollPercent;
                if (pos < 0) continue;
                double next = Math.Clamp(pos + notches * Math.Max(1, view) * 0.12, 0, 100);
                if (horizontal) sp.SetScrollPercent(next, ScrollPattern.NoScroll); else sp.SetScrollPercent(ScrollPattern.NoScroll, next);
                return (true, $"scrolled to {next:0}%");
            }
            return (false, "nothing scrollable there");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
