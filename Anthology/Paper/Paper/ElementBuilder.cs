using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.PaperUI.Utilities;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.PaperUI;

/// <summary> Provides a fluent-style API for setting visual style properties on UI elements. The type parameter enables chained calls that return the concrete setter type. </summary>
public interface IStyleSetter<T> where T : IStyleSetter<T>
{
    /// <summary> Sets the style property identified by property to the given value and returns
    /// the setter for chaining. Generic so a value reaches its typed field without being boxed
    /// on the way; TValue is always the property's own type. </summary>
    T SetStyleProperty<TValue>(GuiProp property, TValue value);
}

/// <summary> Base class for fluent style-builder types. Provides chainable methods that set UI properties on the wrapped element and return the derived type T so callers can continue the builder pattern. </summary>
public abstract class StyleSetterBase<T> : IStyleSetter<T> where T : StyleSetterBase<T>
{
    public ElementHandle Handle { get; protected set; }

    // Where a value written through this setter lands, held as data rather than reached through
    // a virtual call. The setter is generic, and a generic virtual method cannot be dispatched
    // through a vtable slot, so making it virtual would put a runtime lookup on every single
    // style call. A null target means the values are being collected into a template instead.
    // Where a value written through this setter lands. Reached through non-generic virtual
    // properties rather than a virtual setter: the setter itself is generic, and a generic
    // virtual method cannot be dispatched through a vtable slot, so making it virtual would put
    // a runtime lookup on every style call. These cost a plain vtable call and, being
    // properties rather than fields, add nothing to the size of a builder.
    private protected abstract Paper? SinkPaper { get; }

    /// <summary>Set only by a template, which collects declarations instead of applying them.</summary>
    private protected virtual StyleTemplate? SinkCollector => null;

    protected StyleSetterBase(ElementHandle element)
    {
        Handle = element;
    }

    /// <summary> Sets the given style property to the specified value on the element. This is the base method that all typed convenience setters delegate to; returns the setter for fluent chaining. </summary>
    public T SetStyleProperty<TValue>(GuiProp property, TValue value)
    {
        Paper? paper = SinkPaper;
        if (paper != null) paper.SetStyleProperty(Handle.Data.ID, property, value);
        else SinkCollector?.Collect(property, value);

        return (T)this;
    }

    // Shared implementation methods

    #region Appearance Properties

    /// <summary>Sets the background color of the element.</summary>
    public T BackgroundColor(Color color) => SetStyleProperty(GuiProp.BackgroundColor, color);

    /// <summary>Sets a linear gradient background gradient.</summary>
    public T BackgroundLinearGradient(float x1, float y1, float x2, float y2, Color color1, Color color2) =>
        SetStyleProperty(GuiProp.BackgroundGradient, Gradient.Linear(x1, y1, x2, y2, color1, color2));

    /// <summary> Sets a radial gradient background on the element. </summary>
    public T BackgroundRadialGradient(float centerX, float centerY, float innerRadius, float outerRadius, Color innerColor, Color outerColor) =>
        SetStyleProperty(GuiProp.BackgroundGradient, Gradient.Radial(centerX, centerY, innerRadius, outerRadius, innerColor, outerColor));

    /// <summary>Sets a box gradient background gradient.</summary>
    public T BackgroundBoxGradient(float centerX, float centerY, float width, float height, float radius, float feather, Color innerColor, Color outerColor) =>
        SetStyleProperty(GuiProp.BackgroundGradient, Gradient.Box(centerX, centerY, width, height, radius, feather, innerColor, outerColor));

    /// <summary>Clears any background gradient on the element.</summary>
    public T ClearBackgroundGradient() => SetStyleProperty(GuiProp.BackgroundGradient, Gradient.None);

    /// <summary>Sets a background image texture on the element. The texture is stretched to fill the element rect.</summary>
    public T BackgroundImage(object texture) => SetStyleProperty(GuiProp.BackgroundImage, texture);

    /// <summary>Clears the background image from the element.</summary>
    public T ClearBackgroundImage() => SetStyleProperty(GuiProp.BackgroundImage, (object?)null);

    /// <summary>Sets the border color of the element.</summary>
    public T BorderColor(Color color) => SetStyleProperty(GuiProp.BorderColor, color);

    /// <summary>Sets the border width of the element.</summary>
    public T BorderWidth(float width) => SetStyleProperty(GuiProp.BorderWidth, width);

    /// <summary>Sets a box shadow on the element.</summary>
    public T BoxShadow(float offsetX, float offsetY, float blur, float spread, Color color) =>
        SetStyleProperty(GuiProp.BoxShadow, new BoxShadow(offsetX, offsetY, blur, spread, color));

    /// <summary>Sets a box shadow on the element.</summary>
    public T BoxShadow(BoxShadow shadow) => SetStyleProperty(GuiProp.BoxShadow, shadow);

    /// <summary>
    /// Blurs whatever is rendered behind this element (frosted glass / backdrop blur), with the
    /// given radius in pixels. Combine with a translucent <see cref="BackgroundColor"/> for a tint.
    /// A radius of 0 disables it. Requires a renderer backend with backdrop blur support.
    /// </summary>
    public T BackdropBlur(float radius) => SetStyleProperty(GuiProp.BackdropBlur, radius);

    /// <summary>Fades the element and everything inside it. 0 is invisible, 1 is opaque. It still takes the pointer while faded.</summary>
    public T Opacity(float opacity) => SetStyleProperty(GuiProp.Opacity, opacity);

    #endregion

    #region Corner Rounding

    /// <summary>Rounds the top corners of the element.</summary>
    public T RoundedTop(float radius) => SetStyleProperty(GuiProp.Rounded, new Float4(radius, radius, 0, 0));

    /// <summary>Rounds the bottom corners of the element.</summary>
    public T RoundedBottom(float radius) => SetStyleProperty(GuiProp.Rounded, new Float4(0, 0, radius, radius));

    /// <summary>Rounds the left corners of the element.</summary>
    public T RoundedLeft(float radius) => SetStyleProperty(GuiProp.Rounded, new Float4(radius, 0, 0, radius));

    /// <summary>Rounds the right corners of the element.</summary>
    public T RoundedRight(float radius) => SetStyleProperty(GuiProp.Rounded, new Float4(0, radius, radius, 0));

    /// <summary>Rounds all corners of the element with the same radius.</summary>
    public T Rounded(float radius) => SetStyleProperty(GuiProp.Rounded, new Float4(radius, radius, radius, radius));

    /// <summary>Rounds each corner of the element with individual radii.</summary>
    /// <param name="tlRadius">Top-left radius</param>
    /// <param name="trRadius">Top-right radius</param>
    /// <param name="brRadius">Bottom-right radius</param>
    /// <param name="blRadius">Bottom-left radius</param>
    public T Rounded(float tlRadius, float trRadius, float brRadius, float blRadius) =>
        SetStyleProperty(GuiProp.Rounded, new Float4(tlRadius, trRadius, brRadius, blRadius));

    #endregion

    #region Layout Properties

    /// <summary>Sets the aspect ratio (width/height) of the element.</summary>
    public T AspectRatio(float ratio) => SetStyleProperty(GuiProp.AspectRatio, ratio);

    /// <summary>Sets both width and height to the same value.</summary>
    public T Size(in UnitValue sizeUniform) => Size(sizeUniform, sizeUniform);

    /// <summary>Sets the width and height of the element.</summary>
    public T Size(in UnitValue width, in UnitValue height)
    {
        SetStyleProperty(GuiProp.Width, width);
        return SetStyleProperty(GuiProp.Height, height);
    }

    /// <summary>Sets the width of the element.</summary>
    public T Width(in UnitValue width) => SetStyleProperty(GuiProp.Width, width);

    /// <summary>Sets the height of the element.</summary>
    public T Height(in UnitValue height) => SetStyleProperty(GuiProp.Height, height);

    /// <summary>Sets the minimum width of the element.</summary>
    public T MinWidth(in UnitValue minWidth) => SetStyleProperty(GuiProp.MinWidth, minWidth);

    /// <summary>Sets the maximum width of the element.</summary>
    public T MaxWidth(in UnitValue maxWidth) => SetStyleProperty(GuiProp.MaxWidth, maxWidth);

    /// <summary>Sets the minimum height of the element.</summary>
    public T MinHeight(in UnitValue minHeight) => SetStyleProperty(GuiProp.MinHeight, minHeight);

    /// <summary>Sets the maximum height of the element.</summary>
    public T MaxHeight(in UnitValue maxHeight) => SetStyleProperty(GuiProp.MaxHeight, maxHeight);

    /// <summary>Sets the position of the element from the left and top edges.</summary>
    public T Position(in UnitValue left, in UnitValue top)
    {
        SetStyleProperty(GuiProp.Left, left);
        return SetStyleProperty(GuiProp.Top, top);
    }

    /// <summary>Sets the left position of the element.</summary>
    public T Left(in UnitValue left) => SetStyleProperty(GuiProp.Left, left);

    /// <summary>Sets the right position of the element.</summary>
    public T Right(in UnitValue right) => SetStyleProperty(GuiProp.Right, right);

    /// <summary>Sets the top position of the element.</summary>
    public T Top(in UnitValue top) => SetStyleProperty(GuiProp.Top, top);

    /// <summary>Sets the bottom position of the element.</summary>
    public T Bottom(in UnitValue bottom) => SetStyleProperty(GuiProp.Bottom, bottom);


    /// <summary>Anchors a SelfDirected element to its parent's left content edge. Auto is unanchored.</summary>
    public T AnchorLeft(in UnitValue anchorLeft) => SetStyleProperty(GuiProp.AnchorLeft, anchorLeft);

    /// <summary>Anchors a SelfDirected element to its parent's right content edge. Auto is unanchored.</summary>
    public T AnchorRight(in UnitValue anchorRight) => SetStyleProperty(GuiProp.AnchorRight, anchorRight);

    /// <summary>Anchors a SelfDirected element to its parent's top content edge. Auto is unanchored.</summary>
    public T AnchorTop(in UnitValue anchorTop) => SetStyleProperty(GuiProp.AnchorTop, anchorTop);

    /// <summary>Anchors a SelfDirected element to its parent's bottom content edge. Auto is unanchored.
    /// Anchoring both edges of an axis stretches the element across it.</summary>
    public T AnchorBottom(in UnitValue anchorBottom) => SetStyleProperty(GuiProp.AnchorBottom, anchorBottom);

    /// <summary>
    /// The element's own outer spacing on each side, mapping to the
    /// <see cref="GuiProp.Left"/>/<see cref="GuiProp.Right"/>/<see cref="GuiProp.Top"/>/<see cref="GuiProp.Bottom"/>
    /// style properties. Auto means no margin. Use the parent's padding for a uniform inset and
    /// its <see cref="Gap(float)"/> for the space between siblings.
    /// <para>
    /// A stretch value makes the edge a flexible spacer that competes for leftover space, which
    /// is how a single element is centered or pushed without a wrapper.
    /// </para>
    /// </summary>
    public T Margin(in UnitValue all) => Margin(all, all, all, all);

    /// <summary> Sets the horizontal and vertical outer spacing of the element. </summary>
    public T Margin(in UnitValue horizontal, in UnitValue vertical) =>
        Margin(horizontal, horizontal, vertical, vertical);

    /// <inheritdoc cref="Margin(in UnitValue)"/>
    public T Margin(in UnitValue left, in UnitValue right, in UnitValue top, in UnitValue bottom)
    {
        SetStyleProperty(GuiProp.Left, left);
        SetStyleProperty(GuiProp.Right, right);
        SetStyleProperty(GuiProp.Top, top);
        return SetStyleProperty(GuiProp.Bottom, bottom);
    }

    /// <summary> Sets the left outer spacing of the element. </summary>
    public T MarginLeft(in UnitValue left) => SetStyleProperty(GuiProp.Left, left);

    /// <summary> Sets the right outer spacing of the element. </summary>
    public T MarginRight(in UnitValue right) => SetStyleProperty(GuiProp.Right, right);

    /// <summary> Sets the top outer spacing of the element. </summary>
    public T MarginTop(in UnitValue top) => SetStyleProperty(GuiProp.Top, top);

    /// <summary> Sets the bottom outer spacing of the element. </summary>
    public T MarginBottom(in UnitValue bottom) => SetStyleProperty(GuiProp.Bottom, bottom);

    /// <summary>Space between adjacent children along the layout direction.</summary>
    public T Gap(float gap) => SetStyleProperty(GuiProp.Gap, gap);

    /// <summary>Space between wrapped lines or grid rows.</summary>
    public T LineGap(float lineGap) => SetStyleProperty(GuiProp.LineGap, lineGap);

    /// <summary> Sets the inner padding on the left side of the element. </summary>
    public T PaddingLeft(in UnitValue paddingLeft) => SetStyleProperty(GuiProp.PaddingLeft, paddingLeft);

    /// <inheritdoc cref="PaddingLeft(in UnitValue)"/>
    public T PaddingRight(in UnitValue paddingRight) => SetStyleProperty(GuiProp.PaddingRight, paddingRight);

    /// <summary> Sets the inner padding on the top side of the element's content area. </summary>
    public T PaddingTop(in UnitValue paddingTop) => SetStyleProperty(GuiProp.PaddingTop, paddingTop);

