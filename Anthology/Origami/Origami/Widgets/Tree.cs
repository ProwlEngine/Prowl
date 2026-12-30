// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Vector;
using Prowl.Vector.Spatial;

using Color = System.Drawing.Color;

namespace Prowl.OrigamiUI;

// ================================================================
//  Data types
// ================================================================

/// <summary>
/// Describes one node in an Origami tree. Built by the caller for each visible node;
/// the tree widget handles layout, selection, expand/collapse, checkboxes, drag-drop, etc.
/// </summary>
public sealed class TreeNode
{
    /// <summary>Stable unique ID for this node (used for expand state, selection, etc.).</summary>
    public string Id = "";

    /// <summary>Display label.</summary>
    public string Label = "";

    /// <summary>Icon glyph (FontAwesome etc.) shown before the label. Empty = no icon.</summary>
    public string Icon = "";

    /// <summary>
    /// Optional node-type icon (~13px), drawn tinted to <see cref="IconColor"/>. Takes precedence
    /// over the glyph <see cref="Icon"/>.
    /// </summary>
    public IOrigamiIcon? IconDraw;

    /// <summary>Icon color override. Null = use default ink color.</summary>
    public Color? IconColor;

    /// <summary>Label color override. Null = use default ink color.</summary>
    public Color? LabelColor;

    /// <summary>Optional right-aligned badge text (counts, status, etc.).</summary>
    public string? Badge;

    /// <summary>Badge color override.</summary>
    public Color? BadgeColor;

    /// <summary>Whether this node has children (shows expand arrow even if children aren't provided yet - for lazy loading).</summary>
    public bool HasChildren;

    /// <summary>Whether this node starts expanded on first appearance. Ignored after first frame (state persists).</summary>
    public bool DefaultExpanded;

    /// <summary>Whether this node is a leaf that cannot be expanded (no arrow shown regardless of HasChildren).</summary>
    public bool IsLeaf;

    /// <summary>Depth in the tree (0 = root). Set by the caller; controls indentation.</summary>
    public int Depth;

    /// <summary>Arbitrary user data attached to this node.</summary>
    public object? UserData;

    /// <summary>If true, the node's checkbox is checked (only used when the tree has checkboxes enabled).</summary>
    public bool Checked;

    /// <summary>If true, the node is in an indeterminate/partial check state (visual only - drawn as a dash).</summary>
    public bool Indeterminate;

    /// <summary>If true, this node cannot be interacted with (dimmed, no click/drag).</summary>
    public bool Disabled;

    /// <summary>If true, this node is currently being renamed (draws a text field instead of a label).</summary>
    public bool IsRenaming;

    /// <summary>Optional secondary icon on the right side of the row (e.g., visibility eye).</summary>
    public string? TrailingIcon;

    /// <summary>Color for the trailing icon.</summary>
    public Color? TrailingIconColor;

    /// <summary>
    /// If set, overrides the internal expand state this frame AND persists it.
    /// Use to force-expand parents of pinged/searched nodes.
    /// </summary>
    public bool? OverrideExpanded;

    /// <summary>
    /// If set, the tree draws a drop indicator (above/below bar or into-tint) on this node.
    /// Set by the caller each frame based on drag state.
    /// </summary>
    public TreeDropPosition? DropIndicator;
}

/// <summary>Where a drag payload was dropped relative to a tree node.</summary>
public enum TreeDropPosition
{
    Above,
    Into,
    Below,
    /// <summary>Drop as the node's first child (index 0). Shown as an indented line at the child slot.</summary>
    IntoFirst
}

/// <summary>Event args for tree node interactions.</summary>
public readonly struct TreeNodeEvent
{
    public readonly TreeNode Node;
    public readonly int Index; // Flat index in the visible list
    public TreeNodeEvent(TreeNode node, int index) { Node = node; Index = index; }
}

/// <summary>Event args for tree drag-drop.</summary>
public readonly struct TreeDropEvent
{
    public readonly TreeNode TargetNode;
    public readonly TreeDropPosition Position;
    public readonly float NormalizedY; // 0..1 within the row
    public TreeDropEvent(TreeNode target, TreeDropPosition pos, float normY) { TargetNode = target; Position = pos; NormalizedY = normY; }
}

// ================================================================
//  Builder
// ================================================================

/// <summary>
/// Fluent builder for an Origami tree view. Construct via <see cref="Origami.Tree"/>;
/// configure callbacks and options; call <see cref="Show"/> to render.
///
/// The tree is virtualised for large lists: only visible rows are laid out. Nodes are
/// provided as a flat list (pre-ordered depth-first) with a Depth field for indentation;
/// expand/collapse state is managed internally via Paper element storage.
/// </summary>
public sealed class TreeBuilder
{
    private readonly Paper _paper;
    private readonly string _id;
    private readonly OrigamiTheme _theme;

    // Node data
    private List<TreeNode>? _nodes;

    // Layout - default to 0 meaning "use theme HeaderHeight"
    private float _rowHeight;
    private float _indentSize = 14f;
    private float _baseIndent = 6f;
    private float _arrowWidth = 12f;
    private float _width;
    private float _height;
    private float _padding = 4f;

    // Features
    private bool _checkboxes;
    private bool _multiSelect;
    private bool _reorderable; // show above/below drop indicators

    // Selection (external state)
    private Func<TreeNode, bool>? _isSelected;
    private Action<TreeNodeEvent>? _onSelect;
    private Action<TreeNodeEvent, bool, bool>? _onSelectPreview; // (node, ctrl, shift)
    private Action<TreeNodeEvent, bool, bool>? _onSelectModified; // (node, ctrl, shift)

