using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Scribe;
using Prowl.Vector;

using static Prowl.Editor.GUI.EditorGUI;

using Color = System.Drawing.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI.Panels;

/// <summary>How the Console panel shows logs.</summary>
[EditorPreferences("Console", EditorIcons.Terminal, order: 20)]
public sealed class ConsolePreferences : EditorPreferences
{
    [Range(0, 32), Tooltip("Size of log text. 0 follows the small UI text size.")]
    public float FontSize;

    /// <summary>The log text size in use.</summary>
    public float TextSize => FontSize > 0f ? FontSize : EditorTheme.FontSizeSmall;
}

public partial class ConsolePanel : DockPanel
{
    [GeneratedRegex(@"^(?<path>[^\r\n]+?\.cs)\((?<line>\d+),(?<column>\d+)\)")]
    private static partial Regex CompilerLocation();

    [MenuItem("Window/Console", priority: 0)]
    static void Open() => EditorApplication.Instance?.TogglePanel<ConsolePanel>();

    public override string Title => Loc.Get("panel.console");
    public override string Icon => EditorIcons.Terminal;

    private const int MaxMessages = 500;

    // Past this many undrained logs the oldest go, so nothing grows while no console or status bar is drawn.
    private const int MaxPending = 5000;
    private static float RowHeight => MathF.Max(EditorTheme.RowHeight + 2f, TextSize * 1.5f);
    private static float TextSize => Preferences.Get<ConsolePreferences>().TextSize;

    // What the cached layouts were built with, so a font or size change rebuilds them.
    private (float Size, FontFile? Mono, FontFile? Semi, FontFile? Bold) _layoutKey;

    private static readonly List<LogEntry> s_messages = [];
    private static bool s_subscribed;
    private static TextWriter? s_consoleOut;
    private static TextWriter? s_consoleError;

    // Every log waits here until a reader drains it into _messages, so logging from any thread never touches the list.
    private static readonly ConcurrentQueue<(string Message, DebugStackTrace? StackTrace, LogSeverity Severity, DateTime Time)> s_pending = new();
    private static readonly Lock s_messagesLock = new();

    // Settings
    private bool _showTime = true;
    private bool _collapse = true;
    private bool _multiLine = false;

    // Filters
    private bool _showInfo = true;
    private bool _showWarnings = true;
    private bool _showErrors = true;
    private string _searchText = "";

    // Cached filtered list (rebuilt when messages or filters change). Per-instance: each Console
    // tab has its own filter settings/selection, so the cache derived from them must be per-instance
    // too - a shared static cache lets two open tabs stomp each other's filtered view and selection.
    private int _lastMessagesVersion = -1;
    private int _lastFilterHash;
    private bool _lastCollapseState;
    private readonly List<int> _filteredIndices = [];
    private int _selectedFilteredIndex = -1;
    private long _selectedId = -1;
    private TextLayout? _ellipsis;

    private static int s_messagesVersion; // Changes whenever s_messages does
    private static long s_nextId;

    internal struct LogEntry
    {
        public long Id;
        public string Message;
        public string FullMessage;
        public LogSeverity Severity;
        public string TimeString;
        public int Count;
        public DebugStackTrace? StackTrace;

        // Cached text layouts, built lazily on first draw and reused every frame.
        public TextLayout? NameLayout;
        public TextLayout? MessageLayout;
        public TextLayout? TimeLayout;
        public TextLayout? CountLayout;
        public TextLayout? SourceLayout;
        public TextLayout? StackLayout;

        // Truncated copies for when the full line does not fit, with the width they were cut for.
        public TextLayout? MessageCut;
        public float MessageCutWidth;
        public TextLayout? StackCut;
        public float StackCutWidth;
    }

    public ConsolePanel() => EnsureSubscribed();

    /// <summary>Removes every log shown in the Console.</summary>
    public static void Clear()
    {
        lock (s_messagesLock)
        {
            s_messages.Clear();
            s_messagesVersion++;
        }
    }

