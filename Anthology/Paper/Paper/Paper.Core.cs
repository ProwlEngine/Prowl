using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;

using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.PaperUI;

/// <summary> The main entry point for the Paper immediate-mode UI system. Manages the frame lifecycle, element hierarchy, rendering, text layout, and input scaling. </summary>
public partial class Paper
{
    #region Fields & Properties

    // Layout and hierarchy management
    private ElementHandle _rootElementHandle;
    internal Stack<ElementHandle> _elementStack = new Stack<ElementHandle>();
    private readonly Stack<int> _idStack = new Stack<int>();
    private readonly HashSet<int> _createdElements = [];

    // Per-element storage. Values of a value type sit in a StrongBox<T> that is updated in place.
    private readonly Dictionary<int, Dictionary<string, object?>> _storage = [];

    // Reused across frames so the deferred-layer render doesn't allocate a dictionary + buckets
    // every frame. Buckets are pooled and returned as each layer drains.
    private readonly Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>> _deferredRender = [];
    private readonly Stack<List<(ElementHandle handle, Transform2D transform, float alpha)>> _deferredBucketPool = new();
    // Scratch list reused by EndOfFrameCleanupStorage (avoids _storage.Keys.ToArray() each frame).
    private readonly List<int> _storageCleanupScratch = [];

    // Rendering context
    private Canvas _canvas;
    private ICanvasRenderer _renderer;
    private float _width;
    private float _height;
    private Stopwatch _timer = new Stopwatch();

    // Built-in developer tools. Off unless DevTools.Enabled is set; then F12 toggles the panel.
    private readonly PaperDevTools _devTools;
    /// <summary>Built-in DevTools (console / element inspector / profiler). Set
    /// <c>DevTools.Enabled = true</c> and press F12 to open.</summary>
    public PaperDevTools DevTools => _devTools;

    /// <summary>Append a message to the DevTools console.</summary>
    public void Log(string message, PaperDevTools.LogLevel level = PaperDevTools.LogLevel.Info) => _devTools.Log(message, level);

    // Events
    /// <summary> Invoked at the end of each frame, before the element layout phase. </summary>
    public Action? OnEndOfFramePreLayout = null;
    /// <summary> Invoked at the end of each frame, after element layout has completed. </summary>
    public Action? OnEndOfFramePostLayout = null;

    // Performance metrics
    /// <summary> Total milliseconds spent processing the most recent frame. Updated at the end of EndFrame. </summary>
    public float MillisecondsSpent { get; private set; }
    /// <summary> Total number of elements created during the current frame. Updated at the end of each frame for performance metrics. </summary>
    public uint CountOfAllElements { get; private set; }
    /// <summary> Number of frames begun so far. Unlike <see cref="Time"/>, it always differs between two frames. </summary>
    public long FrameCount { get; private set; }

    // Public properties
    /// <summary> Rect covering the full viewport in logical coordinates, from (0,0) to (Width, Height). </summary>
    public Rect ScreenRect => new Rect(0, 0, _canvas?.Width ?? _width, _canvas?.Height ?? _height);

    /// <summary>Viewport width in logical units (matches <see cref="ScreenRect"/>.Width).</summary>
    public float Width => _canvas?.Width ?? _width;

    /// <summary>Viewport height in logical units (matches <see cref="ScreenRect"/>.Height).</summary>
    public float Height => _canvas?.Height ?? _height;

    /// <summary> Gets the root element of the UI hierarchy. All other elements are descendants of this element. </summary>
    public ElementHandle RootElement => _rootElementHandle;
    public Canvas Canvas => _canvas;
    public ICanvasRenderer Renderer => _renderer;

    /// <summary>
    /// Physical-pixels-per-logical-pixel ratio for the main viewport. Default is <c>(1,1)</c>.
    /// Set this to the host's DPI ratio (e.g. <c>(2,2)</c> on a Retina display) before
    /// <see cref="BeginFrame"/>. Paper uses this to scale vertex output and to rasterize fonts
    /// at the right density for crisp HiDPI rendering.
    /// </summary>
    public Float2 DisplayFramebufferScale = new Float2(1.0f, 1.0f);

    /// <summary>
    /// Convenience shorthand for <c>DisplayFramebufferScale.X</c>.
    /// </summary>
    public float DpiScale => DisplayFramebufferScale.X;

    /// <summary>
    /// Gets the current parent element in the element hierarchy.
    /// </summary>
    public ElementHandle CurrentParent => _elementStack.Peek();

    #endregion

    #region Initialization and Frame Management

    /// <summary> Initializes a new Paper with a renderer, viewport dimensions, and font atlas settings for text rendering. </summary>
    public Paper(ICanvasRenderer renderer, float width, float height, FontAtlasSettings fontAtlas)
        : this(renderer, width, height, new Canvas(renderer, fontAtlas)) { }

    /// <summary>
    /// Initializes a Paper that shares another canvas's text renderer and glyph atlas, for many Papers
    /// drawing at once. The Paper that created the atlas has to outlive this one.
    /// </summary>
    public Paper(ICanvasRenderer renderer, float width, float height, TextRenderer sharedText)
        : this(renderer, width, height, new Canvas(renderer, sharedText)) { }

    private Paper(ICanvasRenderer renderer, float width, float height, Canvas canvas)
    {
        _width = width;
        _height = height;
        _renderer = renderer;

        // Initialize element storage and create root element
        ClearElements();
        InitializeRootElement(_width, _height);
        _rootElementHandle = GetRootElementHandle();

        // Clear collections
        _elementStack.Clear();
        _idStack.Clear();
        _createdElements.Clear();

        // Push the root element onto the stack
        _elementStack.Push(_rootElementHandle);

        _canvas = canvas;

        _devTools = new PaperDevTools(this);
    }

    /// <summary>
    /// Updates the viewport resolution.
    /// </summary>
    public void SetResolution(float width, float height)
    {
        _width = width;
        _height = height;
    }

    /// <summary> Registers a font that Paper will use as a fallback when a glyph is missing from the primary font. </summary>
    public void AddFallbackFont(FontFile font)
    {
        if (_canvas.Text.FontEngine.FallbackFonts.Contains(font)) return;
        _canvas.AddFallbackFont(font);
        // The fallback chain is not part of an element's text fingerprint, so glyphs that
        // previously resolved elsewhere would keep their stale measurement without this.
        MarkAllLayoutDirty();
    }

    public IEnumerable<FontFile> EnumerateSystemFonts() => _canvas.EnumerateSystemFonts();