    // Expand/collapse
    private Action<TreeNode, bool>? _onExpandChanged;

    // Checkbox
    private Action<TreeNode, bool>? _onCheckedChanged;

    // Clicks
    private Action<TreeNodeEvent>? _onDoubleClick;
    private Action<TreeNodeEvent>? _onRightClick;

    // Trailing icon click
    private Action<TreeNode>? _onTrailingIconClick;

    // Context menu
    private Action<TreeNode>? _onContextMenu;

    // Drag-drop
    private Func<TreeNode, bool>? _canDrag;
    private Action<TreeNode>? _onDragStart;
    private Action<TreeNode>? _onDragEnd;
    private Func<TreeNode, bool>? _canDrop;
    private Action<TreeDropEvent>? _onDrop;

    // Hover
    private Action<TreeNode, float>? _onHover; // (node, normalizedY)

    // Rename
    private Action<TreeNode, string>? _onRenamed;

    // Custom row rendering
    private Action<Paper, TreeNode, bool, bool>? _customRowContent; // (paper, node, isSelected, isExpanded)

    // Ping highlight
    private Func<TreeNode, bool>? _isPinged;
    private Func<float>? _pingAlpha;

    // Optional sink: each Show() fills this with the resolved expanded state per node id, so callers
    // (e.g. a hierarchy panel doing drag-drop) can know whether a node is currently expanded.
    private Dictionary<string, bool>? _expandStateSink;

    // Empty state
    private string? _emptyMessage;

    internal TreeBuilder(Paper paper, string id, OrigamiTheme theme)
    {
        _paper = paper ?? throw new ArgumentNullException(nameof(paper));
        _id = id ?? throw new ArgumentNullException(nameof(id));
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
    }

    // ── Data ──────────────────────────────────────────────────────────

    /// <summary>
    /// Provide the flat, depth-first-ordered node list. Each node's Depth field
    /// controls indentation. Children of a collapsed parent should be omitted by
    /// the caller (or the tree will skip them based on expand state).
    /// </summary>
    public TreeBuilder Nodes(List<TreeNode> nodes) { _nodes = nodes; return this; }

    // ── Layout ────────────────────────────────────────────────────────

    public TreeBuilder RowHeight(float h) { _rowHeight = MathF.Max(16, h); return this; }
    public TreeBuilder IndentSize(float s) { _indentSize = MathF.Max(0, s); return this; }

    /// <summary>Left inset (px) applied to every row before the per-depth indent. Default 6.</summary>
    public TreeBuilder BaseIndent(float s) { _baseIndent = MathF.Max(0, s); return this; }

    /// <summary>Width (px) reserved for the caret/arrow slot, drawn or not. Default 12.</summary>
    public TreeBuilder ArrowWidth(float w) { _arrowWidth = MathF.Max(0, w); return this; }

    public TreeBuilder Size(float w, float h) { _width = w; _height = h; return this; }
    public TreeBuilder Padding(float p) { _padding = p; return this; }

    // ── Features ──────────────────────────────────────────────────────

    /// <summary>Show checkboxes on each node.</summary>
    public TreeBuilder Checkboxes(bool show = true) { _checkboxes = show; return this; }

    /// <summary>Enable multi-select (Ctrl+Click, Shift+Click). Requires OnSelectModified callback.</summary>
    public TreeBuilder MultiSelect(bool enable = true) { _multiSelect = enable; return this; }

    /// <summary>Show above/below drop indicators during drag (for reorder trees like Hierarchy).</summary>
    public TreeBuilder Reorderable(bool enable = true) { _reorderable = enable; return this; }

    // ── Selection ─────────────────────────────────────────────────────

    /// <summary>Predicate to determine if a node is currently selected (for highlighting).</summary>
    public TreeBuilder IsSelected(Func<TreeNode, bool> predicate) { _isSelected = predicate; return this; }

    /// <summary>Called on plain click (no modifiers). Single-select behavior.</summary>
    public TreeBuilder OnSelect(Action<TreeNodeEvent> handler) { _onSelect = handler; return this; }

    /// <summary>Called on mouse down with modifier key info. For multi-select trees.</summary>
    public TreeBuilder OnSelectPreview(Action<TreeNodeEvent, bool, bool> handler) { _onSelectPreview = handler; return this; }

    /// <summary>Called on click with modifier key info. For multi-select trees.</summary>
    public TreeBuilder OnSelectModified(Action<TreeNodeEvent, bool, bool> handler) { _onSelectModified = handler; return this; }

    // ── Expand / Collapse ─────────────────────────────────────────────

    /// <summary>Called when a node's expand state changes. Use to trigger lazy child loading.</summary>
    public TreeBuilder OnExpandChanged(Action<TreeNode, bool> handler) { _onExpandChanged = handler; return this; }

    // ── Checkbox ──────────────────────────────────────────────────────

    /// <summary>Called when a node's checkbox is toggled.</summary>
    public TreeBuilder OnCheckedChanged(Action<TreeNode, bool> handler) { _onCheckedChanged = handler; return this; }

    // ── Clicks ────────────────────────────────────────────────────────

    public TreeBuilder OnDoubleClick(Action<TreeNodeEvent> handler) { _onDoubleClick = handler; return this; }
    public TreeBuilder OnRightClick(Action<TreeNodeEvent> handler) { _onRightClick = handler; return this; }
    public TreeBuilder OnTrailingIconClick(Action<TreeNode> handler) { _onTrailingIconClick = handler; return this; }

