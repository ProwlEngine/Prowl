// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI.Events;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;
using Prowl.Vector.Geometry;
using Prowl.Vector.Spatial;

namespace Prowl.PaperUI.LayoutEngine;


/// <summary> Configuration data for a UI element, including its identifiers, interactivity flags, event callbacks, layout properties, and font settings. </summary>
public struct ElementData
{
    public int ID;
    /// <summary> The string the element was created with, which <see cref="ID"/> is partly hashed from. Null for the root or elements created directly with CreateElement. </summary>
    public string? Key;

    // Events
    public bool IsFocusable;
    /// <summary> When true, the element ignores all input events (mouse, keyboard, touch). </summary>
    public bool IsNotInteractable;
    /// <summary> When true, events on this element do not propagate to parent elements. </summary>
    public bool StopPropagation;
    /// <summary> When true, drags on this element stay here while clicks and presses still reach its parents. </summary>
    public bool StopDragPropagation;

    /// <summary>Mouse cursor shape requested while this element is hovered. Defaults to
    /// <see cref="PaperCursor.Inherit"/> (take the nearest ancestor's, or the arrow at the root).</summary>
    public PaperCursor Cursor;

    /// <summary>Mouse cursor shape requested while this element is pressed/dragged. Defaults to
    /// <see cref="PaperCursor.Inherit"/>, which falls back to <see cref="Cursor"/> during a drag.</summary>
    public PaperCursor CursorDragging;

    // Event handlers
    public Action<ClickEvent> OnClick;
    public Action<ClickEvent> OnPress;
    public Action<ClickEvent> OnRelease;
    public Action<ClickEvent> OnDoubleClick;
    public Action<ClickEvent> OnRightClick;
    public Action<ClickEvent> OnHeld;
    public Action<ClickEvent> OnLongPress;

    public Action<DragEvent> OnDragStart;
    public Action<DragEvent> OnDragging;
    public Action<DragEvent> OnDragEnd;

    public Action<ScrollEvent> OnScroll;
    public Action<GestureEvent> OnGesture;
    public Action<ElementEvent> OnHover;
    public Action<ElementEvent> OnEnter;
    public Action<ElementEvent> OnLeave;

    public Action<KeyEvent> OnKeyPressed;
    public Action<TextInputEvent> OnTextInput;
    public Action<FocusEvent> OnFocusChange;
    /// <summary> Raised by <see cref="Paper.Cancel"/>, bubbling up from the focused element. </summary>
    public Action<ElementEvent> OnCancel;
    /// <summary> Raised on ancestors when navigation focuses an element inside them, so a scroll container can bring it into view. </summary>
    public Action<ScrollIntoViewEvent> OnScrollIntoView;

    /// <summary> Called after this element's layout is computed, with the element handle and its final layout rectangle. </summary>
    public Action<ElementHandle, Rect> OnPostLayout;


    // Hierarchy
    /// <summary> Index of the parent element in the owner's element array, or -1 if this element is the root. </summary>
    public int ParentIndex;
    /// <summary> Indices of child elements in the owning element array. </summary>
    public List<int> ChildIndices;

    /// <summary> Whether this element inherits its parent's interaction state (mouse hover, press, etc.) instead of tracking its own. </summary>
    public bool IsHookedToParent;

    /// <summary> Whether this element has one or more children that are hooked to it. An optimization flag for interaction hooking. </summary>
    public bool IsAHookedParent;

    /// <summary>  Tab navigation - element's position in tab order (-1 means not focusable via tab) </summary>
    public int TabIndex;

    /// <summary> Whether keyboard and gamepad navigation can move focus to this element. </summary>
    public bool Navigable;

    /// <summary> Whether navigation picks this element first when nothing in its scope holds focus. </summary>
    public bool DefaultFocus;

    /// <summary> Whether the element is rendered and participates in layout. Defaults to true. </summary>
    public bool Visible;

    // Layout properties
    public LayoutType LayoutType;
    public PositionType PositionType;
    internal LayoutAlignment? _alignItems, _alignSelf;
    internal LayoutJustification? _justify;
    internal int _gridColumns;
    internal bool _reverseLayout;
    internal Prowl.Scaffold.Size? _intrinsicSize;
    internal long _contentRevision;
    internal bool _cacheContentSizer;

    // Text properties
    public bool IsRichText;
    public string Paragraph;
    /// <summary>Set to draw every character as this one, for password fields.</summary>
    public char? MaskChar;

    /// <summary>Rich text is drawn only when nothing masks it, since a mask has to hide the characters.</summary>
    internal bool DrawsRichText => IsRichText && !MaskChar.HasValue;
    public FontFile Font;
    public FontFile? FontBold;
    public FontFile? FontItalic;
    public FontFile? FontBoldItalic;
    public FontFile? FontMono;
    public FontStyle FontStyle;
    /// <summary> How text wraps within the element's bounds. Defaults to NoWrap. </summary>
    public TextWrapMode WrapMode;
    /// <summary>When true (single-line only), text wider than the element is cut and suffixed with
    /// an ellipsis that is guaranteed to fit.</summary>
    public bool Truncate;
    public TextAlignment TextAlignment;

    /// <summary>Flex-wrap: parent-directed children flow onto new lines when they overrun the main axis.</summary>
    public bool ContentWrap;

