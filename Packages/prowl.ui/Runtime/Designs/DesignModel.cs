// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Prowl.Echo;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Scribe;
using Prowl.Vector;

using Color = Prowl.Vector.Color;
using Gradient = Prowl.PaperUI.Gradient;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Runtime.GUI.Designs;

public enum NodeKind { Frame, Text, Image, Input }

public enum HConstraint { Left, Right, LeftRight, Center }
public enum VConstraint { Top, Bottom, TopBottom, Center }
public enum SelfAlign { Auto, Start, Center, End, Stretch }
public enum UiState { Normal, Hovered, Pressed, Focused }
public enum ScaleMode { ConstantPixelSize, ScaleWithScreen }
public enum TransitionEase { Linear, EaseIn, EaseOut, EaseInOut, SineInOut, CubicOut, BackOut, ElasticOut, BounceOut }
public enum ScrollMode { None, Vertical, Horizontal, Both }
public enum AppearAnimation { None, Fade, SlideUp, SlideDown, SlideLeft, SlideRight, Pop }
public enum IdleAnimation { None, Pulse, Spin, Bob, Sway, Blink }
/// <summary>What starts an interaction. Text change is typing in a text input, not text set from code, and submit is Enter in a single line one.</summary>
public enum InteractionTrigger { Click, PointerEnter, PointerLeave, Focus, Unfocus, TextChange, Submit }
public enum InteractionAction { NavigateTo, Back, Toggle, Show, Hide, SetVariable, ToggleVariable, StepVariable, SetFromPointer, Event }
public enum VarType { Bool, Number, Text }
public enum BindMode { Value, Toggle, Equals, Range }

public enum PropGroup { Layout, Self, Position, Fill, Stroke, Effects, Transform, Text, Image, Input, Behaviour, Transition }

public enum P
{
    AutoLayout, Direction, Wrap, Reverse, Columns, AlignItems, Justify, Gap, LineGap,
    PaddingLeft, PaddingRight, PaddingTop, PaddingBottom, Clip,
    Scroll, ScrollbarWidth, ScrollbarColor,

    Absolute, AlignSelf, Width, Height, MinWidth, MaxWidth, MinHeight, MaxHeight, AspectRatio,
    MarginLeft, MarginRight, MarginTop, MarginBottom,

    ConstraintH, ConstraintV, PosLeft, PosRight, PosTop, PosBottom, CenterX, CenterY,

    BackgroundColor, Gradient, BackgroundImage,
    BorderColor, BorderWidth, Radius,
    Shadow, BackdropBlur, Opacity,

    TranslateX, TranslateY, ScaleX, ScaleY, Rotate, SkewX, SkewY, OriginX, OriginY,

    Text, Font, FontSize, TextColor, TextAlign, TextWrap, Truncate, LetterSpacing, WordSpacing, LineHeight, RichText,
    TextShadowColor, TextShadowX, TextShadowY, TextOutlineColor, TextOutlineWidth,

    Image, ImageTint, ImageScale,

    Placeholder, Multiline, Password,

    Visible, Interactable, Cursor, Layer, HookToParent, Focusable, DefaultFocus, IgnoreSafeArea,

    TransitionDuration, TransitionEase,

    Idle, IdleSpeed, IdleAmount,
    Appear, AppearDelay, AppearDuration,

    TextQuality,

    Disappear, DisappearDuration,
}

/// <summary>One overridden value on an instance node: which layer and which property.</summary>
[MovedFrom("Prowl.Runtime")]
public record struct OverrideKey
{
    public string Breakpoint;
    public UiState State;
    public P Prop;

    public OverrideKey(string breakpoint, UiState state, P prop)
    {
        Breakpoint = breakpoint;
        State = state;
        Prop = prop;
    }
}

public sealed record PropInfo(P Id, string Label, Type Type, object Default, PropGroup Group, bool Animatable);

public static class Props
{
    private static readonly Dictionary<P, PropInfo> s_info = new();

    public static PropInfo Info(P p) => s_info[p];
    public static IEnumerable<PropInfo> All => s_info.Values;