    // ── Context Menu ──────────────────────────────────────────────────

    /// <summary>Called to build a context menu for a node. Use with ContextMenuHelper inside the callback.</summary>
    public TreeBuilder OnContextMenu(Action<TreeNode> handler) { _onContextMenu = handler; return this; }

    // ── Drag & Drop ───────────────────────────────────────────────────

    public TreeBuilder CanDrag(Func<TreeNode, bool> predicate) { _canDrag = predicate; return this; }
    public TreeBuilder OnDragStart(Action<TreeNode> handler) { _onDragStart = handler; return this; }
    public TreeBuilder OnDragEnd(Action<TreeNode> handler) { _onDragEnd = handler; return this; }
    public TreeBuilder CanDrop(Func<TreeNode, bool> predicate) { _canDrop = predicate; return this; }
    public TreeBuilder OnDrop(Action<TreeDropEvent> handler) { _onDrop = handler; return this; }

    // ── Hover ─────────────────────────────────────────────────────────

    /// <summary>Called when hovering a node during drag. Receives normalizedY (0..1) within the row.</summary>
    public TreeBuilder OnHover(Action<TreeNode, float> handler) { _onHover = handler; return this; }

    // ── Rename ────────────────────────────────────────────────────────

    /// <summary>Called when a rename is committed. Node.IsRenaming must be set by the caller.</summary>
    public TreeBuilder OnRenamed(Action<TreeNode, string> handler) { _onRenamed = handler; return this; }

    // ── Custom Content ────────────────────────────────────────────────

    /// <summary>
    /// Override the default row content rendering. The callback receives the paper,
    /// the node, whether it's selected, and whether it's expanded. The callback draws
    /// inside the row's layout scope. Arrow and checkbox are still drawn by the tree.
    /// </summary>
    public TreeBuilder CustomRowContent(Action<Paper, TreeNode, bool, bool> renderer) { _customRowContent = renderer; return this; }

    // ── Ping ──────────────────────────────────────────────────────────

    /// <summary>Predicate to determine if a node should show a ping highlight.</summary>
    public TreeBuilder IsPinged(Func<TreeNode, bool> predicate) { _isPinged = predicate; return this; }

    /// <summary>Returns the current ping alpha (0..1) for fade animation.</summary>
    public TreeBuilder PingAlpha(Func<float> getter) { _pingAlpha = getter; return this; }

    /// <summary>Provide a dictionary that Show() fills with each node's resolved expanded state (by node id).</summary>
    public TreeBuilder ExpandStateSink(Dictionary<string, bool> sink) { _expandStateSink = sink; return this; }

    // ── Empty state ───────────────────────────────────────────────────

    /// <summary>Message shown when the node list is empty.</summary>
    public TreeBuilder EmptyMessage(string msg) { _emptyMessage = msg; return this; }

    // ── Terminator ────────────────────────────────────────────────────

    public void Show()
    {
        List<TreeNode>? nodes = _nodes;
        if (nodes == null) return;

        Scribe.FontFile? font = _theme.Font;
        OrigamiRamp ink = _theme.Ink;
        OrigamiMetrics metrics = _theme.Metrics;

        // Resolve row height from the theme so it follows RowHeight changes (caller can still override).
        if (_rowHeight <= 0)
            _rowHeight = metrics.RowHeight;

        // Capture a stable handle for expand state storage. We use a hidden box
        // that lives outside the scroll so its handle doesn't shift with scroll content.
        ElementBuilder stateBox = _paper.Box($"{_id}_state").Height(0).Width(0);
        ElementHandle stateHandle = stateBox.Handle;

        // Full-width rows (no side inset) with a small top gap so the first row's selection doesn't
        // butt up against the tab bar / container edge above it.
        float padTop = MathF.Max(6f, _padding);
        Origami.ScrollView(_paper, $"{_id}_scroll", _width, _height)
            .Padding(0f, 0f, padTop, _padding)
            .Body(vp =>
            {
                if (nodes.Count == 0 && !string.IsNullOrEmpty(_emptyMessage) && font != null)
                {
                    _paper.Box($"{_id}_empty").Height(40)
                        .Text(_emptyMessage, font)
                        .TextColor(ink.C300)
                        .FontSize(metrics.FontSize - 1)
                        .Alignment(TextAlignment.MiddleCenter);
                    return;
                }

                _stateHandle = stateHandle;
                _states = ArrayPool<NodeState>.Shared.Rent(nodes.Count);
                try
                {
                    // Pass 1: resolve every reachable node's expand state and measure its subtree.
                    // Cheap - no elements are built.
                    ResolveAll();
                    HandleKeys(_paper.CurrentParent);

                    // Pass 2: build only the rows near the viewport. The content starts padTop below
                    // the scroll view's top edge, and what shows is clipped by the view's full height
                    // (padding included), not the padded viewport.
                    float overscan = _rowHeight * 3f;
                    float viewTop = vp.ScrollY - padTop;
                    DrawVisible(viewTop - overscan, viewTop + _height + overscan);
                }
                finally
                {
                    ArrayPool<NodeState>.Shared.Return(_states);
                    _states = null!;
                }
            });
    }

    // ── Virtualization ────────────────────────────────────────────────

    // Valid only while Show() is building the scroll content.
    private ElementHandle _stateHandle;
    private ElementHandle _content;
    private NodeState[] _states = null!;