    /// <inheritdoc cref="PaddingLeft(in UnitValue)"/>
    public T PaddingBottom(in UnitValue paddingBottom) => SetStyleProperty(GuiProp.PaddingBottom, paddingBottom);

    /// <summary>Uniform inner padding on all four sides.</summary>
    /// <inheritdoc cref="PaddingLeft(in UnitValue)"/>
    public T Padding(in UnitValue all) => Padding(all, all, all, all);

    /// <summary>Inner padding split into horizontal (left/right) and vertical (top/bottom).</summary>
    /// <inheritdoc cref="PaddingLeft(in UnitValue)"/>
    public T Padding(in UnitValue horizontal, in UnitValue vertical) =>
        Padding(horizontal, horizontal, vertical, vertical);

    /// <summary>Inner padding specified per side.</summary>
    /// <inheritdoc cref="PaddingLeft(in UnitValue)"/>
    public T Padding(in UnitValue left, in UnitValue right, in UnitValue top, in UnitValue bottom)
    {
        SetStyleProperty(GuiProp.PaddingLeft, left);
        SetStyleProperty(GuiProp.PaddingRight, right);
        SetStyleProperty(GuiProp.PaddingTop, top);
        return SetStyleProperty(GuiProp.PaddingBottom, bottom);
    }

    #endregion

    #region Text Properties

    /// <summary>Sets the color of text.</summary>
    public T TextColor(Color color) => SetStyleProperty(GuiProp.TextColor, color);

    /// <summary>Sets the spacing between words in text.</summary>
    public T WordSpacing(float spacing) => SetStyleProperty(GuiProp.WordSpacing, spacing);
    /// <summary>Sets the spacing between letters in text.</summary>
    public T LetterSpacing(float spacing) => SetStyleProperty(GuiProp.LetterSpacing, spacing);
    /// <summary>Sets the height of a line in text.</summary>
    public T LineHeight(float height) => SetStyleProperty(GuiProp.LineHeight, height);

    /// <summary>Sets the size of a Tab character in spaces.</summary>
    public T TabSize(int size) => SetStyleProperty(GuiProp.TabSize, size);
    /// <summary>Sets the size of text in pixels.</summary>
    public T FontSize(float size) => SetStyleProperty(GuiProp.FontSize, size);

    /// <summary>Atlas rasterization quality for this element's text. Higher is crisper at very large
    /// sizes/zoom, at the cost of atlas memory. The distance field is resolution independent, so
    /// Normal is fine for typical UI text. Defaults to <see cref="FontQuality.Normal"/>.</summary>
    public T TextQuality(FontQuality quality) => SetStyleProperty(GuiProp.TextQuality, quality);

    /// <summary>Draws an outline <paramref name="width"/> logical pixels wide around all of this element's text, text fields included.</summary>
    public T TextOutline(Color color, float width) => SetStyleProperty(GuiProp.TextOutline, new TextOutline(color, width));

    /// <summary>Draws an outline around all of this element's text, text fields included.</summary>
    public T TextOutline(TextOutline outline) => SetStyleProperty(GuiProp.TextOutline, outline);

    /// <summary>Draws a shadow of this element's text, and its outline, offset by (<paramref name="offsetX"/>, <paramref name="offsetY"/>) and softened over <paramref name="blur"/> logical pixels.</summary>
    public T TextShadow(Color color, float offsetX, float offsetY, float blur = 0f) => SetStyleProperty(GuiProp.TextShadow, new TextShadow(color, offsetX, offsetY, blur));

    /// <summary>Draws a shadow of this element's text and its outline.</summary>
    public T TextShadow(TextShadow shadow) => SetStyleProperty(GuiProp.TextShadow, shadow);

    #endregion

    #region Transform Properties

    /// <summary>Sets horizontal translation.</summary>
    public T TranslateX(float x) => SetStyleProperty(GuiProp.TranslateX, x);

    /// <summary>Sets vertical translation.</summary>
    public T TranslateY(float y) => SetStyleProperty(GuiProp.TranslateY, y);

    /// <summary>Sets both horizontal and vertical translation.</summary>
    public T Translate(float x, float y)
    {
        SetStyleProperty(GuiProp.TranslateX, x);
        return SetStyleProperty(GuiProp.TranslateY, y);
    }

    /// <summary>Sets horizontal scaling factor.</summary>
    public T ScaleX(float x) => SetStyleProperty(GuiProp.ScaleX, x);

    /// <summary>Sets vertical scaling factor.</summary>
    public T ScaleY(float y) => SetStyleProperty(GuiProp.ScaleY, y);

    /// <summary>Sets uniform scaling in both directions.</summary>
    public T Scale(float scale) => Scale(scale, scale);

    /// <summary>Sets individual scaling factors for each axis.</summary>
    public T Scale(float x, float y)
    {
        SetStyleProperty(GuiProp.ScaleX, x);
        return SetStyleProperty(GuiProp.ScaleY, y);
    }

    /// <summary>Sets rotation angle in degrees.</summary>
    public T Rotate(float angleInDegrees) => SetStyleProperty(GuiProp.Rotate, angleInDegrees);

    /// <summary>Sets horizontal skew angle.</summary>
    public T SkewX(float angle) => SetStyleProperty(GuiProp.SkewX, angle);

    /// <summary>Sets vertical skew angle.</summary>
    public T SkewY(float angle) => SetStyleProperty(GuiProp.SkewY, angle);

    /// <summary>Sets both horizontal and vertical skew angles.</summary>
    public T Skew(float x, float y)
    {
        SetStyleProperty(GuiProp.SkewX, x);
        return SetStyleProperty(GuiProp.SkewY, y);
    }

    /// <summary>Sets the origin point for transformations.</summary>
    public T TransformOrigin(float x, float y)
    {
        SetStyleProperty(GuiProp.OriginX, x);
        return SetStyleProperty(GuiProp.OriginY, y);
    }

    /// <summary>Sets a complete transform matrix.</summary>
    public T Transform(Transform2D transform) => SetStyleProperty(GuiProp.Transform, transform);

    #endregion

    #region Transition Properties

    /// <summary>
    /// Configures a property transition with the specified duration and easing function.
    /// </summary>
    /// <param name="property">The property to animate</param>
    /// <param name="duration">Animation duration in seconds</param>
    /// <param name="easing">Optional easing function</param>
    public T Transition(GuiProp property, float duration, Func<float, float>? easing = null) => SetTransition(property, duration, easing);

    /// <summary> Configures a property transition with the specified duration and easing function. </summary>
    protected abstract T SetTransition(GuiProp property, float duration, Func<float, float>? easing);

    #endregion
}

/// <summary>
/// Represents a reference to a style state that can be conditionally applied.
/// Provides a fluent API for setting style properties based on element state conditions.
/// </summary>
public class StateDrivenStyle : StyleSetterBase<StateDrivenStyle>
{
    private ElementBuilder _owner = null!;
    private bool _isActive;
    // One pool per thread, so taking a style never locks even with several Paper instances around.
    [ThreadStatic] private static ObjectPool<StateDrivenStyle>? s_pool;
    private static ObjectPool<StateDrivenStyle> Pool => s_pool ??= new ObjectPool<StateDrivenStyle>(() => new StateDrivenStyle());

    // Private constructor for the pool
    private StateDrivenStyle() : base(default)
    {
        _isActive = false;
    }

    // Constructor for direct creation (used internally)
    private StateDrivenStyle(ElementBuilder owner, bool isActive) : base(owner.Handle)
    {
        _owner = owner;
        _isActive = isActive;
    }

    /// <summary>
    /// Gets a StateDrivenStyle from the pool
    /// </summary>
    internal static StateDrivenStyle Get(ElementBuilder owner, bool isActive)
    {
        StateDrivenStyle style = Pool.Get();
        style.Initialize(owner, isActive);
        return style;
    }

    /// <summary>
    /// Initializes a pooled StateDrivenStyle with new values
    /// </summary>
    private void Initialize(ElementBuilder owner, bool isActive)
    {
        // Use reflection or another method to set base.Element
        Handle = owner.Handle;

        // Set fields with new values
        _owner = owner;
        _isActive = isActive;
    }

    // Nothing is written while the state is not the one in effect.
    private protected override Paper? SinkPaper => _isActive ? _owner._paper : null;

    /// <summary> Applies the predefined styles from the given template to the element, but only when this state-driven style is active (the condition is met). Returns this instance for fluent chaining. </summary>
    public StateDrivenStyle Style(StyleTemplate style)
    {
        if (_isActive)
            style.ApplyTo(Handle);

        return this;
    }

    /// <summary> Applies the named styles to the element if the current state condition is active. </summary>
    public StateDrivenStyle Style(params string[] names)
    {
        if (_isActive)
            foreach (string styleName in names)
                _owner._paper.ApplyStyleWithStates(Handle, styleName);

        return this;
    }

    /// <summary> Conditionally applies the named style templates to the element when condition is true and the state is active. </summary>
    public StateDrivenStyle StyleIf(bool condition, params string[] names)
    {
        if (_isActive && condition)
        {
            foreach (string styleName in names)
                _owner._paper.ApplyStyleWithStates(Handle, styleName);
        }
        return this;
    }

    /// <summary>
    /// Configures a property transition with the specified duration and easing function.
    /// </summary>
    /// <param name="property">The property to animate</param>
    /// <param name="duration">Animation duration in seconds</param>
    /// <param name="easing">Optional easing function</param>
    protected override StateDrivenStyle SetTransition(GuiProp property, float duration, Func<float, float>? easing)
    {
        if (_isActive)
            _owner._paper.SetTransitionConfig(Handle.Data.ID, property, duration, easing);
        return this;
    }

    /// <summary>
    /// Returns to the element builder to continue the building chain and
    /// returns this object to the pool
    /// </summary>
    public ElementBuilder End()
    {
        ElementBuilder owner = _owner;
        Pool.Return(this);
        return owner;
    }
}

/// <summary>
/// A template that can store and apply a collection of style properties
/// </summary>
public class StyleTemplate : StyleSetterBase<StyleTemplate>
{
    private readonly Dictionary<GuiProp, (float duration, Func<float, float>? easing)> _transitions = [];

    /// <summary>
    /// Creates a new style template
    /// </summary>
    private StyleValues _collected;

    // A template has no element to write at; it gathers what was declared instead.
    private protected override Paper? SinkPaper => null;
    private protected override StyleTemplate? SinkCollector => this;

    public StyleTemplate() : base(default) { }

    /// <summary>Records a declared value. Called by the shared setter, not through it.</summary>
    internal void Collect<TValue>(GuiProp property, TValue value) => _collected.Set(property, value);

    /// <summary>
    /// Sets a style property in the template
    /// </summary>
    /// <summary>
    /// Configures a property transition with the specified duration and easing function.
    /// </summary>
    /// <param name="property">The property to animate</param>
    /// <param name="duration">Animation duration in seconds</param>
    /// <param name="easing">Optional easing function</param>
    protected override StyleTemplate SetTransition(GuiProp property, float duration, Func<float, float>? easing)
    {
        _transitions[property] = (duration, easing);
        return this;
    }

    /// <summary>
    /// Applies all style properties in this template to an element
    /// </summary>
    /// <param name="element">The element to apply styles to</param>
    public void ApplyTo(ElementHandle element)
    {
        if (element.Owner == null) throw new ArgumentNullException(nameof(element));
        element.Owner!.MergeStyleValues(element.Data.ID, ref _collected);

        // Apply transitions
        foreach (KeyValuePair<GuiProp, (float duration, Func<float, float>? easing)> kvp in _transitions)
        {
            element.Owner!.SetTransitionConfig(element.Data.ID, kvp.Key, kvp.Value.duration, kvp.Value.easing);
        }
    }

    /// <summary>
    /// Applies a template to another template
    /// </summary>
    public StyleTemplate ApplyTo(StyleTemplate other)
    {
        StyleValues.MergeInto(ref _collected, ref other._collected);

        // Apply transitions
        foreach (KeyValuePair<GuiProp, (float duration, Func<float, float>? easing)> kvp in _transitions)
        {
            other.SetTransition(kvp.Key, kvp.Value.duration, kvp.Value.easing);
        }
        return other;
    }

    /// <summary>
    /// Creates a copy of this template
    /// </summary>
    public StyleTemplate Clone()
    {
        var clone = new StyleTemplate
        {
            _collected = _collected
        };

        // Clone transitions
        foreach (KeyValuePair<GuiProp, (float duration, Func<float, float>? easing)> kvp in _transitions)
        {
            clone._transitions[kvp.Key] = kvp.Value;
        }
        return clone;
    }
}

/// <summary>
/// Provides a fluent API for building and configuring UI elements.
/// Implements IDisposable to support hierarchical element creation using 'using' blocks.
/// </summary>
public sealed class ElementBuilder : StyleSetterBase<ElementBuilder>, IDisposable
{
    internal Paper _paper;

    /// <summary>Style properties that are always applied.</summary>
    public StateDrivenStyle Normal => StateDrivenStyle.Get(this, true);

    /// <summary>Style properties applied when the element is hovered.</summary>
    public StateDrivenStyle Hovered => StateDrivenStyle.Get(this, _paper.IsElementHovered(Handle.Data.ID));

    /// <summary>Style properties applied when the element is active (pressed).</summary>
    public StateDrivenStyle Active => StateDrivenStyle.Get(this, _paper.IsElementActive(Handle.Data.ID));

