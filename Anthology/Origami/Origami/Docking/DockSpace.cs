// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Color = System.Drawing.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.OrigamiUI;

public class DockSpace
{
    public DockNode Root { get; set; }
    public List<FloatingWindow> FloatingWindows { get; } = [];

    /// <summary>The tooltip of a floating window's close button.</summary>
    public string CloseTooltip { get; set; } = "Close";

    // --- Drag state (one unified mode: dragging a tab) ---
    private bool _isDragging;
    private DockPanel? _draggedPanel;
    private DockNode? _dragSourceNode;
    private FloatingWindow? _dragSourceWindow; // non-null if tab came from a floating window

    // A floating window being moved, or resized when any edge is set, and how it was when the drag began.
    private readonly record struct WindowDrag(FloatingWindow Window, Float2 Pointer, Float2 Position, Float2 Size,
        bool Right = false, bool Bottom = false, bool Left = false, bool Top = false);
    private WindowDrag? _windowDrag;

    // --- Dock zone hover ---
    private DockNode? _hoveredLeaf;
    private DockZone _hoveredZone;
    private Rect _hoveredLeafRect;
    private int _hoveredTabIndex;         // insertion index when _hoveredZone == DockZone.Tab
    private float _hoveredTabCaretX;      // absolute X of the insertion caret

    // --- Root docking ---
    private DockZone _rootHoveredZone;
    private Rect _dockSpaceBounds;

    // --- Splitter ---
    private DockNode? _splitterDragNode;
    private float _splitterDragPointer;
    private float _splitterDragRatio;

    // --- Layout cache ---
    private readonly Dictionary<DockNode, Rect> _leafRects = [];
    // Per-leaf tab-bar geometry (absolute), for computing tab-insertion drops.
    private readonly Dictionary<DockNode, (Rect Bar, float[] Edges)> _tabBars = [];
    // Which floating window a leaf belongs to (null = it's in the root tree). For z-ordered hit testing.
    private readonly Dictionary<DockNode, FloatingWindow?> _leafOwner = [];
    // Frame snapshot of FloatingWindows so mutations during panel OnGUI or callbacks don't skip or double-draw windows.
    private readonly List<FloatingWindow> _drawnWindows = [];

    // --- Drop preview animation ---
    private Rect _previewRect;
    private float _previewAlpha;
    private bool _previewVisible;

    // --- Cached delta time for methods without paper access ---
    private float _lastDeltaTime;


    public DockSpace(DockNode root) { Root = root; }

    /// <summary>Removes a panel's tab wherever it is docked or floating, and tells the panel it closed. False when it is not here.</summary>
    public bool Close(DockPanel panel)
    {
        if (RemoveFrom(Root, panel)) return true;
        foreach (FloatingWindow window in FloatingWindows)
            if (RemoveFrom(window.Node, panel)) return true;
        return false;
    }

    private static bool RemoveFrom(DockNode? node, DockPanel panel)
    {
        if (node == null) return false;
        int index = node.Tabs?.IndexOf(panel) ?? -1;
        if (index >= 0)
        {
            node.RemoveTab(index);
            panel.OnClosed();
            return true;
        }
        return RemoveFrom(node.ChildA, panel) || RemoveFrom(node.ChildB, panel);
    }

    // Asks each panel in turn and closes them only once all have agreed, so cancelling one keeps the whole window.
    private void RequestClose(List<DockPanel> panels, int next = 0)
    {
        for (int i = next; i < panels.Count; i++)
        {
            int following = i + 1;
            if (!panels[i].OnCloseRequested(() => RequestClose(panels, following))) return;
        }
        foreach (DockPanel panel in panels)
            Close(panel);
    }

    private static void CollectPanels(DockNode? node, List<DockPanel> panels)
    {
        if (node == null) return;
        if (node.Tabs != null) panels.AddRange(node.Tabs);
        CollectPanels(node.ChildA, panels);
        CollectPanels(node.ChildB, panels);
    }

    /// <summary>Find the screen rect of the leaf that hosts a panel of the given type across drawn docked and floating
    /// leaves (prefers an active tab when multiple leaves match, and falls back to any tab). Valid after the relevant
    /// tree has been drawn for the frame. Returns false if no drawn leaf has one.</summary>
    public bool TryGetPanelRect(Type panelType, out Rect rect)
        => FindPanelRect(null, panelType, out rect);

    /// <summary>Find the screen rect of the leaf inside <paramref name="window"/> that hosts a panel of the given type
    /// (prefers an active tab when multiple leaves match, and falls back to any tab). Returns false if
    /// <paramref name="window"/> has not been drawn with such a panel.</summary>
    public bool TryGetPanelRect(FloatingWindow window, Type panelType, out Rect rect)
        => FindPanelRect(window, panelType, out rect);

    // Null window = every drawn leaf.
    private bool FindPanelRect(FloatingWindow? window, Type panelType, out Rect rect)
    {
        Rect inactive = default;
        bool foundInactive = false;
        foreach ((DockNode? node, Rect r) in _leafRects)
        {
            if (window != null && _leafOwner.GetValueOrDefault(node) != window) continue;
            if (node.Tabs == null) continue;
            for (int i = 0; i < node.Tabs.Count; i++)
            {
                if (!panelType.IsInstanceOfType(node.Tabs[i])) continue;
                if (i == node.ActiveTabIndex) { rect = r; return true; }
                if (!foundInactive) { inactive = r; foundInactive = true; }
            }
        }
        rect = inactive;
        return foundInactive;
    }

    public void Draw(Paper paper, float x, float y, float w, float h)
        => Draw(paper, x, y, w, h, null, null);