    /// <summary>Per-node state resolved in the first pass of <see cref="Show"/>.</summary>
    private struct NodeState
    {
        public bool Expandable;
        public bool Expanded;
        /// <summary>Expand animation progress, 0 (collapsed) to 1 (open). 1 for non-expandable nodes.</summary>
        public float Anim;
        /// <summary>Index one past this node's subtree in the flat list.</summary>
        public int End;
        /// <summary>Height of the node's children when fully open (nested animations applied).</summary>
        public float ChildHeight;

        /// <summary>Collapsed with the animation finished: the children aren't shown at all.</summary>
        public readonly bool IsCollapsed => Expandable && !Expanded && Anim <= float.Epsilon;
        /// <summary>No children, or expanded with the animation finished: the children are ordinary rows.</summary>
        public readonly bool IsOpen => !Expandable || (Expanded && Anim >= 1f);
        /// <summary>Mid expand/collapse: the children are shown in a wrapper that animates their height.</summary>
        public readonly bool IsAnimating => !IsCollapsed && !IsOpen;
    }

    private const string CursorKey = "tree:cursor";

    /// <summary>Arrow key navigation, live while the tree's content holds the keyboard focus.</summary>
    private void HandleKeys(ElementHandle content)
    {
        List<TreeNode> nodes = _nodes!;

        _content = content;
        if (!KeyNav.TakeFocus(_paper, content)) return;

        int move = _paper.IsKeyPressedOrRepeating(PaperKey.Down) ? 1 : _paper.IsKeyPressedOrRepeating(PaperKey.Up) ? -1 : 0;
        bool home = _paper.IsKeyPressed(PaperKey.Home), end = _paper.IsKeyPressed(PaperKey.End);
        bool left = _paper.IsKeyPressedOrRepeating(PaperKey.Left), right = _paper.IsKeyPressedOrRepeating(PaperKey.Right);
        if (move == 0 && !home && !end && !left && !right) return;
        if (home || end) KeyNav.TakeKeys(_paper);

        // The rows the keys can move to, and where each shows. The disabled ones they skip still take up room.
        var visible = new List<int>();
        var shownAt = new List<int>();
        int shown = 0;
        for (int i = 0; i < nodes.Count; i = _states[i].Expandable && !_states[i].Expanded ? _states[i].End : i + 1)
        {
            if (!nodes[i].Disabled)
            {
                visible.Add(i);
                shownAt.Add(shown);
            }
            shown++;
        }
        if (visible.Count == 0) return;

        int current = CurrentRow(visible);
        int target = current;
        if (home) target = 0;
        else if (end) target = visible.Count - 1;
        else if (move != 0) target = current < 0 ? (move > 0 ? 0 : visible.Count - 1) : Math.Clamp(current + move, 0, visible.Count - 1);
        else if (current >= 0)
        {
            TreeNode node = nodes[visible[current]];
            NodeState st = _states[visible[current]];
            if (right)
            {
                if (st.Expandable && !st.Expanded) SetExpanded(node, true);
                else if (current + 1 < visible.Count && nodes[visible[current + 1]].Depth > node.Depth) target = current + 1;
            }
            else if (st.Expandable && st.Expanded) SetExpanded(node, false);
            else
            {
                for (int p = current - 1; p >= 0; p--)
                    if (nodes[visible[p]].Depth < node.Depth) { target = p; break; }
            }
        }
        if (target < 0) return;

        // Even when the row is current already, as it may have been scrolled out of sight.
        Origami.ScrollIntoView($"{_id}_scroll", shownAt[target] * _rowHeight, (shownAt[target] + 1) * _rowHeight);
        if (target == current) return;

        int index = visible[target];
        var evt = new TreeNodeEvent(nodes[index], index);
        _paper.SetElementStorage(_stateHandle, CursorKey, nodes[index].Id);
        if (_multiSelect)
        {
            bool shift = _paper.IsKeyDown(PaperKey.LeftShift) || _paper.IsKeyDown(PaperKey.RightShift);
            _onSelectPreview?.Invoke(evt, false, shift);
            _onSelectModified?.Invoke(evt, false, shift);
        }
        else _onSelect?.Invoke(evt);
    }

    /// <summary>The row the keys move from: the last one pressed or moved to while it is still selected, else the first selected row.</summary>
    private int CurrentRow(List<int> visible)
    {
        string cursor = _paper.GetElementStorage(_stateHandle, CursorKey, "");
        int cursorRow = -1, selectedRow = -1;
        for (int v = 0; v < visible.Count; v++)
        {
            TreeNode node = _nodes![visible[v]];
            bool selected = _isSelected?.Invoke(node) ?? false;
            if (node.Id == cursor)
            {
                if (selected || _isSelected == null) return v;
                cursorRow = v;
            }
            if (selected && selectedRow < 0) selectedRow = v;
        }
        return selectedRow >= 0 ? selectedRow : cursorRow;
    }

    private void SetExpanded(TreeNode node, bool expanded)
    {
        _paper.SetElementStorage(_stateHandle, node.Id, expanded);
        _onExpandChanged?.Invoke(node, expanded);
    }

