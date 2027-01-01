// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using Prowl.PaperUI;
using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Color = Prowl.Vector.Color;
using Gradient = Prowl.PaperUI.Gradient;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Runtime.GUI.Designs;

/// <summary>An image a host has loaded: its texture object, as its Paper renderer understands it, and its size.</summary>
public readonly record struct ImageAsset(object Texture, int Width, int Height);

/// <summary>Fonts and images a document refers to by name.</summary>
public sealed class DesignAssets
{
    public readonly SortedDictionary<string, FontFile> Fonts = new(StringComparer.OrdinalIgnoreCase);
    public readonly SortedDictionary<string, ImageAsset> Images = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Fonts any text falls back to for characters its own font lacks, in the order they are tried.</summary>
    public readonly List<FontFile> Fallbacks = new();
    public FontFile DefaultFont;

    public FontFile Font(string name) => name != null && Fonts.TryGetValue(name, out var f) ? f : DefaultFont;
    /// <summary>The texture for an image name, whatever object the host's Paper renderer uses, or null.</summary>
    public object Image(string name) => !string.IsNullOrEmpty(name) && Images.TryGetValue(name, out var t) ? t.Texture : null;
}

/// <summary>What the prototype preview remembers between frames: the screen stack, toggled visibility and typed text.</summary>
public sealed class UiRuntime
{
    public string ScreenId;
    public readonly Stack<string> History = new();
    public readonly Dictionary<string, bool> Visibility = new();
    /// <summary>Each node's Visible value as last resolved for the current screen size and state.</summary>
    public readonly Dictionary<string, bool> Resolved = new();
    public readonly Dictionary<string, string> Inputs = new();
    public readonly VariableStore Variables = new();
    /// <summary>The layer holding focus, kept in step with Paper's focus every frame.</summary>
    public string FocusedNode;
    /// <summary>A layer to focus next frame, set by keyboard or gamepad navigation.</summary>
    public string PendingFocus;
    /// <summary>True after keys or a gamepad moved focus, false after a click, so focus styles only show for keyboard and gamepad players.</summary>
    public bool KeyboardFocus;
    /// <summary>When the current screen opened, for appear animations. NaN until it is first drawn.</summary>
    public float ScreenShownAt = float.NaN;
    /// <summary>When layers were last shown by an interaction, so their appear animation replays. NaN until drawn.</summary>
    public readonly Dictionary<string, float> ShownAt = new();
    /// <summary>When each layer still playing its disappear animation was hidden, NaN until it next draws.</summary>
    public readonly Dictionary<string, float> HiddenAt = new();
    /// <summary>Raised for Event interactions, the hook a game uses to react to its UI.</summary>
    public event Action<string> OnEvent;
    /// <summary>Whether a Go to screen target can be shown, asked before the current screen is left. Null allows any.</summary>
    public Func<string, bool> CanNavigate;

    /// <summary>Drops everything remembered about the layers of a subtree that was removed.</summary>
    public void Forget(DesignNode removed)
    {
        foreach (var n in removed.Walk())
        {
            Visibility.Remove(n.Id);
            Resolved.Remove(n.Id);
            Inputs.Remove(n.Id);
            ShownAt.Remove(n.Id);
            HiddenAt.Remove(n.Id);
            Variables.Forget(n.Id);
            if (FocusedNode == n.Id) FocusedNode = null;
        }
    }

    public void Reset(string screenId)
    {
        ScreenId = screenId;
        History.Clear();
        Visibility.Clear();
        Resolved.Clear();
        Inputs.Clear();
        Variables.Clear();
        FocusedNode = null;
        PendingFocus = "";
        ScreenShownAt = float.NaN;
        ShownAt.Clear();
        HiddenAt.Clear();
        _focused.Clear();
        _focusing.Clear();
    }

    private List<string> _focused = new(), _focusing = new();

    /// <summary>Notes that a layer with focus interactions holds focus, itself or in a layer inside it, in the frame being built.</summary>
    internal void NoteFocus(DesignNode node) => _focusing.Add(node.Id);

    /// <summary>Runs the Focus and Unfocus interactions of layers that gained or lost focus since the last frame.</summary>
    internal void RaiseFocusChanges(DesignDocument doc)
    {
        var (before, now) = (_focused, _focusing);
        (_focused, _focusing) = (now, before);
        foreach (string id in before)
            if (!now.Contains(id)) Raise(doc, doc.FindNode(id), InteractionTrigger.Unfocus);
        foreach (string id in now)
            if (!before.Contains(id)) Raise(doc, doc.FindNode(id), InteractionTrigger.Focus);
        before.Clear();
    }

    /// <summary>Runs every interaction a layer has for a trigger.</summary>
    internal void Raise(DesignDocument doc, DesignNode node, InteractionTrigger trigger)
    {
        if (node == null) return;
        foreach (var interaction in node.Interactions)
            if (interaction.Action != InteractionAction.SetFromPointer && interaction.Trigger == trigger)
                Run(doc, ComponentSync.Localize(interaction, node, doc), node);
    }

    /// <summary>Activates the focused layer the way a click would: confirm on a gamepad, Enter or Space on a keyboard.</summary>
    public void Submit(DesignDocument doc) => Raise(doc, doc.FindNode(FocusedNode), InteractionTrigger.Click);

    /// <summary>Runs an interaction for <paramref name="node"/>. <paramref name="pointer"/> is where it was pressed, 0 to 1 across the node, for SetFromPointer.</summary>
    public void Run(DesignDocument doc, Interaction interaction, DesignNode node, Float2 pointer = default)
    {
        switch (interaction.Action)
        {
            case InteractionAction.SetVariable:
                Variables.Set(doc, node, interaction.Variable, interaction.Value);
                break;
            case InteractionAction.ToggleVariable:
                Variables.Set(doc, node, interaction.Variable, !VariableStore.Truthy(Variables.Get(doc, node, interaction.Variable)));
                break;
            case InteractionAction.StepVariable:
                var (_, stepped) = VariableStore.Find(doc, node, interaction.Variable);
                if (stepped == null) break;
                float next = VariableStore.Number(Variables.Get(doc, node, interaction.Variable)) + VariableStore.Number(interaction.Value);
                Variables.Set(doc, node, interaction.Variable, Math.Clamp(next, MathF.Min(stepped.Min, stepped.Max), MathF.Max(stepped.Min, stepped.Max)));
                break;
            case InteractionAction.SetFromPointer:
                var (_, def) = VariableStore.Find(doc, node, interaction.Variable);
                if (def == null) break;
                float t = interaction.Value == "y" ? pointer.Y : pointer.X;
                float value = def.Min + (def.Max - def.Min) * Math.Clamp(t, 0f, 1f);
                Variables.Set(doc, node, interaction.Variable, MathF.Round(value * 100) / 100);
                break;
            case InteractionAction.Event:
                OnEvent?.Invoke(interaction.Target);
                break;
            case InteractionAction.NavigateTo:
                if (!string.IsNullOrEmpty(interaction.Target) && interaction.Target != ScreenId && (CanNavigate == null || CanNavigate(interaction.Target)))
                {
                    // Going to a screen already behind this one unwinds back to it, so loops never grow the history
                    if (History.Contains(interaction.Target))
                        while (History.Pop() != interaction.Target) { }
                    else
                        History.Push(ScreenId);
                    ScreenId = interaction.Target;
                    PendingFocus = "";
                    ScreenShownAt = float.NaN;
                    ShownAt.Clear();
        HiddenAt.Clear();
                }
                break;
            case InteractionAction.Back:
                if (History.Count > 0)
                {
                    ScreenId = History.Pop();
                    PendingFocus = "";
                    ScreenShownAt = float.NaN;
                    ShownAt.Clear();
        HiddenAt.Clear();
                }
                break;
            case InteractionAction.Toggle:
            case InteractionAction.Show:
            case InteractionAction.Hide:
                var target = doc.FindNode(interaction.Target);
                if (target == null) break;
                bool now = IsVisible(target);
                bool visible = interaction.Action switch
                {
                    InteractionAction.Show => true,
                    InteractionAction.Hide => false,
                    _ => !now,
                };
                SetVisible(target, visible);
                break;
        }
    }