    /// <summary>Style properties applied when the element has focus.</summary>
    public StateDrivenStyle Focused => StateDrivenStyle.Get(this, _paper.IsElementFocused(Handle.Data.ID));

    /// <summary>Style properties applied when the element has focus while navigation is active, for focus rings that only keyboard and gamepad users see.</summary>
    public StateDrivenStyle FocusVisible => StateDrivenStyle.Get(this, _paper.IsElementFocusVisible(Handle.Data.ID));

    // <summary>Style properties applied when the _Parent_ element has focus - but we want to apply to this element even though it's not interactable
    public StateDrivenStyle ParentFocused => StateDrivenStyle.Get(this, _paper.IsParentFocused);


    public ElementBuilder(Paper paper, ElementHandle handle) : base(handle)
    {
        _paper = paper;
    }

    internal void Rebind(ElementHandle handle) => Handle = handle;

    private protected override Paper? SinkPaper => _paper;

    /// <summary>
    /// Configures a property transition with the specified duration and easing function.
    /// </summary>
    /// <param name="property">The property to animate</param>
    /// <param name="duration">Animation duration in seconds</param>
    /// <param name="easing">Optional easing function</param>
    protected override ElementBuilder SetTransition(GuiProp property, float duration, Func<float, float>? easing)
    {
        _paper.SetTransitionConfig(Handle.Data.ID, property, duration, easing);
        return this;
    }

    /// <summary>
    /// Creates a conditional style state that only applies if the condition is true.
    /// </summary>
    /// <param name="condition">Boolean condition to evaluate</param>
    public StateDrivenStyle If(bool condition) => StateDrivenStyle.Get(this, condition);

    /// <summary>Style properties applied while the named breakpoint matches the viewport.</summary>
    public StateDrivenStyle Breakpoint(string name) => StateDrivenStyle.Get(this, _paper.IsBreakpoint(name));

    /// <summary>Style properties applied while the breakpoint matches the viewport.</summary>
    public StateDrivenStyle Breakpoint(in Breakpoint breakpoint) => StateDrivenStyle.Get(this, _paper.ViewportMatches(breakpoint));

    /// <summary>Style properties applied while the viewport is at least this wide.</summary>
    public StateDrivenStyle MinViewportWidth(float width) => StateDrivenStyle.Get(this, _paper.ViewportWidth >= width);

    /// <summary>Style properties applied while the viewport is at most this wide.</summary>
    public StateDrivenStyle MaxViewportWidth(float width) => StateDrivenStyle.Get(this, _paper.ViewportWidth <= width);

    /// <summary>Style properties applied while the viewport is at least this tall.</summary>
    public StateDrivenStyle MinViewportHeight(float height) => StateDrivenStyle.Get(this, _paper.ViewportHeight >= height);

    /// <summary>Style properties applied while the viewport is at most this tall.</summary>
    public StateDrivenStyle MaxViewportHeight(float height) => StateDrivenStyle.Get(this, _paper.ViewportHeight <= height);

    /// <summary>Style properties applied while the viewport is taller than it is wide.</summary>
    public StateDrivenStyle Portrait => StateDrivenStyle.Get(this, _paper.IsPortrait);

    /// <summary>Style properties applied while the viewport is at least as wide as it is tall.</summary>
    public StateDrivenStyle Landscape => StateDrivenStyle.Get(this, _paper.IsLandscape);

    /// <summary>
    /// Inherits style properties from the specified element or from the parent if not specified.
    /// </summary>
    public ElementBuilder InheritStyle(ElementHandle? element = null)
    {
        if (element != null)
        {
            Handle.Data._elementStyle.SetParent(element.Value.Data._elementStyle);
            return this;
        }

        ElementHandle parentHandle = Handle.GetParentHandle();
        if (parentHandle.IsValid)
            Handle.Data._elementStyle.SetParent(parentHandle.Data._elementStyle);

        return this;
    }

    /// <summary> Applies all style properties from the specified template to this element. </summary>
    public ElementBuilder Style(StyleTemplate style)
    {
        style.ApplyTo(Handle);
        return this;
    }

    /// <summary>
    /// Applies a named style, and the variants of it for the states the element is in, to the element.
    /// </summary>
    /// <param name="name">The name the style was registered under.</param>
    /// <returns>This builder.</returns>
    public ElementBuilder Style(string name)
    {
        _paper.ApplyStyleWithStates(Handle, name);
        return this;
    }

    /// <summary> Applies one or more named styles to the element. </summary>
    public ElementBuilder Style(params string[] names)
    {
        foreach (string name in names)
            _paper.ApplyStyleWithStates(Handle, name);

        return this;
    }

    /// <summary>
    /// Applies a named style, and the variants of it for the states the element is in, when a condition holds.
    /// </summary>
    /// <param name="condition">Whether to apply the style.</param>
    /// <param name="name">The name the style was registered under.</param>
    /// <returns>This builder.</returns>
    public ElementBuilder StyleIf(bool condition, string name)
    {
        if (condition)
            _paper.ApplyStyleWithStates(Handle, name);
        return this;
    }

    /// <summary>
    /// Applies one or more named styles, and the variants of them for the states the element is in, when a condition holds.
    /// </summary>
    /// <param name="condition">Whether to apply the styles.</param>
    /// <param name="names">The names the styles were registered under.</param>
    /// <returns>This builder.</returns>
    public ElementBuilder StyleIf(bool condition, params string[] names)
    {
        if (condition)
            foreach (string name in names)
                _paper.ApplyStyleWithStates(Handle, name);
        return this;
    }

    #region Event Handlers

    /// <summary>Makes the element incapable of receiving focus.</summary>
    public ElementBuilder IsNotFocusable()
    {
        Handle.Data.IsFocusable = false;
        return this;
    }

    /// <summary>
    /// Hooks this element to its parent's interaction states.
    /// When the parent is hovered, active, focused, or dragging, this element will also be considered in those states and receive the events.
    /// </summary>
    public ElementBuilder HookToParent()
    {
        Handle.Data.IsHookedToParent = true;

        // Mark the parent as having hooked children for optimization
        ElementHandle parent = Handle.GetParentHandle();
        if (parent.IsValid)
        {
            parent.Data.IsAHookedParent = true;
        }

        return this;
    }

    /// <summary>
    /// Sets the tab index for keyboard navigation.
    /// Elements with lower tab indices are focused first when pressing Tab.
    /// Use -1 to exclude from tab navigation (default).
    /// </summary>
    public ElementBuilder TabIndex(int index)
    {
        Handle.Data.TabIndex = index;
        return this;
    }

    /// <summary>
    /// Lets keyboard and gamepad navigation move focus to this element: arrow keys or
    /// <see cref="Paper.Navigate"/> pick it spatially and Tab visits it in tree order after any positive TabIndex.
    /// </summary>
    public ElementBuilder Navigable(bool navigable = true)
    {
        Handle.Data.Navigable = navigable;
        return this;
    }

    /// <summary> Makes this element navigable and the one navigation focuses first on screen, or inside a scope passed to <see cref="Paper.FocusDefault"/>. </summary>
    public ElementBuilder DefaultFocus(bool isDefault = true)
    {
        Handle.Data.DefaultFocus = isDefault;
        if (isDefault) Handle.Data.Navigable = true;
        return this;
    }

    /// <summary> Sets a callback for <see cref="Paper.Cancel"/> while focus is on this element or inside it. Stop propagation to keep it from reaching parents and <see cref="Paper.OnCancel"/>. </summary>
    public ElementBuilder OnCancel(Action<ElementEvent> handler)
    {
        Handle.Data.OnCancel += handler;
        return this;
    }

    /// <summary> Sets a callback for when navigation focuses an element inside this one, so a scroll container can scroll by <see cref="ScrollIntoViewEvent.Delta"/>. </summary>
    public ElementBuilder OnScrollIntoView(Action<ScrollIntoViewEvent> handler)
    {
        Handle.Data.OnScrollIntoView += handler;
        return this;
    }

    /// <summary>Sets a callback that runs after layout calculation is complete.</summary>
    public ElementBuilder OnPostLayout(Action<ElementHandle, Rect> handler)
    {
        Handle.Data.OnPostLayout += handler;
        return this;
    }