    /// <summary> Measures the rendered width and height of the given text at the specified pixel size, font, and letter spacing. </summary>
    public Float2 MeasureText(string text, float pixelSize, FontFile font, float letterSpacing = 0.0f) => _canvas.MeasureText(text, (float)pixelSize, font, (float)letterSpacing);

    /// <summary> Measures the width and height of the specified text when laid out with the given settings. </summary>
    public Float2 MeasureText(string text, TextLayoutSettings settings) => _canvas.MeasureText(text, settings);

    /// <summary> Creates a pre-computed text layout for the given text and settings, which can be positioned and drawn efficiently. </summary>
    public TextLayout CreateLayout(string text, TextLayoutSettings settings) => _canvas.CreateLayout(text, settings);

    /// <summary>
    /// Begins a new UI frame, resetting the element hierarchy. Before calling this the host
    /// must have set <see cref="DisplayFramebufferScale"/> for the current frame
    /// (or supply <paramref name="dpiScale"/> here).
    /// </summary>
    /// <param name="deltaTime">Time elapsed since the last frame.</param>
    /// <param name="dpiScale">
    /// Optional convenience: when <c>&gt; 0</c>, sets <see cref="DisplayFramebufferScale"/> to
    /// <c>(dpiScale, dpiScale)</c> for this frame. Pass <c>&lt;= 0</c> to leave whatever the host
    /// already set on <see cref="DisplayFramebufferScale"/> untouched.
    /// </param>
    public void BeginFrame(float deltaTime, float dpiScale = 1.0f)
    {
        if (dpiScale > 0)
            DisplayFramebufferScale = new Float2(dpiScale, dpiScale);

        _timer.Restart();
        FrameCount++;
        SetTime(deltaTime);

        _canvas.BeginFrame(_width, _height, DisplayFramebufferScale.X);

        _layoutValid = false;
        _layeredElements.Clear();

        _elementStack.Clear();
        _viewportStack.Clear();

        ClearElements();
        InitializeRootElement(_width, _height);
        _rootElementHandle = GetRootElementHandle();

        // Initialize stacks
        _elementStack.Push(_rootElementHandle);
        _idStack.Clear();
        _idStack.Push(0);
        _createdElements.Clear();
        _builderCount = 0;
        ReleasePooledHandlers();

        StartInputFrame();

        // Toggle / reserve space for the DevTools panel (no-op unless DevTools.Enabled).
        _devTools.OnBeginFrame();
    }

    /// <summary>
    /// Ends the current UI frame, performing layout calculations and rendering.
    /// </summary>
    public void EndFrame()
    {
        // Build the DevTools UI (if open) so it is part of this frame's tree, then time each phase.
        _devTools.OnEndFrameStart();
        long t = _devTools.Timing ? Stopwatch.GetTimestamp() : 0;

        // Update element styles
        UpdateStyles(DeltaTime, RootElement);
        t = _devTools.Phase("Styles", t);

        // Layout phase
        OnEndOfFramePreLayout?.Invoke();
        ComputeLayout();
        OnEndOfFramePostLayout?.Invoke();
        t = _devTools.Phase("Layout", t);

        // Post-layout callbacks
        CallPostLayoutRecursive(RootElement);
        t = _devTools.Phase("PostLayout", t);

        // Resolve every element's transform once, now that positions are final. Rendering,
        // culling, layer collection and both hit-test walks all need it, and each of them used
        // to rebuild it from the style itself.
        ComputeTransforms(_rootElementHandle, Transform2D.Identity, true);
        t = _devTools.Phase("Transforms", t);

        // Compute per-element subtree culling bounds now that positions are final, so
        // RenderElement can skip subtrees that fall entirely outside the clip.
        ComputeCullingBounds(_rootElementHandle);
        t = _devTools.Phase("Culling", t);

        // Collect layered elements for independent hit testing
        CollectLayeredElements(_rootElementHandle);
        _layoutValid = true;
        t = _devTools.Phase("Layered", t);

        // Reset rendering state
        _canvas.ResetState();

        // Input and interaction handling
        HandleInteractions();
        t = _devTools.Phase("Interaction", t);

        // Render all elements.
        //
        // Deferred elements capture the canvas transform at collection time so they render
        // at the correct position even though they draw later. We bucket by layer value so
        // any int Layer works, not just the three named tiers; a child at layer 250 inside
        // a parent at layer 150 ends up in its own bucket and gets drained after layer 150.
        Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>> deferred = _deferredRender;
        deferred.Clear();
        RenderElement(_rootElementHandle, Layer.Base, deferred);
        DrainDeferred(deferred);
        t = _devTools.Phase("Render", t);

        // Update stats
        CountOfAllElements = (uint)_createdElements.Count;

        // Finalize rendering
        _canvas.Render();
        t = _devTools.Phase("Upload", t);

        EndInputFrame();

        // Cleanup
        EndOfFrameCleanupStyles(_createdElements);
        EndOfFrameCleanupStorage();
        EndOfFrameCleanupElements();

        // Performance measurement
        _timer.Stop();
        MillisecondsSpent = (float)_timer.Elapsed.TotalMilliseconds;

        // Capture snapshot + stats for next frame's DevTools panels.
        _devTools.OnEndFrameEnd();
    }

    /// <summary>
    /// Renders deferred elements lowest layer first. Each captured the transform and alpha it was
    /// reached with, so it draws where it would have inline, only later.
    /// </summary>
    private void DrainDeferred(Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>> deferred)
    {
        float enclosingAlpha = _canvas.GlobalAlpha;
        while (deferred.Count > 0)
        {
            // Find the lowest pending layer. There are only ever a handful of layers, so a scan is
            // cheap, and unlike a SortedDictionary (tree nodes per insert, a Stack per enumeration)
            // a Dictionary reuses its entry slots and its enumerator is a struct, so nothing allocates.
            int nextLayer = int.MaxValue;
            foreach (int k in deferred.Keys)
                if (k < nextLayer) nextLayer = k;
            List<(ElementHandle handle, Transform2D transform, float alpha)> list = deferred[nextLayer];
            deferred.Remove(nextLayer);

            foreach ((ElementHandle handle, Transform2D transform, float alpha) in list)
            {
                _canvas.SaveState();
                _canvas.CurrentTransform(transform);
                _canvas.SetGlobalAlpha(alpha);
                RenderElement(handle, nextLayer, deferred);
                _canvas.SetGlobalAlpha(enclosingAlpha);
                _canvas.RestoreState();
            }

            list.Clear();
            _deferredBucketPool.Push(list);
        }
    }