    /// <summary>Shows or hides a layer, starting its appear or disappear animation when that changes whether it shows.</summary>
    public void SetVisible(DesignNode node, bool visible)
    {
        bool now = IsVisible(node);
        Visibility[node.Id] = visible;
        if (visible == now) return;
        if (visible)
        {
            ShownAt[node.Id] = float.NaN;
            HiddenAt.Remove(node.Id);
        }
        else HiddenAt[node.Id] = float.NaN;
    }

    public bool IsVisible(DesignNode node) =>
        Visibility.TryGetValue(node.Id, out bool v) ? v : Resolved.TryGetValue(node.Id, out bool r) ? r : node.Get<bool>(P.Visible);
}

public struct NodeLayout
{
    /// <summary>Layout rect in Paper's untransformed layout space.</summary>
    public Rect Rect;
    /// <summary>Area inside the padding, in the same space as <see cref="Rect"/>.</summary>
    public Rect Content;
}

/// <summary>One render of a screen at one resolution, and the layout it produced.</summary>
public sealed class RenderPass
{
    public bool Design;
    /// <summary>Run idle animations. Always on in the preview, optional while designing.</summary>
    public bool Animate = true;
    public DesignScreen Screen;
    public float DeviceWidth, DeviceHeight;
    public float UiScale = 1f;
    public float LogicalWidth, LogicalHeight;
    /// <summary>Designer only: when appear animations were replayed on the canvas, NaN when not.</summary>
    public float AppearStart = float.NaN;
    /// <summary>Unsafe screen edges in UI units: left, top, right, bottom.</summary>
    public Float4 Safe;
    public string ForcedNode;
    public UiState ForcedState;
    public UiRuntime Runtime;
    /// <summary>Variable values the pass reads. The preview runtime's own while playing, the editor's preview values while designing.</summary>
    public VariableStore Variables;
    public readonly List<string> MatchedBreakpoints = new();
    /// <summary>Last laid out rects. Kept across frames so code running before layout can still read them.</summary>
    public readonly Dictionary<string, NodeLayout> Layouts = new();
    public readonly Dictionary<string, int> ElementIds = new();
    public readonly List<string> PaintOrder = new();
    /// <summary>Scroll position of each scrolling frame, eased toward <see cref="ScrollTargets"/>.</summary>
    public readonly Dictionary<string, Float2> ScrollOffsets = new();
    public readonly Dictionary<string, Float2> ScrollTargets = new();
    /// <summary>Laid out size of each scrolling frame's content, from the last frame.</summary>
    public readonly Dictionary<string, Float2> ScrollContent = new();
    /// <summary>Layers that can take focus, in paint order, as drawn this frame.</summary>
    public readonly List<string> Focusables = new();
    /// <summary>Focus moves through Paper's own navigation, for a Paper that only this design draws into.</summary>
    public bool PaperNavigation;
    /// <summary>Nodes whose drawn transform should be captured into <see cref="Transforms"/>, for exact overlays.</summary>
    public readonly HashSet<string> TrackTransforms = new();

    /// <summary>Drops the layout and scroll state of the layers of a subtree that was removed.</summary>
    public void Forget(DesignNode removed)
    {
        foreach (var n in removed.Walk())
        {
            Layouts.Remove(n.Id);
            ElementIds.Remove(n.Id);
            ScrollOffsets.Remove(n.Id);
            ScrollTargets.Remove(n.Id);
            ScrollContent.Remove(n.Id);
            Transforms.Remove(n.Id);
        }
    }
    /// <summary>Selected node ids, so layers hidden in game can still be shown faintly while being edited.</summary>
    public readonly HashSet<string> Selected = new();
    /// <summary>A text node being edited on the canvas. Its own text is hidden so the editor shows instead.</summary>
    public string EditingText;
    /// <summary>Layout space to screen space, as the canvas had it when each tracked node was drawn.</summary>
    public readonly Dictionary<string, Prowl.Vector.Spatial.Transform2D> Transforms = new();
}

public sealed class DesignRenderer
{
    private readonly DesignAssets _assets;
    private readonly Dictionary<P, object> _eff = new();
    private readonly HashSet<P> _used = new();
    private readonly List<string> _definedBreakpoints = new();
    private DesignDocument _doc;
    private Paper _paper;
    private readonly HashSet<string> _painted = new();
    private readonly List<string> _unpainted = new();
    private readonly Dictionary<(FontFile, string), string> _fontVariants = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DesignNode, Hooks> _hooks = new();

    public DesignRenderer(DesignAssets assets) => _assets = assets;

    /// <summary>
    /// The event handlers of one layer, made once and reused every frame so building allocates none. They read what can
    /// change, such as the scroll range or the text field's element, from fields set while the layer builds.
    /// </summary>
    private sealed class Hooks
    {
        public readonly DesignNode Node;
        public readonly RenderPass Pass;
        public readonly DesignDocument Doc;
        public Paper Paper;
        public bool Horizontal, Vertical;
        public Float2 Max, Viewport, Content;
        public ElementHandle Field;

        public readonly Action<ClickEvent> Click, Press, FieldPress;
        public readonly Action<ElementEvent> Enter, Leave;
        public readonly Action<DragEvent> Drag, BarX, BarY;
        public readonly Action<ScrollEvent> Scroll;
        public readonly Action<ScrollIntoViewEvent> Reveal;
        public readonly Action<string> Typed;
        public readonly Action<KeyEvent> FieldKey;

        public Hooks(DesignNode node, RenderPass pass, DesignDocument doc)
        {
            Node = node;
            Pass = pass;
            Doc = doc;
            Click = _ => Run(InteractionTrigger.Click);
            Enter = _ => Run(InteractionTrigger.PointerEnter);
            Leave = _ => Run(InteractionTrigger.PointerLeave);
            Press = e => FromPointer(e);
            Drag = e => FromPointer(e);
            FieldPress = _ => Paper.SetFocus(Field);
            Typed = v =>
            {
                Pass.Runtime.Inputs[Node.Id] = v;
                Run(InteractionTrigger.TextChange);
            };
            FieldKey = e =>
            {
                if (!e.IsRepeat && e.Key is (PaperKey.Enter or PaperKey.KeypadEnter)) Run(InteractionTrigger.Submit);
            };
            Scroll = e =>
            {
                // A tilting wheel or trackpad scrolls sideways directly. Shift+wheel, or the wheel on a
                // horizontal only scroller, turns vertical scrolling sideways too.
                bool shift = Paper.IsKeyDown(PaperKey.LeftShift) || Paper.IsKeyDown(PaperKey.RightShift);
                float dx = e.PixelDelta.X, dy = e.PixelDelta.Y;
                if (shift || !Vertical) { dx += dy; dy = 0f; }
                var step = new Float2(Horizontal ? -dx : 0, Vertical ? -dy : 0);
                ScrollTo(Target + step);
                e.StopPropagation();
            };
            Reveal = e => ScrollTo(Target + e.Delta);
            BarY = e =>
            {
                var at = Target;
                at.Y += e.Delta.Y * Content.Y / MathF.Max(1, Viewport.Y);
                ScrollTo(at, snap: true);
            };
            BarX = e =>
            {
                var at = Target;
                at.X += e.Delta.X * Content.X / MathF.Max(1, Viewport.X);
                ScrollTo(at, snap: true);
            };
        }