    static Props()
    {
        UnitValue px0 = UnitValue.ZeroPixels, auto = UnitValue.Auto, fill = UnitValue.StretchOne;

        Add(P.AutoLayout, "Auto layout", false, PropGroup.Layout);
        Add(P.Direction, "Direction", LayoutType.Column, PropGroup.Layout);
        Add(P.Wrap, "Wrap", false, PropGroup.Layout);
        Add(P.Reverse, "Reverse", false, PropGroup.Layout);
        Add(P.Columns, "Columns", 2, PropGroup.Layout);
        Add(P.AlignItems, "Align items", LayoutAlignment.Start, PropGroup.Layout);
        Add(P.Justify, "Justify", LayoutJustification.Start, PropGroup.Layout);
        Add(P.Gap, "Gap", 0f, PropGroup.Layout, true);
        Add(P.LineGap, "Line gap", 0f, PropGroup.Layout, true);
        Add(P.PaddingLeft, "Padding left", px0, PropGroup.Layout, true);
        Add(P.PaddingRight, "Padding right", px0, PropGroup.Layout, true);
        Add(P.PaddingTop, "Padding top", px0, PropGroup.Layout, true);
        Add(P.PaddingBottom, "Padding bottom", px0, PropGroup.Layout, true);
        Add(P.Clip, "Clip content", false, PropGroup.Layout);
        Add(P.Scroll, "Scroll", ScrollMode.None, PropGroup.Layout);
        Add(P.ScrollbarWidth, "Scrollbar width", 6f, PropGroup.Layout);
        Add(P.ScrollbarColor, "Scrollbar colour", new Color(1, 1, 1, 0.35f), PropGroup.Layout);

        Add(P.Absolute, "Absolute position", false, PropGroup.Self);
        Add(P.AlignSelf, "Align self", SelfAlign.Auto, PropGroup.Self);
        Add(P.Width, "Width", fill, PropGroup.Self, true);
        Add(P.Height, "Height", fill, PropGroup.Self, true);
        Add(P.MinWidth, "Min width", px0, PropGroup.Self, true);
        Add(P.MaxWidth, "Max width", UnitValue.Pixels(float.MaxValue), PropGroup.Self, true);
        Add(P.MinHeight, "Min height", px0, PropGroup.Self, true);
        Add(P.MaxHeight, "Max height", UnitValue.Pixels(float.MaxValue), PropGroup.Self, true);
        Add(P.AspectRatio, "Aspect ratio", -1f, PropGroup.Self);
        Add(P.MarginLeft, "Margin left", auto, PropGroup.Self, true);
        Add(P.MarginRight, "Margin right", auto, PropGroup.Self, true);
        Add(P.MarginTop, "Margin top", auto, PropGroup.Self, true);
        Add(P.MarginBottom, "Margin bottom", auto, PropGroup.Self, true);

        Add(P.ConstraintH, "Horizontal", HConstraint.Left, PropGroup.Position);
        Add(P.ConstraintV, "Vertical", VConstraint.Top, PropGroup.Position);
        Add(P.PosLeft, "Left", 0f, PropGroup.Position, true);
        Add(P.PosRight, "Right", 0f, PropGroup.Position, true);
        Add(P.PosTop, "Top", 0f, PropGroup.Position, true);
        Add(P.PosBottom, "Bottom", 0f, PropGroup.Position, true);
        Add(P.CenterX, "Center X", 0f, PropGroup.Position, true);
        Add(P.CenterY, "Center Y", 0f, PropGroup.Position, true);

        Add(P.BackgroundColor, "Fill", Color.Transparent, PropGroup.Fill, true);
        Add(P.Gradient, "Gradient", Gradient.None, PropGroup.Fill, true);
        Add(P.BackgroundImage, "Fill image", "", PropGroup.Fill);
        Add(P.BorderColor, "Stroke", Color.Transparent, PropGroup.Stroke, true);
        Add(P.BorderWidth, "Stroke width", 0f, PropGroup.Stroke, true);
        Add(P.Radius, "Corner radius", new Float4(0, 0, 0, 0), PropGroup.Stroke, true);
        Add(P.Shadow, "Shadow", BoxShadow.None, PropGroup.Effects, true);
        Add(P.BackdropBlur, "Background blur", 0f, PropGroup.Effects, true);
        Add(P.Opacity, "Opacity", 1f, PropGroup.Effects, true);

        Add(P.TranslateX, "Translate X", 0f, PropGroup.Transform, true);
        Add(P.TranslateY, "Translate Y", 0f, PropGroup.Transform, true);
        Add(P.ScaleX, "Scale X", 1f, PropGroup.Transform, true);
        Add(P.ScaleY, "Scale Y", 1f, PropGroup.Transform, true);
        Add(P.Rotate, "Rotation", 0f, PropGroup.Transform, true);
        Add(P.SkewX, "Skew X", 0f, PropGroup.Transform, true);
        Add(P.SkewY, "Skew Y", 0f, PropGroup.Transform, true);
        Add(P.OriginX, "Origin X", 0.5f, PropGroup.Transform, true);
        Add(P.OriginY, "Origin Y", 0.5f, PropGroup.Transform, true);

        Add(P.Text, "Text", "", PropGroup.Text);
        Add(P.Font, "Font", "Geist", PropGroup.Text);
        Add(P.FontSize, "Size", 16f, PropGroup.Text, true);
        Add(P.TextColor, "Color", Color.White, PropGroup.Text, true);
        Add(P.TextAlign, "Align", TextAlignment.Left, PropGroup.Text);
        Add(P.TextWrap, "Wrap", TextWrapMode.NoWrap, PropGroup.Text);
        Add(P.Truncate, "Truncate", false, PropGroup.Text);
        Add(P.LetterSpacing, "Letter spacing", 0f, PropGroup.Text, true);
        Add(P.WordSpacing, "Word spacing", 0f, PropGroup.Text, true);
        Add(P.LineHeight, "Line height", 1f, PropGroup.Text, true);
        Add(P.TextQuality, "Quality", FontQuality.Normal, PropGroup.Text);
        Add(P.RichText, "Rich text", false, PropGroup.Text);
        Add(P.TextShadowColor, "Text shadow", Color.Transparent, PropGroup.Text, true);
        Add(P.TextShadowX, "Shadow X", 0f, PropGroup.Text);
        Add(P.TextShadowY, "Shadow Y", 2f, PropGroup.Text);
        Add(P.TextOutlineColor, "Text outline", Color.Transparent, PropGroup.Text, true);
        Add(P.TextOutlineWidth, "Outline width", 2f, PropGroup.Text);

        Add(P.Image, "Image", "", PropGroup.Image);
        Add(P.ImageTint, "Tint", Color.White, PropGroup.Image);
        Add(P.ImageScale, "Scale mode", ImageScaleMode.Fit, PropGroup.Image);

        Add(P.Placeholder, "Placeholder", "", PropGroup.Input);
        Add(P.Multiline, "Multiline", false, PropGroup.Input);
        Add(P.Password, "Password", false, PropGroup.Input);

        Add(P.Visible, "Visible", true, PropGroup.Behaviour);
        Add(P.Interactable, "Blocks pointer", true, PropGroup.Behaviour);
        Add(P.Cursor, "Cursor", PaperCursor.Inherit, PropGroup.Behaviour);
        Add(P.Layer, "Layer", 0, PropGroup.Behaviour);
        Add(P.HookToParent, "Share parent state", false, PropGroup.Behaviour);
        Add(P.Focusable, "Focusable", false, PropGroup.Behaviour);
        Add(P.DefaultFocus, "Default focus", false, PropGroup.Behaviour);
        Add(P.IgnoreSafeArea, "Ignore safe area", false, PropGroup.Behaviour);

        Add(P.TransitionDuration, "Duration", 0f, PropGroup.Transition);
        Add(P.TransitionEase, "Easing", TransitionEase.EaseOut, PropGroup.Transition);

        Add(P.Idle, "Idle animation", IdleAnimation.None, PropGroup.Transition);
        Add(P.IdleSpeed, "Speed", 0.5f, PropGroup.Transition);
        Add(P.IdleAmount, "Amount", 1f, PropGroup.Transition);
        Add(P.Appear, "Appear", AppearAnimation.None, PropGroup.Transition);
        Add(P.AppearDelay, "Appear delay", 0f, PropGroup.Transition);
        Add(P.AppearDuration, "Appear duration", 0.35f, PropGroup.Transition);
        Add(P.Disappear, "Disappear", AppearAnimation.None, PropGroup.Transition);
        Add(P.DisappearDuration, "Disappear duration", 0.25f, PropGroup.Transition);
    }

