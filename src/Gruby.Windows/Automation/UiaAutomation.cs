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
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty) return (false, "Element has no clickable area.");
            _input.Click((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2), MouseButton.Left, 1);
            return (true, "clicked at element center");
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
            el.SetFocus();
            _input.PressKeys("ctrl+a");
            _input.TypeText(value);
            return (true, "typed into element");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