        private Float2 Target => Pass.ScrollTargets.TryGetValue(Node.Id, out var at) ? at : default;

        private void ScrollTo(Float2 at, bool snap = false)
        {
            at = new Float2(Math.Clamp(at.X, 0, Max.X), Math.Clamp(at.Y, 0, Max.Y));
            Pass.ScrollTargets[Node.Id] = at;
            if (snap) Pass.ScrollOffsets[Node.Id] = at;
        }

        private void Run(InteractionTrigger trigger) => Pass.Runtime.Raise(Doc, Node, trigger);

        private void FromPointer(ElementEvent e)
        {
            var fraction = new Float2(
                e.ElementRect.Size.X > 0 ? e.RelativePosition.X / e.ElementRect.Size.X : 0,
                e.ElementRect.Size.Y > 0 ? e.RelativePosition.Y / e.ElementRect.Size.Y : 0);
            foreach (var interaction in Node.Interactions)
                if (interaction.Action == InteractionAction.SetFromPointer)
                    Pass.Runtime.Run(Doc, interaction, Node, fraction);
        }
    }

    private Hooks HooksFor(DesignNode node, RenderPass pass)
    {
        if (!_hooks.TryGetValue(node, out var hooks) || !ReferenceEquals(hooks.Pass, pass) || !ReferenceEquals(hooks.Doc, _doc))
        {
            hooks = new Hooks(node, pass, _doc);
            _hooks.AddOrUpdate(node, hooks);
        }
        hooks.Paper = _paper;
        return hooks;
    }

    public static readonly UiState[] StateOrder = { UiState.Hovered, UiState.Focused, UiState.Pressed };

    /// <summary>
    /// Builds the screen inside the current Paper parent, scaled from the device resolution down to
    /// the screen's logical size the same way a game would, and with responsive queries answering
    /// for that logical size.
    /// </summary>
    public void RenderScreen(Paper paper, DesignDocument doc, RenderPass pass)
    {
        _paper = paper;
        _doc = doc;
        foreach (var name in _definedBreakpoints)
            if (doc.FindBreakpoint(name) == null)
                paper.RemoveBreakpoint(name);
        _definedBreakpoints.Clear();
        foreach (var bp in doc.Breakpoints)
        {
            paper.DefineBreakpoint(bp.Id, bp.Range);
            _definedBreakpoints.Add(bp.Id);
        }

        // Fallbacks join the Paper's font system for good: it has one list for all text
        foreach (var fallback in _assets.Fallbacks) paper.AddFallbackFont(fallback);

        var screen = pass.Screen;
        pass.UiScale = screen.ScaleFor(pass.DeviceWidth, pass.DeviceHeight);
        pass.LogicalWidth = pass.DeviceWidth / pass.UiScale;
        pass.LogicalHeight = pass.DeviceHeight / pass.UiScale;
        _safe = pass.Safe;
        if (pass.Runtime != null && !pass.Design && float.IsNaN(pass.Runtime.ScreenShownAt))
            pass.Runtime.ScreenShownAt = paper.Time;
        pass.ElementIds.Clear();
        _painted.Clear();
        foreach (var id in pass.PaintOrder) _painted.Add(id);
        _unpainted.Clear();
        foreach (var id in pass.Layouts.Keys)
            if (!_painted.Contains(id)) _unpainted.Add(id);
        foreach (var id in _unpainted) pass.Layouts.Remove(id);
        pass.PaintOrder.Clear();
        pass.Focusables.Clear();
        if (pass.Runtime != null && !pass.Design) pass.Runtime.FocusedNode = null;

        using var viewport = paper.PushViewport(pass.LogicalWidth, pass.LogicalHeight);
        pass.MatchedBreakpoints.Clear();
        foreach (var bp in doc.Breakpoints)
            if (paper.IsBreakpoint(bp.Id))
                pass.MatchedBreakpoints.Add(bp.Id);

        var root = paper.Box(screen.Root.Id)
            .PositionType(PositionType.SelfDirected)
            .AnchorLeft(0).AnchorTop(0)
            .Width(pass.LogicalWidth).Height(pass.LogicalHeight)
            .Clip();
        if (pass.UiScale != 1f)
            root.Scale(pass.UiScale).TransformOrigin(0, 0);

        EmitNode(root, screen.Root, pass, true, false);
        if (pass.Runtime != null && !pass.Design) pass.Runtime.RaiseFocusChanges(doc);
    }

    private void Emit(DesignNode node, RenderPass pass, bool parentAuto)
    {
        if (pass.Design && node.EditorHidden)
            return;
        var b = _paper.Box(node.Id);
        EmitNode(b, node, pass, false, parentAuto);
    }