    private static void Add<T>(P id, string label, T def, PropGroup group, bool animatable = false) =>
        s_info[id] = new PropInfo(id, label, typeof(T), def, group, animatable);

    public static T Default<T>(P p) => (T)s_info[p].Default;

    /// <summary>
    /// A value as the type a property stores: numbers become floats, ints or pixel sizes, colours of any kind become
    /// <see cref="Color"/>. Throws when the value cannot be that type.
    /// </summary>
    public static object Coerce(P p, object value)
    {
        Type type = s_info[p].Type;
        if (value != null && type.IsInstanceOfType(value)) return value;
        object converted = value switch
        {
            int or long or double or decimal or short or byte when type == typeof(float) => Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture),
            float or long or double or decimal or short or byte when type == typeof(int) => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture),
            int or float or long or double or decimal or short or byte when type == typeof(UnitValue) => UnitValue.Pixels(Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture)),
            Color32 c when type == typeof(Color) => (Color)c,
            System.Drawing.Color c when type == typeof(Color) => new Color(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f),
            string text when type.IsEnum && Enum.TryParse(type, text, true, out object parsed) => parsed,
            int number when type.IsEnum => Enum.ToObject(type, number),
            _ => null,
        };
        return converted ?? throw new ArgumentException($"{s_info[p].Label} takes a {type.Name}, not {(value == null ? "null" : value.GetType().Name)}.", nameof(value));
    }
}