    /// <summary>
    /// Resolve every node that can be shown: its expand state, where its subtree ends, and how tall its
    /// children are. One pass in list order, with an explicit stack of the parents whose children are
    /// being measured, so a deep tree can't overflow the call stack.
    /// </summary>
    private void ResolveAll()
    {
        List<TreeNode> nodes = _nodes!;
        var parents = new Stack<int>();

        int i = 0;
        while (i < nodes.Count)
        {
            TreeNode node = nodes[i];

            // Close the parents this node isn't beneath.
            while (parents.Count > 0 && node.Depth <= nodes[parents.Peek()].Depth)
                CloseParent(parents, i);

            ref NodeState st = ref _states[i];
            ResolveNode(node, ref st);

            int next = i + 1;
            if (st.IsCollapsed)
            {
                // Its children are never shown, so they're skipped, not resolved.
                while (next < nodes.Count && nodes[next].Depth > node.Depth)
                    next++;
            }

            if (st.Expandable && !st.IsCollapsed)
            {
                // Its end and height are known once its children have been resolved.
                parents.Push(i);
            }
            else
            {
                // A non-expandable node's deeper followers (if any) aren't its children: they count
                // towards the enclosing parent, and show as its siblings.
                st.End = next;
                AddToParent(parents, _rowHeight);
            }

            i = next;
        }

        while (parents.Count > 0)
            CloseParent(parents, nodes.Count);
    }

    /// <summary>Finish the innermost open parent, whose subtree ends at <paramref name="end"/>.</summary>
    private void CloseParent(Stack<int> parents, int end)
    {
        ref NodeState st = ref _states[parents.Pop()];
        st.End = end;
        AddToParent(parents, _rowHeight + st.Anim * st.ChildHeight);
    }

    /// <summary>Add a resolved node's current height to the parent it shows beneath, if any.</summary>
    private void AddToParent(Stack<int> parents, float height)
    {
        if (parents.Count > 0)
            _states[parents.Peek()].ChildHeight += height;
    }

    /// <summary>Resolve a node's own expand state and animation; its subtree is measured by the caller.</summary>
    private void ResolveNode(TreeNode node, ref NodeState st)
    {
        st.Expandable = node.HasChildren && !node.IsLeaf;
        // Expand state lives on the tree's own state element, so the node id alone is a unique key.
        if (node.OverrideExpanded.HasValue)
        {
            st.Expanded = st.Expandable && node.OverrideExpanded.Value;
            _paper.SetElementStorage(_stateHandle, node.Id, node.OverrideExpanded.Value);
        }
        else
        {
            st.Expanded = st.Expandable && _paper.GetElementStorage(_stateHandle, node.Id, node.DefaultExpanded);
        }

        if (_expandStateSink != null)
            _expandStateSink[node.Id] = st.Expanded;

        // Animated here, at the scroll content's scope, so the key is the same whether or not the row
        // ends up built this frame.
        st.Anim = st.Expandable ? _paper.AnimateBool(st.Expanded, 0.15f, id: node.Id) : 1f;
        st.ChildHeight = 0f;
    }

    /// <summary>
    /// Walk the top-level items, building those that intersect [<paramref name="viewTop"/>,
    /// <paramref name="viewBottom"/>) and standing in for each run of the rest with a spacer, so the
    /// content height - and the scrollbar - match a fully built tree. An item is a single row, except an
    /// animating parent, which is built together with its children as one block.
    /// </summary>
    private void DrawVisible(float viewTop, float viewBottom)
    {
        List<TreeNode> nodes = _nodes!;
        float y = 0f, gap = 0f;
        int spacerCount = 0;

        for (int i = 0; i < nodes.Count;)
        {
            ref NodeState st = ref _states[i];

            // An open parent's children follow as items of their own; a collapsed or animating parent's
            // item covers its whole subtree.
            int next = st.IsOpen ? i + 1 : st.End;
            int builtEnd = st.IsAnimating ? st.End : i + 1;
            float height = _rowHeight + (st.IsAnimating ? st.Anim * st.ChildHeight : 0f);

            // A row being renamed is built even out of view: its text field (and the typed text, kept
            // in the row's storage) would otherwise be dropped the frame it scrolls away.
            bool inView = y + height > viewTop && y < viewBottom;
            if (inView || ContainsRenamingRow(i, builtEnd))
            {
                AddSpacer(ref gap, ref spacerCount);
                if (st.IsAnimating)
                    DrawAnimating(i, st.End);
                else
                    DrawRow(i);
            }
            else
            {
                gap += height;
            }

            y += height;
            i = next;
        }

        // If nothing was built (e.g. a stale scroll offset after the list shrank), this is the full
        // height as one spacer, so the scroll view can clamp back.
        AddSpacer(ref gap, ref spacerCount);
    }

    /// <summary>Stand in for the rows skipped since the last one built, if any.</summary>
    private void AddSpacer(ref float gap, ref int spacerCount)
    {
        if (gap <= 0f) return;
        _paper.Box($"{_id}_gap", spacerCount++).Width(UnitValue.Stretch()).Height(gap).IsNotInteractable();
        gap = 0f;
    }

    /// <summary>Whether any row in [<paramref name="start"/>, <paramref name="end"/>) shows the rename field.</summary>
    private bool ContainsRenamingRow(int start, int end)
    {
        if (_onRenamed == null) return false;
        for (int i = start; i < end; i++)
            if (_nodes![i].IsRenaming) return true;
        return false;
    }

    private void DrawRow(int i)
    {
        TreeNode node = _nodes![i];
        ref NodeState st = ref _states[i];
        bool isSelected = _isSelected?.Invoke(node) ?? false;
        bool isPinged = _isPinged?.Invoke(node) ?? false;
        DrawNode(_theme.Font, _theme.Ink, _theme.Metrics, _theme.Metrics.Rounding, _stateHandle, _nodes,
            node, i, isSelected, st.Expanded, st.Expandable, isPinged);
    }