    private void EmitNode(ElementBuilder b, DesignNode node, RenderPass pass, bool isRoot, bool parentAuto)
    {
        int id = b.Handle.Data.ID;
        pass.ElementIds[node.Id] = id;
        pass.PaintOrder.Add(node.Id);

        if (ResolveForBreakpoints<bool>(node, P.HookToParent, pass.MatchedBreakpoints)) b.HookToParent();

        Resolve(node, pass, id);
        float leaving = float.NaN;
        if (!pass.Design)
        {
            bool visible = Get<bool>(P.Visible);
            pass.Runtime.Resolved[node.Id] = visible;
            if (pass.Runtime.Visibility.TryGetValue(node.Id, out bool toggled)) visible = toggled;
            if (!visible && !Leaving(node, pass, out leaving))
            {
                b.Visible(false);
                return;
            }
        }
        ApplyBehaviour(b, node, pass);
        if (!float.IsNaN(leaving)) b.IsNotInteractable();
        if (!isRoot) ApplySelf(b, node, parentAuto);
        ApplyContainer(b, node);
        ApplyVisual(b);
        ApplyTransform(b);
        if (pass.Animate) ApplyIdle(b);
        ApplyAppear(b, node, pass);
        if (!float.IsNaN(leaving)) Animate(b, Get<AppearAnimation>(P.Disappear), 1f - Easing.EaseIn(leaving), 1f - leaving);
        if (!pass.Design) ApplyTransitions(b, node);
        ApplyContent(b, node, pass);

        b.OnPostLayout((pass, node.Id), static (s, h, r) => s.pass.Layouts[s.Item2] = new NodeLayout
        {
            Rect = r,
            Content = new Rect(r.Min.X + h.Data.ContentRect.Min.X, r.Min.Y + h.Data.ContentRect.Min.Y,
                r.Min.X + h.Data.ContentRect.Max.X, r.Min.Y + h.Data.ContentRect.Max.Y),
        });

        if (pass.TrackTransforms.Contains(node.Id))
        {
            var handle = b.Handle;
            string nodeId = node.Id;
            _paper.Draw(ref handle, (canvas, r) => pass.Transforms[nodeId] = canvas.GetTransform());
        }

        if (!pass.Design && node.Interactions.Count > 0)
            WireInteractions(b, node, pass);

        if (!pass.Design && pass.PaperNavigation)
        {
            if (node.Kind != NodeKind.Input && (Get<bool>(P.Focusable) || node.Interactions.Any(i => i.Trigger == InteractionTrigger.Click)))
            {
                b.Navigable();
                if (Get<bool>(P.DefaultFocus)) b.DefaultFocus();
            }
            if (_paper.IsElementFocusWithin(id) && (pass.Runtime.FocusedNode == null || node.Parent != null && pass.Runtime.FocusedNode == node.Parent.Id))
                pass.Runtime.FocusedNode = node.Id;
        }
        else if (!pass.Design)
        {
            if (Get<bool>(P.Focusable) || node.Kind == NodeKind.Input || node.Interactions.Any(i => i.Trigger == InteractionTrigger.Click))
            {
                pass.Focusables.Add(node.Id);
                if (Get<bool>(P.DefaultFocus) && pass.Runtime.PendingFocus == "")
                    pass.Runtime.PendingFocus = node.Id;
            }
            if (pass.Runtime.PendingFocus == node.Id)
            {
                _paper.SetFocus(node.Kind == NodeKind.Input && b.Handle.Data.ChildIndices.Count > 0 ? new ElementHandle(_paper, b.Handle.Data.ChildIndices[0]) : b.Handle);
                pass.Runtime.PendingFocus = null;
                RevealInScrolls(node, pass);
            }
            if (_paper.IsElementFocusWithin(id) && (pass.Runtime.FocusedNode == null || node.Parent != null && pass.Runtime.FocusedNode == node.Parent.Id))
                pass.Runtime.FocusedNode = node.Id;
        }

        var scroll = node.IsContainer ? Get<ScrollMode>(P.Scroll) : ScrollMode.None;
        if (node.Children.Count == 0 && scroll == ScrollMode.None) return;
        bool auto = Get<bool>(P.AutoLayout);
        using (b.Enter())
        {
            if (scroll == ScrollMode.None)
            {
                foreach (var child in node.Children)
                    Emit(child, pass, auto);
                return;
            }
            var content = ScrollContent(b, node, pass, scroll);
            using (content.Enter())
                foreach (var child in node.Children)
                    Emit(child, pass, auto);
        }
    }

    /// <summary>Scrolls every scrolling frame around a node so the node is in view, for keyboard and gamepad focus.</summary>
    private static void RevealInScrolls(DesignNode node, RenderPass pass)
    {
        if (!pass.Layouts.TryGetValue(node.Id, out var target)) return;
        for (var a = node.Parent; a != null; a = a.Parent)
        {
            if (!pass.Layouts.TryGetValue(a.Id, out var frame) || !pass.ScrollTargets.TryGetValue(a.Id, out var scroll)) continue;
            var view = frame.Content;
            float dy = target.Rect.Min.Y < view.Min.Y ? target.Rect.Min.Y - view.Min.Y : target.Rect.Max.Y > view.Max.Y ? target.Rect.Max.Y - view.Max.Y : 0;
            float dx = target.Rect.Min.X < view.Min.X ? target.Rect.Min.X - view.Min.X : target.Rect.Max.X > view.Max.X ? target.Rect.Max.X - view.Max.X : 0;
            pass.ScrollTargets[a.Id] = new Float2(MathF.Max(0, scroll.X + dx), MathF.Max(0, scroll.Y + dy));
        }
    }

    /// <summary>
    /// A scrolling frame keeps its look and clip, and its children move into a content box that is
    /// offset through layout. So everything inside stays pickable and measured where it is drawn.
    /// </summary>
    private ElementBuilder ScrollContent(ElementBuilder frame, DesignNode node, RenderPass pass, ScrollMode mode)
    {
        bool vertical = mode is ScrollMode.Vertical or ScrollMode.Both;
        bool horizontal = mode is ScrollMode.Horizontal or ScrollMode.Both;
        string id = node.Id;
        var viewport = pass.Layouts.TryGetValue(id, out var l) ? l.Content.Size : default;
        var contentSize = pass.ScrollContent.TryGetValue(id, out var cs) ? cs : default;
        var max = new Float2(horizontal ? MathF.Max(0, contentSize.X - viewport.X) : 0, vertical ? MathF.Max(0, contentSize.Y - viewport.Y) : 0);

        var target = pass.Design ? max * node.ScrollPreview : pass.ScrollTargets.TryGetValue(id, out var t) ? t : default;
        target = new Float2(Math.Clamp(target.X, 0, max.X), Math.Clamp(target.Y, 0, max.Y));
        pass.ScrollTargets[id] = target;
        var offset = pass.ScrollOffsets.TryGetValue(id, out var o) ? o : target;
        offset = pass.Design ? target : offset + (target - offset) * (1f - MathF.Exp(-_paper.DeltaTime * 18f));
        pass.ScrollOffsets[id] = offset;

        var content = _paper.Box("scrollContent").PositionType(PositionType.SelfDirected);
        if (vertical && !horizontal) content.AnchorLeft(0).AnchorRight(0).AnchorTop(-offset.Y).Height(UnitValue.Auto);
        else if (horizontal && !vertical) content.AnchorTop(0).AnchorBottom(0).AnchorLeft(-offset.X).Width(UnitValue.Auto);
        else content.AnchorLeft(-offset.X).AnchorTop(-offset.Y).Width(UnitValue.Auto).Height(UnitValue.Auto);
        ApplyLayout(content, node);
        content.OnPostLayout((pass, id), static (s, h, r) => s.pass.ScrollContent[s.id] = r.Size);
        if (pass.Design)
        {
            Scrollbars(frame, null, max, viewport, contentSize, offset);
            return content;
        }

        var hooks = HooksFor(node, pass);
        hooks.Horizontal = horizontal;
        hooks.Vertical = vertical;
        hooks.Max = max;
        hooks.Viewport = viewport;
        hooks.Content = contentSize;
        if (pass.PaperNavigation) frame.OnScrollIntoView(hooks.Reveal);
        frame.OnScroll(hooks.Scroll);
        Scrollbars(frame, hooks, max, viewport, contentSize, offset);
        return content;
    }