/// <summary>Property values that apply under one breakpoint (null for every size) and one interaction state.</summary>
[MovedFrom("Prowl.Runtime")]
public sealed class StyleLayer
{
    public string Breakpoint;
    public UiState State;
    public Dictionary<P, object> Values = new();

    public StyleLayer Clone() => new() { Breakpoint = Breakpoint, State = State, Values = new Dictionary<P, object>(Values) };
}

[MovedFrom("Prowl.Runtime")]
public sealed class Interaction
{
    public InteractionTrigger Trigger;
    public InteractionAction Action;
    /// <summary>A screen or node id for navigation and visibility, or an event name for <see cref="InteractionAction.Event"/>.</summary>
    public string Target = "";
    public string Variable = "";
    /// <summary>The value to set, the step to add, or for SetFromPointer the axis ("x" or "y").</summary>
    public string Value = "";

    public Interaction Clone() => new() { Trigger = Trigger, Action = Action, Target = Target, Variable = Variable, Value = Value };
}

/// <summary>A named value the UI reads and interactions change. Declared on a layer it belongs to that layer, so every instance of a component gets its own.</summary>
[MovedFrom("Prowl.Runtime")]
public sealed class Variable
{
    public string Name = "value";
    public VarType Type = VarType.Number;
    public object Default = 0f;
    /// <summary>The range sliders and steps keep a number in. Values the game sets are not limited by it.</summary>
    public float Min = 0, Max = 100;

    public Variable Clone() => new() { Name = Name, Type = Type, Default = Default, Min = Min, Max = Max };

    public static object DefaultFor(VarType type) => type switch { VarType.Bool => false, VarType.Text => "", _ => (object)0f };
}

/// <summary>Drives one property from a variable.</summary>
[MovedFrom("Prowl.Runtime")]
public sealed class Binding
{
    public P Prop;
    public string Variable = "";
    public BindMode Mode;
    /// <summary>Value when true, equal, or at the low end of the range.</summary>
    public object A;
    /// <summary>Value when false, not equal, or at the high end of the range.</summary>
    public object B;
    public string Compare = "";
    public float InMin = 0, InMax = 100;

    public Binding Clone() => new() { Prop = Prop, Variable = Variable, Mode = Mode, A = A, B = B, Compare = Compare, InMin = InMin, InMax = InMax };
}

[MovedFrom("Prowl.Runtime")]
public sealed class DesignNode
{
    public string Id = NewId();
    public string Name = "";
    public NodeKind Kind;
    public bool Locked;
    public bool EditorHidden;
    public bool Expanded = true;
    /// <summary>Editor only: how far a scrolling frame is shown scrolled while designing, 0 to 1.</summary>
    public float ScrollPreview;

    /// <summary>This node is a main component that instances copy from.</summary>
    public bool IsComponent;
    /// <summary>For a node inside an instance, the main component node it mirrors.</summary>
    public string SourceId;
    /// <summary>Values changed on this instance node. Sync leaves these alone.</summary>
    public HashSet<OverrideKey> Overridden = new();
    public bool NameOverridden;
    public bool InteractionsOverridden;
    public bool BindingsOverridden;
    /// <summary>Names of local variables whose default this instance changed.</summary>
    public HashSet<string> VariableOverrides = new();

    public List<Variable> Variables = new();
    public List<Binding> Bindings = new();