    /// <summary>
    /// Build the rows in [<paramref name="start"/>, <paramref name="end"/>) in full, with each expandable
    /// parent's children inside a wrapper whose height lerps 0..Auto with its expand animation.
    /// </summary>
    private void DrawAnimating(int start, int end)
    {
        // Open wrappers by parent depth, closed as the depth climbs back out.
        var wrappers = new Stack<(int depth, IDisposable scope)>();

        for (int i = start; i < end; i++)
        {
            TreeNode node = _nodes![i];

            while (wrappers.Count > 0 && node.Depth <= wrappers.Peek().depth)
                wrappers.Pop().scope.Dispose();

            DrawRow(i);

            ref NodeState st = ref _states[i];
            if (!st.Expandable) continue;

            if (st.IsCollapsed)
            {
                i = st.End - 1; // skip its children
                continue;
            }

            ElementBuilder wrapper = _paper.Column(node.Id, 1)
                .Width(UnitValue.Stretch())
                .Height(UnitValue.Lerp(0, UnitValue.Auto, st.Anim));

            // Only clip during animation (not at rest) since Clip isn't cheap
            if (st.IsAnimating)
                wrapper.Clip();

            wrappers.Push((node.Depth, wrapper.Enter()));
        }

        while (wrappers.Count > 0)
            wrappers.Pop().scope.Dispose();
    }