    // A thumb along each scrolling edge, sized to how much of the content shows, dragged to scroll outside designing
    private void Scrollbars(ElementBuilder frame, Hooks hooks, Float2 max, Float2 viewport, Float2 content, Float2 offset)
    {
        float barWidth = Get<float>(P.ScrollbarWidth);
        if (barWidth <= 0) return;
        var color = Get<Color>(P.ScrollbarColor);
        if (max.Y > 0 && content.Y > 0)
        {
            float track = viewport.Y - 4;
            float thumb = MathF.Max(24, track * viewport.Y / content.Y);
            var bar = _paper.Box("scrollbar").PositionType(PositionType.SelfDirected)
                .AnchorRight(2).AnchorTop(2 + (track - thumb) * offset.Y / max.Y)
                .Width(barWidth).Height(thumb).Rounded(barWidth * 0.5f).BackgroundColor(color).Layer(Layer.Base);
            if (hooks == null) bar.IsNotInteractable();
            else bar.Cursor(PaperCursor.Grab).OnDragging(hooks.BarY);
        }
        if (max.X > 0 && content.X > 0)
        {
            float track = viewport.X - 4;
            float thumb = MathF.Max(24, track * viewport.X / content.X);
            var bar = _paper.Box("scrollbarX").PositionType(PositionType.SelfDirected)
                .AnchorBottom(2).AnchorLeft(2 + (track - thumb) * offset.X / max.X)
                .Height(barWidth).Width(thumb).Rounded(barWidth * 0.5f).BackgroundColor(color).Layer(Layer.Base);
            if (hooks == null) bar.IsNotInteractable();
            else bar.Cursor(PaperCursor.Grab).OnDragging(hooks.BarX);
        }
    }

    #region Resolution

    private void Resolve(DesignNode node, RenderPass pass, int elementId)
    {
        _eff.Clear();
        _used.Clear();
        Merge(node.Base);
        foreach (var layer in node.Overrides)
            foreach (var key in layer.Values.Keys)
                _used.Add(key);

        foreach (var bp in pass.MatchedBreakpoints)
            Merge(node.FindLayer(bp, UiState.Normal));

        foreach (var state in StateOrder)
        {
            if (!IsInState(node, pass, elementId, state)) continue;
            Merge(node.FindLayer(null, state));
            foreach (var bp in pass.MatchedBreakpoints)
                Merge(node.FindLayer(bp, state));
        }

        if (pass.Variables != null)
            foreach (var binding in node.Bindings)
                if (pass.Variables.Evaluate(_doc, node, binding) is { } value)
                {
                    _eff[binding.Prop] = value;
                    _used.Add(binding.Prop);
                }
    }

    private bool IsInState(DesignNode node, RenderPass pass, int id, UiState state)
    {
        if (pass.Design)
        {
            if (pass.ForcedNode == null || !(pass.ForcedState == state || pass.ForcedState == UiState.Pressed && state == UiState.Hovered)) return false;
            for (var n = node; n != null; n = n.Parent)
            {
                if (n.Id == pass.ForcedNode) return true;
                if (!ResolveForBreakpoints<bool>(n, P.HookToParent, pass.MatchedBreakpoints)) return false;
            }
            return false;
        }
        return state switch
        {
            UiState.Hovered => _paper.IsElementHovered(id),
            UiState.Pressed => _paper.IsElementActive(id),
            UiState.Focused => _paper.IsElementFocusWithin(FocusElement(node, pass, id))
                && ((pass.PaperNavigation ? _paper.IsNavigationActive : pass.Runtime?.KeyboardFocus != false) || node.Kind == NodeKind.Input),
            _ => false,
        };
    }

    // A node sharing its parent's state takes focus from the nearest parent that does not
    private static int FocusElement(DesignNode node, RenderPass pass, int id)
    {
        for (var n = node; n.Parent != null && ResolveForBreakpoints<bool>(n, P.HookToParent, pass.MatchedBreakpoints); n = n.Parent)
        {
            if (!pass.ElementIds.TryGetValue(n.Parent.Id, out int parent)) break;
            id = parent;
        }
        return id;
    }

    /// <summary>A node's normal state value on a screen matching <paramref name="breakpoints"/>.</summary>
    public static T ResolveForBreakpoints<T>(DesignNode node, P p, IReadOnlyList<string> breakpoints)
    {
        object value = node.Base.Values.TryGetValue(p, out var v) ? v : Props.Info(p).Default;
        foreach (var bp in breakpoints)
            if (node.FindLayer(bp, UiState.Normal) is { } layer && layer.Values.TryGetValue(p, out var lv))
                value = lv;
        return (T)value;
    }

    /// <summary>The value a node shows when edited in one breakpoint and state, for the inspector.</summary>
    public static T ResolveFor<T>(DesignNode node, P p, string breakpoint, UiState state)
    {
        object value = node.Base.Values.TryGetValue(p, out var v) ? v : Props.Info(p).Default;
        void Take(StyleLayer layer)
        {
            if (layer != null && layer.Values.TryGetValue(p, out var lv)) value = lv;
        }
        if (breakpoint != null) Take(node.FindLayer(breakpoint, UiState.Normal));
        if (state != UiState.Normal)
        {
            Take(node.FindLayer(null, state));
            if (breakpoint != null) Take(node.FindLayer(breakpoint, state));
        }
        return (T)value;
    }

    private void Merge(StyleLayer layer)
    {
        if (layer == null) return;
        foreach (var kv in layer.Values)
        {
            _eff[kv.Key] = kv.Value;
            _used.Add(kv.Key);
        }
    }

    private T Get<T>(P p) => _eff.TryGetValue(p, out var v) ? (T)v : Props.Default<T>(p);
    private bool Has(P p) => _used.Contains(p);

    #endregion

    #region Apply

    private bool _fadedHidden;

    private void ApplyBehaviour(ElementBuilder b, DesignNode node, RenderPass pass)
    {
        _fadedHidden = false;
        if (pass.Design || !Get<bool>(P.Interactable)) b.IsNotInteractable();
        if (!pass.Design && Has(P.Cursor)) b.Cursor(Get<PaperCursor>(P.Cursor));
        if (Has(P.Layer)) b.Layer(Get<int>(P.Layer));
        if (Has(P.Visible) && !Get<bool>(P.Visible) && pass.Design)
        {
            if (pass.Selected.Contains(node.Id))
            {
                b.Opacity(0.3f);
                _fadedHidden = true;
            }
            else b.Visible(false);
        }
    }

    private Float4 _safe;