    public bool IsInstance => SourceId != null;

    public StyleLayer Base = new();
    public List<StyleLayer> Overrides = new();
    public List<DesignNode> Children = new();
    public List<Interaction> Interactions = new();
    [SerializeIgnore] public DesignNode Parent;

    public static string NewId() => "n" + Guid.NewGuid().ToString("N");

    /// <summary>The id of the copy of <paramref name="sourceId"/> under <paramref name="parentId"/>: the same every time, so a copy made again keeps its state.</summary>
    public static string DerivedId(string parentId, string sourceId)
    {
        ulong hash = 14695981039346656037UL;
        foreach (char c in parentId) hash = (hash ^ c) * 1099511628211UL;
        hash = (hash ^ '/') * 1099511628211UL;
        foreach (char c in sourceId) hash = (hash ^ c) * 1099511628211UL;
        ulong second = hash * 0x9E3779B97F4A7C15UL ^ (hash >> 29);
        return $"n{hash:x16}{second:x16}";
    }

    public DesignNode() { }

    public DesignNode(NodeKind kind, string name)
    {
        Kind = kind;
        Name = name;
        if (kind is NodeKind.Text or NodeKind.Image)
            Base.Values[P.Interactable] = false;
    }

    public bool IsContainer => Kind == NodeKind.Frame;

    public T Get<T>(P p) => Base.Values.TryGetValue(p, out var v) ? (T)v : Props.Default<T>(p);

    /// <summary>Sets a base value. On an instance node this also marks it overridden, so syncing keeps it.</summary>
    public DesignNode Set(P p, object value)
    {
        Base.Values[p] = value;
        if (SourceId != null) Overridden.Add(new OverrideKey(null, UiState.Normal, p));
        return this;
    }

    public StyleLayer FindLayer(string breakpoint, UiState state)
    {
        if (breakpoint == null && state == UiState.Normal) return Base;
        foreach (var layer in Overrides)
            if (layer.Breakpoint == breakpoint && layer.State == state)
                return layer;
        return null;
    }

    public StyleLayer GetOrCreateLayer(string breakpoint, UiState state)
    {
        var layer = FindLayer(breakpoint, state);
        if (layer != null) return layer;
        layer = new StyleLayer { Breakpoint = breakpoint, State = state };
        Overrides.Add(layer);
        return layer;
    }

    public void Add(DesignNode child, int index = -1)
    {
        child.Parent?.Children.Remove(child);
        child.Parent = this;
        if (index < 0 || index > Children.Count) Children.Add(child);
        else Children.Insert(index, child);
    }

    public bool IsAncestorOf(DesignNode node)
    {
        for (var n = node?.Parent; n != null; n = n.Parent)
            if (n == this) return true;
        return false;
    }

    public IEnumerable<DesignNode> Walk()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var n in child.Walk())
                yield return n;
    }

    public int Depth
    {
        get
        {
            int d = 0;
            for (var n = Parent; n != null; n = n.Parent) d++;
            return d;
        }
    }

    /// <summary>Deep copy with new ids. Interactions that pointed inside the original point at the matching copied node.</summary>
    public DesignNode CloneFresh()
    {
        var copy = Clone(true);
        var map = new Dictionary<string, string>();
        using (var a = Walk().GetEnumerator())
        using (var b = copy.Walk().GetEnumerator())
            while (a.MoveNext() && b.MoveNext())
                map[a.Current.Id] = b.Current.Id;
        foreach (var n in copy.Walk())
            foreach (var i in n.Interactions)
                if (map.TryGetValue(i.Target, out var target))
                    i.Target = target;
        return copy;
    }

    /// <summary>Deep copy. Keeps ids when <paramref name="freshIds"/> is false so undo snapshots resolve the same nodes.</summary>
    public DesignNode Clone(bool freshIds)
    {
        var copy = new DesignNode(Kind, Name)
        {
            Id = freshIds ? NewId() : Id,
            Locked = Locked,
            EditorHidden = EditorHidden,
            Expanded = Expanded,
            ScrollPreview = ScrollPreview,
            IsComponent = IsComponent && !freshIds,
            SourceId = SourceId,
            NameOverridden = NameOverridden,
            InteractionsOverridden = InteractionsOverridden,
            BindingsOverridden = BindingsOverridden,
        };
        copy.Base.Values.Clear();
        foreach (var kv in Base.Values) copy.Base.Values[kv.Key] = kv.Value;
        foreach (var layer in Overrides) copy.Overrides.Add(layer.Clone());
        foreach (var i in Interactions) copy.Interactions.Add(i.Clone());
        copy.Overridden.UnionWith(Overridden);
        copy.VariableOverrides.UnionWith(VariableOverrides);
        foreach (var v in Variables) copy.Variables.Add(v.Clone());
        foreach (var b in Bindings) copy.Bindings.Add(b.Clone());
        foreach (var child in Children)
        {
            var c = child.Clone(freshIds);
            c.Parent = copy;
            copy.Children.Add(c);
        }
        return copy;
    }
}