    // A rich text block lives in element storage across frames, and this is this frame's reference
    // to it, so the draw pass does not have to look it up again.
    internal RichText.RichTextBlock _richText;
    internal TextLayout _textLayout;

    // Rendering
    internal List<ElementRenderCommand> _renderCommands;
    internal List<ElementRenderCommand> _foregroundRenderCommands;
    internal ElementStyle _elementStyle;
    internal bool _scissorEnabled;
    internal bool _clampToScreen;
    internal Rect _clampToScreenAvoidanceArea;
    /// <summary>Raised layers inside this element stay inside it. See ElementBuilder.IsolateLayers.</summary>
    internal bool _isolateLayers;

    // Transforms, computed once per frame after layout by Paper.ComputeTransforms. Rendering and
    // culling want the element's own transform; hit testing wants the accumulated one and its
    // inverse. All of those used to rebuild the matrix from the style themselves, several times per
    // element per frame. The identity flags carry the common case, where there is no matrix to
    // apply at all and every one of those walks can skip the work outright.
    internal Transform2D _localTransform;
    internal Transform2D _worldTransform;
    internal Transform2D _worldInverse;

    /// <summary>True when this element declares no transform of its own.</summary>
    internal bool _isIdentityTransform;

    /// <summary>True when neither this element nor any ancestor declares a transform.</summary>
    internal bool _isIdentityWorldTransform;

    // Culling bounds: the element's whole-subtree extent in its own local (layout) space, grown
    // to cover box shadow and every descendant. _cullHasLayerBreakout is set when any descendant
    // sits on a higher layer and therefore escapes this element's clip. Recomputed each frame
    // after layout; RenderElement uses them to skip fully-clipped subtrees.
    internal float _cullMinX, _cullMinY, _cullMaxX, _cullMaxY;
    internal bool _cullHasLayerBreakout;

    /// <summary>
    /// Layer assignment. Defaults to <see cref="Layer.Base"/> (0). Higher values render later
    /// and are hit-tested first. Use <see cref="Layer.Overlay"/> / <see cref="Layer.Topmost"/>
    /// for the well-known tiers, or any custom <see cref="int"/> for in-between tiers.
    /// </summary>
    public int Layer;

    // Per-frame memo for ProcessText. Layout runs an element several times per frame during
    // stretch resolution, and DrawText calls ProcessText again at render; each pass otherwise
    // re-derives identical settings and repeats the layout-cache lookups. The first compute of
    // the frame fills these; later calls reuse the size while the width still applies.
    // ElementData is recreated every frame, so _textMemoValid starts false automatically.
    internal Float2 _textMemoSize;
    internal float _textMemoWidth;
    internal bool _textMemoWidthIndependent;
    internal bool _textMemoValid;

    // Layout results
    /// <summary> Whether text layout has been computed for this element this frame. Set to true by ProcessText so subsequent layout and render passes skip redundant work. </summary>
    public bool ProcessedText;
    /// <summary> The resolved X position of the top-left corner of this element's layout rectangle. </summary>
    public float X;
    /// <summary> The resolved Y position of the top-left corner of this element's layout rectangle. </summary>
    public float Y;
    /// <summary> The width of this element as computed by the layout engine, in the parent's coordinate space. </summary>
    public float LayoutWidth;
    /// <summary> The Height of this element as computed by the layout engine, in the parent's coordinate space </summary>
    public float LayoutHeight;
    /// <summary> The resolved X position of the top-left corner of this element's layout rectangle, in the parent's coordinate space. </summary>
    public float RelativeX;
    /// <summary> The resolved Y position of the top-left corner of this element's layout rectangle, in the parent's coordinate space. </summary>
    public float RelativeY;
    /// <summary> The area inside this element's padding, relative to its own top-left corner. Text is drawn here. </summary>
    public Prowl.Vector.Rect ContentRect;

    /// <summary> Callback that measures the element's content size given optional width and height constraints. Returns the measured (width, height) or null if the measurement is unavailable. </summary>
    public Func<float?, float?, (float, float)?>? ContentSizer;

    /// <summary> Gets the bounding rectangle of this element in sceen (or root) cordinate space, derived from X, Y, LayoutWidth and LayoutHeight. </summary>
    public readonly Rect LayoutRect => new Rect(X, Y, X + LayoutWidth, Y + LayoutHeight);

    /// <summary> Creates a new ElementData with the given ID and all fields set to their default values. </summary>
    public static ElementData Create(int id)
    {
        ElementData data = default;
        Init(ref data, id);
        return data;
    }

    /// <summary> Resets an element in place, which avoids copying the whole struct into its slot. </summary>
    internal static void Init(ref ElementData data, int id)
    {
        data = default;
        data.ID = id;
        data.IsFocusable = true;
        data.ParentIndex = -1;
        data.TabIndex = -1;
        data.Visible = true;
        // No transform until ComputeTransforms says otherwise, so reads before it never use the zeroed matrices.
        data._isIdentityTransform = true;
        data._isIdentityWorldTransform = true;
        data.LayoutType = LayoutType.Column;
        data.PositionType = PositionType.ParentDirected;
        data.FontStyle = FontStyle.Regular;
        data.WrapMode = TextWrapMode.NoWrap;
        data.TextAlignment = TextAlignment.Left;
        // ChildIndices and _elementStyle stay null here, CreateElement supplies both.
        data.Layer = PaperUI.Layer.Base;
    }
}