    private void ApplySelf(ElementBuilder b, DesignNode node, bool parentAuto)
    {
        bool absolute = !parentAuto || Get<bool>(P.Absolute);
        // The screen root is inset by the safe area. A child of it can reach the real edges instead.
        var reach = node.Parent?.Parent == null && Get<bool>(P.IgnoreSafeArea) ? _safe : default;
        UnitValue width = Get<UnitValue>(P.Width), height = Get<UnitValue>(P.Height);

        if (absolute)
        {
            b.PositionType(PositionType.SelfDirected);
            switch (Get<HConstraint>(P.ConstraintH))
            {
                case HConstraint.Left: b.AnchorLeft(Get<float>(P.PosLeft) - reach.X).Width(width); break;
                case HConstraint.Right: b.AnchorRight(Get<float>(P.PosRight) - reach.Z).Width(width); break;
                case HConstraint.LeftRight: b.AnchorLeft(Get<float>(P.PosLeft) - reach.X).AnchorRight(Get<float>(P.PosRight) - reach.Z); break;
                case HConstraint.Center:
                    float cx = Get<float>(P.CenterX) - (reach.X - reach.Z) * 0.5f;
                    b.Width(width);
                    b.SetStyleProperty(GuiProp.Left, new UnitValue(MathF.Max(0, cx * 2), 0, 1));
                    b.SetStyleProperty(GuiProp.Right, new UnitValue(MathF.Max(0, -cx * 2), 0, 1));
                    break;
            }
            switch (Get<VConstraint>(P.ConstraintV))
            {
                case VConstraint.Top: b.AnchorTop(Get<float>(P.PosTop) - reach.Y).Height(height); break;
                case VConstraint.Bottom: b.AnchorBottom(Get<float>(P.PosBottom) - reach.W).Height(height); break;
                case VConstraint.TopBottom: b.AnchorTop(Get<float>(P.PosTop) - reach.Y).AnchorBottom(Get<float>(P.PosBottom) - reach.W); break;
                case VConstraint.Center:
                    float cy = Get<float>(P.CenterY) - (reach.Y - reach.W) * 0.5f;
                    b.Height(height);
                    b.SetStyleProperty(GuiProp.Top, new UnitValue(MathF.Max(0, cy * 2), 0, 1));
                    b.SetStyleProperty(GuiProp.Bottom, new UnitValue(MathF.Max(0, -cy * 2), 0, 1));
                    break;
            }
        }
        else
        {
            b.Width(width).Height(height);
            if (Has(P.MarginLeft)) b.SetStyleProperty(GuiProp.Left, Get<UnitValue>(P.MarginLeft));
            if (Has(P.MarginRight)) b.SetStyleProperty(GuiProp.Right, Get<UnitValue>(P.MarginRight));
            if (Has(P.MarginTop)) b.SetStyleProperty(GuiProp.Top, Get<UnitValue>(P.MarginTop));
            if (Has(P.MarginBottom)) b.SetStyleProperty(GuiProp.Bottom, Get<UnitValue>(P.MarginBottom));
            var self = Get<SelfAlign>(P.AlignSelf);
            if (self != SelfAlign.Auto) b.AlignSelf((LayoutAlignment)(self - 1));
        }

        if (Has(P.MinWidth)) b.MinWidth(Get<UnitValue>(P.MinWidth));
        if (Has(P.MaxWidth)) b.MaxWidth(Get<UnitValue>(P.MaxWidth));
        if (Has(P.MinHeight)) b.MinHeight(Get<UnitValue>(P.MinHeight));
        if (Has(P.MaxHeight)) b.MaxHeight(Get<UnitValue>(P.MaxHeight));
        float aspect = Get<float>(P.AspectRatio);
        if (aspect > 0) b.AspectRatio(aspect);
    }

    private void ApplyContainer(ElementBuilder b, DesignNode node)
    {
        if (node.IsContainer && Get<ScrollMode>(P.Scroll) != ScrollMode.None)
        {
            b.Clip();
            return;
        }
        ApplyLayout(b, node);
        if (Get<bool>(P.Clip)) b.Clip();
    }

    /// <summary>Auto layout and padding. A scrolling frame puts these on its content box instead of itself.</summary>
    private void ApplyLayout(ElementBuilder b, DesignNode node)
    {
        if (node.IsContainer && Get<bool>(P.AutoLayout))
        {
            b.LayoutType(Get<LayoutType>(P.Direction));
            if (Get<bool>(P.Wrap)) b.WrapContent();
            if (Get<bool>(P.Reverse)) b.ReverseLayout();
            if (Get<LayoutType>(P.Direction) == LayoutType.Grid) b.Columns(Math.Max(1, Get<int>(P.Columns)));
            b.AlignItems(Get<LayoutAlignment>(P.AlignItems));
            b.JustifyContent(Get<LayoutJustification>(P.Justify));
            b.Gap(Get<float>(P.Gap));
            if (Has(P.LineGap)) b.LineGap(Get<float>(P.LineGap));
        }
        var safe = node.Parent == null ? _safe : default;
        b.Padding(Get<UnitValue>(P.PaddingLeft) + UnitValue.Pixels(safe.X), Get<UnitValue>(P.PaddingRight) + UnitValue.Pixels(safe.Z),
            Get<UnitValue>(P.PaddingTop) + UnitValue.Pixels(safe.Y), Get<UnitValue>(P.PaddingBottom) + UnitValue.Pixels(safe.W));
    }

    private void ApplyVisual(ElementBuilder b)
    {
        b.BackgroundColor(Get<Color>(P.BackgroundColor));
        var gradient = Get<Gradient>(P.Gradient);
        if (gradient.Type != GradientType.None) b.SetStyleProperty(GuiProp.BackgroundGradient, gradient);
        var bgImage = _assets.Image(Get<string>(P.BackgroundImage));
        if (bgImage != null) b.BackgroundImage(bgImage);

        float borderWidth = Get<float>(P.BorderWidth);
        if (borderWidth > 0 || Has(P.BorderWidth)) b.BorderWidth(borderWidth).BorderColor(Get<Color>(P.BorderColor));
        var r = Get<Float4>(P.Radius);
        if (Has(P.Radius)) b.Rounded(r.X, r.Y, r.Z, r.W);
        if (Has(P.Shadow)) b.BoxShadow(Get<BoxShadow>(P.Shadow));
        if (Has(P.BackdropBlur)) b.BackdropBlur(Get<float>(P.BackdropBlur));
        if (Has(P.Opacity) && !_fadedHidden) b.Opacity(Math.Clamp(Get<float>(P.Opacity), 0f, 1f));
    }

    private void ApplyTransform(ElementBuilder b)
    {
        if (Has(P.TranslateX)) b.TranslateX(Get<float>(P.TranslateX));
        if (Has(P.TranslateY)) b.TranslateY(Get<float>(P.TranslateY));
        if (Has(P.ScaleX)) b.ScaleX(Get<float>(P.ScaleX));
        if (Has(P.ScaleY)) b.ScaleY(Get<float>(P.ScaleY));
        if (Has(P.Rotate)) b.Rotate(Get<float>(P.Rotate));
        if (Has(P.SkewX)) b.SkewX(Get<float>(P.SkewX));
        if (Has(P.SkewY)) b.SkewY(Get<float>(P.SkewY));
        if (Has(P.OriginX) || Has(P.OriginY)) b.TransformOrigin(Get<float>(P.OriginX), Get<float>(P.OriginY));
    }

    /// <summary>Looping motion layered on top of the node's own transform and opacity. Amount 1 is a sensible default strength for each kind.</summary>
    private void ApplyIdle(ElementBuilder b)
    {
        var idle = Get<IdleAnimation>(P.Idle);
        if (idle == IdleAnimation.None) return;
        float amount = Get<float>(P.IdleAmount);
        float phase = _paper.Time * Get<float>(P.IdleSpeed) * MathF.Tau;
        float wave = MathF.Sin(phase);
        switch (idle)
        {
            case IdleAnimation.Pulse:
                float s = 1f + (wave * 0.5f + 0.5f) * 0.06f * amount;
                b.ScaleX(Get<float>(P.ScaleX) * s).ScaleY(Get<float>(P.ScaleY) * s);
                break;
            case IdleAnimation.Spin:
                b.Rotate(Get<float>(P.Rotate) + _paper.Time * Get<float>(P.IdleSpeed) * 360f * amount);
                break;
            case IdleAnimation.Bob:
                b.TranslateY(Get<float>(P.TranslateY) + wave * 8f * amount);
                break;
            case IdleAnimation.Sway:
                b.Rotate(Get<float>(P.Rotate) + wave * 6f * amount);
                break;
            case IdleAnimation.Blink:
                b.Opacity(Math.Clamp(Get<float>(P.Opacity) * (1f - (wave * 0.5f + 0.5f) * 0.6f * Math.Clamp(amount, 0f, 1.6f)), 0f, 1f));
                break;
        }
    }