/// <summary>A breakpoint. Layers and overrides refer to it by <see cref="Id"/>, so renaming never touches them.</summary>
[MovedFrom("Prowl.Runtime")]
public sealed class NamedBreakpoint
{
    public string Id = DesignNode.NewId();
    public string Name;
    public Breakpoint Range;
    public Color Tint;

    public NamedBreakpoint Clone() => new() { Id = Id, Name = Name, Range = Range, Tint = Tint };
}

[MovedFrom("Prowl.Runtime")]
public sealed class Device
{
    public string Name;
    public float Width;
    public float Height;
    public bool Shown = true;
    /// <summary>Screen pixels lost to notches, rounded corners, home bars or TV overscan, on each edge.</summary>
    public float SafeLeft, SafeTop, SafeRight, SafeBottom;

    public Device Clone() => new() { Name = Name, Width = Width, Height = Height, Shown = Shown, SafeLeft = SafeLeft, SafeTop = SafeTop, SafeRight = SafeRight, SafeBottom = SafeBottom };
}

[MovedFrom("Prowl.Runtime")]
public sealed class DesignScreen
{
    public string Id = DesignNode.NewId();
    public string Name;
    public DesignNode Root;
    public float ReferenceWidth = 1920;
    public float ReferenceHeight = 1080;
    public ScaleMode ScaleMode = ScaleMode.ScaleWithScreen;
    /// <summary>0 matches the reference width, 1 matches the reference height, values between blend.</summary>
    public float Match = 0.5f;

    public DesignScreen Clone(bool freshIds) => new()
    {
        Id = freshIds ? DesignNode.NewId() : Id,
        Name = Name,
        Root = freshIds ? Root.CloneFresh() : Root.Clone(false),
        ReferenceWidth = ReferenceWidth,
        ReferenceHeight = ReferenceHeight,
        ScaleMode = ScaleMode,
        Match = Match,
    };

    /// <summary>UI scale for a physical screen size, blending width and height in log space so 2x wide and 2x tall cancel out.</summary>
    public float ScaleFor(float width, float height)
    {
        if (ScaleMode == ScaleMode.ConstantPixelSize || ReferenceWidth <= 0 || ReferenceHeight <= 0 || !(width > 0) || !(height > 0)) return 1f;
        float lw = MathF.Log2(width / ReferenceWidth);
        float lh = MathF.Log2(height / ReferenceHeight);
        return MathF.Pow(2, lw + (lh - lw) * Math.Clamp(Match, 0f, 1f));
    }
}

/// <summary>
/// What the designer and the player work on: one screen, the roots of the components its instances copy, the project's
/// breakpoints and the screen's variables. Built from a <see cref="UIAsset"/>, never saved itself.
/// </summary>
[MovedFrom("Prowl.Runtime")]
public sealed class DesignDocument
{
    public List<DesignScreen> Screens = new();
    public List<NamedBreakpoint> Breakpoints = new();
    public List<Device> Devices = new();
    /// <summary>Variables the game feeds the UI.</summary>
    public List<Variable> Variables = new();
    /// <summary>The roots of the components this document's instances copy, read only copies of their assets.</summary>
    public List<DesignNode> Components = new();
    /// <summary>Variables the components declare, found after the screen's own.</summary>
    public List<Variable> ComponentVariables = new();
    /// <summary>True when a component some instance copies could not be loaded, so instances without a source keep what they hold.</summary>
    public bool HasMissingComponents;

    private readonly Dictionary<string, UIComponent> _owners = new();

    /// <summary>Every tree in the document: its screens, then its components.</summary>
    public IEnumerable<DesignNode> Roots
    {
        get
        {
            foreach (var screen in Screens)
                if (screen.Root != null) yield return screen.Root;
            foreach (var component in Components) yield return component;
        }
    }