    private readonly Stack<Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>>> _isolatedDeferredPool = new();

    /// <summary>
    /// Calls post-layout callbacks for an element and its children.
    /// </summary>
    private void CallPostLayoutRecursive(ElementHandle handle)
    {
        if (handle.IsValid == false) return;

        _elementStack.Push(handle);
        try
        {
            handle.Data.OnPostLayout?.Invoke(handle, new Rect(handle.Data.X, handle.Data.Y, handle.Data.X + handle.Data.LayoutWidth, handle.Data.Y + handle.Data.LayoutHeight));
            for (int i = 0; i < handle.Data.ChildIndices.Count; i++)
            {
                var child = new ElementHandle(this, handle.Data.ChildIndices[i]);
                CallPostLayoutRecursive(child);
            }
        }
        finally
        {
            _elementStack.Pop();
        }
    }

    #endregion

    #region Rendering

    /// <summary>
    /// Renders an element and its children recursively with layering support. Elements whose
    /// <see cref="ElementData.Layer"/> is greater than <paramref name="currentLayer"/> get
    /// deferred into <paramref name="deferred"/> instead of rendering inline; the caller
    /// drains the dictionary in ascending key order so higher layers always render on top.
    /// </summary>
    private void RenderElement(in ElementHandle handle, int currentLayer, Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>>? deferred)
    {
        // Fast path when DevTools deep-profiling is off (the common case).
        if (!_devTools.DeepProfiling)
        {
            RenderElementInner(handle, currentLayer, deferred);
            return;
        }

        // Deep profile: the wall time of this call is the element's inclusive subtree render time
        // (children recurse through this same wrapper before it returns).
        int id = handle.Data.ID;
        int parentIndex = handle.Data.ParentIndex;
        int parentId = parentIndex >= 0 ? GetElementData(parentIndex).ID : 0;
        long start = Stopwatch.GetTimestamp();
        RenderElementInner(handle, currentLayer, deferred);
        _devTools.RecordRender(id, parentId, Stopwatch.GetTimestamp() - start);
    }

    private void RenderElementInner(in ElementHandle handle, int currentLayer, Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>>? deferred)
    {
        ref ElementData data = ref handle.Data;

        if (data.Visible == false)
            return;

        if (data.Layer > currentLayer && deferred != null)
        {
            if (!deferred.TryGetValue(data.Layer, out List<(ElementHandle handle, Transform2D transform, float alpha)>? bucket))
            {
                bucket = _deferredBucketPool.Count > 0 ? _deferredBucketPool.Pop() : [];
                deferred[data.Layer] = bucket;
            }
            bucket.Add((handle, _canvas.GetTransform(), _canvas.GlobalAlpha));
            return;
        }

        float opacity = data._elementStyle.GetOpacity();
        if (!(opacity < 1f))
        {
            RenderElementBody(handle, currentLayer, deferred);
            return;
        }
        if (opacity <= 0f)
            return;

        float inheritedAlpha = _canvas.GlobalAlpha;
        _canvas.SetGlobalAlpha(inheritedAlpha * opacity);
        RenderElementBody(handle, currentLayer, deferred);
        _canvas.SetGlobalAlpha(inheritedAlpha);
    }