    /// <summary>Sets a callback that runs after layout calculation is complete, with a captured value.</summary>
    public ElementBuilder OnPostLayout<T>(T capturedValue, Action<T, ElementHandle, Rect> handler) =>
        OnPostLayout(StateHandler<T, ElementHandle, Rect>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the element is pressed. Both the left and right mouse button
    /// trigger this event.</summary>
    public ElementBuilder OnPress(Action<ClickEvent> handler)
    {
        Handle.Data.OnPress += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is pressed, with a captured value. Both the left and
    /// right mouse button trigger this event.</summary>
    public ElementBuilder OnPress<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnPress(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the element is held down.</summary>
    public ElementBuilder OnHeld(Action<ClickEvent> handler)
    {
        Handle.Data.OnHeld += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is held down, with a captured value.</summary>
    public ElementBuilder OnHeld<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnHeld(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>
    /// Sets a callback that runs once the element has been pressed and held still for <see cref="Paper.LongPressTime"/>.
    /// Letting go afterwards does not click it. Without one, a finger held on an element with a right click handler right
    /// clicks it.
    /// </summary>
    public ElementBuilder OnLongPress(Action<ClickEvent> handler)
    {
        Handle.Data.OnLongPress += handler;
        return this;
    }

    /// <summary>Sets a callback that runs once the element has been pressed and held still, with a captured value.</summary>
    public ElementBuilder OnLongPress<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnLongPress(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>
    /// Sets a callback that runs while two fingers pan, pinch and turn on the element or its children. What the fingers
    /// pressed lets go when the gesture starts.
    /// </summary>
    public ElementBuilder OnGesture(Action<GestureEvent> handler)
    {
        Handle.Data.OnGesture += handler;
        return this;
    }

    /// <summary>Sets a callback that runs while two fingers pan, pinch and turn on the element, with a captured value.</summary>
    public ElementBuilder OnGesture<T>(T capturedValue, Action<T, GestureEvent> handler) =>
        OnGesture(StateHandler<T, GestureEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the element is clicked.</summary>
    public ElementBuilder OnClick(Action<ClickEvent> handler)
    {
        Handle.Data.OnClick += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is clicked, with a captured value.</summary>
    public ElementBuilder OnClick<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnClick(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary> Sets a callback that runs when the user starts dragging the element. </summary>
    public ElementBuilder OnDragStart(Action<DragEvent> handler)
    {
        Handle.Data.OnDragStart += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is dragged, with a captured value.</summary>
    public ElementBuilder OnDragStart<T>(T capturedValue, Action<T, DragEvent> handler) =>
        OnDragStart(StateHandler<T, DragEvent>.Rent(_paper, capturedValue, handler));

    /// <summary> Sets a callback that runs while the element is being dragged. </summary>
    public ElementBuilder OnDragging(Action<DragEvent> handler)
    {
        Handle.Data.OnDragging += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is dragged, with a captured value.</summary>
    public ElementBuilder OnDragging<T>(T capturedValue, Action<T, DragEvent> handler) =>
        OnDragging(StateHandler<T, DragEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the element is released after dragging.</summary>
    public ElementBuilder OnDragEnd(Action<DragEvent> handler)
    {
        Handle.Data.OnDragEnd += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is released after dragging, with a captured value.</summary>
    public ElementBuilder OnDragEnd<T>(T capturedValue, Action<T, DragEvent> handler) =>
        OnDragEnd(StateHandler<T, DragEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the mouse button is released after clicking this element. Both the
    /// left and right mouse button trigger this event.</summary>
    public ElementBuilder OnRelease(Action<ClickEvent> handler)
    {
        Handle.Data.OnRelease += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the mouse button is released after clicking this element, with a
    /// captured value. Both the left and right mouse button trigger this event.</summary>
    public ElementBuilder OnRelease<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnRelease(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary> Sets a callback that runs when the element is double-clicked. </summary>
    public ElementBuilder OnDoubleClick(Action<ClickEvent> handler)
    {
        Handle.Data.OnDoubleClick += handler;
        return this;
    }

    /// <summary> Sets a callback that runs when the element is double-clicked, with a captured value. </summary>
    public ElementBuilder OnDoubleClick<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnDoubleClick(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the element is right-clicked.</summary>
    public ElementBuilder OnRightClick(Action<ClickEvent> handler)
    {
        Handle.Data.OnRightClick += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the element is right-clicked, with a captured value.</summary>
    public ElementBuilder OnRightClick<T>(T capturedValue, Action<T, ClickEvent> handler) =>
        OnRightClick(StateHandler<T, ClickEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when scrolling occurs over the element.</summary>
    public ElementBuilder OnScroll(Action<ScrollEvent> handler)
    {
        Handle.Data.OnScroll += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when scrolling occurs over the element, with a captured value.</summary>
    public ElementBuilder OnScroll<T>(T capturedValue, Action<T, ScrollEvent> handler) =>
        OnScroll(StateHandler<T, ScrollEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when a key is pressed while the element is focused.</summary>
    public ElementBuilder OnKeyPressed(Action<KeyEvent> handler)
    {
        Handle.Data.OnKeyPressed += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when a key is pressed while the element is focused, with a captured value.</summary>
    public ElementBuilder OnKeyPressed<T>(T capturedValue, Action<T, KeyEvent> handler) =>
        OnKeyPressed(StateHandler<T, KeyEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when a character is typed while the element is focused.</summary>
    public ElementBuilder OnTextInput(Action<TextInputEvent> handler)
    {
        Handle.Data.OnTextInput += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when a character is typed while the element is focused, with a captured value.</summary>
    public ElementBuilder OnTextInput<T>(T capturedValue, Action<T, TextInputEvent> handler) =>
        OnTextInput(StateHandler<T, TextInputEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the cursor hovers over the element.</summary>
    public ElementBuilder OnHover(Action<ElementEvent> handler)
    {
        Handle.Data.OnHover += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the cursor hovers over the element, with a captured value.</summary>
    public ElementBuilder OnHover<T>(T capturedValue, Action<T, ElementEvent> handler) =>
        OnHover(StateHandler<T, ElementEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the Focused state changes.</summary>
    public ElementBuilder OnFocusChange(Action<FocusEvent> handler)
    {
        Handle.Data.OnFocusChange += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the Focused state changes, with a captured value.</summary>
    public ElementBuilder OnFocusChange<T>(T capturedValue, Action<T, FocusEvent> handler) =>
        OnFocusChange(StateHandler<T, FocusEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the cursor enters the element's bounds.</summary>
    public ElementBuilder OnEnter(Action<ElementEvent> handler)
    {
        Handle.Data.OnEnter += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the cursor enters the element's bounds, with a captured value.</summary>
    public ElementBuilder OnEnter<T>(T capturedValue, Action<T, ElementEvent> handler) =>
        OnEnter(StateHandler<T, ElementEvent>.Rent(_paper, capturedValue, handler));

    /// <summary>Sets a callback that runs when the cursor leaves the element's bounds.</summary>
    public ElementBuilder OnLeave(Action<ElementEvent> handler)
    {
        Handle.Data.OnLeave += handler;
        return this;
    }

    /// <summary>Sets a callback that runs when the cursor leaves the element's bounds, with a captured value.</summary>
    public ElementBuilder OnLeave<T>(T capturedValue, Action<T, ElementEvent> handler) =>
        OnLeave(StateHandler<T, ElementEvent>.Rent(_paper, capturedValue, handler));

    #endregion

    #region Behavior Configuration

    /// <summary>Makes the element non-interactive (ignores mouse/touch events).</summary>
    public ElementBuilder IsNotInteractable()
    {
        Handle.Data.IsNotInteractable = true;
        return this;
    }

    /// <summary>
    /// Sets the mouse cursor shape shown while this element is hovered (e.g.
    /// <see cref="PaperCursor.Pointer"/> for clickable elements, <see cref="PaperCursor.ResizeHorizontal"/>
    /// for a splitter). Read the resolved shape via <see cref="Paper.CurrentCursor"/> or hook
    /// <see cref="Paper.OnCursorChange"/> to apply it to the OS window.
    /// </summary>
    public ElementBuilder Cursor(PaperCursor cursor)
    {
        Handle.Data.Cursor = cursor;
        return this;
    }

    /// <summary>
    /// Sets the mouse cursor shape shown while this element is pressed/dragged (e.g.
    /// <see cref="PaperCursor.Grabbing"/> to pair with a <see cref="PaperCursor.Grab"/> hover cursor).
    /// While dragging this takes priority over <see cref="Cursor"/>; if left unset the drag falls
    /// back to the hover cursor.
    /// </summary>
    public ElementBuilder CursorDragging(PaperCursor cursor)
    {
        Handle.Data.CursorDragging = cursor;
        return this;
    }

    /// <summary>
    /// Makes any event on this element not trigger any parent events. Its parents still count as hovered while the
    /// pointer is over it, unless it is also on a raised <see cref="Layer(int)"/>, as a pop-up is.
    /// </summary>
    public ElementBuilder StopEventPropagation()
    {
        Handle.Data.StopPropagation = true;
        return this;
    }

    /// <summary>
    /// Keeps drags that start in this element from reaching its parents, while clicks and presses
    /// still bubble. A control inside something draggable wants exactly this: working the control
    /// must not drag the container, but clicking it should still select the container.
    /// </summary>
    public ElementBuilder StopDragPropagation()
    {
        Handle.Data.StopDragPropagation = true;
        return this;
    }

    /// <summary>Sets the layout direction for child elements.</summary>
    /// <param name="layoutType">How child elements should be arranged (Row or Column)</param>
    public ElementBuilder LayoutType(LayoutType layoutType)
    {
        Handle.Data.LayoutType = layoutType;
        return this;
    }

    /// <summary>Arrange children in the given number of equal-width columns.</summary>
    public ElementBuilder Columns(int columns)
    {
        Handle.Data.LayoutType = PaperUI.LayoutType.Grid;
        Handle.Data._gridColumns = columns;
        return this;
    }
    /// <summary>Arrange children in overlapping layers.</summary>
    public ElementBuilder Overlay()
    {
        Handle.Data.LayoutType = PaperUI.LayoutType.Overlay;
        return this;
    }
    /// <summary>Set the default cross-axis alignment of children.</summary>
    public ElementBuilder AlignItems(LayoutAlignment alignment)
    {
        Handle.Data._alignItems = alignment;
        return this;
    }
    /// <summary>Override the cross-axis alignment of this element.</summary>
    public ElementBuilder AlignSelf(LayoutAlignment alignment)
    {
        Handle.Data._alignSelf = alignment;
        return this;
    }
    /// <summary>Distribute leftover space along the layout direction.</summary>
    public ElementBuilder JustifyContent(LayoutJustification justify)
    {
        Handle.Data._justify = justify;
        return this;
    }
    /// <summary>Reverse the layout order without changing declaration order.</summary>
    public ElementBuilder ReverseLayout(bool reverse = true)
    {
        Handle.Data._reverseLayout = reverse;
        return this;
    }
    /// <summary>Sets how the element is positioned within its parent.</summary>
    /// <param name="positionType">Position strategy (SelfDirected or ParentDirected)</param>
    public ElementBuilder PositionType(PositionType positionType)
    {
        Handle.Data.PositionType = positionType;
        return this;
    }

    /// <summary>Sets whether the element is visible.</summary>
    /// <param name="visible">True to show the element, false to hide it</param>
    public ElementBuilder Visible(bool visible)
    {
        Handle.Data.Visible = visible;
        return this;
    }

    /// <summary>
    /// Sets a content sizing function for auto-sized elements.
    /// The function receives optional width and height constraints and should return the preferred content size.
    /// This is particularly useful for custom controls that need to calculate their own size based on content.
    /// </summary>
    /// <param name="sizer">
    /// Function that takes (maxWidth?, maxHeight?) and returns (preferredWidth, preferredHeight)?.
    /// Return null if the element cannot be sized with the given constraints.
    /// </param>
    /// <returns>This builder for method chaining</returns>
    /// <example>
    /// // Example: Size based on text content
    /// .ContentSizer((maxWidth, maxHeight) => {
    ///     var textSize = MeasureText("My content", font, fontSize);
    ///     return (textSize.Width + padding * 2, textSize.Height + padding * 2);
    /// })
    ///
    /// // Example: Aspect ratio sizing
    /// .ContentSizer((maxWidth, maxHeight) => {
    ///     const float aspectRatio = 16.0 / 9.0;
    ///     if (maxWidth.HasValue) {
    ///         return (maxWidth.Value, maxWidth.Value / aspectRatio);
    ///     }
    ///     if (maxHeight.HasValue) {
    ///         return (maxHeight.Value * aspectRatio, maxHeight.Value);
    ///     }
    ///     return (320, 180); // Default size
    /// })
    /// </example>
    public ElementBuilder ContentSizer(Func<float?, float?, (float, float)?> sizer)
    {
        Handle.Data.ContentSizer = sizer;
        Handle.Data._intrinsicSize = null;
        Handle.Data._cacheContentSizer = false;
        return this;
    }

    /// <summary>
    /// Caches the sizer's result across frames instead of calling it every frame.
    /// Increment the revision when the measured content changes.
    /// </summary>
    public ElementBuilder ContentSizer(Func<float?, float?, (float, float)?> sizer, long revision)
    {
        Handle.Data.ContentSizer = sizer;
        Handle.Data._intrinsicSize = null;
        Handle.Data._cacheContentSizer = true;
        Handle.Data._contentRevision = revision;
        return this;
    }

    /// <summary>
    /// Sets a simple content sizing function that returns a fixed size.
    /// </summary>
    /// <param name="width">Fixed preferred width</param>
    /// <param name="height">Fixed preferred height</param>
    /// <returns>This builder for method chaining</returns>
    public ElementBuilder ContentSizer(float width, float height)
    {
        Handle.Data.ContentSizer = null;
        Handle.Data._intrinsicSize = new Prowl.Scaffold.Size(width, height);
        return this;
    }

    /// <summary>
    /// Removes any content sizing function, allowing the element to use default sizing behavior.
    /// </summary>
    /// <returns>This builder for method chaining</returns>
    public ElementBuilder ClearContentSizer()
    {
        Handle.Data.ContentSizer = null;
        Handle.Data._intrinsicSize = null;
        return this;
    }

    /// <summary>Enables content clipping to the element's bounds.</summary>
    public ElementBuilder Clip()
    {
        Handle.Data._scissorEnabled = true;
        return this;
    }

    /// <summary>
    /// Keeps raised layers inside this element. Descendants on a higher <see cref="Layer(int)"/>
    /// still draw and take the pointer above their siblings, but within this element and its clip
    /// instead of over everything else. Useful for a UI drawn into a panel, a preview, or a
    /// scrolling list whose popups should stay put.
    /// </summary>
    public ElementBuilder IsolateLayers()
    {
        Handle.Data._isolateLayers = true;
        return this;
    }

    /// <summary>
    /// Flips the alignment of the element so it stays within the screen bounds.
    /// Applied after layout, before rendering. Works with both SelfDirected and ParentDirected elements.
    /// Children are moved with the parent automatically.
    /// </summary>
    /// <param name="areaToAvoid">Optionally specifies an area the element opens beside, such as the parent item
    /// of a submenu. The element flips to the other side of it horizontally, and aligns with its bottom or top edge
    /// vertically. If neither side has enough room, it goes below or above the area.</param>
    public ElementBuilder ClampToScreen(Rect areaToAvoid = default)
    {
        Handle.Data._clampToScreen = true;
        Handle.Data._clampToScreenAvoidanceArea = areaToAvoid;
        return this;
    }

    /// <summary>
    /// Places the element on a specific rendering layer. Higher values render on top of
    /// lower ones and are hit-tested first.
    /// </summary>
    /// <param name="layer">
    /// Layer value. Use <see cref="Layer.Base"/>, <see cref="Layer.Overlay"/>,
    /// <see cref="Layer.Topmost"/>, or any custom <see cref="int"/> (e.g. <c>Layer.Overlay + 10</c>
    /// to wedge a new tier between the named ones).
    /// </param>
    public ElementBuilder Layer(int layer)
    {
        Handle.Data.Layer = layer;
        return this;
    }

    /// <summary> Sets the text content of the element with the specified font. Add <see cref="RichText"/> to draw it as rich text. </summary>
    public ElementBuilder Text(string text, FontFile font)
    {
        Handle.Data.Paragraph = text;
        Handle.Data.Font = font;
        return this;
    }

    /// <summary>
    /// Draws this element's text as a mask character, for passwords and anything else that
    /// should not be readable over someone's shoulder. The element keeps the real text, so
    /// measuring and hit testing still work on it. A mask also wins over <see cref="RichText"/>.
    /// </summary>
    public ElementBuilder IsPassword(char mask = '*')
    {
        Handle.Data.MaskChar = mask;
        return this;
    }

    /// <summary>
    /// Draws this element's <see cref="Text"/> as rich text.
    ///
    /// <para>A tag is a name and optional arguments between angle brackets, and an empty closing
    /// tag ends the most recent one. Styling: <c>b</c>, <c>i</c>, <c>u</c>, <c>s</c>, <c>mono</c>,
    /// <c>size 1.5</c>, <c>link url</c>, and a colour as <c>#f80</c> or a name like <c>red</c>.
    /// Effects, each taking an optional strength, speed and <c>#colour</c>: <c>shake</c>,
    /// <c>wiggle</c>, <c>wave</c>, <c>sizewave</c>, <c>bounce</c>, <c>slide</c>, <c>dangle</c>,
    /// <c>pendulum</c>, <c>swing</c>, <c>rotate</c>, <c>pulse</c>, <c>rainbow</c>.</para>
    ///
    /// <para>The faces are optional. A style whose face is missing falls back to the regular font.</para>
    /// </summary>
    public ElementBuilder RichText(FontFile? bold = null, FontFile? italic = null, FontFile? boldItalic = null, FontFile? mono = null)
    {
        Handle.Data.IsRichText = true;
        Handle.Data.FontBold = bold;
        Handle.Data.FontItalic = italic;
        Handle.Data.FontBoldItalic = boldItalic;
        Handle.Data.FontMono = mono;
        return this;
    }

    /// <summary>
    /// Sets the text Alignment mode of the element.
    /// </summary>
    /// <param name="mode">The Text Alignment mode to apply</param>
    public ElementBuilder Alignment(TextAlignment mode)
    {
        Handle.Data.TextAlignment = mode;
        return this;
    }

    /// <summary>
    /// Sets the text wrapping mode of the element.
    /// </summary>
    /// <param name="mode">The text wrapping mode to apply</param>
    public ElementBuilder Wrap(TextWrapMode mode)
    {
        Handle.Data.WrapMode = mode;
        return this;
    }

    /// <summary>
    /// Truncate single-line text with a trailing ellipsis ("...") when it's wider than the element.
    /// The ellipsis is guaranteed to fit; has no effect on wrapped (multi-line) text.
    /// </summary>
    public ElementBuilder TextTruncate(bool truncate = true)
    {
        Handle.Data.Truncate = truncate;
        return this;
    }

    /// <summary>
    /// Whether this element's text was cut by <see cref="TextTruncate"/> when it was last drawn, which
    /// while the element is being built means the previous frame. <c>false</c> on its first frame.
    /// </summary>
    public bool WasTextTruncated => _paper.WasTextTruncated(Handle.Data.ID);

    /// <summary> Flex-wrap the parent-directed children: when they overrun this element's main axis they flow onto a new line, and the element auto-grows on the cross axis to fit every line. Space them with Gap (between items) and LineGap (between lines). Cross-axis stretch is resolved against the wrapped line size. Use fixed or auto cross sizes for content-driven lines. </summary>
    public ElementBuilder WrapContent(bool wrap = true)
    {
        Handle.Data.ContentWrap = wrap;
        return this;
    }


    /// <summary>
    /// Sets an image to be drawn inside the element, filling the element's layout rect.
    /// </summary>
    /// <param name="texture">The texture object (created via the renderer's CreateTexture).</param>
    /// <param name="tint">Optional tint color applied to the image. Defaults to white (no tint).</param>
    /// <param name="rotation">Rotation angle in degrees.</param>
    /// <param name="pivot">Pivot point for rotation as normalized coordinates (0-1). Defaults to center (0.5, 0.5).</param>
    /// <param name="scaleMode">How the image fills the element rect.</param>
    public ElementBuilder Image(object texture, Color32? tint = null, float rotation = 0f, Float2? pivot = null, ImageScaleMode scaleMode = ImageScaleMode.Stretch)
    {
        object tex = texture;
        Color32? color = tint;
        float rot = rotation;
        Float2 piv = pivot ?? new Float2(0.5f, 0.5f);
        ImageScaleMode mode = scaleMode;
        ElementHandle handle = Handle;
        ICanvasRenderer renderer = _paper.Renderer;
        _paper.Draw(ref handle, (canvas, rect) =>
        {
            float x = rect.Min.X;
            float y = rect.Min.Y;
            float w = rect.Size.X;
            float h = rect.Size.Y;

            if (mode != ImageScaleMode.Stretch)
            {
                Int2 texSize = renderer.GetTextureSize(tex);
                float texW = texSize.X;
                float texH = texSize.Y;

                if (texW > 0 && texH > 0)
                {
                    float scaleX = w / texW;
                    float scaleY = h / texH;

                    float scale = mode == ImageScaleMode.Fit
                        ? Maths.Min(scaleX, scaleY)
                        : Maths.Max(scaleX, scaleY); // Fill

                    float drawW = texW * scale;
                    float drawH = texH * scale;
                    x += (w - drawW) * 0.5f;
                    y += (h - drawH) * 0.5f;
                    w = drawW;
                    h = drawH;
                }
            }

            if (rot != 0f)
            {
                canvas.SaveState();
                float pivotX = x + w * piv.X;
                float pivotY = y + h * piv.Y;
                Transform2D transform = Transform2D.CreateTranslation(pivotX, pivotY)
                    * Transform2D.CreateRotation(rot)
                    * Transform2D.CreateTranslation(-pivotX, -pivotY);
                canvas.TransformBy(transform);
                canvas.DrawImage(tex, x, y, w, h, color);
                canvas.RestoreState();
            }
            else
            {
                canvas.DrawImage(tex, x, y, w, h, color);
            }
        });
        return this;
    }

    /// <summary>
    /// Applies a custom shader to the element's background rendering.
    /// The shader replaces the default rendering pipeline for this element's background.
    /// </summary>
    /// <param name="shader">The backend-specific shader object.</param>
    /// <param name="setupUniforms">Optional callback to set shader uniforms each frame.</param>
    public ElementBuilder CustomShader(object shader, Action<Quill.ShaderUniforms>? setupUniforms = null)
    {
        object shaderObj = shader;
        Action<ShaderUniforms>? setup = setupUniforms;
        ElementHandle handle = Handle;
        _paper.Draw(ref handle, (canvas, rect) =>
        {
            canvas.SetCustomShader(shaderObj);
            if (setup != null)
            {
                var uniforms = new Quill.ShaderUniforms();
                setup(uniforms);
                foreach (KeyValuePair<string, object> kvp in uniforms.Values)
                    canvas.SetShaderUniform(kvp.Key, kvp.Value);
            }
            canvas.RectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, Color.White);
            canvas.ClearCustomShader();
        });
        return this;
    }

    #endregion

    #region Text Input

    /// <summary>
    /// Settings for text input controls (TextField and TextArea).
    /// </summary>
    public struct TextInputSettings
    {
        /// <summary>Font used to render the text</summary>
        public FontFile? Font;

        /// <summary>Color of the text</summary>
        public Color TextColor;

        /// <summary>Placeholder text shown when the field is empty</summary>
        public string Placeholder;

        /// <summary>Color of the placeholder text</summary>
        public Color PlaceholderColor;

        /// <summary>Whether the input is read-only</summary>
        public bool ReadOnly;

        /// <summary>Maximum number of characters allowed (0 = no limit)</summary>
        public int MaxLength;

        /// <summary>Allow text to wrap instead of scrolling (For Multi-Line Only)</summary>
        public bool DoWrap;

        /// <summary>
        /// Optional filter for character input. Return true to accept the character, false to reject it.
        /// When null, all non-control characters are accepted.
        /// </summary>
        public Func<char, string, bool>? CharFilter;

        /// <summary>When true, all text is selected when the field gains focus.</summary>
        public bool SelectAllOnFocus;

        /// <summary> When non-null, every visible character is replaced with this glyph for layout and rendering; the underlying value is unchanged. Used by password fields. </summary>
        public char? MaskChar;

        /// <summary>
        /// Programmatic value override. When non-null, the field's internal value is forced
        /// to this string for the current frame, even when focused. Use this for explicit
        /// pushes from outside the field — autocomplete picks, undo/redo, code-side rewrites
        /// — where simply comparing the external value to internal state would be unsafe
        /// (filters / formatters can round-trip stripped characters mid-typing, e.g. a
        /// numeric field stripping the trailing "." in "0." before the decimal lands).
        /// <para>Set this only on the frame where you want to force the change; on
        /// subsequent frames the field's internal state is authoritative again.</para>
        /// </summary>
        public string? ForceValue;

        /// <summary> Companion to ForceValue: when true and a force-update lands while focused, the new text is fully selected so the user's next keystroke replaces it. When the field isn't focused this flag is ignored (no selection on a non-focused field). </summary>
        public bool ForceSelectAll;

        /// <summary>Creates default text input settings</summary>
        public static TextInputSettings Default => new TextInputSettings
        {
            Font = null,
            TextColor = Color32.FromArgb(255, 250, 250, 250),
            Placeholder = "",
            PlaceholderColor = Color32.FromArgb(160, 200, 200, 200),
            ReadOnly = false,
            MaxLength = 0,
            DoWrap = true,
            SelectAllOnFocus = false,
            MaskChar = null,
            ForceValue = null,
            ForceSelectAll = false,
        };
    }

    /// <summary>
    /// Internal state container for text input data to reduce storage operations.
    /// Supports both single-line and multi-line text input.
    /// </summary>
    public struct TextInputState
    {
        public string Value;
        public int CursorPosition;
        public int SelectionStart;
        public int SelectionEnd;
        public float ScrollOffsetX;
        public float ScrollOffsetY;
        public bool IsFocused;
        public bool IsMultiLine;
        /// <summary>The cursor still has to be scrolled into view once the input has been laid out.</summary>
        public bool RevealCursor;
        /// <summary>Where Up and Down aim for, kept while the cursor only moves vertically.</summary>
        public float? GoalX;
        /// <summary>When the cursor last moved, which its blink restarts from.</summary>
        public float BlinkStart;

        public readonly bool HasSelection => SelectionStart >= 0 && SelectionEnd >= 0 && SelectionStart != SelectionEnd;

        public void ClearSelection()
        {
            SelectionStart = -1;
            SelectionEnd = -1;
        }

        public void DeleteSelection()
        {
            if (!HasSelection) return;

            int start = Maths.Min(SelectionStart, SelectionEnd);
            int end = Maths.Max(SelectionStart, SelectionEnd);
            Value = Value.Remove(start, end - start);
            CursorPosition = start;
            ClearSelection();
        }

        public void ClampValues()
        {
            CursorPosition = Maths.Clamp(CursorPosition, 0, Value.Length);
            SelectionStart = SelectionStart < 0 ? -1 : Maths.Clamp(SelectionStart, 0, Value.Length);
            SelectionEnd = SelectionEnd < 0 ? -1 : Maths.Clamp(SelectionEnd, 0, Value.Length);
        }

        /// <summary>Gets the current line that contains the cursor</summary>
        public readonly int GetCursorLine()
        {
            if (!IsMultiLine || string.IsNullOrEmpty(Value)) return 0;

            int line = 0;
            for (int i = 0; i < CursorPosition && i < Value.Length; i++)
            {
                if (Value[i] == '\n') line++;
            }
            return line;
        }

        /// <summary>Gets all lines in the text</summary>
        public readonly string[] GetLines()
        {
            if (string.IsNullOrEmpty(Value)) return new[] { "" };
            return Value.Split('\n');
        }

        /// <summary>Gets the column position of the cursor within its line</summary>
        public readonly int GetCursorColumn()
        {
            if (string.IsNullOrEmpty(Value)) return 0;
            if (CursorPosition == 0) return 0;

            int lastNewline = Value.LastIndexOf('\n', Maths.Min(CursorPosition - 1, Value.Length - 1));
            return CursorPosition - (lastNewline + 1);
        }

        /// <summary>Clamps scroll offsets to valid ranges for text input</summary>
        public void ClampScrollOffsets(float contentWidth, float contentHeight, float visibleWidth, float visibleHeight)
        {
            float maxScrollX = Maths.Max(0, contentWidth - visibleWidth);
            float maxScrollY = Maths.Max(0, contentHeight - visibleHeight);

            ScrollOffsetX = Maths.Clamp(ScrollOffsetX, 0, maxScrollX);
            ScrollOffsetY = Maths.Clamp(ScrollOffsetY, 0, maxScrollY);
        }
    }

    /// <summary>
    /// Helper methods for text input state management.
    /// </summary>
    private TextInputState LoadTextInputState(string initialValue, bool isMultiLine)
    {
        var defaultState = new TextInputState
        {
            Value = initialValue ?? "",
            CursorPosition = (initialValue ?? "").Length,
            SelectionStart = -1,
            SelectionEnd = -1,
            ScrollOffsetX = 0.0f,
            ScrollOffsetY = 0.0f,
            IsFocused = false,
            IsMultiLine = isMultiLine
        };

        TextInputState state = _paper.GetElementStorage(Handle, "TextInputState", defaultState);
        state.IsFocused = _paper.IsElementFocused(Handle.Data.ID);
        state.IsMultiLine = isMultiLine; // Ensure consistency
        state.ClampValues();
        return state;
    }

    /// <summary>
    /// Loads state and reconciles it against the externally-provided value, with these rules:
    /// <list type="bullet">
    /// <item><description><see cref="TextInputSettings.ForceValue"/> set > apply unconditionally
    /// (the caller explicitly asked for this push). Optionally select-all per
    /// <see cref="TextInputSettings.ForceSelectAll"/>.</description></item>
    /// <item><description>Field NOT focused > external value is authoritative (gizmos, undo,
    /// code-side writes propagate in).</description></item>
    /// <item><description>Field IS focused (no force) > internal state wins; the external
    /// value is ignored. This avoids spurious select-alls when the caller's setter chain
    /// round-trips through filters/formatters that strip in-progress characters (e.g. a
    /// NumericField formatter stripping the trailing "." in "0.").</description></item>
    /// </list>
    /// Only safe to call once per frame, at the top of CreateTextInput where
    /// <paramref name="initialValue"/> is fresh from user code. Inside deferred callbacks
    /// (events, OnPostLayout render lambdas) the captured value is stale relative to storage
    /// that may have been mutated earlier in the same frame > use LoadTextInputState there.
    /// </summary>
    private TextInputState SyncTextInputState(string initialValue, bool isMultiLine, in TextInputSettings settings)
    {
        TextInputState state = LoadTextInputState(initialValue, isMultiLine);

        if (settings.ForceValue != null)
        {
            // Caller explicitly pushed a value > replace internal state regardless of focus.
            string forced = settings.ForceValue;
            state.Value = forced;
            if (state.IsFocused && settings.ForceSelectAll)
            {
                state.SelectionStart = 0;
                state.SelectionEnd = forced.Length;
                state.CursorPosition = forced.Length;
            }
            else
            {
                state.CursorPosition = forced.Length;
                state.SelectionStart = -1;
                state.SelectionEnd = -1;
            }
            SaveTextInputState(state);
            return state;
        }

        if (!state.IsFocused)
        {
            // Unfocused: external value is authoritative. Sync if it diverged.
            string expected = initialValue ?? "";
            if (state.Value != expected)
            {
                state.Value = expected;
                state.CursorPosition = expected.Length;
                state.SelectionStart = -1;
                state.SelectionEnd = -1;
                SaveTextInputState(state);
            }
        }
        // Focused without ForceValue: leave internal state alone. Callers that genuinely
        // need to push a new value mid-edit (autocomplete, validator rewrite) must opt in
        // via TextInputSettings.ForceValue.

        return state;
    }

    private void SaveTextInputState(TextInputState state)
    {
        _paper.SetElementStorage(Handle, "TextInputState", state);
    }

    private TextLayoutSettings CreateTextLayoutSettings(TextInputSettings inputSettings, bool isMultiLine, float maxWidth = float.MaxValue)
    {
        float fontSize = Handle.Data._elementStyle.GetFontSize();
        float letterSpacing = Handle.Data._elementStyle.GetLetterSpacing();

        TextLayoutSettings settings = TextLayoutSettings.Default;
        settings.PixelSize = (float)fontSize;
        settings.Quality = Handle.Data._elementStyle.GetTextQuality();
        settings.Font = inputSettings.Font!;
        settings.LetterSpacing = (float)letterSpacing;
        settings.WordSpacing = Handle.Data._elementStyle.GetWordSpacing();
        settings.LineHeight = Handle.Data._elementStyle.GetLineHeight();
        settings.TabSize = Handle.Data._elementStyle.GetTabSize();
        settings.Alignment = Scribe.TextAlignment.Left;
        settings.MaxWidth = (float)maxWidth;
        settings.WrapMode = (isMultiLine && inputSettings.DoWrap) ? Scribe.TextWrapMode.Wrap : TextWrapMode.NoWrap;
        settings.Customizer = TextMask.For(inputSettings.MaskChar);
        _paper.ApplyTextDefaults(ref settings);

        return settings;
    }

    private bool IsShiftPressed() => _paper.IsKeyDown(PaperKey.LeftShift) || _paper.IsKeyDown(PaperKey.RightShift);
    private bool IsControlPressed() => _paper.IsCommandDown();

    // Moving by word: Option on macOS, Ctrl elsewhere.
    private bool IsWordModifierPressed() => RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
        ? _paper.IsKeyDown(PaperKey.LeftAlt) || _paper.IsKeyDown(PaperKey.RightAlt)
        : IsControlPressed();

    // One character back or forward, keeping a surrogate pair whole.
    private static int StepBack(string text, int position) =>
        position >= 2 && char.IsLowSurrogate(text[position - 1]) && char.IsHighSurrogate(text[position - 2]) ? position - 2 : Maths.Max(0, position - 1);

    private static int StepForward(string text, int position) =>
        position + 1 < text.Length && char.IsHighSurrogate(text[position]) && char.IsLowSurrogate(text[position + 1]) ? position + 2 : Maths.Min(text.Length, position + 1);

    // The start of the text, up to a length, without cutting a surrogate pair in half.
    private static string Truncate(string text, int length) =>
        text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>
    /// Finds the start of the previous word from the current position
    /// </summary>
    private static int FindPreviousWordStart(string text, int position)
    {
        if (string.IsNullOrEmpty(text) || position <= 0) return 0;

        int pos = Maths.Min(position - 1, text.Length - 1);

        // Skip whitespace
        while (pos > 0 && char.IsWhiteSpace(text[pos]))
            pos--;

        // Skip word characters
        while (pos > 0 && !char.IsWhiteSpace(text[pos]))
            pos--;

        // Move to start of word if we stopped at whitespace
        if (pos > 0 && char.IsWhiteSpace(text[pos]))
            pos++;

        return pos;
    }

    /// <summary>
    /// Finds the end of the next word from the current position
    /// </summary>
    private static int FindNextWordEnd(string text, int position)
    {
        if (string.IsNullOrEmpty(text) || position >= text.Length) return text?.Length ?? 0;

        int pos = position;

        // Skip whitespace
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            pos++;

        // Skip word characters
        while (pos < text.Length && !char.IsWhiteSpace(text[pos]))
            pos++;

        return pos;
    }

    /// <summary>
    /// Finds the boundaries of the word at the given position
    /// </summary>
    private static (int start, int end) FindWordBoundaries(string text, int position)
    {
        if (string.IsNullOrEmpty(text) || position < 0 || position >= text.Length)
            return (position, position);

        // If we're on whitespace, return the position as both start and end
        if (char.IsWhiteSpace(text[position]))
            return (position, position);

        int start = position;
        int end = position;

        // Find start of word
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
            start--;

        // Find end of word
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
            end++;

        return (start, end);
    }

    private void MoveCursorVertical(ref TextInputState state, int direction, TextInputSettings settings)
    {
        Float2 area = TextInputArea.Size;
        if (!state.IsMultiLine || area.X <= 0) return;

        InputText text = LayoutInput(state.Value, settings, true, area);
        int target = text.LineOf(state.CursorPosition) + direction;
        if (target < 0 || target >= text.Layout.Lines.Count) return;

        state.GoalX ??= text.CursorAt(state.CursorPosition).X;
        MoveCursor(ref state, Maths.Clamp(text.IndexOnLine(target, state.GoalX.Value), 0, state.Value.Length));
    }

    private static int LineStart(string text, int position) => position <= 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;

    private static int LineEnd(string text, int position)
    {
        int end = text.IndexOf('\n', position);
        return end < 0 ? text.Length : end;
    }

    // Moves the cursor, extending the selection while Shift is held.
    private void MoveCursor(ref TextInputState state, int position)
    {
        if (IsShiftPressed())
        {
            if (state.SelectionStart < 0) state.SelectionStart = state.CursorPosition;
            state.CursorPosition = position;
            state.SelectionEnd = position;
        }
        else
        {
            state.CursorPosition = position;
            state.ClearSelection();
        }
    }

    private bool ProcessKeyCommand(ref TextInputState state, PaperKey key, TextInputSettings settings)
    {
        bool valueChanged = false;
        int cursorBefore = state.CursorPosition;

        switch (key)
        {
            case PaperKey.Backspace when !settings.ReadOnly:
                if (state.HasSelection)
                {
                    state.DeleteSelection();
                    valueChanged = true;
                }
                else if (state.CursorPosition > 0)
                {
                    int from = IsWordModifierPressed() ? FindPreviousWordStart(state.Value, state.CursorPosition) : StepBack(state.Value, state.CursorPosition);
                    state.Value = state.Value.Remove(from, state.CursorPosition - from);
                    state.CursorPosition = from;
                    valueChanged = true;
                }
                break;

            case PaperKey.Delete when !settings.ReadOnly:
                if (state.HasSelection)
                {
                    state.DeleteSelection();
                    valueChanged = true;
                }
                else if (state.CursorPosition < state.Value.Length)
                {
                    int to = IsWordModifierPressed() ? FindNextWordEnd(state.Value, state.CursorPosition) : StepForward(state.Value, state.CursorPosition);
                    state.Value = state.Value.Remove(state.CursorPosition, to - state.CursorPosition);
                    valueChanged = true;
                }
                break;

            case PaperKey.Left:
                if (IsWordModifierPressed())
                {
                    // Ctrl+Left: Move to previous word
                    int newPos = FindPreviousWordStart(state.Value, state.CursorPosition);
                    if (IsShiftPressed())
                    {
                        if (state.SelectionStart < 0) state.SelectionStart = state.CursorPosition;
                        state.CursorPosition = newPos;
                        state.SelectionEnd = state.CursorPosition;
                    }
                    else
                    {
                        state.CursorPosition = newPos;
                        state.ClearSelection();
                    }
                }
                else if (IsShiftPressed())
                {
                    if (state.SelectionStart < 0) state.SelectionStart = state.CursorPosition;
                    state.CursorPosition = StepBack(state.Value, state.CursorPosition);
                    state.SelectionEnd = state.CursorPosition;
                }
                else
                {
                    if (state.HasSelection)
                        state.CursorPosition = Maths.Min(state.SelectionStart, state.SelectionEnd);
                    else
                        state.CursorPosition = StepBack(state.Value, state.CursorPosition);
                    state.ClearSelection();
                }
                break;

            case PaperKey.Right:
                if (IsWordModifierPressed())
                {
                    // Ctrl+Right: Move to next word
                    int newPos = FindNextWordEnd(state.Value, state.CursorPosition);
                    if (IsShiftPressed())
                    {
                        if (state.SelectionStart < 0) state.SelectionStart = state.CursorPosition;
                        state.CursorPosition = newPos;
                        state.SelectionEnd = state.CursorPosition;
                    }
                    else
                    {
                        state.CursorPosition = newPos;
                        state.ClearSelection();
                    }
                }
                else if (IsShiftPressed())
                {
                    if (state.SelectionStart < 0) state.SelectionStart = state.CursorPosition;
                    state.CursorPosition = StepForward(state.Value, state.CursorPosition);
                    state.SelectionEnd = state.CursorPosition;
                }
                else
                {
                    if (state.HasSelection)
                        state.CursorPosition = Maths.Max(state.SelectionStart, state.SelectionEnd);
                    else
                        state.CursorPosition = StepForward(state.Value, state.CursorPosition);
                    state.ClearSelection();
                }
                break;

            case PaperKey.Home:
                MoveCursor(ref state, IsControlPressed() ? 0 : LineStart(state.Value, state.CursorPosition));
                break;

            case PaperKey.End:
                MoveCursor(ref state, IsControlPressed() ? state.Value.Length : LineEnd(state.Value, state.CursorPosition));
                break;

            case PaperKey.A when IsControlPressed():
                state.SelectionStart = 0;
                state.SelectionEnd = state.Value.Length;
                state.CursorPosition = state.SelectionEnd;
                break;

            case PaperKey.C when IsControlPressed() && state.HasSelection:
                {
                    // Masked fields (passwords) suppress copy so plaintext can't leave the field.
                    if (settings.MaskChar.HasValue) break;
                    int start = Maths.Min(state.SelectionStart, state.SelectionEnd);
                    int end = Maths.Max(state.SelectionStart, state.SelectionEnd);
                    _paper.SetClipboard(state.Value.Substring(start, end - start));
                }
                break;

            case PaperKey.X when IsControlPressed() && state.HasSelection && !settings.ReadOnly:
                {
                    if (settings.MaskChar.HasValue) break;
                    int start = Maths.Min(state.SelectionStart, state.SelectionEnd);
                    int end = Maths.Max(state.SelectionStart, state.SelectionEnd);
                    _paper.SetClipboard(state.Value.Substring(start, end - start));
                    state.DeleteSelection();
                    valueChanged = true;
                }
                break;

            case PaperKey.V when IsControlPressed() && !settings.ReadOnly:
                {
                    string clipText = _paper.GetClipboard();
                    if (!string.IsNullOrEmpty(clipText))
                    {
                        clipText = clipText.Replace("\r\n", "\n").Replace('\r', '\n');

                        // For single-line, replace newlines with spaces
                        if (!state.IsMultiLine)
                            clipText = clipText.Replace('\n', ' ');

                        // Apply character filter to pasted text
                        if (settings.CharFilter != null)
                        {
                            string currentVal = state.Value;
                            clipText = new string(clipText.Where(c => settings.CharFilter(c, currentVal)).ToArray());
                        }

                        // Check max length
                        if (settings.MaxLength > 0)
                        {
                            int availableLength = settings.MaxLength - state.Value.Length;
                            if (state.HasSelection)
                            {
                                int selectionLength = Maths.Abs(state.SelectionEnd - state.SelectionStart);
                                availableLength += selectionLength;
                            }
                            if (clipText.Length > availableLength)
                                clipText = Truncate(clipText, Maths.Max(0, availableLength));
                        }

                        if (!string.IsNullOrEmpty(clipText))
                        {
                            if (state.HasSelection) state.DeleteSelection();
                            state.Value = state.Value.Insert(state.CursorPosition, clipText);
                            state.CursorPosition += clipText.Length;
                            valueChanged = true;
                        }
                    }
                }
                break;

            // Seems a bit buggy in scribe so ignoring this for the time being
            case PaperKey.Tab:
                if (!settings.ReadOnly && settings.CharFilter?.Invoke('\t', state.Value) != false)
                {
                    if (state.HasSelection) state.DeleteSelection();

                    // Check max length
                    if (settings.MaxLength == 0 || state.Value.Length < settings.MaxLength)
                    {
                        state.Value = state.Value.Insert(state.CursorPosition, "\t");
                        state.CursorPosition++;
                        valueChanged = true;
                    }
                }
                break;

            case PaperKey.Enter when state.IsMultiLine && !settings.ReadOnly:
                if (state.HasSelection) state.DeleteSelection();

                // Check max length
                if (settings.MaxLength == 0 || state.Value.Length < settings.MaxLength)
                {
                    state.Value = state.Value.Insert(state.CursorPosition, "\n");
                    state.CursorPosition++;
                    valueChanged = true;
                }
                break;

            case PaperKey.Up when state.IsMultiLine:
                MoveCursorVertical(ref state, -1, settings);
                break;

            case PaperKey.Down when state.IsMultiLine:
                MoveCursorVertical(ref state, 1, settings);
                break;
        }

        if (key is not (PaperKey.Up or PaperKey.Down) && (valueChanged || state.CursorPosition != cursorBefore))
            state.GoalX = null;

        return valueChanged;
    }

    /// <summary>
    /// Creates a single-line text field control that allows users to input and edit text.
    /// </summary>
    /// <param name="value">Current text value</param>
    /// <param name="settings">Text input settings</param>
    /// <param name="onChange">Optional callback when the text changes</param>
    /// <param name="intID">Line number based identifier (auto-provided as Source Line Number)</param>
    /// <returns>A builder for configuring the text field</returns>
    public ElementBuilder TextField(
        string value,
        TextInputSettings settings,
        Action<string>? onChange = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int intID = 0)
    {
        return CreateTextInput(value, settings, onChange, false, intID);
    }

    /// <summary>
    /// Creates a single-line text field control with simple parameters.
    /// For more control, use the overload that takes TextInputSettings.
    /// </summary>
    /// <param name="value">Current text value</param>
    /// <param name="font">Font used to render the text</param>
    /// <param name="onChange">Optional callback when the text changes</param>
    /// <param name="placeholder">Optional placeholder text shown when the field is empty</param>
    /// <param name="textColor">Color of the text</param>
    /// <param name="placeholderColor">Color of the placeholder text</param>
    /// <param name="intID">Line number based identifier (auto-provided as Source Line Number)</param>
    /// <returns>A builder for configuring the text field</returns>
    public ElementBuilder TextField(
        string value,
        FontFile font,
        Action<string>? onChange = null,
        Color? textColor = null,
        string placeholder = "",
        Color? placeholderColor = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int intID = 0)
    {
        TextInputSettings settings = TextInputSettings.Default;
        settings.Font = font;
        settings.TextColor = textColor ?? settings.TextColor;
        settings.Placeholder = placeholder;
        settings.PlaceholderColor = placeholderColor ?? settings.PlaceholderColor;

        return CreateTextInput(value, settings, onChange, false, intID);
    }

    /// <summary>
    /// Creates a multi-line text area control that allows users to input and edit text with vertical scrolling.
    /// </summary>
    /// <param name="value">Current text value</param>
    /// <param name="settings">Text input settings</param>
    /// <param name="onChange">Optional callback when the text changes</param>
    /// <param name="intID">Line number based identifier (auto-provided as Source Line Number)</param>
    /// <returns>A builder for configuring the text area</returns>
    public ElementBuilder TextArea(
        string value,
        TextInputSettings settings,
        Action<string>? onChange = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int intID = 0)
    {
        return CreateTextInput(value, settings, onChange, true, intID);
    }

    /// <summary>
    /// Creates a multi-line text area control with simple parameters.
    /// For more control, use the overload that takes TextInputSettings.
    /// </summary>
    /// <param name="value">Current text value</param>
    /// <param name="font">Font used to render the text</param>
    /// <param name="onChange">Optional callback when the text changes</param>
    /// <param name="placeholder">Optional placeholder text shown when the area is empty</param>
    /// <param name="textColor">Color of the text</param>
    /// <param name="placeholderColor">Color of the placeholder text</param>
    /// <param name="intID">Line number based identifier (auto-provided as Source Line Number)</param>
    /// <returns>A builder for configuring the text area</returns>
    public ElementBuilder TextArea(
        string value,
        FontFile font,
        Action<string>? onChange = null,
        string placeholder = "",
        Color? textColor = null,
        Color? placeholderColor = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int intID = 0)
    {
        TextInputSettings settings = TextInputSettings.Default;
        settings.Font = font;
        settings.TextColor = textColor ?? settings.TextColor;
        settings.Placeholder = placeholder;
        settings.PlaceholderColor = placeholderColor ?? settings.PlaceholderColor;

        return CreateTextInput(value, settings, onChange, true, intID);
    }

    /// <summary>Where a text input lays out its text: the content box inside its padding, relative to the element.</summary>
    private Rect TextInputArea => Handle.Data.ContentRect;

    private ElementBuilder CreateTextInput(
        string value,
        TextInputSettings settings,
        Action<string>? onChange,
        bool isMultiLine,
        int intID)
    {
        Clip();

        // Editable text shows the I-beam cursor. When the field is hooked into an interactable
        // parent (a common wrapping pattern is IsNotInteractable + HookToParent so the wrapper row
        // takes focus/clicks), surface the cursor on that parent too, since it - not this
        // non-interactable element - is what the pointer actually hovers.
        if (!settings.ReadOnly)
        {
            Handle.Data.Cursor = PaperCursor.Text;
            if (Handle.Data.IsHookedToParent)
            {
                ElementHandle textParent = Handle.GetParentHandle();
                if (textParent.IsValid && textParent.Data.Cursor == PaperCursor.Inherit)
                    textParent.Data.Cursor = PaperCursor.Text;
            }
        }

        if (isMultiLine && !settings.ReadOnly && _paper.IsElementFocused(Handle.Data.ID))
        {
            // If a text input field is focused and its a Multi-Line input field, Then Tab navigation is disabled
            // Since we want tab to actually add the tab character
            _paper.SkipKeyboardNavigation = true;
        }

        // Initialize state (sync against the freshly-provided external value once per frame)
        TextInputState state = SyncTextInputState(value, isMultiLine, settings);

        if (isMultiLine)
        {
            ContentSizer((width, height) =>
            {
                TextInputState currentState = LoadTextInputState(value, isMultiLine);
                TextLayoutSettings textSettings = CreateTextLayoutSettings(settings, true, (float)(width ?? float.MaxValue));
                TextLayout textLayout = _paper.CreateLayout(currentState.Value, textSettings);

                // textSettings.PixelSize is in logical-with-DPI units (CreateTextLayoutSettings
                // pre-scales). textLayout.Size is pixel-space - divide by FramebufferScale to
                // reach logical-with-DPI for comparison.
                float invFb = 1.0f / _paper.Canvas.FramebufferScale;
                return (width ?? textSettings.PixelSize,
                        Maths.Max(height ?? textSettings.PixelSize * textSettings.LineHeight, textLayout.Size.Y * invFb));
            });
        }

        // Handle focus changes
        OnFocusChange((FocusEvent e) =>
        {
            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            currentState.IsFocused = e.IsFocused;

            if (e.IsFocused)
            {
                if (settings.SelectAllOnFocus && currentState.Value.Length > 0)
                {
                    currentState.SelectionStart = 0;
                    currentState.SelectionEnd = currentState.Value.Length;
                    currentState.CursorPosition = currentState.Value.Length;
                }
                else if (!_paper.IsPointerPressed(PaperMouseBtn.Left))
                {
                    currentState.CursorPosition = currentState.Value.Length;
                    currentState.ClearSelection();
                }
                EnsureCursorVisible(ref currentState, settings, isMultiLine);
            }

            SaveTextInputState(currentState);
        });

        // Handle mouse clicks for cursor positioning and Shift+Click range selection
        OnPress((ClickEvent e) =>
        {
            if (e.Button != PaperMouseBtn.Left)
                return;

            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            currentState.GoalX = null;
            float clickPos = e.RelativePosition.X - TextInputArea.Min.X + currentState.ScrollOffsetX;
            float clickPosY = isMultiLine ? e.RelativePosition.Y - TextInputArea.Min.Y + currentState.ScrollOffsetY : 0;
            int newPosition = Maths.Clamp(
                CalculateTextPosition(currentState.Value, settings, isMultiLine, clickPos, clickPosY),
                0, currentState.Value.Length);

            if (IsShiftPressed())
            {
                // Shift+Click: Extend or create selection to clicked position
                if (currentState.SelectionStart < 0)
                {
                    // Start new selection from current cursor position
                    currentState.SelectionStart = currentState.CursorPosition;
                }
                currentState.SelectionEnd = newPosition;
                currentState.CursorPosition = newPosition;
            }
            else
            {
                // Regular click: Place cursor and clear selection
                currentState.CursorPosition = newPosition;
                currentState.ClearSelection();
            }

            EnsureCursorVisible(ref currentState, settings, isMultiLine);
            SaveTextInputState(currentState);
        });

        // Handle double-click for word selection
        OnDoubleClick((ClickEvent e) =>
        {
            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            float clickPos = e.RelativePosition.X - TextInputArea.Min.X + currentState.ScrollOffsetX;
            float clickPosY = isMultiLine ? e.RelativePosition.Y - TextInputArea.Min.Y + currentState.ScrollOffsetY : 0;
            int clickPosition = Maths.Clamp(
                CalculateTextPosition(currentState.Value, settings, isMultiLine, clickPos, clickPosY),
                0, currentState.Value.Length);

            // Select the word at the clicked position. Word boundaries are computed against the real string - masked text has no real word boundaries (it's all the same glyph).
            (int wordStart, int wordEnd) = FindWordBoundaries(currentState.Value, clickPosition);
            if (wordStart != wordEnd)
            {
                currentState.SelectionStart = wordStart;
                currentState.SelectionEnd = wordEnd;
                currentState.CursorPosition = wordEnd;
                EnsureCursorVisible(ref currentState, settings, isMultiLine);
                SaveTextInputState(currentState);
            }
        });

        // Handle dragging for text selection
        OnDragStart((DragEvent e) =>
        {
            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            float dragPos = e.RelativePosition.X - TextInputArea.Min.X + currentState.ScrollOffsetX;
            float dragPosY = isMultiLine ? e.RelativePosition.Y - TextInputArea.Min.Y + currentState.ScrollOffsetY : 0;
            int pos = Maths.Clamp(CalculateTextPosition(currentState.Value, settings, isMultiLine, dragPos, dragPosY), 0, currentState.Value.Length);

            currentState.CursorPosition = pos;
            currentState.SelectionStart = pos;
            currentState.SelectionEnd = pos;
            EnsureCursorVisible(ref currentState, settings, isMultiLine);
            SaveTextInputState(currentState);
        });

        OnDragging((DragEvent e) =>
        {
            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            if (currentState.SelectionStart < 0) return;

            // Auto-scroll when dragging near edges
            const float EdgeScrollSensitivity = 20.0f;
            const float ScrollSpeed = 2.0f;

            Rect area = TextInputArea;
            Float2 local = e.RelativePosition - area.Min;
            if (local.X < EdgeScrollSensitivity)
                currentState.ScrollOffsetX = Maths.Max(0, currentState.ScrollOffsetX - ScrollSpeed);
            else if (local.X > area.Size.X - EdgeScrollSensitivity)
                currentState.ScrollOffsetX += ScrollSpeed;

            if (isMultiLine)
            {
                if (local.Y < EdgeScrollSensitivity)
                    currentState.ScrollOffsetY = Maths.Max(0, currentState.ScrollOffsetY - ScrollSpeed);
                else if (local.Y > area.Size.Y - EdgeScrollSensitivity)
                    currentState.ScrollOffsetY += ScrollSpeed;
            }

            // Clamp scroll offsets after auto-scroll (textLayout.Size is pixel-space; convert
            // to logical via FramebufferScale).
            TextLayoutSettings layoutSettings = CreateTextLayoutSettings(settings, isMultiLine, area.Size.X);
            string displayValue = currentState.Value;
            TextLayout textLayout = _paper.CreateLayout(displayValue, layoutSettings);
            float visibleWidth = area.Size.X;
            float visibleHeight = area.Size.Y;
            float invFb = 1.0f / _paper.Canvas.FramebufferScale;
            currentState.ClampScrollOffsets((float)textLayout.Size.X * invFb, (float)textLayout.Size.Y * invFb, visibleWidth, visibleHeight);

            float dragPos = e.RelativePosition.X - TextInputArea.Min.X + currentState.ScrollOffsetX;
            float dragPosY = isMultiLine ? e.RelativePosition.Y - TextInputArea.Min.Y + currentState.ScrollOffsetY : 0;
            int pos = Maths.Clamp(CalculateTextPosition(displayValue, settings, isMultiLine, dragPos, dragPosY), 0, currentState.Value.Length);

            currentState.CursorPosition = pos;
            currentState.SelectionEnd = pos;
            currentState.GoalX = null;
            EnsureCursorVisible(ref currentState, settings, isMultiLine);
            SaveTextInputState(currentState);
        });

        // Handle keyboard input
        OnKeyPressed((KeyEvent e) =>
        {
            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            if (!currentState.IsFocused) return;

            bool valueChanged = ProcessKeyCommand(ref currentState, e.Key, settings);

            EnsureCursorVisible(ref currentState, settings, isMultiLine);
            SaveTextInputState(currentState);

            if (valueChanged)
                onChange?.Invoke(currentState.Value);
        });

        // Handle character input
        OnTextInput((TextInputEvent e) =>
        {
            TextInputState currentState = LoadTextInputState(value, isMultiLine);
            if (!currentState.IsFocused || char.IsControl(e.Character) || settings.ReadOnly) return;

            // Apply character filter if set
            if (settings.CharFilter != null && !settings.CharFilter(e.Character, currentState.Value))
                return;

            // The second half of a surrogate pair is only typed after its first half
            int cursor = currentState.CursorPosition;
            if (char.IsLowSurrogate(e.Character) && (cursor == 0 || !char.IsHighSurrogate(currentState.Value[cursor - 1])))
                return;

            // Check max length, with room for both halves of a surrogate pair
            int added = char.IsHighSurrogate(e.Character) ? 2 : 1;
            int replaced = currentState.HasSelection ? Maths.Abs(currentState.SelectionEnd - currentState.SelectionStart) : 0;
            if (settings.MaxLength > 0 && currentState.Value.Length - replaced + added > settings.MaxLength)
                return;

            if (currentState.HasSelection) currentState.DeleteSelection();

            // For single-line, don't allow newlines
            if (!isMultiLine && (e.Character == '\n' || e.Character == '\r'))
                return;

            currentState.Value = currentState.Value.Insert(currentState.CursorPosition, e.Character.ToString());
            currentState.CursorPosition++;
            currentState.GoalX = null;

            EnsureCursorVisible(ref currentState, settings, isMultiLine);
            SaveTextInputState(currentState);
            onChange?.Invoke(currentState.Value);
        });

        // Render cursor and selection
        OnPostLayout((ElementHandle elHandle, Rect rect) =>
        {
            TextInputState layoutState = LoadTextInputState(value, isMultiLine);
            if (layoutState.RevealCursor)
            {
                EnsureCursorVisible(ref layoutState, settings, isMultiLine);
                SaveTextInputState(layoutState);
            }
            else if (layoutState.ScrollOffsetX != 0 || layoutState.ScrollOffsetY != 0)
            {
                ClampScrollToContent(ref layoutState, settings, isMultiLine);
                SaveTextInputState(layoutState);
            }

            _paper.Draw(ref elHandle, (canvas, r) =>
            {
                TextInputState renderState = LoadTextInputState(value, isMultiLine);
                Rect content = elHandle.Data.ContentRect;
                r = new Rect(r.Min + content.Min, r.Min + content.Max);

                canvas.SaveState();
                canvas.IntersectScissor(r.Min.X, r.Min.Y, r.Size.X, r.Size.Y);
                canvas.TransformBy(Transform2D.CreateTranslation(-renderState.ScrollOffsetX, -renderState.ScrollOffsetY));

                // Layout positions and sizes are in pixel space, divide by FramebufferScale for logical units.
                float invFb = 1.0f / canvas.FramebufferScale;
                float fontSize = elHandle.Data._elementStyle.GetFontSize();

                // The layout settings carry the mask, so what is drawn is the real string and
                // cursor, selection and clipboard all stay on it too.
                bool empty = string.IsNullOrEmpty(renderState.Value);
                string shown = empty ? settings.Placeholder : renderState.Value;
                InputText text = LayoutInput(renderState.Value, settings, isMultiLine, r.Size);
                if (!string.IsNullOrEmpty(shown))
                {
                    InputText drawn = empty ? LayoutInput(shown, settings, isMultiLine, r.Size) : text;
                    TextLayout shownLayout = drawn.Layout;
                    // Left aligned text is the layout hit testing already uses. Other alignments need their own.
                    if (drawn.AlignX > 0)
                    {
                        TextLayoutSettings drawSettings = CreateTextLayoutSettings(settings, isMultiLine, drawn.AlignWidth);
                        drawSettings.Alignment = drawn.ScribeAlignment;
                        shownLayout = InputLayout(shown, drawSettings);
                    }
                    Paper.ApplyTextEffect(canvas, elHandle.Data._elementStyle);
                    canvas.DrawLayout(shownLayout, r.Min.X, r.Min.Y + drawn.OffsetY, empty ? settings.PlaceholderColor : settings.TextColor);
                    canvas.ClearTextEffect();
                }

                // Draw selection and cursor if focused
                if (renderState.IsFocused)
                {
                    _paper.CaptureKeyboard();

                    if (renderState.HasSelection)
                    {
                        int start = Maths.Min(renderState.SelectionStart, renderState.SelectionEnd);
                        int end = Maths.Max(renderState.SelectionStart, renderState.SelectionEnd);

                        canvas.SetFillColor(Color32.FromArgb(100, 100, 150, 255));
                        for (int i = 0; i < text.Layout.Lines.Count; i++)
                        {
                            Line line = text.Layout.Lines[i];
                            int from = Maths.Max(start, line.StartIndex);
                            int to = Maths.Min(end, line.EndIndex);
                            if (to <= from) continue;

                            float lineStart = text.LineOffset(i);
                            float x0 = from <= line.StartIndex ? lineStart : text.CursorAt(from).X;
                            float x1 = to >= line.EndIndex ? lineStart + line.Width * invFb : text.CursorAt(to).X;
                            canvas.BeginPath();
                            canvas.RoundedRect(r.Min.X + x0, r.Min.Y + text.OffsetY + line.Position.Y * invFb, x1 - x0, line.Height * invFb, 2, 2, 2, 2);
                            canvas.Fill();
                        }
                    }

                    // Draw blinking cursor
                    if ((int)((_paper.Time - renderState.BlinkStart) * 2) % 2 == 0)
                    {
                        Float2 cursorPos = text.CursorAt(renderState.CursorPosition);
                        float cursorX = r.Min.X + cursorPos.X;
                        float cursorY = r.Min.Y + cursorPos.Y;

                        canvas.BeginPath();
                        canvas.MoveTo(cursorX, cursorY);
                        canvas.LineTo(cursorX, cursorY + fontSize);
                        canvas.SetStrokeColor(settings.TextColor);
                        canvas.SetStrokeWidth(1);
                        canvas.Stroke();
                    }
                }

                canvas.RestoreState();
            });
        });

        return this;
    }

    // Helper methods for text field functionality

    /// <summary>
    /// An input's text laid out left aligned, which cursor and hit testing work from, plus how far the
    /// element's text alignment moves each line within the input. All in logical units, relative to the
    /// input's content box and before scrolling.
    /// </summary>
    private readonly struct InputText
    {
        public readonly TextLayout Layout;
        public readonly Float2 Size;
        public readonly float AlignWidth, OffsetY, AlignX;
        private readonly float _invFb;

        public InputText(TextLayout layout, float invFb, Float2 area, TextAlignment alignment, bool wraps)
        {
            Layout = layout;
            _invFb = invFb;
            Size = (Float2)layout.Size * invFb;
            // TextAlignment runs Left, Center, Right, then the Middle and Bottom rows in the same order.
            AlignX = (int)alignment % 3 * 0.5f;
            AlignWidth = wraps ? area.X : Maths.Max(area.X, Size.X);
            OffsetY = Maths.Max(0, area.Y - Size.Y) * ((int)alignment / 3 * 0.5f);
        }

        public Scribe.TextAlignment ScribeAlignment => AlignX switch
        {
            0f => Scribe.TextAlignment.Left,
            1f => Scribe.TextAlignment.Right,
            _ => Scribe.TextAlignment.Center,
        };

        public float LineOffset(int line) => (AlignWidth - Layout.Lines[line].Width * _invFb) * AlignX;

        /// <summary>The line holding a character index, picked the same way the layout places its cursor.</summary>
        public int LineOf(int index)
        {
            for (int i = 0; i < Layout.Lines.Count; i++)
                if (index <= Layout.Lines[i].EndIndex) return i;
            return Layout.Lines.Count - 1;
        }

        public Float2 CursorAt(int index)
        {
            if (Layout.Lines.Count == 0) return new Float2(AlignWidth * AlignX, OffsetY);
            Float2 p = (Float2)Layout.GetCursorPosition(index) * _invFb;
            return new Float2(p.X + LineOffset(LineOf(index)), p.Y + OffsetY);
        }

        /// <summary>The character index nearest a horizontal position on a line.</summary>
        public int IndexOnLine(int line, float x)
        {
            Line l = Layout.Lines[line];
            int index = Layout.GetCursorIndex(new Float2((x - LineOffset(line)) / _invFb, l.Position.Y + l.Height * 0.5f));

            // A wrapped line can start on the index the line above ends on, where the cursor shows on the line above.
            bool onLineAbove = line > 0 && index == l.StartIndex && Layout.Lines[line - 1].EndIndex == index;
            return onLineAbove && index < l.EndIndex ? index + 1 : index;
        }

        public int IndexAt(Float2 point)
        {
            if (Layout.Lines.Count == 0) return 0;
            float scale = 1f / _invFb;
            float y = (point.Y - OffsetY) * scale;
            int line = Layout.Lines.Count - 1;
            for (int i = 0; i < Layout.Lines.Count; i++)
                if (y < Layout.Lines[i].Position.Y + Layout.Lines[i].Height) { line = i; break; }
            return Layout.GetCursorIndex(new Float2((point.X - LineOffset(line)) * scale, y));
        }
    }

    private InputText LayoutInput(string text, TextInputSettings settings, bool isMultiLine, Float2 area)
    {
        TextLayout layout = InputLayout(text, CreateTextLayoutSettings(settings, isMultiLine, isMultiLine ? area.X : float.MaxValue));
        return new InputText(layout, 1f / _paper.Canvas.FramebufferScale, area, Handle.Data.TextAlignment, isMultiLine && settings.DoWrap);
    }

    /// <summary>A layout the input owns, rebuilt in place only when its text or settings change.</summary>
    private TextLayout InputLayout(string text, in TextLayoutSettings settings)
    {
        Canvas canvas = _paper.Canvas;
        FontSystem fonts = canvas.Text.FontEngine;
        float scale = canvas.FramebufferScale;

        if (string.IsNullOrEmpty(text))
        {
            fonts.UpdateLayout(_paper._textScratch, text, TextMeasurement.Scaled(settings, scale));
            return _paper._textScratch;
        }

        var key = new PlainTextKey(text, settings, scale, settings.MaxWidth, false);
        TextLayoutCache cache = _paper.GetTextCache(Handle.Data.ID);
        TextLayout? layout = cache.Find(key);
        if (layout == null)
        {
            layout = cache.Take(key, true);
            fonts.UpdateLayout(layout, text, TextMeasurement.Scaled(settings, scale));
        }
        return layout;
    }

    /// <summary>Pulls the scroll back within the text, for when the input has grown since it scrolled.</summary>
    private void ClampScrollToContent(ref TextInputState state, TextInputSettings settings, bool isMultiLine)
    {
        Rect area = TextInputArea;
        if (area.Size.X <= 0 || area.Size.Y <= 0) return;
        Float2 content = _paper.MeasureText(state.Value, CreateTextLayoutSettings(settings, isMultiLine, isMultiLine ? area.Size.X : float.MaxValue));
        state.ClampScrollOffsets(content.X, content.Y, area.Size.X, area.Size.Y);
    }

    /// <summary>Scrolls so the cursor is inside the visible area, keeping a margin from the edges.</summary>
    private void EnsureCursorVisible(ref TextInputState state, TextInputSettings settings, bool isMultiLine)
    {
        Float2 area = TextInputArea.Size;
        state.BlinkStart = _paper.Time;

        // Focus set from code arrives before layout, when there is no area to scroll within yet.
        state.RevealCursor = area.X <= 0 || area.Y <= 0;
        if (state.RevealCursor) return;

        InputText text = LayoutInput(state.Value, settings, isMultiLine, area);
        Float2 cursorPos = text.CursorAt(state.CursorPosition);
        float margin = isMultiLine ? 10.0f : 20.0f;

        if (cursorPos.X < state.ScrollOffsetX + margin)
            state.ScrollOffsetX = Maths.Max(0, cursorPos.X - margin);
        else if (cursorPos.X > state.ScrollOffsetX + area.X - margin)
            state.ScrollOffsetX = cursorPos.X - area.X + margin;

        if (isMultiLine)
        {
            if (cursorPos.Y < state.ScrollOffsetY + margin)
                state.ScrollOffsetY = Maths.Max(0, cursorPos.Y - margin);
            else if (cursorPos.Y > state.ScrollOffsetY + area.Y - margin)
                state.ScrollOffsetY = cursorPos.Y - area.Y + margin;
        }

        state.ClampScrollOffsets(text.Size.X, text.Size.Y, area.X, area.Y);
    }

    /// <summary>The character index nearest a point in logical units, relative to the input's content box and scroll.</summary>
    private int CalculateTextPosition(string text, TextInputSettings settings, bool isMultiLine, float x, float y = 0)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        return LayoutInput(text, settings, isMultiLine, TextInputArea.Size).IndexAt(new Float2(x, y));
    }

    #endregion

    /// <summary>
    /// Begins a new parent scope with this element as the parent.
    /// Used with 'using' statements to create a hierarchical UI structure.
    /// </summary>
    /// <returns>This builder as an IDisposable to be used with 'using' statements</returns>
    public IDisposable Enter()
    {
        ElementHandle currentParent = _paper.CurrentParent;
        if (currentParent.Equals(Handle))
            throw new InvalidOperationException("Cannot enter the same element twice.");

        // Push this element onto the stack
        _paper._elementStack.Push(Handle);

        return this;
    }

    /// <summary>
    /// Ends the current parent scope by removing this element from the stack.
    /// Called automatically at the end of a 'using' block.
    /// </summary>
    void IDisposable.Dispose()
    {
        // Pop this element from the stack when the using block ends
        if (_paper._elementStack.Count > 1) // Don't pop the root
            _paper._elementStack.Pop();
    }
}