    public void AddComponent(UIComponent owner, DesignNode root)
    {
        root.IsComponent = true;
        Components.Add(root);
        foreach (var n in root.Walk()) _owners[n.Id] = owner;
    }

    /// <summary>The component asset a node of the document belongs to, null for the screen's own nodes.</summary>
    public UIComponent OwnerOf(string id) => id != null && _owners.TryGetValue(id, out var owner) ? owner : null;

    public bool IsComponentRoot(DesignNode node) => Components.Contains(node);

    /// <summary>Adds a subtree placed in the document since the last reindex to the id lookup, without walking the rest.</summary>
    public void IndexSubtree(DesignNode root)
    {
        foreach (var n in root.Walk()) _index[n.Id] = n;
        _localized.Clear();
    }

    /// <summary>Takes a subtree removed from the document out of the id lookup, without walking the rest.</summary>
    public void UnindexSubtree(DesignNode root)
    {
        foreach (var n in root.Walk()) _index.Remove(n.Id);
        _localized.Clear();
    }

    /// <summary>Drops every component root, to load them again from their assets.</summary>
    public void ClearComponents()
    {
        Components.Clear();
        ComponentVariables.Clear();
        _owners.Clear();
    }

    [SerializeIgnore] private readonly Dictionary<(string Node, string Target), string> _localized = new();

    /// <summary>Remembered copies of interaction targets inside instances, cleared whenever the tree is reindexed.</summary>
    internal Dictionary<(string Node, string Target), string> Localized => _localized;

    public DesignDocument Clone()
    {
        var doc = new DesignDocument();
        foreach (var v in Variables) doc.Variables.Add(v.Clone());
        foreach (var s in Screens) doc.Screens.Add(s.Clone(false));
        foreach (var b in Breakpoints) doc.Breakpoints.Add(b.Clone());
        foreach (var d in Devices) doc.Devices.Add(d.Clone());
        foreach (var c in Components) doc.Components.Add(c.Clone(false));
        foreach (var v in ComponentVariables) doc.ComponentVariables.Add(v.Clone());
        foreach (var (id, owner) in _owners) doc._owners[id] = owner;
        doc.HasMissingComponents = HasMissingComponents;
        doc.Reindex();
        return doc;
    }

    /// <summary>A copy of only what the asset itself holds: its screens, variables and which component each instance comes from, without the component trees, breakpoints or devices.</summary>
    public DesignDocument CloneOwn()
    {
        var doc = new DesignDocument();
        foreach (var v in Variables) doc.Variables.Add(v.Clone());
        foreach (var s in Screens) doc.Screens.Add(s.Clone(false));
        foreach (var (id, owner) in _owners) doc._owners[id] = owner;
        doc.HasMissingComponents = HasMissingComponents;
        doc.Reindex();
        return doc;
    }

    [SerializeIgnore] private readonly Dictionary<string, DesignNode> _index = new();

    /// <summary>Rebuilds the id lookup and every node's parent link. Lookups still work between rebuilds, falling back to a walk for new nodes.</summary>
    public void Reindex()
    {
        _index.Clear();
        _localized.Clear();
        foreach (var root in Roots)
        {
            root.Parent = null;
            LinkParents(root);
            foreach (var n in root.Walk()) _index[n.Id] = n;
        }
    }

    // Parent links are not saved, so a loaded document gets them back from the tree
    private static void LinkParents(DesignNode node)
    {
        foreach (var child in node.Children)
        {
            child.Parent = node;
            LinkParents(child);
        }
    }

    public DesignScreen FindScreen(string id) => Screens.FirstOrDefault(s => s.Id == id);

    public DesignNode FindNode(string id)
    {
        if (id == null) return null;
        if (_index.TryGetValue(id, out var found)) return found;
        foreach (var root in Roots)
            foreach (var n in root.Walk())
                if (n.Id == id)
                {
                    _index[id] = n;
                    return n;
                }
        return null;
    }

    public DesignScreen ScreenOf(DesignNode node)
    {
        while (node?.Parent != null) node = node.Parent;
        return Screens.FirstOrDefault(s => s.Root == node);
    }

    public NamedBreakpoint FindBreakpoint(string id) => Breakpoints.FirstOrDefault(b => b.Id == id);

    public string BreakpointName(string id) => FindBreakpoint(id)?.Name ?? "Removed breakpoint";
}