    private void RenderElementBody(in ElementHandle handle, int currentLayer, Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>>? deferred)
    {
        ref ElementData data = ref handle.Data;
        var rect = new Rect(data.X, data.Y, data.X + data.LayoutWidth, data.Y + data.LayoutHeight);
        _canvas.SaveState();

        // Apply element transform
        if (!data._isIdentityTransform)
            _canvas.TransformBy(data._localTransform);

        // Cull: if this whole subtree (including its shadow) lies outside the current clip and
        // nothing in it escapes to a higher layer, skip drawing it and all of its children.
        if (!data._cullHasLayerBreakout && _canvas.GetCurrentClipRect(out Rect clip) &&
            (data._cullMaxX < clip.Min.X || data._cullMinX > clip.Max.X ||
             data._cullMaxY < clip.Min.Y || data._cullMinY > clip.Max.Y))
        {
            _canvas.RestoreState();
            return;
        }

        // Draw box shadow before background
        Float4 rounded = data._elementStyle.GetRounded();
        bool hasRounding = rounded.X > 0 || rounded.Y > 0 || rounded.Z > 0 || rounded.W > 0;
        BoxShadow boxShadow = data._elementStyle.GetBoxShadow();
        if (boxShadow.IsVisible)
        {
            // Soft falloff: the lit "core" of the brush box is the element box itself (no outward
            // buffer), and the feather (full falloff width) is twice the blur. Together with the
            // geometry buffer of one blur below, this keeps the OUTER radius at element+spread+blur
            // while pushing the solid core inward by a blur, so the shadow reads as a smooth gradient
            // instead of a near-solid shape with a thin fringe.
            float buffer = 0f;
            float sx = rect.Min.X + boxShadow.OffsetX - buffer - boxShadow.Spread;
            float sy = rect.Min.Y + boxShadow.OffsetY - buffer - boxShadow.Spread;
            float sw = rect.Size.X + (buffer * 2) + (boxShadow.Spread * 2);
            float sh = rect.Size.Y + (buffer * 2) + (boxShadow.Spread * 2);
            float radi = (float)(Maths.Max(Maths.Max(rounded.X, rounded.Y), Maths.Max(rounded.Z, rounded.W)));
            _canvas.SetBoxBrush(
                sx + sw / 2,
                sy + sh / 2,
                sw,
                sh,
                radi,
                (float)boxShadow.Blur * 2f,
                boxShadow.Color,
                Color32.FromArgb(0, boxShadow.Color));

            buffer = (boxShadow.Blur) * 1.0f;
            sx = rect.Min.X + boxShadow.OffsetX - buffer - boxShadow.Spread;
            sy = rect.Min.Y + boxShadow.OffsetY - buffer - boxShadow.Spread;
            sw = rect.Size.X + (buffer * 2) + (boxShadow.Spread * 2);
            sh = rect.Size.Y + (buffer * 2) + (boxShadow.Spread * 2);

            // Paint the halo as a ring: the shadow geometry with the element's own rounded rect
            // punched out (even-odd hole). Without this the shadow is painted under the element too,
            // which shows through any translucent fill (a glass window/card revealing its own shadow).
            // The ring is built directly, and only a shadow offset past the element's edge needs the
            // tessellated even-odd path.
            if (!_canvas.RoundedRectRingFilled(sx, sy, sw, sh, rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y,
                    rounded.X, rounded.Y, rounded.Z, rounded.W, Prowl.Vector.Color.White))
            {
                _canvas.SaveState();
                _canvas.SetFillColor(Prowl.Vector.Color.White);
                _canvas.SetSolidity(WindingMode.OddEven);
                _canvas.BeginPath();
                AddRoundedContour(_canvas, sx, sy, sw, sh, rounded);
                AddRoundedContour(_canvas, (float)rect.Min.X, (float)rect.Min.Y, (float)rect.Size.X, (float)rect.Size.Y, rounded);
                _canvas.FillComplex();
                _canvas.RestoreState();
            }

            _canvas.ClearBrush();
        }

        // Draw backdrop blur (frosted glass) behind the background. The blurred backdrop is laid
        // down with a transparent fill so the element's own background color acts as the glass tint.
        float backdropBlur = data._elementStyle.GetBackdropBlur();
        if (backdropBlur > 0f)
        {
            _canvas.SetBackdropBlur(backdropBlur);
            if (hasRounding)
                _canvas.RoundedRectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, rounded.X, rounded.Y, rounded.Z, rounded.W, Prowl.Vector.Color.Transparent);
            else
                _canvas.RectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, Prowl.Vector.Color.Transparent);
            _canvas.ClearBackdropBlur();
        }

        // Draw background (gradient overrides background color)
        Gradient gradient = data._elementStyle.GetBackgroundGradient();
        if (gradient.Type != GradientType.None)
        {
            switch (gradient.Type)
            {
                case GradientType.Linear:
                    float lx1 = rect.Min.X + gradient.X1 * rect.Size.X;
                    float ly1 = rect.Min.Y + gradient.Y1 * rect.Size.Y;
                    float lx2 = rect.Min.X + gradient.X2 * rect.Size.X;
                    float ly2 = rect.Min.Y + gradient.Y2 * rect.Size.Y;
                    _canvas.SetLinearBrush(lx1, ly1, lx2, ly2, gradient.Color1, gradient.Color2);
                    break;
                case GradientType.Radial:
                    float rcx = rect.Min.X + gradient.X1 * rect.Size.X;
                    float rcy = rect.Min.Y + gradient.Y1 * rect.Size.Y;
                    float ir = gradient.InnerRadius * Maths.Min(rect.Size.X, rect.Size.Y);
                    float or = gradient.OuterRadius * Maths.Min(rect.Size.X, rect.Size.Y);
                    _canvas.SetRadialBrush(rcx, rcy, ir, or, gradient.Color1, gradient.Color2);
                    break;
                case GradientType.Box:
                    float bcx = rect.Min.X + gradient.X1 * rect.Size.X;
                    float bcy = rect.Min.Y + gradient.Y1 * rect.Size.Y;
                    float bw = gradient.Width * rect.Size.X;
                    float bh = gradient.Height * rect.Size.Y;
                    float brad = gradient.Radius * (float)Maths.Min(rect.Size.X, rect.Size.Y);
                    float bfeather = gradient.Feather * (float)Maths.Min(rect.Size.X, rect.Size.Y);
                    _canvas.SetBoxBrush(bcx, bcy, bw, bh, brad, bfeather, gradient.Color1, gradient.Color2);
                    break;
            }
            if (hasRounding)
            {
                _canvas.RoundedRectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, rounded.X, rounded.Y, rounded.Z, rounded.W, Color.White);
            }
            else
            {
                _canvas.RectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, Color.White);
            }
            _canvas.ClearBrush();
        }
        else
        {
            Color backgroundColor = data._elementStyle.GetBackgroundColor();
            if (backgroundColor.A > 0)
            {
                if (hasRounding)
                    _canvas.RoundedRectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, rounded.X, rounded.Y, rounded.Z, rounded.W, backgroundColor);
                else
                    _canvas.RectFilled(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, backgroundColor);
            }
        }

        // Draw background image if set (rendered on top of background color/gradient)
        object? bgImage = data._elementStyle.GetBackgroundImage();
        if (bgImage != null)
        {
            if (hasRounding)
                _canvas.DrawImageRounded(bgImage, rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, rounded.X, rounded.Y, rounded.Z, rounded.W);
            else
                _canvas.DrawImage(bgImage, rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y);
        }

        // Draw border if needed
        Color borderColor = data._elementStyle.GetBorderColor();
        float borderWidth = data._elementStyle.GetBorderWidth();
        if (borderWidth > 0.0f && borderColor.A > 0)
        {
            if (hasRounding)
                _canvas.RoundedRectBorder(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, rounded.X, rounded.Y, rounded.Z, rounded.W, borderWidth, borderColor);
            else
                _canvas.RectBorder(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y, borderWidth, borderColor);
        }

        // Apply scissor if enabled
        if (data._scissorEnabled)
        {
            _canvas.IntersectScissor(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y);
        }

        // Draw text style
        if (!string.IsNullOrEmpty(data.Paragraph))
        {
            _canvas.SaveState();
            // Text was measured to fit inside the padding, so that is where it is drawn.
            Rect content = data.ContentRect;
            DrawText(handle, rect.Min.X + content.Min.X, rect.Min.Y + content.Min.Y, content.Size.X, content.Size.Y);
            _canvas.RestoreState();
        }


        // Process custom render actions
        if (data._renderCommands != null)
        {
            foreach (ElementRenderCommand cmd in data._renderCommands)
            {
                //_canvas.SaveState(); // Making this the Users responsibility to ensure they restore state, since not all custom draws will change state.
                _elementStack.Push(handle);
                try
                {
                    cmd.RenderAction?.Invoke(_canvas, rect);
                }
                finally
                {
                    _elementStack.Pop();
                    //_canvas.RestoreState();
                }
            }
        }

        // Draw children. An isolating element drains its own raised layers here, inside its clip.
        if (data._isolateLayers)
        {
            Dictionary<int, List<(ElementHandle handle, Transform2D transform, float alpha)>> local = _isolatedDeferredPool.Count > 0 ? _isolatedDeferredPool.Pop() : [];
            foreach (int childIndex in data.ChildIndices)
                RenderElement(new ElementHandle(this, childIndex), Layer.Base, local);
            DrainDeferred(local);
            _isolatedDeferredPool.Push(local);
        }
        else
        {
            foreach (int childIndex in data.ChildIndices)
            {
                var child = new ElementHandle(this, childIndex);
                RenderElement(child, currentLayer, deferred);
            }
        }

        // Process foreground render actions (after children)
        if (data._foregroundRenderCommands != null)
        {
            foreach (ElementRenderCommand cmd in data._foregroundRenderCommands)
            {
                _elementStack.Push(handle);
                try
                {
                    cmd.RenderAction?.Invoke(_canvas, rect);
                }
                finally
                {
                    _elementStack.Pop();
                }
            }
        }

        _canvas.RestoreState();
    }

    /// <summary>
    /// Computes, for <paramref name="handle"/> and every descendant, the axis-aligned bounds of
    /// its whole subtree (in the element's own local space, grown to include box shadow) and
    /// whether the subtree contains a higher-layer element that escapes clipping. Results are
    /// stored on each element for <see cref="RenderElement"/> to cull against; returns this
    /// element's subtree bounds so the parent can fold them in under the child's transform.
    /// </summary>
    /// <summary>
    /// Works out each element's own transform and its accumulated world transform, plus that
    /// world transform's inverse for hit testing, in one pass over the tree.
    /// <para>
    /// An element that declares no transform, which is nearly all of them, keeps the identity
    /// flags set and costs nothing: no matrix is built, no multiply happens, and a subtree whose
    /// ancestors are all untransformed stays flagged all the way down.
    /// </para>
    /// </summary>
    private void ComputeTransforms(ElementHandle handle, in Transform2D parentWorld, bool parentIsIdentity)
    {
        ref ElementData data = ref handle.Data;

        bool hasLocal = data._elementStyle.HasTransform;
        data._isIdentityTransform = !hasLocal;
        data._localTransform = hasLocal
            ? data._elementStyle.GetTransformForElement(data.LayoutRect)
            : Transform2D.Identity;

        bool worldIsIdentity = parentIsIdentity && !hasLocal;
        data._isIdentityWorldTransform = worldIsIdentity;

        if (worldIsIdentity)
        {
            data._worldTransform = Transform2D.Identity;
            data._worldInverse = Transform2D.Identity;
        }
        else
        {
            // Same order as Canvas.TransformBy: a point goes through this element's own transform
            // first, then everything above it.
            data._worldTransform = hasLocal ? parentWorld * data._localTransform : parentWorld;
            data._worldInverse = data._worldTransform.Inverse();
        }

        Transform2D world = data._worldTransform;
        List<int> children = data.ChildIndices;
        for (int i = 0; i < children.Count; i++)
            ComputeTransforms(new ElementHandle(this, children[i]), world, worldIsIdentity);
    }

    private Rect ComputeCullingBounds(ElementHandle handle)
    {
        ref ElementData data = ref handle.Data;

        // Own visual bounds: the layout rect grown by the border and box shadow (glow) reach.
        Rect rect = data.LayoutRect;
        float minX = rect.Min.X, minY = rect.Min.Y, maxX = rect.Max.X, maxY = rect.Max.Y;

        float border = data._elementStyle.GetBorderWidth();
        if (border > 0f)
        {
            minX -= border; minY -= border; maxX += border; maxY += border;
        }

        BoxShadow shadow = data._elementStyle.GetBoxShadow();
        if (shadow.IsVisible)
        {
            float reach = shadow.Spread + shadow.Blur;
            minX = Maths.Min(minX, rect.Min.X + shadow.OffsetX - reach);
            minY = Maths.Min(minY, rect.Min.Y + shadow.OffsetY - reach);
            maxX = Maths.Max(maxX, rect.Max.X + shadow.OffsetX + reach);
            maxY = Maths.Max(maxY, rect.Max.Y + shadow.OffsetY + reach);
        }

        if (data.Paragraph != null || data._renderCommands != null)
        {
            TextOutline outline = data._elementStyle.GetTextOutline();
            TextShadow textShadow = data._elementStyle.GetTextShadow();
            float reach = outline.IsVisible ? outline.Width : 0f;
            if (textShadow.IsVisible)
                reach += textShadow.Blur + MathF.Max(MathF.Abs(textShadow.OffsetX), MathF.Abs(textShadow.OffsetY));
            minX = Maths.Min(minX, rect.Min.X - reach);
            minY = Maths.Min(minY, rect.Min.Y - reach);
            maxX = Maths.Max(maxX, rect.Max.X + reach);
            maxY = Maths.Max(maxY, rect.Max.Y + reach);
        }

        bool breakout = false;

        for (int i = 0; i < data.ChildIndices.Count; i++)
        {
            var child = new ElementHandle(this, data.ChildIndices[i]);
            Rect cb = ComputeCullingBounds(child);

            ref ElementData childData = ref child.Data;

            // Fold the child in under its own style transform, matching what RenderElement applies.
            if (!childData._isIdentityTransform)
                cb = TransformBoundsAABB(childData._localTransform, cb);

            minX = Maths.Min(minX, cb.Min.X);
            minY = Maths.Min(minY, cb.Min.Y);
            maxX = Maths.Max(maxX, cb.Max.X);
            maxY = Maths.Max(maxY, cb.Max.Y);

            breakout = breakout || childData._cullHasLayerBreakout || childData.Layer > data.Layer;
        }

        data._cullMinX = minX; data._cullMinY = minY;
        data._cullMaxX = maxX; data._cullMaxY = maxY;
        data._cullHasLayerBreakout = breakout && !data._isolateLayers;

        return new Rect(minX, minY, maxX, maxY);
    }

    // Axis-aligned bounds of a rectangle after mapping its corners through 'xform'.
    private static Rect TransformBoundsAABB(Transform2D xform, Rect r)
    {
        Float2 p0 = xform.TransformPoint(new Float2(r.Min.X, r.Min.Y));
        Float2 p1 = xform.TransformPoint(new Float2(r.Max.X, r.Min.Y));
        Float2 p2 = xform.TransformPoint(new Float2(r.Max.X, r.Max.Y));
        Float2 p3 = xform.TransformPoint(new Float2(r.Min.X, r.Max.Y));
        float lx = Maths.Min(Maths.Min(p0.X, p1.X), Maths.Min(p2.X, p3.X));
        float ly = Maths.Min(Maths.Min(p0.Y, p1.Y), Maths.Min(p2.Y, p3.Y));
        float hx = Maths.Max(Maths.Max(p0.X, p1.X), Maths.Max(p2.X, p3.X));
        float hy = Maths.Max(Maths.Max(p0.Y, p1.Y), Maths.Max(p2.Y, p3.Y));
        return new Rect(lx, ly, hx, hy);
    }

    /// <summary>
    /// Appends a closed rounded-rect contour to the canvas' current path (unlike
    /// <see cref="Canvas.RoundedRect(float, float, float, float, float)"/>, it does not call BeginPath), so several contours can be
    /// combined in one path — e.g. an outer rect plus an inner hole for an even-odd fill.
    /// </summary>
    private static void AddRoundedContour(Canvas canvas, float x, float y, float w, float h, Float4 r)
    {
        if (w <= 0 || h <= 0) return;
        float mr = MathF.Min(w, h) * 0.5f;
        float tl = MathF.Min((float)r.X, mr), tr = MathF.Min((float)r.Y, mr);
        float br = MathF.Min((float)r.Z, mr), bl = MathF.Min((float)r.W, mr);
        float halfPi = MathF.PI * 0.5f;
        canvas.MoveTo(x + tl, y);
        canvas.LineTo(x + w - tr, y);
        canvas.Arc(x + w - tr, y + tr, tr, -halfPi, 0f, false);
        canvas.LineTo(x + w, y + h - br);
        canvas.Arc(x + w - br, y + h - br, br, 0f, halfPi, false);
        canvas.LineTo(x + bl, y + h);
        canvas.Arc(x + bl, y + h - bl, bl, halfPi, MathF.PI, false);
        canvas.LineTo(x, y + tl);
        canvas.Arc(x + tl, y + tl, tl, MathF.PI, MathF.PI + halfPi, false);
        canvas.ClosePath();
    }

    private void DrawText(in ElementHandle handle, float x, float y, float availableWidth, float availableHeight)
    {
        if (string.IsNullOrWhiteSpace(handle.Data.Paragraph)) return;

        handle.Data.ProcessText(this, availableWidth);

        Canvas canvas = handle.Owner?.Canvas ?? throw new InvalidOperationException("Owner paper or canvas is not set.");
        ApplyTextEffect(canvas, handle.Data._elementStyle);

        var color = (Color32)handle.Data._elementStyle.GetTextColor();
        Float2 textSize;

        // TextLayout.Size is in pixel space (because Canvas.CreateLayout scales settings by
        // FramebufferScale for crispness). Convert back to logical units for alignment math.
        float invScale = 1.0f / canvas.FramebufferScale;

        if (handle.Data.DrawsRichText)
        {
            if (handle.Data._richText == null) throw new InvalidOperationException("Rich text layout is not processed.");
            textSize = handle.Data._richText.Size * invScale;
        }
        else
        {
            if (handle.Data._textLayout == null) throw new InvalidOperationException("Text layout is not processed.");

            textSize = handle.Data._textLayout.Size * invScale;
        }

        // Calculate vertical alignment offset
        float yOffset = handle.Data.TextAlignment switch
        {
            TextAlignment.MiddleLeft or TextAlignment.MiddleCenter or TextAlignment.MiddleRight => (availableHeight - textSize.Y) / 2.0f,
            TextAlignment.BottomLeft or TextAlignment.BottomCenter or TextAlignment.BottomRight => availableHeight - textSize.Y,
            _ => 0,// Top alignment (default)
        };

        // Apply the calculated offset to the y position
        float finalY = y + yOffset;

        if (handle.Data.DrawsRichText)
        {
            // The block is laid out in physical pixels, like every other layout the canvas makes.
            float scale = canvas.FramebufferScale;
            handle.Data._richText.Draw(canvas.Text.FontEngine, new Float2(x * scale, finalY * scale), Time);
        }
        else
        {
            canvas.DrawLayout(handle.Data._textLayout, x, finalY, color);
        }
    }

    /// <summary>Sets the canvas text effect from an element's outline and shadow, or clears it when it has neither.</summary>
    internal static void ApplyTextEffect(Canvas canvas, ElementStyle style)
    {
        TextOutline outline = style.GetTextOutline();
        TextShadow shadow = style.GetTextShadow();
        if (!outline.IsVisible && !shadow.IsVisible)
        {
            canvas.ClearTextEffect();
            return;
        }
        canvas.SetTextEffect(new TextEffect(
            (Color32)outline.Color, outline.IsVisible ? outline.Width : 0f,
            (Color32)shadow.Color, new Float2(shadow.OffsetX, shadow.OffsetY), shadow.Blur));
    }

    #endregion

    #region Element Management

    /// <summary>
    /// Finds an element by its unique ID.
    /// </summary>
    /// <param name="id">The ID to search for</param>
    /// <returns>The found element or null if not found</returns>
    public ElementHandle FindElementByID(int id)
    {
        ElementHandle handle = FindElementHandleByID(id);
        return handle;
    }

    /// <summary>
    /// Creates a generic layout container.
    /// </summary>
    /// <param name="stringID">String identifier for the element</param>
    /// <param name="intID">Integer identifier useful for when creating elements in loops</param>
    /// <param name="lineID">Line number based identifier (auto-provided as Source Line Number)</param>
    /// <returns>A builder for configuring the element</returns>
    public ElementBuilder Box(string stringID, int intID = 0, [CallerLineNumber] int lineID = 0)
    {
        ArgumentNullException.ThrowIfNull(stringID);

        int storageHash = HashCode.Combine(CurrentParent.Data.ID, _idStack.Peek(), stringID, intID, lineID);

        if (!_createdElements.Add(storageHash))
            throw new Exception($"Element already exists with this ID: {stringID}:{intID}:{lineID} = {storageHash} Parent: {CurrentParent.Data.ID}\nPlease use a different ID.");

        ElementHandle handle = CreateElement(storageHash);
        handle.Data.Key = stringID;

        ElementBuilder builder;
        if (_builderCount < _builders.Count)
        {
            builder = _builders[_builderCount];
            builder.Rebind(handle);
        }
        else
        {
            builder = new ElementBuilder(this, handle);
            _builders.Add(builder);
        }
        _builderCount++;

        AddChild(ref handle);

        return builder;
    }

    /// <summary>
    /// Creates a row layout container (horizontal layout).
    /// </summary>
    public ElementBuilder Row(string stringID, int intID = 0, [CallerLineNumber] int lineID = 0)
        => Box(stringID, intID, lineID).LayoutType(LayoutType.Row);

    /// <summary>
    /// Creates a column layout container (vertical layout).
    /// </summary>
    public ElementBuilder Column(string stringID, int intID = 0, [CallerLineNumber] int lineID = 0)
        => Box(stringID, intID, lineID).LayoutType(LayoutType.Column);

    /// <summary>Create a grid container. Set the column count with Columns.</summary>
    public ElementBuilder Grid(string stringID, int intID = 0, [CallerLineNumber] int lineID = 0)
        => Box(stringID, intID, lineID).LayoutType(LayoutType.Grid);
    /// <summary>Create a container whose children share the same content box.</summary>
    public ElementBuilder Overlay(string stringID, int intID = 0, [CallerLineNumber] int lineID = 0)
        => Box(stringID, intID, lineID).Overlay();

    /// <summary>
    /// Moves the current parent element to the root of the hierarchy.
    /// Useful for things like popups or modals that need to be rendered at the top level.
    /// You can combine this with Depth to ensure something always renders ontop!
    /// </summary>
    /// <exception cref="Exception"></exception>
    public void MoveToRoot()
    {
        if (CurrentParent.IsValid == false)
            throw new Exception("Not currently inside an Element.");

        ElementHandle parentHandle = CurrentParent.GetParentHandle();
        if (parentHandle.IsValid)
            parentHandle.Data.ChildIndices.Remove(CurrentParent.Index);

        RootElement.Data.ChildIndices.Add(CurrentParent.Index);
        CurrentParent.Data.ParentIndex = RootElement.Index;
    }

    /// <summary>
    /// Adds a child element to the current parent.
    /// </summary>
    internal void AddChild(ref ElementHandle handle)
    {
        ElementHandle parentHandle = handle.GetParentHandle();

        if (parentHandle.IsValid)
            throw new Exception("Element already has a parent.");

        handle.Data.ParentIndex = CurrentParent.Index;
        CurrentParent.Data.ChildIndices.Add(handle.Index);
    }

    /// <summary> Registers a custom render action on the current parent element. The action receives the Canvas and the element's bounding Rect and executes before the element's children are drawn. Throws ArgumentException if renderAction is null. </summary>
    public void Draw(Action<Canvas, Rect> renderAction)
    {
        ElementHandle current = CurrentParent;
        Draw(ref current, renderAction);
    }

    /// <summary> Registers a custom render action on the current parent element. The action receives the Canvas and the element's bounding Rect and executes before the element's children are drawn. Throws ArgumentException if renderAction is null. </summary>
    public void Draw(ref ElementHandle handle, Action<Canvas, Rect> renderAction)
    {
        ArgumentNullException.ThrowIfNull(renderAction);

        handle.Data._renderCommands ??= TakeCommandList();
        handle.Data._renderCommands.Add(new ElementRenderCommand {
            Element = handle,
            RenderAction = renderAction,
        });
    }

    // Builders handed out this frame. A builder is only a handle to its element, so the same
    // ones are bound to the next frame's elements in order instead of allocating one each.
    private readonly List<ElementBuilder> _builders = [];
    private int _builderCount;

    // Stateful handlers rented for last frame's elements. Those elements are gone once a new frame
    // begins, so the handlers go back to their pools then.
    private readonly List<IDisposable> _pooledHandlers = [];

    internal void TrackPooledHandler(IDisposable handler) => _pooledHandlers.Add(handler);

    /// <summary>Returns every stateful handler rented during the previous frame to its pool.</summary>
    private void ReleasePooledHandlers()
    {
        for (int i = 0; i < _pooledHandlers.Count; i++)
            _pooledHandlers[i].Dispose();
        _pooledHandlers.Clear();
    }

    // Command lists handed back by element slots as they are reused, so a frame allocates none.
    private readonly Stack<List<ElementRenderCommand>> _commandLists = new Stack<List<ElementRenderCommand>>();

    private List<ElementRenderCommand> TakeCommandList()
        => _commandLists.Count > 0 ? _commandLists.Pop() : [];

    internal void ReturnCommandList(List<ElementRenderCommand> list)
    {
        if (list == null) return;
        list.Clear();
        _commandLists.Push(list);
    }

    /// <summary> Registers a custom render action on the current parent element. The action receives the Canvas and the element's bounding Rect and executes after the element's children are drawn. Throws ArgumentException if renderAction is null. </summary>
    public void DrawForeground(Action<Canvas, Rect> renderAction)
    {
        ElementHandle current = CurrentParent;
        DrawForeground(ref current, renderAction);
    }

    /// <summary> Registers a custom render action on the current parent element. The action receives the Canvas and the element's bounding Rect and executes after the element's children are drawn. Throws ArgumentException if renderAction is null. </summary>
    public void DrawForeground(ref ElementHandle handle, Action<Canvas, Rect> renderAction)
    {
        ArgumentNullException.ThrowIfNull(renderAction);

        handle.Data._foregroundRenderCommands ??= TakeCommandList();
        handle.Data._foregroundRenderCommands.Add(new ElementRenderCommand {
            Element = handle,
            RenderAction = renderAction,
        });
    }

    #endregion

    #region ID Stack Management

    /// <summary>
    /// Pushes an ID onto the ID stack to create a new scope.
    /// </summary>
    public void PushID(string id)
    {
        PushID(id.GetHashCode());
    }

    /// <summary>
    /// Pushes an ID onto the ID stack to create a new scope.
    /// </summary>
    public void PushID(int id)
    {
        _idStack.Push(HashCode.Combine(id, _idStack.Peek()));
    }

    /// <summary>
    /// Pops the current ID from the stack, returning to the parent scope.
    /// </summary>
    public void PopID()
    {
        if (_idStack.Count > 1)
            _idStack.Pop();
        else
            throw new Exception("Cannot pop the root ID.");
    }

    #endregion

    #region Element Storage

    /// <summary> Get a value from the root element this persists across all Frames and Elements </summary>
    public T GetRootStorage<T>(string key) => GetElementStorage<T>(_rootElementHandle, key, default!);
    /// <summary> Set a value in the root element </summary>
    public void SetRootStorage<T>(string key, T value) => SetElementStorage(_rootElementHandle, key, value);

    /// <summary> Get a value from the current element's storage </summary>
    public T GetElementStorage<T>(string key, T defaultValue = default!) => GetElementStorage(CurrentParent, key, defaultValue);

    /// <summary>Gets a value stored on an element, or a default when the element has none under that key.</summary>
    /// <typeparam name="T">The type of the stored value.</typeparam>
    /// <param name="el">The element the value is stored on.</param>
    /// <param name="key">The key the value was stored under.</param>
    /// <param name="defaultValue">The value to return when nothing is stored under <paramref name="key"/>.</param>
    /// <returns>The stored value, or <paramref name="defaultValue"/>.</returns>
    /// <exception cref="InvalidCastException">The stored value can't be converted to <typeparamref name="T"/>.</exception>
    public T GetElementStorage<T>(ElementHandle el, string key, T defaultValue = default!)
        => GetElementStorageById(el.Data.ID, key, defaultValue)!;

    /// <summary>Returns whether an element has a value stored under a key.</summary>
    /// <param name="el">The element to look at.</param>
    /// <param name="key">The key to look for.</param>
    /// <returns><c>true</c> if a value is stored under <paramref name="key"/>; otherwise <c>false</c>.</returns>
    public bool HasElementStorage(ElementHandle el, string key) => _storage.TryGetValue(el.Data.ID, out Dictionary<string, object?>? storage) && storage.ContainsKey(key);

    /// <summary> Set a value in the current element's storage, persisting across frames. </summary>
    public void SetElementStorage<T>(string key, T value) => SetElementStorage(CurrentParent, key, value);

    /// <summary>Stores a value on an element, where it persists across frames for as long as the element does.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="el">The element to store the value on.</param>
    /// <param name="key">The key to store the value under, replacing any value already there.</param>
    /// <param name="value">The value to store.</param>
    public void SetElementStorage<T>(ElementHandle el, string key, T value) => SetElementStorageById(el.Data.ID, key, value);

    /// <summary>Gets a value stored on the element with an ID, or a default when there is none.</summary>
    internal T? GetElementStorageById<T>(int id, string key, T? defaultValue = default)
    {
        if (!_storage.TryGetValue(id, out Dictionary<string, object?>? storage)
            || !storage.TryGetValue(key, out object? stored))
            return defaultValue;

        // A value type is kept in a box of its own type, so the usual read needs no unboxing.
        if (stored is StrongBox<T> box) return box.Value;
        if (stored is IStrongBox other) return (T?)other.Value;
        return (T?)stored;
    }

    /// <summary>Stores a value on the element with an ID, updating a value type's existing box in place.</summary>
    internal void SetElementStorageById<T>(int id, string key, T value)
    {
        if (!_storage.TryGetValue(id, out Dictionary<string, object?>? storage))
            _storage[id] = storage = [];

        if (!typeof(T).IsValueType)
        {
            // A caller's own StrongBox is boxed once more, so reading it back doesn't unwrap it.
            storage[key] = value is IStrongBox ? new StrongBox<T>(value) : value;
            return;
        }

        // Value types would box on every store, so each key keeps one box and overwrites it.
        if (storage.TryGetValue(key, out object? stored) && stored is StrongBox<T> box)
            box.Value = value;
        else
            storage[key] = new StrongBox<T>(value);
    }

    internal void ClearElementStorageKey(int id, string key)
    {
        if (_storage.TryGetValue(id, out Dictionary<string, object?>? storage))
            storage.Remove(key);
    }

    /// <summary>DevTools helper: the raw per-element storage table for an ID (null if none). Value types are wrapped in a <see cref="StrongBox{T}"/>.</summary>
    internal Dictionary<string, object?>? DebugGetStorage(int id) => _storage.TryGetValue(id, out Dictionary<string, object?>? storage) ? storage : null;

    // A rich text element keeps its block across frames; the block decides for itself when a
    // re-parse or re-shape is actually needed.
    internal const string RichTextBlockKey = "_pp_rt_block";

    // Plain text layouts by element ID, kept across frames and rebuilt in place when their inputs change.
    private readonly Dictionary<int, TextLayoutCache> _textCache = [];

    // Layout reused for measurements that are thrown away, such as fitting truncated text.
    internal readonly TextLayout _textScratch = new TextLayout();

    internal TextLayoutCache GetTextCache(int id)
    {
        if (!_textCache.TryGetValue(id, out TextLayoutCache? cache))
            _textCache[id] = cache = new TextLayoutCache();
        return cache;
    }

    /// <summary>
    /// Whether the element's text was cut and given an ellipsis by
    /// <see cref="ElementBuilder.TextTruncate"/> when it was last drawn. Text is laid out at its final
    /// width while the frame renders, so while an element is being built this describes the previous
    /// frame. It is <c>false</c> for an element that has not been drawn yet.
    /// </summary>
    /// <param name="elementId">The element's ID, as given by its handle's <c>Data.ID</c>.</param>
    /// <returns><c>true</c> if the element's text was truncated when it was last drawn; otherwise <c>false</c>.</returns>
    public bool WasTextTruncated(int elementId)
        => _textCache.TryGetValue(elementId, out TextLayoutCache? cache) && cache.CurrentTruncated;

    private void EndOfFrameCleanupStorage()
    {
        // Collect stale ids into a reused scratch list (can't Remove while enumerating _storage.Keys),
        // avoiding the per-frame _storage.Keys.ToArray() allocation.
        _storageCleanupScratch.Clear();
        int rootID = _rootElementHandle.Data.ID;
        foreach (int storedID in _storage.Keys)
        {
            // We didnt create this element this frame, so it no longer exists, delete any storage for it.
            // The root is never created through Box, and its storage lives for the whole session.
            if (storedID != rootID && !_createdElements.Contains(storedID))
                _storageCleanupScratch.Add(storedID);
        }

        for (int i = 0; i < _storageCleanupScratch.Count; i++)
            _storage.Remove(_storageCleanupScratch[i]);

        _storageCleanupScratch.Clear();
        foreach (int storedID in _textCache.Keys)
        {
            if (!_createdElements.Contains(storedID))
                _storageCleanupScratch.Add(storedID);
        }

        for (int i = 0; i < _storageCleanupScratch.Count; i++)
            _textCache.Remove(_storageCleanupScratch[i]);
    }

    #endregion

    #region Layout Helpers

    /// <summary>
    /// Creates a stretch unit value with the specified factor.
    /// </summary>
    public UnitValue Stretch(float factor = 1f) => UnitValue.Stretch(factor);

    /// <summary>
    /// Creates a pixel-based unit value.
    /// </summary>
    public UnitValue Pixels(float value) => UnitValue.Pixels(value);

    /// <summary>
    /// Creates a percentage-based unit value with optional pixel offset.
    /// </summary>
    public UnitValue Percent(float value, float pixelOffset = 0f) => UnitValue.Percentage(value, pixelOffset);

    /// <summary>
    /// Creates an auto-sized unit value.
    /// </summary>
    public UnitValue Auto => UnitValue.Auto;

    #endregion
}