    private void DrawNode(Prowl.Scribe.FontFile? font, OrigamiRamp ink, OrigamiMetrics metrics,
        float rounding, ElementHandle stateHandle, List<TreeNode> allNodes,
        TreeNode node, int index, bool isSelected, bool isExpanded,
        bool isExpandable, bool isPinged)
    {
        // Indentation: 6px base left padding + 14px per depth level (prototype .w2trow).
        float indent = _baseIndent + node.Depth * _indentSize;
        int capturedIndex = index;
        TreeNode capturedNode = node;
        bool disabled = node.Disabled;

        // Accent (#A855F7) for drop tints / indicators.
        Color accentColor = _theme.Primary.C500;
        // Full-width, square rows (matches the Nebula tree: solid selection edge-to-edge, no inset).
        const float RowRounding = 0f;

        // Selection is a solid accent fill; hover is a soft purple wash; drop-into a translucent tint.
        Color selFill = Color.FromArgb(230, _theme.Primary.C500.R, _theme.Primary.C500.G, _theme.Primary.C500.B);
        Color hoverBg = _theme.Hover;   // rgba(168,85,247,0.12)

        bool isDropInto = node.DropIndicator == TreeDropPosition.Into;
        Color rowBg = isDropInto
            ? Color.FromArgb(60, accentColor.R, accentColor.G, accentColor.B)
            : Color.Transparent;

        // Build the row element
        // Node ids are unique within the tree, and everything below is scoped to the row, so none
        // of these element ids need building per node.
        ElementBuilder row = _paper.Row(node.Id)
            .Height(_rowHeight)
            .BackgroundColor(rowBg)
            .Hovered.BackgroundColor(hoverBg).End()
            .Rounded(RowRounding)
            .Clip()   // keep long labels from spilling under the overlay scrollbar
            .Padding(indent, 6, 0, 0);

        // Click handling
        if (!disabled)
        {
            ElementHandle content = _content;
            row.OnPress(_ =>
            {
                KeyNav.MarkPressed(_paper, content);
                _paper.SetElementStorage(stateHandle, CursorKey, capturedNode.Id);
            });

            if (_multiSelect && _onSelectPreview != null)
            {
                row.OnPress(e =>
                {
                    e.StopPropagation();
                    bool ctrl = _paper.IsCommandDown();
                    bool shift = _paper.IsKeyDown(PaperKey.LeftShift) || _paper.IsKeyDown(PaperKey.RightShift);
                    _onSelectPreview(new TreeNodeEvent(capturedNode, capturedIndex), ctrl, shift);
                });
            }
            if (_multiSelect && _onSelectModified != null)
            {
                row.OnClick(e =>
                {
                    e.StopPropagation();
                    bool ctrl = _paper.IsCommandDown();
                    bool shift = _paper.IsKeyDown(PaperKey.LeftShift) || _paper.IsKeyDown(PaperKey.RightShift);
                    _onSelectModified(new TreeNodeEvent(capturedNode, capturedIndex), ctrl, shift);
                });
            }
            if (!_multiSelect && _onSelect != null)
            {
                row.OnClick(e =>
                {
                    e.StopPropagation();
                    _onSelect(new TreeNodeEvent(capturedNode, capturedIndex));
                });
            }

            if (_onSelect != null || _onSelectModified != null)
                row.Cursor(PaperCursor.Pointer);

            if (_onDoubleClick != null)
                row.OnDoubleClick(e =>
                {
                    e.StopPropagation();
                    _onDoubleClick(new TreeNodeEvent(capturedNode, capturedIndex));
                });

            if (_onRightClick != null)
                row.OnRightClick(e =>
                {
                    e.StopPropagation();
                    _onRightClick(new TreeNodeEvent(capturedNode, capturedIndex));
                });

            // Drag
            if (_canDrag == null || _canDrag(node))
            {
                if (_onDragStart != null)
                    row.OnDragStart(_ => _onDragStart(capturedNode)).CursorDragging(PaperCursor.Grabbing);
                if (_onDragEnd != null)
                    row.OnDragEnd(_ => _onDragEnd(capturedNode));
            }

            // Hover (for drag-drop position tracking)
            if (_onHover != null)
            {
                row.OnHover(capturedNode, (n, e) =>
                {
                    _onHover(n, (float)e.NormalizedPosition.Y);
                });
            }
        }

        // Ping highlight
        if (isPinged)
        {
            row.OnPostLayout((handle, rect) =>
            {
                float alpha = _pingAlpha?.Invoke() ?? 1f;
                if (alpha <= 0f) return;
                _paper.Draw(ref handle, (canvas, r) =>
                {
                    int fillA = (int)(alpha * 60);
                    int borderA = (int)(alpha * 200);
                    var fillColor = Color.FromArgb(fillA, 255, 220, 50);
                    var borderColor = Color.FromArgb(borderA, 255, 200, 0);
                    float x = (float)r.Min.X, y = (float)r.Min.Y;
                    float w = (float)r.Size.X, h = (float)r.Size.Y;
                    float pr = _theme.Metrics.SmallRounding, prIn = MathF.Max(0f, pr - 1f);
                    canvas.RoundedRectFilled(x, y, w, h, pr, pr, pr, pr, fillColor);
                    canvas.SetStrokeColor(borderColor);
                    canvas.SetStrokeWidth(2f);
                    canvas.BeginPath();
                    canvas.RoundedRect(x + 1, y + 1, w - 2, h - 2, prIn, prIn, prIn, prIn);
                    canvas.Stroke();
                });
            });
        }

        // Drop indicator (Above / Below / IntoFirst). Drawn as a canvas overlay in post-layout so it
        // never adds layout height the way an inline box would. An inline indicator pushes the row,
        // which moves it out from under the cursor and causes hover/indicator flicker.
        if (node.DropIndicator is TreeDropPosition.Above or TreeDropPosition.Below or TreeDropPosition.IntoFirst)
        {
            TreeDropPosition indPos = node.DropIndicator.Value;
            row.OnPostLayout((handle, rect) =>
            {
                _paper.Draw(ref handle, (canvas, r) =>
                {
                    // IntoFirst points at the node's first-child slot, so indent one more level.
                    float left = indent + _theme.Metrics.SpacingLarge
                        + (indPos == TreeDropPosition.IntoFirst ? _indentSize : 0f);
                    float h = 3f;
                    float x = (float)r.Min.X + left;
                    float w = (float)r.Size.X - left - _theme.Metrics.Spacing;
                    float y = indPos == TreeDropPosition.Above
                        ? (float)r.Min.Y
                        : (float)r.Min.Y + (float)r.Size.Y - h;
                    float rad = _theme.Metrics.SmallRounding;
                    canvas.RoundedRectFilled(x, y, w, h, rad, rad, rad, rad, accentColor);
                });
            });
        }

        using (row.Enter())
        {
            // ---- Selection fill (solid accent, painted behind the row content) ----
            if (isSelected)
            {
                _paper.Draw((canvas, r) =>
                {
                    float x = (float)r.Min.X, y = (float)r.Min.Y;
                    float w = (float)r.Size.X, h = (float)r.Size.Y;
                    canvas.RoundedRectFilled(x, y, w, h, RowRounding, selFill);
                });
            }

            // ---- Caret ----
            // 12px slot. Expandable nodes draw a vector chevron that rotates from
            // pointing-right (collapsed) to pointing-down (expanded). Leaves reserve the gap.
            if (isExpandable)
            {
                float caretT = _paper.AnimateBool(isExpanded, 0.15f);
                Color caretCol = isSelected ? ink.C600 : ink.C200;

                ElementBuilder caret = _paper.Box("arr")
                    .Width(_arrowWidth).Height(_rowHeight)
                    .OnClick(e =>
                    {
                        // Stop the click from bubbling to the row's select handler, but per-event
                        // (not blanket .StopEventPropagation()) so wheel scroll still bubbles to a
                        // parent ScrollView while the pointer is parked over the caret.
                        e.StopPropagation();
                        bool newState = !isExpanded;
                        bool alt = _paper.IsKeyDown(PaperKey.LeftAlt) || _paper.IsKeyDown(PaperKey.RightAlt);

                        _paper.SetElementStorage(stateHandle, capturedNode.Id, newState);
                        _onExpandChanged?.Invoke(capturedNode, newState);

                        // Alt+Click: recursively expand/collapse all descendants
                        if (alt)
                        {
                            int parentDepth = capturedNode.Depth;
                            for (int di = capturedIndex + 1; di < allNodes.Count; di++)
                            {
                                TreeNode desc = allNodes[di];
                                if (desc.Depth <= parentDepth) break;
                                if (desc.HasChildren && !desc.IsLeaf)
                                {
                                    _paper.SetElementStorage(stateHandle, desc.Id, newState);
                                    _onExpandChanged?.Invoke(desc, newState);
                                }
                            }
                        }
                    });

                caret.Cursor(PaperCursor.Pointer);

                using (caret.Enter())
                    _paper.Draw((canvas, r) => DrawCaret(canvas, r, caretT, caretCol));
            }
            else
            {
                _paper.Box("arr").Width(_arrowWidth).Height(_rowHeight);
            }

            // ---- Checkbox ----
            if (_checkboxes && !disabled)
            {
                Origami.Checkbox(_paper, "chk", node.Checked, v =>
                {
                    _onCheckedChanged?.Invoke(capturedNode, v);
                }).Show();
            }
            else if (_checkboxes && disabled)
            {
                Origami.Checkbox(_paper, "chk", node.Checked, _ => { }).Disabled().Show();
            }

            // ---- Custom or default content ----
            if (_customRowContent != null)
            {
                _customRowContent(_paper, node, isSelected, isExpanded);
            }
            else
            {
                DrawDefaultContent(font, ink, metrics, node, isSelected, disabled);
            }
        }

    }