    /// <summary>
    /// Draws the dock space, calling <paramref name="afterDocked"/> after the docked layout and
    /// <paramref name="afterFloatingWindow"/> after each floating window, back to front.
    /// </summary>
    public void Draw(Paper paper, float x, float y, float w, float h,
                     Action<Paper>? afterDocked, Action<Paper, FloatingWindow>? afterFloatingWindow)
    {
        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics m = theme.Metrics;
        OrigamiIcons icons = theme.Icons;
        FontFile? font = theme.Font;
        _lastDeltaTime = paper.DeltaTime;

        _dockSpaceBounds = new Rect(new Float2(x, y), new Float2(x + w, y + h));

        bool mouseUp = !paper.IsPointerDown(PaperMouseBtn.Left);

        // Handle drag end
        if (_isDragging && mouseUp)
        {
            ExecuteDrop(m);
            _isDragging = false;
            _draggedPanel = null;
            _dragSourceNode = null;
            _dragSourceWindow = null;
        }

        if (mouseUp)
        {
            _windowDrag = null;
            _splitterDragNode = null;
        }

        // Clean up any empty leaves from closed tabs
        CleanupTree();

        // Applied before drawing, as drag events only arrive after it and would leave the window a frame behind.
        if (_windowDrag is { } windowDrag)
            ApplyWindowDrag(windowDrag, paper.PointerPos);

        // Clear per-frame state
        _leafRects.Clear();
        _tabBars.Clear();
        _leafOwner.Clear();
        _drawnWindows.Clear();
        _hoveredLeaf = null;
        _hoveredZone = DockZone.None;
        _rootHoveredZone = DockZone.None;

        // 1. Root dock space
        DrawNodeTree(paper, Root, null, x, y, w, h, null, theme, m, icons, font);

        afterDocked?.Invoke(paper);

        // 2. Floating windows (z-ordered)
        _drawnWindows.AddRange(FloatingWindows);
        for (int i = 0; i < _drawnWindows.Count; i++)
        {
            FloatingWindow fw = _drawnWindows[i];
            if (!FloatingWindows.Contains(fw)) continue;
            KeepHeaderReachable(fw, m);
            DrawFloatingWindow(paper, fw, i, theme, m, icons, font);
            if (FloatingWindows.Contains(fw))
                afterFloatingWindow?.Invoke(paper, fw);
        }

        // 3. While dragging a tab: compute hover, draw indicators
        if (_isDragging && _draggedPanel != null)
        {
            ComputeHoveredZone(paper, m);
            if (_hoveredZone == DockZone.Tab)
                DrawTabInsertionCaret(paper, theme);
            else if (_hoveredLeaf != null)
                DrawDockIndicators(paper, m, icons, font);
            DrawRootDockIndicators(paper, m, theme);
        }
    }

    // ================================================================
    //  NODE TREE
    // ================================================================

    private void DrawNodeTree(Paper paper, DockNode node, DockNode? parent,
                               float x, float y, float w, float h, FloatingWindow? fw,
                               OrigamiTheme theme, OrigamiMetrics m, OrigamiIcons icons, FontFile? font)
    {
        if (node == null || w <= 0 || h <= 0) return;
        node.Parent = parent;

        if (node.IsLeaf)
        {
            DrawLeaf(paper, node, x, y, w, h, fw, theme, m, icons, font);
            return;
        }

        float sp = m.SplitterSize;
        if (_splitterDragNode == node)
            ApplySplitterDrag(node, paper.PointerPos, w - sp, h - sp);

        if (node.Direction == SplitDirection.Horizontal)
        {
            float aw = (w - sp) * node.SplitRatio;
            float bw = w - aw - sp;
            DrawNodeTree(paper, node.ChildA!, node, x, y, aw, h, fw, theme, m, icons, font);
            DrawSplitter(paper, node, x + aw, y, sp, h, true, theme, icons);
            DrawNodeTree(paper, node.ChildB!, node, x + aw + sp, y, bw, h, fw, theme, m, icons, font);
        }
        else
        {
            float ah = (h - sp) * node.SplitRatio;
            float bh = h - ah - sp;
            DrawNodeTree(paper, node.ChildA!, node, x, y, w, ah, fw, theme, m, icons, font);
            DrawSplitter(paper, node, x, y + ah, w, sp, false, theme, icons);
            DrawNodeTree(paper, node.ChildB!, node, x, y + ah + sp, w, bh, fw, theme, m, icons, font);
        }
    }

    // ================================================================
    //  SPLITTER
    // ================================================================

    private const float SplitterGripLength = 28f;

    /// <summary>
    /// The focused panel: the one clicked last with any mouse button, or given focus in code, such as when it opens.
    /// Its active tab keeps the accent colour.
    /// </summary>
    public DockNode? FocusedNode { get; set; }

    private static bool ShowsClose(DockNode node, int index, OrigamiMetrics m)
        => m.TabCloseButtons == TabCloseButtons.AllTabs || index == node.ActiveTabIndex;

    private void DrawSplitter(Paper paper, DockNode node, float x, float y, float w, float h, bool horiz,
                               OrigamiTheme theme, OrigamiIcons icons)
    {
        bool active = _splitterDragNode == node;

        using (paper.Box($"spl_{node.GetHashCode()}")
            .PositionType(PositionType.SelfDirected).Position(x, y).Size(w, h)
            .OnDragStart(node, (n, e) =>
            {
                _splitterDragNode = n;
                _splitterDragPointer = horiz ? e.StartPosition.X : e.StartPosition.Y;
                _splitterDragRatio = n.SplitRatio;
            })
            .Cursor(horiz ? PaperCursor.ResizeHorizontal : PaperCursor.ResizeVertical)
            .Enter())
        {
            bool hovered = paper.IsParentHovered || active;
            Float2 pointer = paper.PointerPos;

            // Everything below is plain canvas drawing (no child Boxes) since this repaints every
            // frame regardless and Box elements carry real layout overhead we don't need here.
            paper.Draw((canvas, rect) =>
            {
                // A hairline divider spans the length of the splitter at all times, inset a few
                // pixels at each end with rounded caps.
                const float LineThickness = 1f;
                const float LineInset = 4f;
                float lineW = horiz ? LineThickness : w - LineInset * 2f;
                float lineH = horiz ? h - LineInset * 2f : LineThickness;
                float lx = rect.Min.X + (w - lineW) / 2f;
                float ly = rect.Min.Y + (h - lineH) / 2f;
                canvas.RectFilled(lx, ly, lineW, lineH, theme.Splitter);

                // The grip only appears while the splitter is hovered or being dragged.
                if (!hovered) return;

                float thickness = MathF.Min(w, h) / 2f;
                float gripW = horiz ? thickness : SplitterGripLength;
                float gripH = horiz ? SplitterGripLength : thickness;

                // Slide the grip along the splitter's long axis to track the pointer, clamped so
                // it stays fully inside the (inset) hairline.
                float axisLen = horiz ? h : w;
                float gripLenAlong = horiz ? gripH : gripW;
                float localPointer = horiz ? pointer.Y - rect.Min.Y : pointer.X - rect.Min.X;
                float alongPos = Math.Clamp(localPointer - gripLenAlong / 2f,
                    LineInset, MathF.Max(LineInset, axisLen - LineInset - gripLenAlong));

                float gx = rect.Min.X + (horiz ? (w - gripW) / 2f : alongPos);
                float gy = rect.Min.Y + (horiz ? alongPos : (h - gripH) / 2f);

                Color gripColor = active ? theme.Primary.C400 : theme.Primary.C500;
                canvas.RoundedRectFilled(gx, gy, gripW, gripH, thickness / 2f, gripColor);

                IOrigamiIcon? grip = horiz ? icons.GripVertical : icons.GripHorizontal;
                var gripRect = new Rect(new Float2(gx, gy), new Float2(gx + gripW, gy + gripH));
                grip?.Draw(canvas, gripRect, theme.Ink.C300);
            });
        }
    }