    // Helper class to redirect Console.WriteLine and Console.Error.WriteLine to the console panel.
    private sealed class LoggingTextWriter(LogSeverity severity) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            if (!string.IsNullOrEmpty(value))
                Debug.Log(value, severity);
        }
    }

    /// <summary>Subscribe the shared log store to Debug.OnLog if not already. Safe to call before any
    /// ConsolePanel is opened - the status-bar footer relies on this to show logs regardless.</summary>
    public static void EnsureSubscribed()
    {
        if (s_subscribed) return;
        s_subscribed = true;

        // What was logged before the editor's UI started, such as warnings from migrating the project
        foreach (LogHistory.Entry entry in LogHistory.Since(0, _ => true, int.MaxValue))
            s_pending.Enqueue((entry.Message, entry.Stack, entry.Severity, entry.TimeUtc.ToLocalTime()));
        Debug.OnLog += OnLogMessage;

        // Anthology libraries don't have access to Debug.Log, so they use Console.WriteLine or Console.Error.WriteLine.
        // When running the editor, redirect these to the console panel.
        s_consoleOut = Console.Out;
        s_consoleError = Console.Error;
        Console.SetOut(new LoggingTextWriter(LogSeverity.Warning));
        Console.SetError(new LoggingTextWriter(LogSeverity.Error));

        // Turn off the default console output to prevent duplication.
        Debug.LogToConsole = false;
    }

    /// <summary>Sends logs and console output to the real console again, for when the editor exits without showing its UI.</summary>
    public static void RestoreConsole()
    {
        if (s_consoleOut != null) Console.SetOut(s_consoleOut);
        if (s_consoleError != null) Console.SetError(s_consoleError);
        Debug.LogToConsole = true; // Only after the redirect is gone, or each log would log itself again
    }

    // ---- Status-bar footer accessors (read-only view of the shared log store) ----

    /// <summary>Icon + color for a log severity, matching the console rows.</summary>
    public static (IOrigamiIcon icon, Color color) SeverityStyle(LogSeverity severity)
    {
        (IOrigamiIcon? icon, Color color, string _) = LevelOf(severity);
        return (icon, color);
    }

    /// <summary>Total Info / Warning / Error counts (including collapsed repeats).</summary>
    public static (int info, int warn, int err) LogCounts()
    {
        lock (s_messagesLock)
        {
            DrainPending();
            int info = 0, warn = 0, err = 0;
            foreach (LogEntry m in s_messages)
            {
                if (m.Severity == LogSeverity.Warning) warn += m.Count;
                else if (m.Severity is LogSeverity.Error or LogSeverity.Exception) err += m.Count;
                else info += m.Count;
            }
            return (info, warn, err);
        }
    }

    /// <summary>The most recent log entry (message, source class, collapse count), or null if none.</summary>
    public static (LogSeverity severity, string message, string? source, int count)? LastLog()
    {
        lock (s_messagesLock)
        {
            DrainPending();
            if (s_messages.Count == 0) return null;
            LogEntry m = s_messages[^1];
            return (m.Severity, m.Message, m.StackTrace?.TypeName, m.Count);
        }
    }

    private static void OnLogMessage(LogEvent e)
    {
        s_pending.Enqueue((e.Message, e.StackTrace, e.Severity, DateTime.Now));
        while (s_pending.Count > MaxPending && s_pending.TryDequeue(out _)) { }
    }

    internal static int PendingLogCount => s_pending.Count;

    /// <summary>How many times a message was logged, repeats included, among the entries still held.</summary>
    internal static int CountOf(string message)
    {
        lock (s_messagesLock)
        {
            DrainPending();
            int count = 0;
            foreach (LogEntry m in s_messages)
                if (m.FullMessage == message) count += m.Count;
            return count;
        }
    }

    // Callers hold s_messagesLock.
    private static void DrainPending()
    {
        while (s_pending.TryDequeue(out (string Message, DebugStackTrace? StackTrace, LogSeverity Severity, DateTime Time) log))
            Append(log.Message, log.StackTrace, log.Severity, log.Time);
    }

    private static void Append(string message, DebugStackTrace? stackTrace, LogSeverity severity, DateTime time)
    {
        s_messagesVersion++;
        if (s_messages.Count > 0)
        {
            // Search through the most recent N log entries to find an entry to collapse with.
            const int CollapseSearchWindow = 16;
            int index = s_messages.FindLastIndex(
                startIndex: s_messages.Count - 1,
                count: int.Min(CollapseSearchWindow, s_messages.Count),
                match: m => m.FullMessage == message && m.Severity == severity && string.Equals(m.StackTrace.ToString(), stackTrace?.ToString(), StringComparison.Ordinal));
            if (index != -1)
            {
                LogEntry sameMessage = s_messages[index];
                sameMessage.Count += 1;
                sameMessage.TimeString = time.ToString("T", CultureInfo.CurrentCulture);
                sameMessage.StackTrace = stackTrace ?? sameMessage.StackTrace;
                sameMessage.TimeLayout = null;
                sameMessage.CountLayout = null;
                s_messages[index] = sameMessage;
                return;
            }
        }

        // We can only display one line of the message.
        int newLineIndex = message.IndexOfAny('\r', '\n');
        string firstLine = newLineIndex >= 0 ? message.Substring(0, newLineIndex) : message;

        s_messages.Add(new LogEntry
        {
            Id = s_nextId++,
            Message = firstLine,
            FullMessage = message,
            Severity = severity,
            TimeString = time.ToString("T", CultureInfo.CurrentCulture),
            Count = 1,
            StackTrace = stackTrace,
        });

        while (s_messages.Count > MaxMessages)
            s_messages.RemoveAt(0);
    }

    // ================================================================
    public override void OnGUI(Paper paper, float width, float height)
    {
        lock (s_messagesLock) DrainPending();

        FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        using (paper.Column("con_root").Size(width, height).Enter())
        {
            DrawToolbar(paper, font, width);
            DrawMessages(paper, font, width, height - 35);
        }
    }

    // ================================================================
    //  Toolbar
    // ================================================================
    private void DrawToolbar(Paper paper, FontFile font, float width)
    {
        int infoCount = 0, warnCount = 0, errCount = 0;
        foreach (LogEntry m in s_messages)
        {
            if (m.Severity == LogSeverity.Warning) warnCount += m.Count;
            else if (m.Severity is LogSeverity.Error or LogSeverity.Exception) errCount += m.Count;
            else infoCount += m.Count;
        }

        using (paper.Column("con_tb_col").Height(34).Enter())
        {
            using (paper.Row("con_tb").Height(33).Padding(10, 8, 0, 0).Gap(4).Enter())
            {
                LevelChip(paper, font, "con_collapse", EditorIcons.LayerGroup_I,
                    _collapse ? EditorTheme.AccentText : EditorTheme.InkDim, Loc.Get("console.collapse"), null, _collapse, false, () => _collapse = !_collapse);

                paper.Box("con_div1").Width(1).Margin(4, 0).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();

                LevelChip(paper, font, "con_info", EditorIcons.CircleInfo_I, EditorTheme.Blue400, null, infoCount.ToString(CultureInfo.CurrentCulture), _showInfo, !_showInfo, () => _showInfo = !_showInfo);
                LevelChip(paper, font, "con_warn", EditorIcons.TriangleExclamation_I, EditorTheme.Amber400, null, warnCount.ToString(CultureInfo.CurrentCulture), _showWarnings, !_showWarnings, () => _showWarnings = !_showWarnings);
                LevelChip(paper, font, "con_err", EditorIcons.CircleExclamation_I, EditorTheme.Red400, null, errCount.ToString(CultureInfo.CurrentCulture), _showErrors, !_showErrors, () => _showErrors = !_showErrors);

                paper.Box("con_sp");

                using (paper.Row("con_search_wrap").Width(130).Height(24).Margin(0, UnitValue.StretchOne).Enter())
                    Origami.SearchField(paper, "con_search", _searchText, v => _searchText = v, Loc.Get("console.filter")).Width(130).Height(24).Show();

                bool hasSelection = SelectedEntry() != null;
                LevelChip(paper, font, "con_copy", EditorIcons.Copy_I, EditorTheme.InkDim, Loc.Get("console.copy"), null, false, !hasSelection,
                    () => { if (SelectedEntry() is { } entry) paper.SetClipboard(CopyText(entry, withStack: true)); });

                ToolbarIconBtn(paper, "con_clear", EditorIcons.Trash, Loc.Get("console.clear"), () => { Clear(); _filteredIndices.Clear(); _selectedFilteredIndex = -1; });
                ToolbarIconBtn(paper, "con_opts", EditorIcons.EllipsisVertical, Loc.Get("console.options"),
                    () => Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, BuildOptionsMenu));
            }
            EditorGUI.Divider(paper, "con_tb_div");
        }
    }

    // cs-lvl chip: icon + optional label + optional count; "on" gets a glass inset, "off" dims.
    private static void LevelChip(Paper p, FontFile font, string id, IOrigamiIcon icon, Color iconColor, string? label, string? count, bool on, bool dim, Action onClick)
    {
        FontFile mono = EditorTheme.FontMono ?? font;
        Color ic = dim ? Color.FromArgb(115, iconColor.R, iconColor.G, iconColor.B) : iconColor;

        using (p.Row(id).Width(UnitValue.Auto).Height(24).Rounded(EditorTheme.Roundness).Padding(8, 0).Gap(5).Margin(0, UnitValue.StretchOne)
            .BackgroundColor(on ? EditorTheme.Glass : Color.Transparent)
            .BorderColor(on ? EditorTheme.BorderSoft : Color.Transparent).BorderWidth(1)
            .Transition(GuiProp.BackgroundColor, 0.15f).Transition(GuiProp.BorderColor, 0.15f)
            .Hovered.BackgroundColor(on ? EditorTheme.Glass : EditorTheme.Hover).End()
            .OnClick(_ => onClick())
            .Enter())
        {
            p.Box(id + "_i").Width(14).Height(24).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                .Icon(p, icon, ic, size: 12f);
            if (!string.IsNullOrEmpty(label))
                p.Box(id + "_l").Width(UnitValue.Auto).Height(24).Margin(0, UnitValue.StretchOne)
                    .Text(label, font).TextColor(on ? EditorTheme.Ink500 : (dim ? EditorTheme.InkFaint : EditorTheme.InkDim)).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
            if (!string.IsNullOrEmpty(count))
                p.Box(id + "_c").Width(UnitValue.Auto).Height(24).Margin(0, UnitValue.StretchOne)
                    .Text(count, mono).TextColor(dim ? EditorTheme.InkFaint : EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
        }
    }

    private void BuildOptionsMenu(ContextBuilder menu)
    {
        menu.Submenu(Loc.Get("console.log_tests"), sub =>
        {
            sub.Item(Loc.Get("console.log"), () => Debug.Log("This is a Normal Log."))
                .Item(Loc.Get("console.log_warning"), () => Debug.LogWarning("This is a Warning Log."))
                .Item(Loc.Get("console.log_error"), () => Debug.LogError("This is an Error Log."))
                .Item(Loc.Get("console.log_success"), () => Debug.LogSuccess("This is a Success Log."));
        }, EditorIcons.Flask);
        menu.Separator();
        menu.Header(Loc.Get("console.display"));
        menu.Toggle(Loc.Get("console.show_time"), () => _showTime = !_showTime, () => _showTime);
        menu.Toggle(Loc.Get("console.multi_line"), () => _multiLine = !_multiLine, () => _multiLine);
    }

    // ================================================================
    //  Message list
    // ================================================================
    // Rows aren't individual elements: the whole list is one fixed-height box that only paints the
    // visible slice, drawing cached TextLayouts straight to the canvas so 500 messages stay cheap.
    private void DrawMessages(Paper paper, FontFile font, float width, float height)
    {
        int filterHash = HashCode.Combine(_showInfo, _showWarnings, _showErrors, _searchText);
        if (_lastMessagesVersion != s_messagesVersion || _lastFilterHash != filterHash || _lastCollapseState != _collapse)
        {
            _lastMessagesVersion = s_messagesVersion;
            _lastFilterHash = filterHash;
            _lastCollapseState = _collapse;
            RebuildFilteredList();
        }

        int count = _filteredIndices.Count;
        float rowH = _multiLine ? RowHeight * 1.85f : RowHeight;

        Origami.ScrollView(paper, "con_msgs", width, height).ForceScrollbar().Body(() =>
        {
            if (count == 0)
            {
                EditorGUI.EmptyState(paper, "con_empty", Loc.Get("console.no_logs"), font);
                return;
            }

            paper.Box("con_content").Width(width - 12).Height(count * rowH).Clip()
                .OnClick(0, (_, e) => SelectRow((int)((float)e.RelativePosition.Y / rowH)))
                .OnDoubleClick(e =>
                {
                    if (SelectRow((int)((float)e.RelativePosition.Y / rowH)) && SourceLocationOf(SelectedEntry()!.Value) is { } location)
                        OpenSource(location);
                })
                .OnRightClick(0, (_, e) =>
                {
                    if (!SelectRow((int)((float)e.RelativePosition.Y / rowH))) return;
                    LogEntry entry = SelectedEntry()!.Value;
                    Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
                    {
                        if (SourceLocationOf(entry) is { } location)
                            menu.Item($"{Loc.Get("console.open_source")} {Path.GetFileName(location.Path)}:{location.Line}", () => OpenSource(location), icon: EditorIcons.Code);
                        menu.Item(Loc.Get("console.copy_message"), () => paper.SetClipboard(CopyText(entry, withStack: false)), icon: EditorIcons.Copy);
                        if (entry.StackTrace is not null)
                            menu.Item(Loc.Get("console.copy_with_stack"), () => paper.SetClipboard(CopyText(entry, withStack: true)), icon: EditorIcons.Copy);
                    });
                })
                .OnPostLayout((handle, contentRect) =>
                {
                    ElementData container = paper.GetElementData(handle.Data.ParentIndex);
                    ElementData clip = paper.GetElementData(container.ParentIndex);
                    float contentTop = (float)contentRect.Min.Y;
                    int first = Math.Max(0, (int)(((float)clip.LayoutRect.Min.Y - contentTop) / rowH) - 1);
                    int last = Math.Min(count - 1, (int)(((float)clip.LayoutRect.Max.Y - contentTop) / rowH) + 1);
                    paper.Draw(ref handle, (canvas, r) => DrawRows(paper, canvas, r, font, rowH, first, last));
                });
        });
    }

    private bool SelectRow(int row)
    {
        if (row < 0 || row >= _filteredIndices.Count) return false;
        _selectedFilteredIndex = row;
        LogEntry entry = s_messages[_filteredIndices[row]];
        _selectedId = entry.Id;
        Selection.Select(new ConsoleLogSelection(entry));
        return true;
    }

    private LogEntry? SelectedEntry()
    {
        if (_selectedFilteredIndex < 0 || _selectedFilteredIndex >= _filteredIndices.Count) return null;
        int index = _filteredIndices[_selectedFilteredIndex];
        return index >= 0 && index < s_messages.Count ? s_messages[index] : null;
    }


    /// <summary>The script a log points at: a compiler message's "path(line,col)" prefix, else the first stack frame inside the project's Assets.</summary>
    internal static (string Path, int Line, int Column)? SourceLocationOf(LogEntry entry)
    {
        Match match = CompilerLocation().Match(entry.FullMessage);
        if (match.Success && File.Exists(match.Groups["path"].Value))
            return (match.Groups["path"].Value, int.Parse(match.Groups["line"].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups["column"].Value, CultureInfo.InvariantCulture));

        if (entry.StackTrace is not { } trace || Projects.Project.Current is not { } project) return null;
        string assets = Path.GetFullPath(project.AssetsPath) + Path.DirectorySeparatorChar;
        return trace.GetAssetSourceLocation(assets);
    }

    private static void OpenSource((string Path, int Line, int Column) location)
        => ScriptEditors.Open(location.Path, location.Line, location.Column);

    internal static string CopyText(LogEntry entry, bool withStack)
    {
        if (!withStack || entry.StackTrace is null) return entry.FullMessage;
        return entry.StackTrace.ToString();
    }

    private void DrawRows(Paper paper, Canvas canvas, Rect r, FontFile font, float rowH, int first, int last)
    {
        FontFile mono = EditorTheme.FontMono ?? font;
        FontFile semi = EditorTheme.FontSemiBold ?? font;
        FontFile bold = EditorTheme.FontBold ?? font;
        float textSize = TextSize;

        (float textSize, FontFile? FontMono, FontFile? FontSemiBold, FontFile? FontBold) key = (textSize, EditorTheme.FontMono, EditorTheme.FontSemiBold, EditorTheme.FontBold);
        if (key != _layoutKey)
        {
            _layoutKey = key;
            _ellipsis = null;
            for (int i = 0; i < s_messages.Count; i++)
            {
                LogEntry m = s_messages[i];
                m.NameLayout = m.MessageLayout = m.TimeLayout = m.CountLayout = m.SourceLayout = m.StackLayout = null;
                m.MessageCut = m.StackCut = null;
                s_messages[i] = m;
            }
        }

        float left = (float)r.Min.X, right = (float)r.Max.X, top = (float)r.Min.Y, w = (float)r.Size.X;
        const float PadL = 12f, PadR = 12f, Gap = 8f, IconSize = 14f;

        Float2 ptr = paper.PointerPos;
        int hoverRow = (ptr.X >= left && ptr.X <= right && ptr.Y >= top && ptr.Y <= (float)r.Max.Y)
            ? (int)(((float)ptr.Y - top) / rowH) : -1;

        float LW(TextLayout l) => canvas.PixelToLogical((float)l.Size.X);
        float LH(TextLayout l) => canvas.PixelToLogical((float)l.Size.Y);
        void DrawMid(TextLayout l, float x, float cy, Color c) => canvas.DrawLayout(l, x, cy - LH(l) * 0.5f, c);
        TextLayout Make(string text, FontFile f, float size) =>
            canvas.CreateLayout(text, new TextLayoutSettings { Font = f, PixelSize = size, LineHeight = 1f, Quality = FontQuality.Normal });

        // The full layout when it fits, otherwise a copy cut before the first character that would
        // overflow, ending in an ellipsis. The cut is found from the glyph positions the layout already
        // holds and is only rebuilt when the width changes.
        TextLayout Fit(TextLayout full, ref TextLayout? cut, ref float cutWidth, float maxWidth, FontFile f)
        {
            if (LW(full) <= maxWidth) return full;
            if (cut != null && cutWidth == maxWidth) return cut;

            float room = canvas.LogicalToPixel(maxWidth - LW(_ellipsis!));
            int index = Math.Max(0, full.GetCursorIndex(new Float2(room, 0)));
            while (index > 0 && full.GetCursorPosition(index).X > room) index--;
            cut = Make(full.Text[..index] + "...", f, textSize);
            cutWidth = maxWidth;
            return cut;
        }

        for (int vi = first; vi <= last; vi++)
        {
            // first/last were captured at layout time; a mid-frame Clear can shrink the list before
            // this deferred draw runs, so re-check bounds against the live collections.
            if (vi < 0 || vi >= _filteredIndices.Count) break;
            int msgIdx = _filteredIndices[vi];
            if (msgIdx < 0 || msgIdx >= s_messages.Count) continue;
            LogEntry msg = s_messages[msgIdx];
            (IOrigamiIcon icon, Color color, string name) = LevelOf(msg.Severity);
            bool selected = vi == _selectedFilteredIndex;

            float rowY = top + vi * rowH;
            float line1 = rowY + (_multiLine ? rowH * 0.33f : rowH * 0.5f);
            float line2 = rowY + rowH * 0.70f;

            if (selected)
            {
                canvas.RectFilled(left, rowY, w, rowH, EditorTheme.Selected);
                canvas.RectFilled(left, rowY, 2f, rowH, EditorTheme.Accent);
            }
            else if (vi == hoverRow)
                canvas.RectFilled(left, rowY, w, rowH, EditorTheme.WithAlpha(EditorTheme.Accent, 13));

            float ix = left + PadL;
            icon.Draw(canvas, new Rect(ix, line1 - IconSize * 0.5f, ix + IconSize, line1 + IconSize * 0.5f), color, 1.6f);
            float cursorX = ix + IconSize + Gap;

            msg.NameLayout ??= Make($"{name}:", semi, textSize);
            DrawMid(msg.NameLayout, cursorX, line1, color);
            cursorX += LW(msg.NameLayout) + 5f;

            // Right cluster, laid out from the right edge inward; message clips before it.
            float rightCursor = right - PadR;

            if (_showTime)
            {
                msg.TimeLayout ??= Make(msg.TimeString, mono, textSize);
                float tw = LW(msg.TimeLayout);
                DrawMid(msg.TimeLayout, rightCursor - tw, line1, EditorTheme.InkFaint);
                rightCursor -= tw + Gap;
            }

            string? src = msg.StackTrace?.TypeName;
            if (!string.IsNullOrEmpty(src))
            {
                msg.SourceLayout ??= Make($"[{src}]", mono, textSize);
                float sw = LW(msg.SourceLayout);
                DrawMid(msg.SourceLayout, rightCursor - sw, line1, EditorTheme.InkDim);
                rightCursor -= sw + Gap;
            }

            if (_collapse && msg.Count > 1)
            {
                msg.CountLayout ??= Make(msg.Count.ToString(CultureInfo.CurrentCulture), bold, textSize);
                float cw = LW(msg.CountLayout), badgeW = cw + 12f, badgeH = 16f;
                float badgeX = rightCursor - badgeW, badgeY = line1 - badgeH * 0.5f;
                canvas.RoundedRectFilled(badgeX, badgeY, badgeW, badgeH, EditorTheme.Roundness > 0f ? badgeH * 0.5f : 0f, EditorTheme.Neutral400);
                canvas.DrawLayout(msg.CountLayout, badgeX + (badgeW - cw) * 0.5f, line1 - LH(msg.CountLayout) * 0.5f, EditorTheme.Ink300);
                rightCursor -= badgeW + Gap;
            }

            float msgWidth = rightCursor - cursorX;
            if (msgWidth > 0f)
            {
                _ellipsis ??= Make("...", mono, textSize);
                msg.MessageLayout ??= Make(msg.Message, mono, textSize);
                DrawMid(Fit(msg.MessageLayout, ref msg.MessageCut, ref msg.MessageCutWidth, msgWidth, mono), cursorX, line1, EditorTheme.Ink400);
                if (_multiLine && msg.StackTrace is not null)
                {
                    msg.StackLayout ??= Make(msg.StackTrace.GetLine(0), mono, textSize);
                    DrawMid(Fit(msg.StackLayout, ref msg.StackCut, ref msg.StackCutWidth, msgWidth, mono), cursorX, line2, EditorTheme.InkDim);
                }
            }

            canvas.RectFilled(left, rowY + rowH - 1f, w, 1f, EditorTheme.BorderSoft);

            s_messages[msgIdx] = msg;
        }
    }

    private static (IOrigamiIcon, Color, string) LevelOf(LogSeverity s) => s switch
    {
        LogSeverity.Success => (EditorIcons.CircleCheck_I, EditorTheme.Green400, "success"),
        LogSeverity.Warning => (EditorIcons.TriangleExclamation_I, EditorTheme.Amber400, "warning"),
        LogSeverity.Error or LogSeverity.Exception => (EditorIcons.CircleExclamation_I, EditorTheme.Red400, "error"),
        _ => (EditorIcons.CircleInfo_I, EditorTheme.Blue400, "info"),
    };

    private void RebuildFilteredList()
    {
        _filteredIndices.Clear();
        for (int i = s_messages.Count - 1; i >= 0; i--)
        {
            LogEntry msg = s_messages[i];
            if (!ShouldShow(msg.Severity)) continue;
            if (!EditorUtils.MatchesSearch(msg.Message, _searchText))
                continue;

            if (_collapse || msg.Count == 1)
                _filteredIndices.Add(i);
            else
                for (int t = 0; t < msg.Count; t++)
                    _filteredIndices.Add(i);
        }

        // The selection stays on its message as rows move
        if (_selectedFilteredIndex >= 0)
            _selectedFilteredIndex = _filteredIndices.FindIndex(i => s_messages[i].Id == _selectedId);
    }

    private bool ShouldShow(LogSeverity severity) => severity switch
    {
        LogSeverity.Normal or LogSeverity.Success => _showInfo,
        LogSeverity.Warning => _showWarnings,
        LogSeverity.Error or LogSeverity.Exception => _showErrors,
        _ => true,
    };
}

/// <summary>Wrapper for a console log entry so it can be selected and shown in the inspector.</summary>
public class ConsoleLogSelection
{
    public string Message { get; }
    public LogSeverity Severity { get; }
    public string Time { get; }
    public int Count { get; }
    public DebugStackTrace? StackTrace { get; }

    internal ConsoleLogSelection(ConsolePanel.LogEntry entry)
    {
        Message = entry.FullMessage;
        Severity = entry.Severity;
        Time = entry.TimeString;
        Count = entry.Count;
        StackTrace = entry.StackTrace;
    }
}
