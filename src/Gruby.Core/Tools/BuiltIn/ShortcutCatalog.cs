namespace Gruby.Core.Tools.BuiltIn;

/// <summary>
/// Named keyboard shortcuts for Windows and popular apps. The model asks for a name ("new_tab", "vscode.command_palette",
/// "excel.insert_row") instead of remembering key chords; names are NOT in the tool schema, so this costs no tokens per turn.
/// Unscoped names are universal/Windows; "app.name" entries are app specific.
/// </summary>
public static class ShortcutCatalog
{
    public static readonly IReadOnlyDictionary<string, (string keys, string what)> All = Build();

    private static Dictionary<string, (string, string)> Build()
    {
        var d = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        void A(string scope, params (string name, string keys, string what)[] items)
        {
            foreach (var (n, k, w) in items) d[scope.Length == 0 ? n : scope + "." + n] = (k, w);
        }

        A("",
            ("copy", "ctrl+c", "Copy"), ("cut", "ctrl+x", "Cut"), ("paste", "ctrl+v", "Paste"), ("paste_plain", "ctrl+shift+v", "Paste without formatting (many apps)"),
            ("undo", "ctrl+z", "Undo"), ("redo", "ctrl+y", "Redo"), ("select_all", "ctrl+a", "Select all"), ("save", "ctrl+s", "Save"),
            ("save_as", "ctrl+shift+s", "Save as"), ("open_file", "ctrl+o", "Open"), ("new", "ctrl+n", "New document/window"), ("print", "ctrl+p", "Print"),
            ("find", "ctrl+f", "Find"), ("replace", "ctrl+h", "Find & replace"), ("bold", "ctrl+b", "Bold"), ("italic", "ctrl+i", "Italic"), ("underline", "ctrl+u", "Underline"),
            ("close_tab", "ctrl+w", "Close tab/document"), ("close_window", "alt+f4", "Close window"), ("refresh", "f5", "Refresh"), ("rename", "f2", "Rename"),
            ("help", "f1", "Help"), ("fullscreen", "f11", "Toggle fullscreen"), ("escape", "escape", "Cancel/close popup"), ("context_menu", "shift+f10", "Context menu"),
            ("zoom_in", "ctrl+plus", "Zoom in"), ("zoom_out", "ctrl+minus", "Zoom out"), ("zoom_reset", "ctrl+0", "Reset zoom"),
            ("next_tab", "ctrl+tab", "Next tab"), ("prev_tab", "ctrl+shift+tab", "Previous tab"), ("next_field", "tab", "Next field"), ("prev_field", "shift+tab", "Previous field"),
            ("word_left", "ctrl+left", "Cursor one word left"), ("word_right", "ctrl+right", "Cursor one word right"), ("select_word_left", "ctrl+shift+left", "Select word left"),
            ("select_word_right", "ctrl+shift+right", "Select word right"), ("line_start", "home", "Start of line"), ("line_end", "end", "End of line"),
            ("doc_start", "ctrl+home", "Top of document"), ("doc_end", "ctrl+end", "Bottom of document"), ("select_to_line_end", "shift+end", "Select to end of line"),
            ("select_to_line_start", "shift+home", "Select to start of line"), ("delete_word", "ctrl+backspace", "Delete previous word"), ("page_down", "pagedown", "Page down"),
            ("page_up", "pageup", "Page up"),
            // Windows shell
            ("start_menu", "win", "Open Start"), ("search", "win+s", "Windows search"), ("run", "win+r", "Run dialog"), ("explorer", "win+e", "File Explorer"),
            ("settings", "win+i", "Windows Settings"), ("show_desktop", "win+d", "Show desktop"), ("minimize_all", "win+m", "Minimize all"), ("task_view", "win+tab", "Task view"),
            ("switch_app", "alt+tab", "Switch to previous app"), ("task_manager", "ctrl+shift+escape", "Task Manager"), ("snip", "win+shift+s", "Screenshot snip"),
            ("clipboard_history", "win+v", "Clipboard history"), ("emoji", "win+period", "Emoji picker"), ("notifications", "win+n", "Notification center"),
            ("quick_settings", "win+a", "Quick settings"), ("action_center", "win+a", "Quick settings"), ("widgets", "win+w", "Widgets"), ("project_display", "win+p", "Display/projector mode"),
            ("snap_left", "win+left", "Snap window left"), ("snap_right", "win+right", "Snap window right"), ("maximize", "win+up", "Maximize window"), ("minimize", "win+down", "Restore/minimize window"),
            ("snap_layouts", "win+z", "Snap layouts"), ("move_to_other_monitor", "win+shift+right", "Move window to next monitor"), ("new_desktop", "win+ctrl+d", "New virtual desktop"),
            ("next_desktop", "win+ctrl+right", "Next virtual desktop"), ("prev_desktop", "win+ctrl+left", "Previous virtual desktop"), ("close_desktop", "win+ctrl+f4", "Close virtual desktop"),
            ("magnifier_zoom_in", "win+plus", "Magnifier zoom in"), ("magnifier_zoom_out", "win+minus", "Magnifier zoom out"), ("voice_typing", "win+h", "Voice typing"),
            ("game_bar", "win+g", "Xbox Game Bar"), ("record_screen", "win+alt+r", "Start/stop screen recording (Game Bar)"), ("screenshot_file", "win+printscreen", "Save a screenshot to Pictures"),
            ("feedback", "win+f", "Feedback hub"), ("system_info", "win+pause", "System info"), ("taskbar_focus", "win+t", "Focus taskbar"), ("open_taskbar_app_1", "win+1", "Open taskbar app 1"),
            ("open_taskbar_app_2", "win+2", "Open taskbar app 2"), ("open_taskbar_app_3", "win+3", "Open taskbar app 3"), ("open_taskbar_app_4", "win+4", "Open taskbar app 4"),
            ("open_taskbar_app_5", "win+5", "Open taskbar app 5"), ("copilot", "win+c", "Copilot"), ("live_captions", "win+ctrl+l", "Live captions"));

        A("browser",
            ("new_tab", "ctrl+t", "New tab"), ("reopen_tab", "ctrl+shift+t", "Reopen closed tab"), ("new_window", "ctrl+n", "New window"), ("incognito", "ctrl+shift+n", "Private window"),
            ("close_tab", "ctrl+w", "Close tab"), ("next_tab", "ctrl+tab", "Next tab"), ("prev_tab", "ctrl+shift+tab", "Previous tab"), ("tab_1", "ctrl+1", "First tab"), ("last_tab", "ctrl+9", "Last tab"),
            ("back", "alt+left", "Back"), ("forward", "alt+right", "Forward"), ("reload", "f5", "Reload"), ("hard_reload", "ctrl+f5", "Reload ignoring cache"), ("stop", "escape", "Stop loading"),
            ("address_bar", "ctrl+l", "Focus address bar"), ("home", "alt+home", "Home page"), ("find", "ctrl+f", "Find on page"), ("bookmark", "ctrl+d", "Bookmark page"),
            ("bookmarks", "ctrl+shift+o", "Bookmarks manager"), ("history", "ctrl+h", "History"), ("downloads", "ctrl+j", "Downloads"), ("devtools", "f12", "Developer tools"),
            ("view_source", "ctrl+u", "View source"), ("print", "ctrl+p", "Print"), ("save_page", "ctrl+s", "Save page"), ("zoom_in", "ctrl+plus", "Zoom in"), ("zoom_out", "ctrl+minus", "Zoom out"),
            ("zoom_reset", "ctrl+0", "Reset zoom"), ("fullscreen", "f11", "Fullscreen"), ("scroll_down", "space", "Scroll down a page"), ("scroll_up", "shift+space", "Scroll up a page"),
            ("top", "home", "Top of page"), ("bottom", "end", "Bottom of page"), ("clear_data", "ctrl+shift+delete", "Clear browsing data"), ("task_manager", "shift+escape", "Browser task manager"),
            ("reader_mode", "f9", "Reader/immersive mode (Edge/Firefox)"), ("caret_browsing", "f7", "Caret browsing"), ("duplicate_tab", "alt+d alt+enter", "Duplicate tab"));

        A("youtube",
            ("play_pause", "k", "Play/pause"), ("forward_10s", "l", "Forward 10 s"), ("back_10s", "j", "Back 10 s"), ("forward_5s", "right", "Forward 5 s"), ("back_5s", "left", "Back 5 s"),
            ("mute", "m", "Mute"), ("fullscreen", "f", "Fullscreen"), ("theater", "t", "Theater mode"), ("miniplayer", "i", "Miniplayer"), ("captions", "c", "Captions"),
            ("faster", "shift+period", "Speed up"), ("slower", "shift+comma", "Slow down"), ("next_video", "shift+n", "Next video"), ("prev_video", "shift+p", "Previous video"),
            ("volume_up", "up", "Volume up"), ("volume_down", "down", "Volume down"), ("search", "slash", "Search"), ("restart", "0", "Jump to start"));

        A("explorer",
            ("new_folder", "ctrl+shift+n", "New folder"), ("up", "alt+up", "Parent folder"), ("back", "alt+left", "Back"), ("forward", "alt+right", "Forward"), ("address", "alt+d", "Address bar"),
            ("search", "ctrl+e", "Search"), ("properties", "alt+enter", "Properties"), ("rename", "f2", "Rename"), ("delete", "delete", "Delete to recycle bin"), ("preview_pane", "alt+p", "Preview pane"),
            ("details_pane", "alt+shift+p", "Details pane"), ("new_window", "ctrl+n", "New window"), ("new_tab", "ctrl+t", "New tab"), ("refresh", "f5", "Refresh"),
            ("large_icons", "ctrl+shift+2", "Large icons"), ("details_view", "ctrl+shift+6", "Details view"), ("list_view", "ctrl+shift+5", "List view"), ("select_all", "ctrl+a", "Select all"));

        A("vscode",
            ("command_palette", "ctrl+shift+p", "Command palette"), ("quick_open", "ctrl+p", "Go to file"), ("terminal", "ctrl+backtick", "Toggle terminal"), ("new_terminal", "ctrl+shift+backtick", "New terminal"),
            ("sidebar", "ctrl+b", "Toggle sidebar"), ("explorer", "ctrl+shift+e", "Explorer"), ("search", "ctrl+shift+f", "Search in files"), ("git", "ctrl+shift+g", "Source control"),
            ("extensions", "ctrl+shift+x", "Extensions"), ("debug", "ctrl+shift+d", "Run & debug"), ("run", "f5", "Start debugging"), ("run_no_debug", "ctrl+f5", "Run without debugging"),
            ("stop", "shift+f5", "Stop debugging"), ("breakpoint", "f9", "Toggle breakpoint"), ("step_over", "f10", "Step over"), ("step_into", "f11", "Step into"),
            ("go_to_line", "ctrl+g", "Go to line"), ("go_to_symbol", "ctrl+shift+o", "Go to symbol"), ("go_to_definition", "f12", "Go to definition"), ("references", "shift+f12", "Find references"),
            ("rename_symbol", "f2", "Rename symbol"), ("format", "shift+alt+f", "Format document"), ("comment", "ctrl+slash", "Toggle line comment"), ("duplicate_line", "shift+alt+down", "Duplicate line"),
            ("move_line_up", "alt+up", "Move line up"), ("move_line_down", "alt+down", "Move line down"), ("delete_line", "ctrl+shift+k", "Delete line"), ("multi_cursor_next", "ctrl+d", "Add next occurrence"),
            ("split_editor", "ctrl+backslash", "Split editor"), ("close_editor", "ctrl+w", "Close editor"), ("reopen_editor", "ctrl+shift+t", "Reopen closed editor"), ("settings", "ctrl+comma", "Settings"),
            ("zen_mode", "ctrl+k z", "Zen mode"), ("problems", "ctrl+shift+m", "Problems panel"), ("quick_fix", "ctrl+period", "Quick fix"), ("suggest", "ctrl+space", "Trigger suggestion"),
            ("fold", "ctrl+shift+bracketleft", "Fold"), ("unfold", "ctrl+shift+bracketright", "Unfold"), ("save_all", "ctrl+k s", "Save all"), ("new_file", "ctrl+n", "New file"));

        A("word",
            ("heading_1", "ctrl+alt+1", "Heading 1"), ("heading_2", "ctrl+alt+2", "Heading 2"), ("heading_3", "ctrl+alt+3", "Heading 3"), ("normal_style", "ctrl+shift+n", "Normal style"),
            ("bullets", "ctrl+shift+l", "Bullet list"), ("align_left", "ctrl+l", "Align left"), ("center", "ctrl+e", "Center"), ("align_right", "ctrl+r", "Align right"), ("justify", "ctrl+j", "Justify"),
            ("page_break", "ctrl+enter", "Page break"), ("insert_link", "ctrl+k", "Insert link"), ("font_bigger", "ctrl+shift+period", "Bigger font"), ("font_smaller", "ctrl+shift+comma", "Smaller font"),
            ("spelling", "f7", "Spelling & grammar"), ("word_count", "ctrl+shift+g", "Word count"), ("track_changes", "ctrl+shift+e", "Track changes"), ("new_comment", "ctrl+alt+m", "New comment"),
            ("subscript", "ctrl+equals", "Subscript"), ("superscript", "ctrl+shift+plus", "Superscript"), ("clear_format", "ctrl+space", "Clear character formatting"), ("dictate", "alt+backtick", "Dictate"));

        A("excel",
            ("insert_row", "ctrl+shift+plus", "Insert cells/row"), ("delete_row", "ctrl+minus", "Delete cells/row"), ("select_row", "shift+space", "Select row"), ("select_column", "ctrl+space", "Select column"),
            ("edit_cell", "f2", "Edit cell"), ("fill_down", "ctrl+d", "Fill down"), ("fill_right", "ctrl+r", "Fill right"), ("autosum", "alt+equals", "AutoSum"), ("today", "ctrl+semicolon", "Insert today's date"),
            ("now_time", "ctrl+shift+semicolon", "Insert time"), ("format_cells", "ctrl+1", "Format cells"), ("table", "ctrl+t", "Create table"), ("filter", "ctrl+shift+l", "Toggle filter"),
            ("next_sheet", "ctrl+pagedown", "Next sheet"), ("prev_sheet", "ctrl+pageup", "Previous sheet"), ("new_sheet", "shift+f11", "New sheet"), ("currency", "ctrl+shift+4", "Currency format"),
            ("percent", "ctrl+shift+5", "Percent format"), ("recalculate", "f9", "Recalculate"), ("chart", "alt+f1", "Insert chart"), ("flash_fill", "ctrl+e", "Flash fill"),
            ("go_to", "ctrl+g", "Go to"), ("data_end_down", "ctrl+down", "Jump to last filled cell down"), ("data_end_right", "ctrl+right", "Jump to last filled cell right"), ("new_line_in_cell", "alt+enter", "Line break in cell"));

        A("powerpoint",
            ("new_slide", "ctrl+m", "New slide"), ("duplicate_slide", "ctrl+d", "Duplicate"), ("start_show", "f5", "Start slideshow"), ("from_current", "shift+f5", "Present from current slide"),
            ("end_show", "escape", "End slideshow"), ("next", "right", "Next slide"), ("previous", "left", "Previous slide"), ("black_screen", "b", "Black screen"), ("group", "ctrl+g", "Group"), ("ungroup", "ctrl+shift+g", "Ungroup"));

        A("outlook",
            ("new_email", "ctrl+shift+m", "New email"), ("reply", "ctrl+r", "Reply"), ("reply_all", "ctrl+shift+r", "Reply all"), ("forward", "ctrl+f", "Forward"), ("send", "ctrl+enter", "Send"),
            ("mail", "ctrl+1", "Mail"), ("calendar", "ctrl+2", "Calendar"), ("contacts", "ctrl+3", "People"), ("mark_read", "ctrl+q", "Mark read"), ("mark_unread", "ctrl+u", "Mark unread"),
            ("new_meeting", "ctrl+shift+q", "New meeting"), ("search", "ctrl+e", "Search"));

        A("gmail",
            ("compose", "c", "Compose"), ("reply", "r", "Reply"), ("reply_all", "a", "Reply all"), ("forward", "f", "Forward"), ("archive", "e", "Archive"), ("delete", "shift+3", "Delete"),
            ("send", "ctrl+enter", "Send"), ("search", "slash", "Search"), ("next", "j", "Older conversation"), ("previous", "k", "Newer conversation"), ("inbox", "g i", "Go to inbox"), ("mark_unread", "shift+u", "Mark unread"));

        A("spotify",
            ("play_pause", "space", "Play/pause"), ("next", "ctrl+right", "Next track"), ("previous", "ctrl+left", "Previous track"), ("volume_up", "ctrl+up", "Volume up"),
            ("volume_down", "ctrl+down", "Volume down"), ("search", "ctrl+l", "Search"), ("like", "alt+shift+b", "Like song"), ("shuffle", "ctrl+s", "Shuffle"), ("repeat", "ctrl+r", "Repeat"));

        A("discord",
            ("mute", "ctrl+shift+m", "Toggle mute"), ("deafen", "ctrl+shift+d", "Toggle deafen"), ("quick_switcher", "ctrl+k", "Quick switcher"), ("upload", "ctrl+shift+u", "Upload file"),
            ("emoji", "ctrl+e", "Emoji picker"), ("mark_read", "escape", "Mark channel read"), ("search", "ctrl+f", "Search"), ("answer_call", "ctrl+enter", "Answer call"), ("decline_call", "escape", "Decline call"));

        A("teams",
            ("mute", "ctrl+shift+m", "Toggle mute"), ("camera", "ctrl+shift+o", "Toggle camera"), ("search", "ctrl+e", "Search"), ("new_chat", "ctrl+n", "New chat"), ("raise_hand", "ctrl+shift+k", "Raise hand"),
            ("leave_call", "ctrl+shift+h", "Leave call"), ("accept_call", "ctrl+shift+a", "Accept call"), ("share_screen", "ctrl+shift+e", "Share screen"));

        A("zoom",
            ("mute", "alt+a", "Mute/unmute"), ("video", "alt+v", "Start/stop video"), ("share", "alt+s", "Share screen"), ("chat", "alt+h", "Chat"), ("participants", "alt+u", "Participants"),
            ("record", "alt+r", "Record"), ("raise_hand", "alt+y", "Raise hand"), ("leave", "alt+q", "End/leave meeting"));

        A("photoshop",
            ("new_layer", "ctrl+shift+n", "New layer"), ("free_transform", "ctrl+t", "Free transform"), ("deselect", "ctrl+d", "Deselect"), ("invert_selection", "ctrl+shift+i", "Invert selection"),
            ("brush", "b", "Brush"), ("move_tool", "v", "Move tool"), ("eraser", "e", "Eraser"), ("zoom_fit", "ctrl+0", "Fit on screen"), ("undo_step", "ctrl+alt+z", "Step backward"),
            ("export_as", "ctrl+alt+shift+w", "Export as"), ("levels", "ctrl+l", "Levels"), ("curves", "ctrl+m", "Curves"));

        A("terminal",
            ("new_tab", "ctrl+shift+t", "New tab"), ("close_tab", "ctrl+shift+w", "Close tab"), ("split", "alt+shift+plus", "Split pane"), ("copy", "ctrl+shift+c", "Copy"), ("paste", "ctrl+shift+v", "Paste"),
            ("interrupt", "ctrl+c", "Interrupt running command"), ("clear", "ctrl+l", "Clear screen"), ("previous_command", "up", "Previous command"), ("search", "ctrl+shift+f", "Search"));

        A("notepad",
            ("new_tab", "ctrl+t", "New tab"), ("word_wrap", "alt+z", "Word wrap (Win 11)"), ("go_to_line", "ctrl+g", "Go to line"), ("time_date", "f5", "Insert time/date"));
        return d;
    }

    public static (string keys, string what)? Find(string name)
    {
        var n = name.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        if (All.TryGetValue(n, out var v)) return v;
        // "chrome.new_tab", "edge.back" … → browser scope
        var dot = n.IndexOf('.');
        if (dot > 0 && n[..dot] is "chrome" or "edge" or "firefox" or "brave" or "opera")
            return All.TryGetValue("browser" + n[dot..], out v) ? v : null;
        if (dot > 0 && n[..dot] is "code") return All.TryGetValue("vscode" + n[dot..], out v) ? v : null;
        return null;
    }

    public static IEnumerable<string> Scopes() => All.Keys.Select(k => k.Contains('.') ? k[..k.IndexOf('.')] : "windows").Distinct();

    public static IEnumerable<KeyValuePair<string, (string keys, string what)>> ForScope(string scope) =>
        scope is "windows" or "" ? All.Where(kv => !kv.Key.Contains('.')) : All.Where(kv => kv.Key.StartsWith(scope + ".", StringComparison.OrdinalIgnoreCase));
}