    private void ApplySplitterDrag(DockNode node, Float2 pointer, float width, float height)
    {
        bool horiz = node.Direction == SplitDirection.Horizontal;
        float total = horiz ? width : height;
        if (total <= 0) return;
        float moved = (horiz ? pointer.X : pointer.Y) - _splitterDragPointer;
        node.SplitRatio = Math.Clamp(_splitterDragRatio + moved / total, 0.1f, 0.9f);
    }

    // ================================================================
    //  LEAF
    // ================================================================

    private void DrawLeaf(Paper paper, DockNode node, float x, float y, float w, float h, FloatingWindow? fw,
                           OrigamiTheme theme, OrigamiMetrics m, OrigamiIcons icons, FontFile? font)
    {
        if (node.Tabs == null || node.Tabs.Count == 0) return;
        float tabH = m.TabBarHeight;
        float cr = m.ContainerRounding;

        // Floating-window content is drawn in the window's local space (0,0), so offset the cached
        // hit rects by the window position to get absolute (screen) coords. Registering floating leaves
        // makes a floating window a valid drop target too — it behaves like a second root.
        float ox = fw?.Position.X ?? 0f, oy = fw?.Position.Y ?? 0f;
        _leafRects[node] = new Rect(new Float2(x + ox, y + oy), new Float2(x + w + ox, y + h + oy));
        _leafOwner[node] = fw;

        float bodyAlpha = Math.Clamp(m.WindowOpacity, 0f, 1f);
        float tabBarAlpha = bodyAlpha + (1f - bodyAlpha) * 0.25f;
        Color bodyColor = OrigamiTheme.WithAlpha(theme.Neutral.C400, (int)(bodyAlpha * 255));
        Color tabBarColor = OrigamiTheme.WithAlpha(theme.Neutral.C300, (int)(tabBarAlpha * 255));
        Color borderColor = theme.Neutral.C200;
        int id = node.GetHashCode();

        float winBlur = fw != null || m.BlurDockedWindows ? m.WindowBackdropBlur : 0f;

        // Everything below is scoped to the leaf element, so its ids are constants or the tab index.
        using (paper.Box("leaf", id)
            .PositionType(PositionType.SelfDirected).Position(x, y).Size(w, h)
            .Enter())
        {
            // Frosted-glass window: body fill + tab-bar strip drawn as two non-overlapping
            // translucent fills, so the alpha never doubles up where they meet. Each blurs the
            // content behind it (backdrop blur), so the translucent fill reads as a tint over frost.
            paper.Box("leaf_body")
                .PositionType(PositionType.SelfDirected).Position(0, tabH).Size(w, h - tabH)
                .IsNotInteractable()
                .BackdropBlur(winBlur)
                .BackgroundColor(bodyColor).RoundedBottom(cr);

            ElementBuilder tabbar = paper.Box("leaf_tabbar")
                .PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, tabH)
                .BackdropBlur(winBlur)
                .BackgroundColor(tabBarColor).RoundedTop(cr);
            // In a floating window, dragging the tab-bar background (behind the tabs) moves the whole
            // window — the tabs sit on top with StopEventPropagation, so a tab drag still detaches it.
            if (fw != null)
                tabbar.OnDragging(fw, (window, e) => _windowDrag ??= new WindowDrag(window, e.StartPosition, window.Position, window.Size));
            else
                tabbar.IsNotInteractable();

            // The last clicked panel keeps the accent, the others go muted. Any button focuses it, so orbiting a
            // view with the right or middle button does too. Hover rather than the leaf's rect, so a click on a
            // menu or popup drawn over the panel doesn't move focus to it.
            bool pressed = paper.IsPointerPressed(PaperMouseBtn.Left) || paper.IsPointerPressed(PaperMouseBtn.Right)
                || paper.IsPointerPressed(PaperMouseBtn.Middle);
            if (pressed && paper.IsParentHovered)
                FocusedNode = node;
            bool focused = !m.HighlightFocusedPanel || FocusedNode == node || FocusedNode == null;
            Color accent = focused ? theme.Primary.C500 : OrigamiTheme.WithAlpha(theme.Ink.C300, 170);

            // Tab widths from measured label text (+ optional icon + close affordance).
            float iconW = 15f;              // icon slot
            float iconGap = 6f;             // gap between the icon and the label
            float tabIconSize = m.FontSize * 0.85f;   // glyph a touch smaller than the label text
            Span<float> tabWidths = stackalloc float[node.Tabs.Count];
            for (int i = 0; i < node.Tabs.Count; i++)
            {
                float textW = 60;
                if (font != null)
                    textW = (float)paper.MeasureText(node.Tabs[i].Title, m.FontSize, font, 0).X;
                bool hasIco = !string.IsNullOrEmpty(node.Tabs[i].Icon);
                bool showsClose = ShowsClose(node, i, m);  // a tab with a close button is wider to fit it
                tabWidths[i] = m.TabPadding * 2 + (hasIco ? iconW + iconGap : 0) + textW + (showsClose ? m.TabCloseSize + 4 : 0);
            }
            Span<float> tabPositions = stackalloc float[node.Tabs.Count];
            float acc = 0;
            for (int i = 0; i < node.Tabs.Count; i++) { tabPositions[i] = acc; acc += tabWidths[i] + m.TabGap; }

            // Cache the tab-bar geometry (absolute) so a drag can compute a between-tabs insertion index.
            if (node.Tabs.Count > 0)
            {
                float[] edges = new float[node.Tabs.Count + 1];
                for (int i = 0; i < node.Tabs.Count; i++) edges[i] = x + ox + tabPositions[i];
                edges[node.Tabs.Count] = x + ox + tabPositions[node.Tabs.Count - 1] + tabWidths[node.Tabs.Count - 1];
                _tabBars[node] = (new Rect(new Float2(x + ox, y + oy), new Float2(x + w + ox, y + tabH + oy)), edges);
            }

            for (int i = 0; i < node.Tabs.Count; i++)
            {
                bool isActive = i == node.ActiveTabIndex;
                DockPanel tab = node.Tabs[i];
                int ci = i;
                float tw = tabWidths[i];
                float tx = tabPositions[i];
                
                Color idleFill = m.TabStyle switch
                {
                    TabStyle.Filled => isActive ? OrigamiTheme.WithAlpha(accent, 60) : Color.FromArgb(0, 0, 0, 0),
                    TabStyle.Flat => Color.FromArgb(0, 0, 0, 0),
                    _ => isActive ? Color.FromArgb(0, 0, 0, 0) : Color.FromArgb(46, 0, 0, 0),
                };
                ElementBuilder tabEl = paper.Box("t", i)
                    .PositionType(PositionType.SelfDirected)
                    .Position(tx, 0).Size(tw, tabH)
                    .Rounded(i == 0 ? cr : 0f, 0f, 0f, 0f) // clip the first tab to the window's rounded top-left
                    .BackgroundColor(idleFill)
                    .Hovered.BackgroundColor(isActive ? idleFill : OrigamiTheme.WithAlpha(theme.Primary.C500, 70)).End()
                    // Per-event stops (not blanket .StopEventPropagation()) isolate the tab's click and
                    // drag from the tab-bar/window underneath, while letting the wheel bubble to a
                    // parent ScrollView. The drag-start frame also fires a dragging event, so stop that
                    // too or it would reach the floating tab-bar's OnDragging and move the window.
                    .OnClick(ci, (idx, e) => { e.StopPropagation(); if (!_isDragging) node.ActiveTabIndex = idx; })
                    .OnDragging(e => e.StopPropagation())
                    .OnDragStart((node, ci, fw), (cap, e) =>
                    {
                        e.StopPropagation();
                        DockNode srcNode = cap.node;
                        int srcIdx = cap.ci;
                        FloatingWindow? srcFw = cap.fw;

                        _draggedPanel = srcNode.Tabs![srcIdx];
                        _isDragging = true;

                        // Detach the tab immediately into a new floating window that follows the cursor —
                        // uniform whether it came from the root or another floating window. This makes
                        // pulling a tab out remove it right away, and lets it be dropped back onto its own
                        // former leaf (it's no longer the drag source).
                        srcNode.RemoveTab(srcIdx);
                        var newNode = DockNode.Leaf(_draggedPanel);
                        var newFw = new FloatingWindow(newNode,
                            e.ElementRect.Min, // The tab is at the top-left of the new window.
                            srcFw?.Size ?? new Float2(400, 300));
                        FloatingWindows.Add(newFw);
                        FocusedNode = newNode;
                        _dragSourceNode = newNode;
                        _dragSourceWindow = newFw;
                        _windowDrag = new WindowDrag(newFw, e.StartPosition, newFw.Position, newFw.Size);
                        CleanupTree();
                    });

                // Full-height separator on the left edge of every tab after the first.
                if (i > 0)
                    paper.Box("t_div", i)
                        .PositionType(PositionType.SelfDirected).Position(tx, 0).Size(1, tabH)
                        .IsNotInteractable().BackgroundColor(borderColor);

                bool hasIcon = !string.IsNullOrEmpty(tab.Icon);
                float contentX = tx + m.TabPadding;

                if (hasIcon && font != null)
                {
                    paper.Box("t_ico", i)
                        .PositionType(PositionType.SelfDirected)
                        .Position(contentX, 0).Size(iconW, tabH)
                        .IsNotInteractable()
                        .Text(tab.Icon, OrigamiFonts.IconSolid ?? font)
                        .TextColor(isActive ? (m.TabStyle == TabStyle.Flat ? accent : theme.Primary.C700) : theme.Ink.C300)
                        .FontSize(tabIconSize)
                        .Alignment(TextAlignment.MiddleCenter);
                    contentX += iconW + iconGap;
                }

                bool showClose = ShowsClose(node, i, m);
                if (font != null)
                {
                    float lblW = tw - (contentX - tx) - m.TabPadding - (showClose ? m.TabCloseSize + 4 : 0);
                    paper.Box("t_lbl", i)
                        .PositionType(PositionType.SelfDirected)
                        .Position(contentX, 0).Height(tabH).Width(lblW)
                        .IsNotInteractable()
                        .Text(tab.Title, font)
                        .TextColor(isActive ? theme.Ink.C500 : theme.Ink.C300)
                        .FontSize(m.FontSize)
                        .Alignment(TextAlignment.MiddleLeft);
                }

                if (showClose)
                {
                    float closeSz = m.TabCloseSize;
                    CloseButton(paper, paper.Box("t_close", i), MathF.Round(tx + tw - closeSz - m.TabPadding + 2), (tabH - closeSz) / 2, closeSz, closeSz, closeSz * 0.44f, theme)
                        .Rounded(closeSz / 2)
                        // Per-event stop so closing a tab doesn't select/drag it, while the wheel bubbles.
                        .OnClick((node, ci, fw), (cap, e) =>
                        {
                            e.StopPropagation();
                            if (cap.ci < 0 || cap.ci >= cap.node.Tabs!.Count) return;
                            DockPanel closing = cap.node.Tabs[cap.ci];
                            if (closing.OnCloseRequested(() => Close(closing))) Close(closing);
                        });
                }

                if (isActive && m.TabStyle == TabStyle.Underline)
                    paper.Box("t_ul")
                        .PositionType(PositionType.SelfDirected).Position(tx, tabH - 2).Size(tw, 2)
                        .IsNotInteractable()
                        .BackgroundColor(accent);
            }

            // Trailing separator on the right edge of the last tab, so the final tab (and a lone tab)
            // is delimited from the empty bar / header controls to its right.
            {
                int last = node.Tabs.Count - 1;
                float rx = tabPositions[last] + tabWidths[last];
                paper.Box("t_div_end")
                    .PositionType(PositionType.SelfDirected).Position(rx, 0).Size(1, tabH)
                    .IsNotInteractable().BackgroundColor(borderColor);
            }

            // The leaf in a floating window's top right corner holds the button that closes the whole window.
            float windowCloseW = 0f;
            if (fw != null && y <= 0f && x + w >= fw.Size.X - 0.5f)
            {
                windowCloseW = WindowCloseWidth;
                CloseButton(paper, paper.Box("fw_close"), w - windowCloseW, 0, windowCloseW, tabH, WindowCloseIconSize, theme)
                    .Rounded(0f, cr, 0f, 0f) // follow the window's rounded top-right
                    .Tooltip(CloseTooltip)
                    .OnDragging(e => e.StopPropagation())
                    .OnClick(fw, (window, e) =>
                    {
                        e.StopPropagation();
                        List<DockPanel> panels = [];
                        CollectPanels(window.Node, panels);
                        RequestClose(panels);
                    });
            }

            // Panel-supplied header controls, right-aligned in the tab bar (e.g. a refresh button).
            DockPanel? activePanel = node.ActiveTabIndex < node.Tabs.Count ? node.Tabs[node.ActiveTabIndex] : null;
            float hdrW = activePanel?.HeaderWidth ?? 0f;
            if (activePanel != null && hdrW > 0f)
            {
                using (paper.Row("leaf_hdr")
                    .PositionType(PositionType.SelfDirected).Position(w - hdrW - windowCloseW - 4, 0).Size(hdrW, tabH)
                    .Enter())
                    activePanel.OnHeaderContent(paper, hdrW, tabH);
            }

            // Hairline under the tab bar.
            paper.Box("leaf_tabdiv")
                .PositionType(PositionType.SelfDirected).Position(0, tabH).Size(w, 1)
                .IsNotInteractable().BackgroundColor(borderColor);

            // Content area (clipped to the panel body).
            float ch = h - tabH;
            if (ch > 0)
            {
                using (paper.Box("c")
                    .PositionType(PositionType.SelfDirected).Position(0, tabH).Size(w, ch)
                    .RoundedBottom(cr).Clip() // round the content to the window's bottom corners
                    .Enter())
                {
                    if (node.ActiveTabIndex < node.Tabs.Count)
                        node.Tabs[node.ActiveTabIndex].OnGUI(paper, w, ch);
                }
            }

            // A press in a pop-up the panel opened focuses the panel too. The pop-up doesn't hover the leaf.
            if (pressed && Origami.IsPointerWithinParent(paper))
                FocusedNode = node;

            // Outer glass border, drawn last so it sits above the body and content edges.
            paper.Box("leaf_border")
                .PositionType(PositionType.SelfDirected).Position(0, 0).Size(w, h)
                .IsNotInteractable()
                .BorderColor(borderColor).BorderWidth(1).Rounded(cr);
        }
    }

    // Matches the close button of a standard Windows title bar.
    private static readonly Color s_closeHover = Color.FromArgb(196, 43, 28);
    private static readonly Color s_closePressed = Color.FromArgb(230, 196, 43, 28);

    // The "x" is stroked onto the canvas because the icon font's glyphs are empty.
    private static ElementBuilder CloseButton(Paper paper, ElementBuilder box, float x, float y, float w, float h, float iconSize, OrigamiTheme theme)
    {
        Color idleColor = theme.Ink.C400;
        return box
            .PositionType(PositionType.SelfDirected)
            .Position(x, y).Size(w, h)
            .Hovered.BackgroundColor(s_closeHover).End()
            .Active.BackgroundColor(s_closePressed).End()
            .Cursor(PaperCursor.Pointer)
            .OnPostLayout((handle, r) =>
            {
                Color color = paper.IsElementHovered(handle.Data.ID) ? Color.White : idleColor;
                paper.Draw(ref handle, (canvas, rr) =>
                {
                    // Centred on a corner between pixels, so both strokes are smoothed alike. The odd quarter pixel keeps
                    // their ends off pixel centres, where rounding would decide which pixels each end covers.
                    float scale = canvas.FramebufferScale;
                    float cx = MathF.Round((float)(rr.Min.X + rr.Size.X / 2) * scale) / scale;
                    float cy = MathF.Round((float)(rr.Min.Y + rr.Size.Y / 2) * scale) / scale;
                    float q = (MathF.Ceiling(iconSize * scale) / 2 - 0.25f) / scale;
                    canvas.SaveState();
                    canvas.SetStrokeColor(color);
                    canvas.SetStrokeWidth(1.5f);
                    canvas.SetStrokeCap(EndCapStyle.Butt);
                    canvas.BeginPath();
                    canvas.MoveTo(cx - q, cy - q); canvas.LineTo(cx + q, cy + q);
                    canvas.MoveTo(cx + q, cy - q); canvas.LineTo(cx - q, cy + q);
                    canvas.Stroke();
                    canvas.RestoreState();
                });
            });
    }

    // ================================================================
    //  FLOATING WINDOWS
    // ================================================================

    private const float WindowCloseWidth = 46f;
    private const float WindowCloseIconSize = 10f;
    private const float ResizeHandleSize = 3f;
    private const float ResizeCornerSize = 8f;
    private const float MinWindowWidth = 150f;
    private const float MinWindowHeight = 80f;

    private void DrawFloatingWindow(Paper paper, FloatingWindow fw, int index,
                                     OrigamiTheme theme, OrigamiMetrics m, OrigamiIcons icons, FontFile? font)
    {
        using (paper.Box($"fw_{index}")
            .PositionType(PositionType.SelfDirected)
            .Position(fw.Position.X, fw.Position.Y)
            .Size(fw.Size.X, fw.Size.Y)
            .OnClick(fw, (win, e) => BringToFront(win))
            .Enter())
        {
            DrawNodeTree(paper, fw.Node, null, 0, 0, fw.Size.X, fw.Size.Y, fw, theme, m, icons, font);

            // Resize handles
            float w = fw.Size.X, h = fw.Size.Y;
            float s = ResizeHandleSize;
            float cs = ResizeCornerSize;

            // Edges
            ResizeHandle(paper, $"fw_r_{index}", fw, w - s, cs, s, h - cs * 2, true, false, false, false);
            ResizeHandle(paper, $"fw_b_{index}", fw, cs, h - s, w - cs * 2, s, false, true, false, false);
            ResizeHandle(paper, $"fw_l_{index}", fw, 0, cs, s, h - cs * 2, false, false, true, false);
            ResizeHandle(paper, $"fw_t_{index}", fw, cs, 0, w - cs * 2, s, false, false, false, true);

            // Corners (slightly larger hit area)
            ResizeHandle(paper, $"fw_br_{index}", fw, w - cs, h - cs, cs, cs, true, true, false, false);
            ResizeHandle(paper, $"fw_bl_{index}", fw, 0, h - cs, cs, cs, false, true, true, false);
            ResizeHandle(paper, $"fw_tr_{index}", fw, w - cs, 0, cs, cs, true, false, false, true);
            ResizeHandle(paper, $"fw_tl_{index}", fw, 0, 0, cs, cs, false, false, true, true);
        }
    }

    private const float MinVisibleHeaderWidth = 60f;

    // Keeps the tab bar inside the dock space so a window can always be grabbed again.
    private void KeepHeaderReachable(FloatingWindow fw, OrigamiMetrics m)
    {
        float minX = (float)_dockSpaceBounds.Min.X, minY = (float)_dockSpaceBounds.Min.Y;
        float maxX = (float)_dockSpaceBounds.Max.X, maxY = (float)_dockSpaceBounds.Max.Y;
        float visible = Math.Min(MinVisibleHeaderWidth, fw.Size.X);

        float x = Math.Clamp(fw.Position.X, minX - fw.Size.X + visible, Math.Max(minX, maxX - visible));
        float y = Math.Clamp(fw.Position.Y, minY, Math.Max(minY, maxY - m.TabBarHeight));
        fw.Position = new Float2(x, y);
    }

    private static void ApplyWindowDrag(in WindowDrag drag, Float2 pointer)
    {
        Float2 moved = pointer - drag.Pointer;
        if (!(drag.Right || drag.Bottom || drag.Left || drag.Top))
        {
            drag.Window.Position = drag.Position + moved;
            return;
        }

        Float2 size = drag.Size;
        if (drag.Right || drag.Left)
            size.X = Math.Max(MinWindowWidth, size.X + (drag.Right ? moved.X : -moved.X));
        if (drag.Bottom || drag.Top)
            size.Y = Math.Max(MinWindowHeight, size.Y + (drag.Bottom ? moved.Y : -moved.Y));

        // The edge opposite the dragged one stays where it is.
        drag.Window.Position = drag.Position + new Float2(
            drag.Left ? drag.Size.X - size.X : 0f,
            drag.Top ? drag.Size.Y - size.Y : 0f);
        drag.Window.Size = size;
    }

    private void ResizeHandle(Paper paper, string id, FloatingWindow fw,
                               float x, float y, float w, float h,
                               bool right, bool bottom, bool left, bool top)
    {
        paper.Box(id)
            .PositionType(PositionType.SelfDirected)
            .Position(x, y).Size(w, h)
            .Hovered.BackgroundColor(Color.FromArgb(60, 51, 122, 183)).End()
            .OnDragging(fw, (window, e) => _windowDrag ??= new WindowDrag(window, e.StartPosition, window.Position, window.Size, right, bottom, left, top))
            .Cursor(ResizeCursorFor(right, bottom, left, top));
    }

    // Diagonal cursors: NW-SE runs top-left/bottom-right, NE-SW runs top-right/bottom-left.
    private static PaperCursor ResizeCursorFor(bool right, bool bottom, bool left, bool top)
    {
        bool horiz = left || right, vert = top || bottom;
        if (horiz && vert)
            return ((top && left) || (bottom && right)) ? PaperCursor.ResizeNWSE : PaperCursor.ResizeNESW;
        return horiz ? PaperCursor.ResizeHorizontal : PaperCursor.ResizeVertical;
    }

    private void BringToFront(FloatingWindow fw)
    {
        if (FloatingWindows.Remove(fw))
            FloatingWindows.Add(fw);
    }

    // ================================================================
    //  DOCK ZONE
    // ================================================================

    private void ComputeHoveredZone(Paper paper, OrigamiMetrics m)
    {
        Float2 mouse = paper.PointerPos;

        // Floating windows are drawn on top -> check them front-to-back first. A window under the cursor
        // captures the hover, so the root (and any window behind it) is ignored.
        for (int i = FloatingWindows.Count - 1; i >= 0; i--)
        {
            FloatingWindow fw = FloatingWindows[i];
            if (fw == _dragSourceWindow) continue;   // the window we're dragging follows the cursor; ignore it
            if (!Hit(mouse, fw.Position.X, fw.Position.Y, fw.Size.X, fw.Size.Y)) continue;
            if (!HoverTabBars(mouse, fw)) HoverLeaves(mouse, m, fw);
            return;   // block fall-through even if the cursor sits on a splitter gap inside the window
        }

        // Reordering into a tab bar wins over root docking, since bars along the edge sit inside the root zones.
        _rootHoveredZone = DockZone.None;
        if (HoverTabBars(mouse, null)) return;

        // Root edge zones (dock to the outer edges of the whole space).
        float edgeW = m.IndicatorSize + m.IndicatorGap;
        float bx = _dockSpaceBounds.Min.X, by = _dockSpaceBounds.Min.Y;
        float bw = _dockSpaceBounds.Size.X, bh = _dockSpaceBounds.Size.Y;
        if (mouse.X >= bx && mouse.X <= bx + bw && mouse.Y >= by && mouse.Y <= by + bh)
        {
            if (mouse.Y >= by && mouse.Y <= by + edgeW) { _rootHoveredZone = DockZone.RootTop; return; }
            if (mouse.Y >= by + bh - edgeW && mouse.Y <= by + bh) { _rootHoveredZone = DockZone.RootBottom; return; }
            if (mouse.X >= bx && mouse.X <= bx + edgeW) { _rootHoveredZone = DockZone.RootLeft; return; }
            if (mouse.X >= bx + bw - edgeW && mouse.X <= bx + bw) { _rootHoveredZone = DockZone.RootRight; return; }
        }
        _rootHoveredZone = DockZone.None;

        // Root leaves.
        HoverLeaves(mouse, m, null);
    }

    // Tab-bar insertion among the leaves owned by <paramref name="owner"/> (null = root tree). True when a bar is hovered.
    private bool HoverTabBars(Float2 mouse, FloatingWindow? owner)
    {
        foreach ((DockNode? node, (Rect Bar, float[] Edges) tb) in _tabBars)
        {
            if (_leafOwner.GetValueOrDefault(node) != owner || node == _dragSourceNode) continue;
            if (!Hit(mouse, (float)tb.Bar.Min.X, (float)tb.Bar.Min.Y, (float)tb.Bar.Size.X, (float)tb.Bar.Size.Y)) continue;
            float[] edges = tb.Edges;
            int idx = edges.Length - 1;
            float caret = edges[edges.Length - 1];
            for (int t = 0; t < edges.Length - 1; t++)
            {
                float mid = (edges[t] + edges[t + 1]) / 2f;
                if (mouse.X < mid) { idx = t; caret = edges[t]; break; }
            }
            _hoveredLeaf = node;
            _hoveredLeafRect = _leafRects.TryGetValue(node, out Rect lr) ? lr : tb.Bar;
            _hoveredZone = DockZone.Tab;
            _hoveredTabIndex = idx;
            _hoveredTabCaretX = caret;
            return true;
        }
        return false;
    }

    // Resolve the hovered leaf and its center/edge dock indicator among the leaves owned by <paramref name="owner"/>.
    private void HoverLeaves(Float2 mouse, OrigamiMetrics m, FloatingWindow? owner)
    {
        foreach ((DockNode? node, Rect rect) in _leafRects)
        {
            if (_leafOwner.GetValueOrDefault(node) != owner) continue;
            if (_dragSourceWindow != null && _dragSourceNode == node) continue;
            if (mouse.X < rect.Min.X || mouse.X > rect.Max.X || mouse.Y < rect.Min.Y || mouse.Y > rect.Max.Y) continue;
            _hoveredLeaf = node;
            _hoveredLeafRect = rect;
            float cx = rect.Min.X + rect.Size.X / 2;
            float cy = rect.Min.Y + rect.Size.Y / 2;
            // Floating windows stay single-leaf (tabs only) — offer just the center (add-as-tab), no split.
            _hoveredZone = GetZoneFromIndicator(mouse, cx, cy, m, centerOnly: owner != null);
            return;
        }
    }

    private static DockZone GetZoneFromIndicator(Float2 mouse, float cx, float cy, OrigamiMetrics m, bool centerOnly = false)
    {
        float s = m.IndicatorSize, g = m.IndicatorGap, hs = s / 2;
        if (Hit(mouse, cx - hs, cy - hs, s, s)) return DockZone.Center;
        if (centerOnly) return DockZone.None;
        if (Hit(mouse, cx - hs, cy - hs - g - s, s, s)) return DockZone.Top;
        if (Hit(mouse, cx - hs, cy + hs + g, s, s)) return DockZone.Bottom;
        if (Hit(mouse, cx - hs - g - s, cy - hs, s, s)) return DockZone.Left;
        if (Hit(mouse, cx + hs + g, cy - hs, s, s)) return DockZone.Right;
        return DockZone.None;
    }

    private static bool Hit(Float2 p, float x, float y, float w, float h)
        => p.X >= x && p.X <= x + w && p.Y >= y && p.Y <= y + h;

    // A vertical accent caret marking where a dragged tab will be inserted in the hovered tab bar.
    private void DrawTabInsertionCaret(Paper paper, OrigamiTheme theme)
    {
        if (_hoveredLeaf == null || !_tabBars.TryGetValue(_hoveredLeaf, out (Rect Bar, float[] Edges) tb)) return;
        float barTop = (float)tb.Bar.Min.Y;
        float barH = (float)tb.Bar.Size.Y;
        paper.Box("tab_caret")
            .PositionType(PositionType.SelfDirected)
            .Position(_hoveredTabCaretX - 1.5f, barTop + 2)
            .Size(3, barH - 4)
            .Layer(Layer.Topmost)
            .IsNotInteractable()
            .Rounded(1.5f)
            .BackgroundColor(theme.Primary.C500);
    }

    // ================================================================
    //  INDICATORS + PREVIEW
    // ================================================================

    private void DrawDockIndicators(Paper paper, OrigamiMetrics m, OrigamiIcons icons, FontFile? font)
    {
        // Animated drop preview runs every frame so fade-out + snap-on-reappear works.
        DrawDropPreview(paper, m);

        if (_hoveredLeaf == null) return;
        Rect rect = _hoveredLeafRect;
        float cx = rect.Min.X + rect.Size.X / 2, cy = rect.Min.Y + rect.Size.Y / 2;
        float s = m.IndicatorSize, g = m.IndicatorGap, hs = s / 2;

        OrigamiTheme theme = Origami.Current;
        var bg = Color.FromArgb(85, theme.Blue.C400);
        var hi = Color.FromArgb(85, theme.Blue.C500);
        var bd = Color.FromArgb(85, theme.Blue.C600);

        Ind(paper, "di_c", cx - hs, cy - hs, s, _hoveredZone == DockZone.Center ? hi : bg, bd, icons.Duplicate, font);

        // Floating windows stay single-leaf (add-as-tab only), so don't offer the split arrows.
        if (_leafOwner.GetValueOrDefault(_hoveredLeaf) != null) return;

        Ind(paper, "di_t", cx - hs, cy - hs - g - s, s, _hoveredZone == DockZone.Top ? hi : bg, bd, icons.ArrowUp, font);
        Ind(paper, "di_b", cx - hs, cy + hs + g, s, _hoveredZone == DockZone.Bottom ? hi : bg, bd, icons.ArrowDown, font);
        Ind(paper, "di_l", cx - hs - g - s, cy - hs, s, _hoveredZone == DockZone.Left ? hi : bg, bd, icons.ArrowLeft, font);
        Ind(paper, "di_r", cx + hs + g, cy - hs, s, _hoveredZone == DockZone.Right ? hi : bg, bd, icons.ArrowRight, font);
    }

    private void DrawRootDockIndicators(Paper paper, OrigamiMetrics m, OrigamiTheme theme)
    {
        if (_rootHoveredZone == DockZone.None) return;

        float bx = _dockSpaceBounds.Min.X, by = _dockSpaceBounds.Min.Y;
        float bw = _dockSpaceBounds.Size.X, bh = _dockSpaceBounds.Size.Y;
        float stripSize = m.IndicatorSize + m.IndicatorGap;

        float hx = bx, hy = by, hw = bw, hh = bh;
        switch (_rootHoveredZone)
        {
            case DockZone.RootTop: hh = stripSize; break;
            case DockZone.RootBottom: hy = by + bh - stripSize; hh = stripSize; break;
            case DockZone.RootLeft: hw = stripSize; break;
            case DockZone.RootRight: hx = bx + bw - stripSize; hw = stripSize; break;
        }

        paper.Box("root_dock_highlight")
            .PositionType(PositionType.SelfDirected)
            .Position(hx, hy).Size(hw, hh)
            .IsNotInteractable()
            .BackgroundColor(Color.FromArgb(60, theme.Blue.C400))
            .BorderColor(Color.FromArgb(120, theme.Blue.C500)).BorderWidth(2);

        // Also run the drop preview animation for root zones
        DrawDropPreview(paper, m);
    }

    private static void Ind(Paper paper, string id, float x, float y, float s, Color bg, Color bd, IOrigamiIcon? icon, FontFile? font)
    {
        Color inkNearWhite = Origami.Current.Ink.C500;
        var iconCol = Color.FromArgb(230, inkNearWhite.R, inkNearWhite.G, inkNearWhite.B);
        paper.Box(id).PositionType(PositionType.SelfDirected).Position(x, y).Size(s, s)
            .BackgroundColor(bg).BorderColor(bd).BorderWidth(1).Rounded(4)
            .OnPostLayout((h, r) => paper.Draw(ref h, (canvas, rr) =>
            {
                float inset = (float)rr.Size.X * 0.28f;
                var inner = new Rect(new Float2(rr.Min.X + inset, rr.Min.Y + inset), new Float2(rr.Max.X - inset, rr.Max.Y - inset));
                icon?.Draw(canvas, inner, iconCol);
            }));
    }

    private void DrawDropPreview(Paper paper, OrigamiMetrics m)
    {
        // Compute the target rect this frame, or null when no zone is hovered.
        Rect? target = null;

        // Check root zones first
        if (_rootHoveredZone != DockZone.None)
        {
            float bx = _dockSpaceBounds.Min.X, by = _dockSpaceBounds.Min.Y;
            float bw = _dockSpaceBounds.Size.X, bh = _dockSpaceBounds.Size.Y;
            float hx = bx, hy = by, hw = bw, hh = bh;
            switch (_rootHoveredZone)
            {
                case DockZone.RootTop: hh *= 0.25f; break;
                case DockZone.RootBottom: hy += hh * 0.75f; hh *= 0.25f; break;
                case DockZone.RootLeft: hw *= 0.25f; break;
                case DockZone.RootRight: hx += hw * 0.75f; hw *= 0.25f; break;
            }
            target = new Rect(new Float2(hx, hy), new Float2(hx + hw, hy + hh));
        }
        else if (_hoveredLeaf != null && _hoveredZone != DockZone.None)
        {
            Rect r = _hoveredLeafRect;
            float hx = r.Min.X, hy = r.Min.Y, hw = r.Size.X, hh = r.Size.Y;
            switch (_hoveredZone)
            {
                case DockZone.Top: hh *= 0.5f; break;
                case DockZone.Bottom: hy += hh * 0.5f; hh *= 0.5f; break;
                case DockZone.Left: hw *= 0.5f; break;
                case DockZone.Right: hx += hw * 0.5f; hw *= 0.5f; break;
            }
            target = new Rect(new Float2(hx, hy), new Float2(hx + hw, hy + hh));
        }

        // Exponential smoothing frame-rate independent. `tMove` follows the target rect;
        // `tAlpha` fades the preview in/out. The chosen rates feel snappy (~120ms to settle)
        // without the perceptible lag of a slower interpolation.
        float dt = MathF.Max(0f, _lastDeltaTime);
        float scale = paper.TransitionScale;
        float tMove = scale <= 0f ? 1f : 1f - MathF.Exp(-dt * 18f / scale);
        float tAlpha = scale <= 0f ? 1f : 1f - MathF.Exp(-dt * 20f / scale);

        if (target.HasValue)
        {
            if (!_previewVisible)
            {
                // Fully hidden -> snap to target on first appearance. The user sees the preview
                // arrive at the right zone immediately; subsequent zone changes animate.
                _previewRect = target.Value;
                _previewVisible = true;
            }
            else
            {
                _previewRect = LerpRect(_previewRect, target.Value, tMove);
            }
            _previewAlpha += (1f - _previewAlpha) * tAlpha;
        }
        else
        {
            _previewAlpha += (0f - _previewAlpha) * tAlpha;
            if (_previewAlpha < 0.01f)
            {
                _previewAlpha = 0f;
                _previewVisible = false;
            }
        }

        if (_previewAlpha <= 0.01f) return;

        int fillA = (int)(40f * _previewAlpha);
        int borderA = (int)(120f * _previewAlpha);
        paper.Box("drop_preview")
            .PositionType(PositionType.SelfDirected)
            .Position((float)_previewRect.Min.X, (float)_previewRect.Min.Y)
            .Size((float)_previewRect.Size.X, (float)_previewRect.Size.Y)
            .IsNotInteractable()
            .BackgroundColor(Color.FromArgb(fillA, 51, 122, 183))
            .BorderColor(Color.FromArgb(borderA, 51, 122, 183)).BorderWidth(2);
    }

    private static Rect LerpRect(Rect a, Rect b, float t)
    {
        float minX = (float)(a.Min.X + (b.Min.X - a.Min.X) * t);
        float minY = (float)(a.Min.Y + (b.Min.Y - a.Min.Y) * t);
        float maxX = (float)(a.Max.X + (b.Max.X - a.Max.X) * t);
        float maxY = (float)(a.Max.Y + (b.Max.Y - a.Max.Y) * t);
        return new Rect(new Float2(minX, minY), new Float2(maxX, maxY));
    }

    // ================================================================
    //  DROP
    // ================================================================

    private void ExecuteDrop(OrigamiMetrics m)
    {
        if (_draggedPanel == null || _dragSourceNode == null) return;

        // Handle root-level docking
        if (_rootHoveredZone != DockZone.None)
        {
            // Remove tab from source
            int srcIdx = _dragSourceNode.Tabs!.IndexOf(_draggedPanel);
            if (srcIdx < 0) return;
            _dragSourceNode.RemoveTab(srcIdx);

            // Create new leaf with the panel
            var newLeaf = DockNode.Leaf(_draggedPanel);

            // Split at root level with 25/75 ratio
            SplitDirection dir;
            bool newFirst;
            switch (_rootHoveredZone)
            {
                case DockZone.RootLeft:
                    dir = SplitDirection.Horizontal;
                    newFirst = true;
                    break;
                case DockZone.RootRight:
                    dir = SplitDirection.Horizontal;
                    newFirst = false;
                    break;
                case DockZone.RootTop:
                    dir = SplitDirection.Vertical;
                    newFirst = true;
                    break;
                case DockZone.RootBottom:
                    dir = SplitDirection.Vertical;
                    newFirst = false;
                    break;
                default:
                    return;
            }

            Root = DockNode.Split(dir, newFirst ? 0.25f : 0.75f,
                newFirst ? newLeaf : Root,
                newFirst ? Root : newLeaf);

            FocusedNode = newLeaf;

            CleanupTree();
            return;
        }

        if (_hoveredLeaf != null && _hoveredZone != DockZone.None)
        {
            // Don't dock onto self
            if (_hoveredLeaf == _dragSourceNode) return;

            // Remove from source (which is always a floating window now)
            int srcIdx = _dragSourceNode.Tabs!.IndexOf(_draggedPanel);
            if (srcIdx < 0) return;
            _dragSourceNode.RemoveTab(srcIdx);

            // Dock it
            if (_hoveredZone == DockZone.Center)
            {
                _hoveredLeaf.InsertTab(_draggedPanel);
                FocusedNode = _hoveredLeaf;
            }
            else if (_hoveredZone == DockZone.Tab)
            {
                // between-tabs insert / reorder
                _hoveredLeaf.InsertTab(_draggedPanel, _hoveredTabIndex);
                FocusedNode = _hoveredLeaf;
            }
            else
                SplitLeaf(_hoveredLeaf, _draggedPanel, _hoveredZone);

            CleanupTree();
        }
        // Otherwise: dropped on nothing -> floating window stays where it is
    }

    private void SplitLeaf(DockNode target, DockPanel panel, DockZone zone)
    {
        var newLeaf = DockNode.Leaf(panel);
        SplitDirection dir = (zone == DockZone.Left || zone == DockZone.Right) ? SplitDirection.Horizontal : SplitDirection.Vertical;
        bool newFirst = zone == DockZone.Left || zone == DockZone.Top;
        var split = DockNode.Split(dir, 0.5f, newFirst ? newLeaf : target, newFirst ? target : newLeaf);
        ReplaceInTree(target, split);
        FocusedNode = newLeaf;
    }

    // ================================================================
    //  TREE
    // ================================================================

    private void ReplaceInTree(DockNode target, DockNode replacement)
    {
        if (target.Parent != null)
        {
            target.Parent.ReplaceChild(target, replacement);
            replacement.Parent = target.Parent;
            return;
        }
        if (Root == target) { Root = replacement; return; }
        for (int i = 0; i < FloatingWindows.Count; i++)
            if (FloatingWindows[i].Node == target) { FloatingWindows[i].Node = replacement; return; }
    }

    private void CleanupTree()
    {
        Root = Cleanup(Root);
        for (int i = FloatingWindows.Count - 1; i >= 0; i--)
        {
            DockNode node = Cleanup(FloatingWindows[i].Node);
            FloatingWindows[i].Node = node;
            if (node.IsLeaf && (node.Tabs == null || node.Tabs.Count == 0))
                FloatingWindows.RemoveAt(i);
        }
    }

    private static DockNode Cleanup(DockNode node)
    {
        if (node.IsLeaf) return node;
        node.ChildA = Cleanup(node.ChildA!);
        node.ChildB = Cleanup(node.ChildB!);
        bool ae = node.ChildA.IsLeaf && (node.ChildA.Tabs == null || node.ChildA.Tabs.Count == 0);
        bool be = node.ChildB.IsLeaf && (node.ChildB.Tabs == null || node.ChildB.Tabs.Count == 0);
        if (ae && be) return DockNode.Leaf();
        if (ae) return node.ChildB;
        if (be) return node.ChildA;
        return node;
    }
}