    /// <summary>Fades, slides or pops a layer in when its screen opens or an interaction shows it.</summary>
    private void ApplyAppear(ElementBuilder b, DesignNode node, RenderPass pass)
    {
        var kind = Get<AppearAnimation>(P.Appear);
        if (kind == AppearAnimation.None) return;
        float start = pass.Design ? pass.AppearStart : pass.Runtime.ScreenShownAt;
        if (!pass.Design && pass.Runtime.ShownAt.TryGetValue(node.Id, out float shown))
        {
            if (float.IsNaN(shown)) pass.Runtime.ShownAt[node.Id] = shown = _paper.Time;
            start = shown;
        }
        if (float.IsNaN(start)) return;
        float t = Math.Clamp((_paper.Time - start - Get<float>(P.AppearDelay)) / MathF.Max(0.01f, Get<float>(P.AppearDuration)), 0f, 1f);
        if (t < 1f) Animate(b, kind, Easing.CubicOut(t), t);
    }

    /// <summary>How far a hidden layer is through its disappear animation, false once it is done or has none.</summary>
    private bool Leaving(DesignNode node, RenderPass pass, out float t)
    {
        t = float.NaN;
        if (!pass.Runtime.HiddenAt.TryGetValue(node.Id, out float hidden)) return false;
        if (Get<AppearAnimation>(P.Disappear) == AppearAnimation.None)
        {
            pass.Runtime.HiddenAt.Remove(node.Id);
            return false;
        }
        if (float.IsNaN(hidden)) pass.Runtime.HiddenAt[node.Id] = hidden = _paper.Time;
        t = Math.Clamp((_paper.Time - hidden) / MathF.Max(0.01f, Get<float>(P.DisappearDuration)), 0f, 1f);
        if (t < 1f) return true;
        pass.Runtime.HiddenAt.Remove(node.Id);
        t = float.NaN;
        return false;
    }

    // Poses a layer part way in, e from hidden at 0 to fully shown at 1
    private void Animate(ElementBuilder b, AppearAnimation kind, float e, float t)
    {
        b.Opacity(Get<float>(P.Opacity) * e);
        float slide = (1f - e) * 48f;
        switch (kind)
        {
            case AppearAnimation.SlideUp: b.TranslateY(Get<float>(P.TranslateY) + slide); break;
            case AppearAnimation.SlideDown: b.TranslateY(Get<float>(P.TranslateY) - slide); break;
            case AppearAnimation.SlideLeft: b.TranslateX(Get<float>(P.TranslateX) + slide); break;
            case AppearAnimation.SlideRight: b.TranslateX(Get<float>(P.TranslateX) - slide); break;
            case AppearAnimation.Pop:
                float s = 0.85f + 0.15f * Easing.BackOut(t);
                b.ScaleX(Get<float>(P.ScaleX) * s).ScaleY(Get<float>(P.ScaleY) * s);
                break;
        }
    }

    private static readonly (P prop, GuiProp gui)[] s_transitionMap =
    {
        (P.Width, GuiProp.Width), (P.Height, GuiProp.Height),
        (P.MinWidth, GuiProp.MinWidth), (P.MinHeight, GuiProp.MinHeight),
        (P.MarginLeft, GuiProp.Left), (P.MarginRight, GuiProp.Right), (P.MarginTop, GuiProp.Top), (P.MarginBottom, GuiProp.Bottom),
        (P.CenterX, GuiProp.Left), (P.CenterX, GuiProp.Right), (P.CenterY, GuiProp.Top), (P.CenterY, GuiProp.Bottom),
        (P.PosLeft, GuiProp.AnchorLeft), (P.PosRight, GuiProp.AnchorRight), (P.PosTop, GuiProp.AnchorTop), (P.PosBottom, GuiProp.AnchorBottom),
        (P.PaddingLeft, GuiProp.PaddingLeft), (P.PaddingRight, GuiProp.PaddingRight), (P.PaddingTop, GuiProp.PaddingTop), (P.PaddingBottom, GuiProp.PaddingBottom),
        (P.Gap, GuiProp.Gap), (P.LineGap, GuiProp.LineGap),
        (P.BackgroundColor, GuiProp.BackgroundColor), (P.Gradient, GuiProp.BackgroundGradient),
        (P.BorderColor, GuiProp.BorderColor), (P.BorderWidth, GuiProp.BorderWidth), (P.Radius, GuiProp.Rounded),
        (P.Shadow, GuiProp.BoxShadow), (P.BackdropBlur, GuiProp.BackdropBlur), (P.Opacity, GuiProp.Opacity),
        (P.TranslateX, GuiProp.TranslateX), (P.TranslateY, GuiProp.TranslateY), (P.ScaleX, GuiProp.ScaleX), (P.ScaleY, GuiProp.ScaleY),
        (P.Rotate, GuiProp.Rotate), (P.SkewX, GuiProp.SkewX), (P.SkewY, GuiProp.SkewY), (P.OriginX, GuiProp.OriginX), (P.OriginY, GuiProp.OriginY),
        (P.TextColor, GuiProp.TextColor), (P.FontSize, GuiProp.FontSize), (P.LetterSpacing, GuiProp.LetterSpacing),
        (P.WordSpacing, GuiProp.WordSpacing), (P.LineHeight, GuiProp.LineHeight),
    };

    private void ApplyTransitions(ElementBuilder b, DesignNode node)
    {
        float duration = Get<float>(P.TransitionDuration);
        if (duration <= 0) return;
        var easing = EasingFor(Get<TransitionEase>(P.TransitionEase));
        foreach (var (prop, gui) in s_transitionMap)
            if (Has(prop))
                b.Transition(gui, duration, easing);
    }

    public static Func<float, float> EasingFor(TransitionEase ease) => ease switch
    {
        TransitionEase.EaseIn => Easing.EaseIn,
        TransitionEase.EaseOut => Easing.EaseOut,
        TransitionEase.EaseInOut => Easing.EaseInOut,
        TransitionEase.SineInOut => Easing.SineInOut,
        TransitionEase.CubicOut => Easing.CubicOut,
        TransitionEase.BackOut => Easing.BackOut,
        TransitionEase.ElasticOut => Easing.ElasticOut,
        TransitionEase.BounceOut => Easing.BounceOut,
        _ => null,
    };