    /// <summary>
    /// Vector disclosure chevron. Points right when collapsed and rotates to point down as
    /// <paramref name="t"/> animates 0..1 (expand progress).
    /// </summary>
    private static void DrawCaret(Canvas canvas, Rect rect, float t, Color color)
    {
        float cx = (float)(rect.Min.X + rect.Size.X * 0.5);
        float cy = (float)(rect.Min.Y + rect.Size.Y * 0.5);

        canvas.SaveState();
        canvas.TransformBy(Transform2D.CreateTranslation(cx, cy));
        canvas.TransformBy(Transform2D.CreateRotation(90f * t));
        canvas.SetStrokeColor(color);
        canvas.SetStrokeWidth(1.5f);
        canvas.SetStrokeCap(EndCapStyle.Round);
        canvas.SetStrokeJoint(JointStyle.Round);
        canvas.BeginPath();
        canvas.MoveTo(-2f, -3.5f);
        canvas.LineTo(1.5f, 0f);
        canvas.LineTo(-2f, 3.5f);
        canvas.Stroke();
        canvas.RestoreState();
    }

    private void DrawDefaultContent(Prowl.Scribe.FontFile? font, OrigamiRamp ink,
        OrigamiMetrics metrics, TreeNode node, bool isSelected, bool disabled)
    {
        // ---- Node type icon (~13px). Vector hook preferred; glyph is a legacy fallback. ----
        if (node.IconDraw != null)
        {
            IOrigamiIcon icon = node.IconDraw;
            Color iconCol = node.IconColor ?? (isSelected ? ink.C600 : (disabled ? ink.C200 : ink.C400));
            using (_paper.Box("ico")
                .Width(13).Height(_rowHeight)
                .MarginLeft(6)
                .IsNotInteractable()
                .Enter())
            {
                _paper.Draw((canvas, r) =>
                {
                    const float IconSize = 13f;
                    float cx = (float)(r.Min.X + r.Size.X * 0.5);
                    float cy = (float)(r.Min.Y + r.Size.Y * 0.5);
                    icon.Draw(canvas, new Rect(
                        new Float2(cx - IconSize * 0.5f, cy - IconSize * 0.5f),
                        new Float2(cx + IconSize * 0.5f, cy + IconSize * 0.5f)), iconCol);
                });
            }
        }
        else if (font != null && !string.IsNullOrEmpty(node.Icon))
        {
            Color iconColor = node.IconColor ?? (isSelected ? ink.C600 : (disabled ? ink.C200 : ink.C400));
            _paper.Box("ico")
                .Width(13).Height(_rowHeight)
                .MarginLeft(6)
                .IsNotInteractable()
                .Text(node.Icon, font)
                .TextColor(iconColor)
                .FontSize(metrics.FontSize).Alignment(TextAlignment.MiddleCenter);
        }

        if (font == null) return;

        // Label or rename field
        if (node.IsRenaming && _onRenamed != null)
        {
            string renameKey = $"{_id}_rename_{node.Id}";
            string currentName = _paper.GetElementStorage(_paper.CurrentParent, renameKey, node.Label);

            Origami.TextField(_paper, "rename", currentName, v =>
            {
                _paper.SetElementStorage(_paper.CurrentParent, renameKey, v);
            }).Show();

            // Commit on Enter
            if (_paper.IsKeyPressed(PaperKey.Enter) || _paper.IsKeyPressed(PaperKey.KeypadEnter))
            {
                string finalName = _paper.GetElementStorage(_paper.CurrentParent, renameKey, node.Label);
                _onRenamed(node, finalName);
            }
        }
        else
        {
            // Row text is `t` (#c0bbd2); a selected row flips to white.
            Color labelColor = node.LabelColor ?? (isSelected ? ink.C600 : (disabled ? ink.C200 : ink.C400));
            _paper.Box("lbl")
                .Width(UnitValue.Stretch()).Height(_rowHeight)
                .MarginLeft(6)
                .IsNotInteractable()
                .Text(node.Label, font)
                .TextColor(labelColor)
                .FontSize(metrics.FontSize)
                .Alignment(TextAlignment.MiddleLeft)
                .TextTruncate();
        }

        // Badge
        if (!string.IsNullOrEmpty(node.Badge))
        {
            _paper.Box("badge")
                .Width(UnitValue.Auto).Height(_rowHeight)
                .MarginLeft(6)
                .IsNotInteractable()
                .Text(node.Badge, font)
                .TextColor(isSelected ? ink.C600 : (node.BadgeColor ?? ink.C300))
                .FontSize(metrics.FontSize - 2)
                .Alignment(TextAlignment.MiddleRight);
        }

        // Trailing icon (e.g., visibility eye)
        if (!string.IsNullOrEmpty(node.TrailingIcon))
        {
            Color trailColor = node.TrailingIconColor ?? (isSelected ? ink.C600 : ink.C400);
            ElementBuilder trailBox = _paper.Box("trail")
                .Width(18).Height(_rowHeight)
                .MarginLeft(6)
                .Text(node.TrailingIcon, font)
                .TextColor(trailColor)
                .FontSize(9f).Alignment(TextAlignment.MiddleCenter);

            // Per-event stop (not blanket .StopEventPropagation()) so the click doesn't select the
            // row but the wheel still bubbles to a parent ScrollView while hovering the icon.
            if (_onTrailingIconClick != null && !disabled)
                trailBox.OnClick(e => { e.StopPropagation(); _onTrailingIconClick(node); }).Cursor(PaperCursor.Pointer);
        }
    }
}