    private void ApplyContent(ElementBuilder b, DesignNode node, RenderPass pass)
    {
        switch (node.Kind)
        {
            case NodeKind.Text:
                ApplyTextStyle(b);
                var font = _assets.Font(Get<string>(P.Font));
                if (node.Id == pass.EditingText) b.TextColor(Color.Transparent);
                string text = Get<string>(P.Text);
                if (pass.Variables != null && node.Id != pass.EditingText) text = pass.Variables.Template(_doc, node, text);
                b.Text(text, font)
                    .Alignment(Get<TextAlignment>(P.TextAlign))
                    .Wrap(Get<TextWrapMode>(P.TextWrap));
                if (Get<bool>(P.Truncate)) b.TextTruncate();
                if (Get<bool>(P.RichText)) b.RichText(_assets.Font(FontVariant(font, "Bold")), null, null, _assets.Font("JetBrainsMono"));
                break;

            case NodeKind.Image:
                var tex = _assets.Image(Get<string>(P.Image));
                if (tex != null)
                    b.Image(tex, (Color32)Get<Color>(P.ImageTint), 0f, null, Get<ImageScaleMode>(P.ImageScale));
                else if (pass.Design)
                {
                    var handle = b.Handle;
                    _paper.Draw(ref handle, DrawMissingImage);
                }
                break;

            case NodeKind.Input:
                bool multiline = Get<bool>(P.Multiline);
                var settings = ElementBuilder.TextInputSettings.Default;
                settings.Font = _assets.Font(Get<string>(P.Font));
                settings.TextColor = Get<Color>(P.TextColor);
                settings.Placeholder = pass.Variables != null ? pass.Variables.Template(_doc, node, Get<string>(P.Placeholder)) : Get<string>(P.Placeholder);
                var pc = Get<Color>(P.TextColor);
                settings.PlaceholderColor = new Color(pc.R, pc.G, pc.B, pc.A * 0.45f);
                if (Get<bool>(P.Password)) settings.MaskChar = '*';
                string value = pass.Runtime != null && pass.Runtime.Inputs.TryGetValue(node.Id, out var typed) ? typed : Get<string>(P.Text);
                var inputHooks = pass.Runtime == null ? null : HooksFor(node, pass);
                Action<string> onChange = inputHooks?.Typed;

                if (!multiline) b.JustifyContent(LayoutJustification.Center);
                using (b.Enter())
                {
                    float lineHeight = Get<float>(P.FontSize) * MathF.Max(1f, Get<float>(P.LineHeight)) * 1.2f;
                    var field = _paper.Box("field").Width(UnitValue.Stretch()).Height(multiline ? UnitValue.Stretch() : UnitValue.Pixels(lineHeight));
                    if (pass.Design) field.IsNotInteractable();
                    ApplyTextStyle(field);
                    if (multiline) field.TextArea(value, settings, onChange);
                    else field.TextField(value, settings, onChange);
                    if (!pass.Design)
                    {
                        inputHooks.Field = field.Handle;
                        b.OnPress(inputHooks.FieldPress);
                        if (!multiline) field.OnKeyPressed(inputHooks.FieldKey);
                        if (pass.PaperNavigation)
                        {
                            field.Navigable();
                            if (Get<bool>(P.DefaultFocus)) field.DefaultFocus();
                        }
                    }
                }
                break;
        }
    }

    private string FontVariant(FontFile font, string suffix)
    {
        if (_fontVariants.TryGetValue((font, suffix), out var known)) return known;
        string found = null;
        foreach (var kv in _assets.Fonts)
            if (kv.Value == font)
            {
                int space = kv.Key.IndexOf(' ');
                string candidate = (space < 0 ? kv.Key : kv.Key[..space]) + " " + suffix;
                found = _assets.Fonts.ContainsKey(candidate) ? candidate : kv.Key;
                break;
            }
        _fontVariants[(font, suffix)] = found;
        return found;
    }

    private void ApplyTextStyle(ElementBuilder b)
    {
        b.FontSize(Get<float>(P.FontSize)).TextColor(Get<Color>(P.TextColor)).TextQuality(Get<FontQuality>(P.TextQuality));
        if (Has(P.LetterSpacing)) b.LetterSpacing(Get<float>(P.LetterSpacing));
        if (Has(P.WordSpacing)) b.WordSpacing(Get<float>(P.WordSpacing));
        if (Has(P.LineHeight)) b.LineHeight(Get<float>(P.LineHeight));
        var outline = Get<Color>(P.TextOutlineColor);
        float outlineWidth = Get<float>(P.TextOutlineWidth);
        if (outline.A > 0 && outlineWidth > 0) b.TextOutline(outline, outlineWidth);
        var shadow = Get<Color>(P.TextShadowColor);
        if (shadow.A > 0) b.TextShadow(shadow, Get<float>(P.TextShadowX), Get<float>(P.TextShadowY));
    }

    private static void DrawMissingImage(Canvas canvas, Rect r)
    {
        canvas.RectFilled(r.Min.X, r.Min.Y, r.Size.X, r.Size.Y, Color32.FromArgb(40, 255, 255, 255));
        canvas.SetStrokeColor(Color32.FromArgb(90, 255, 255, 255));
        canvas.SetStrokeWidth(1f);
        canvas.BeginPath();
        canvas.MoveTo(r.Min.X, r.Min.Y);
        canvas.LineTo(r.Max.X, r.Max.Y);
        canvas.MoveTo(r.Max.X, r.Min.Y);
        canvas.LineTo(r.Min.X, r.Max.Y);
        canvas.Stroke();
    }

    #endregion

    private void WireInteractions(ElementBuilder b, DesignNode node, RenderPass pass)
    {
        bool click = false, enter = false, leave = false, pointer = false, focus = false;
        foreach (var interaction in node.Interactions)
        {
            if (interaction.Action == InteractionAction.SetFromPointer) pointer = true;
            else if (interaction.Trigger == InteractionTrigger.Click) click = true;
            else if (interaction.Trigger == InteractionTrigger.PointerEnter) enter = true;
            else if (interaction.Trigger == InteractionTrigger.PointerLeave) leave = true;
            else if (interaction.Trigger is InteractionTrigger.Focus or InteractionTrigger.Unfocus) focus = true;
        }
        var hooks = HooksFor(node, pass);
        if (click) b.OnClick(hooks.Click);
        if (enter) b.OnEnter(hooks.Enter);
        if (leave) b.OnLeave(hooks.Leave);
        if (pointer)
        {
            b.OnPress(hooks.Press);
            b.OnDragging(hooks.Drag);
        }
        if (focus && _paper.IsElementFocusWithin(b.Handle.Data.ID)) pass.Runtime.NoteFocus(node);
    }
}

/// <summary>Moves focus between layers by direction, the way a gamepad d-pad or arrow keys do.</summary>
public static class FocusNavigation
{
    /// <summary>
    /// The best layer to move to from <paramref name="from"/> in <paramref name="direction"/>: the nearest one whose
    /// centre lies that way, preferring ones in line over ones off to the side.
    /// </summary>
    public static string Next(RenderPass pass, string from, Float2 direction)
    {
        if (pass.Focusables.Count == 0) return null;
        if (from == null || !pass.Layouts.TryGetValue(from, out var current)) return pass.Focusables[0];
        var origin = current.Rect.Min + current.Rect.Size * 0.5f;
        string best = null;
        float bestScore = float.MaxValue;
        foreach (var id in pass.Focusables)
        {
            if (id == from || !pass.Layouts.TryGetValue(id, out var l) || l.Rect.Size.X <= 0) continue;
            var delta = l.Rect.Min + l.Rect.Size * 0.5f - origin;
            float along = delta.X * direction.X + delta.Y * direction.Y;
            if (along <= 1) continue;
            float across = MathF.Abs(delta.X * direction.Y - delta.Y * direction.X);
            float score = along + across * 2.5f;
            if (score < bestScore)
            {
                bestScore = score;
                best = id;
            }
        }
        return best;
    }
}
