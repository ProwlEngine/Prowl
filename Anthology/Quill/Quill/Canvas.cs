using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;

using Prowl.Quill.External.LibTessDotNet;
using Prowl.Scribe;
using Prowl.Scribe.Internal;
using Prowl.Vector;
using Prowl.Vector.Geometry;
using Prowl.Vector.Spatial;

namespace Prowl.Quill;

/// <summary>
/// Specifies the type of brush used for filling shapes.
/// </summary>
public enum BrushType
{
    /// <summary>
    /// No brush; uses solid color from vertex data.
    /// </summary>
    None = 0,

    /// <summary>
    /// Linear gradient brush that transitions between two colors along a line.
    /// </summary>
    Linear = 1,

    /// <summary>
    /// Radial gradient brush that transitions between two colors in a circular pattern.
    /// </summary>
    Radial = 2,

    /// <summary>
    /// Box gradient brush that transitions between two colors with rounded corners.
    /// </summary>
    Box = 3
}

/// <summary>
/// Specifies the winding rule used to determine the interior of complex paths.
/// </summary>
public enum WindingMode
{
    /// <summary>
    /// A point is inside the shape if a ray from that point crosses an odd number of path segments.
    /// Also known as the even-odd fill rule.
    /// </summary>
    OddEven,

    /// <summary>
    /// A point is inside the shape if the winding number is non-zero.
    /// Also known as the non-zero fill rule.
    /// </summary>
    NonZero
}

/// <summary>
/// Represents a single draw call containing rendering state and the number of elements to draw.
/// </summary>
public struct DrawCall
{
    /// <summary>
    /// The number of index elements (vertices * 3) in this draw call.
    /// </summary>
    public int ElementCount;

    /// <summary>
    /// The brush state for this draw call, containing gradient and texture information.
    /// </summary>
    public Brush Brush;

    internal Transform2D _scissor;
    internal Float2 _scissorExtent;
    internal int _stateHash;
    internal object? _fontAtlas;
    internal TextEffect _textEffect;

    // Inverses are what the shader actually wants, and they only change when the draw call is
    // built, so they are computed once here rather than on every property read by the backend.
    internal Transform2D _scissorInverse;
    internal Transform2D _brushInverse;
    internal Transform2D _textureInverse;

    /// <summary>
    /// Gets the texture from the brush. Returns null if no texture is set.
    /// </summary>
    public object? Texture => Brush.Texture;

    /// <summary>
    /// The font atlas texture for text in this draw call, or null if it contains no text.
    /// Backends bind this to a dedicated sampler unit; the default shader samples it for text
    /// fragments (UV >= 2) while shapes sample <see cref="Texture"/>.
    /// </summary>
    public object? FontAtlas => _fontAtlas;

    /// <summary>
    /// Outline and shadow for text in this draw call, in framebuffer pixels. Text fragments come in
    /// layers flagged by their UV: 2 up the glyph fill, 6 up the outline, 10 up the shadow, so a
    /// shader draws each layer from the one distance field.
    /// </summary>
    public TextEffect TextEffect => _textEffect;

    /// <summary>The text effect packed for a shader: premultiplied colours, then (outline width, shadow blur, shadow offset x, shadow offset y) in framebuffer pixels.</summary>
    public void GetTextEffect(out Float4 outlineColor, out Float4 shadowColor, out Float4 parameters)
    {
        outlineColor = Premultiplied(_textEffect.OutlineColor);
        shadowColor = Premultiplied(_textEffect.ShadowColor);
        parameters = new Float4(_textEffect.OutlineWidth, _textEffect.ShadowBlur, _textEffect.ShadowOffset.X, _textEffect.ShadowOffset.Y);
    }

    private static Float4 Premultiplied(Color32 c)
    {
        float a = c.A / 255f;
        return new Float4(c.R / 255f * a, c.G / 255f * a, c.B / 255f * a, a);
    }

    /// <summary>
    /// Gets the custom shader from the brush. Returns null if no custom shader is set (uses default).
    /// </summary>
    public object? Shader => Brush.Shader;

    /// <summary>
    /// Gets the shader uniforms from the brush. Returns null if no custom uniforms are set.
    /// </summary>
    public ShaderUniforms? ShaderUniforms => Brush.Uniforms;

    /// <summary>
    /// Whether this draw call was built from the given state, so more geometry can be folded into
    /// it. Ordered cheapest-discriminating-first so the common mismatch exits on the first test.
    /// </summary>
    internal bool MatchesState(in ProwlCanvasState state, object? currentFontAtlas, in TextEffect currentTextEffect)
    {
        return ReferenceEquals(_fontAtlas, currentFontAtlas)
            && _textEffect.Equals(currentTextEffect)
            && _scissorExtent.X == state._scissorExtent.X
            && _scissorExtent.Y == state._scissorExtent.Y
            && Brush.Matches(in state._brush)
            && SameTransform(in _scissor, in state._scissor);
    }

    internal static bool SameTransform(in Transform2D a, in Transform2D b)
        => a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D && a.E == b.E && a.F == b.F;

    /// <summary>
    /// The scissor transform as a 2D affine with the framebuffer scale folded in, plus the extent
    /// the shader compares against. The extent already carries the half-pixel feather, so the
    /// shader is a subtract and two clamps.
    /// </summary>
    /// <remarks>
    /// A negative extent means no scissor, which the shader early-outs on.
    /// </remarks>
    public void GetScissor(float framebufferScale, out Float4 transform, out Float2 translation, out Float2 extent)
    {
        if (_scissorExtent.X < -0.5f || _scissorExtent.Y < -0.5f)
        {
            transform = default;
            translation = default;
            extent = new Float2(-1, -1);
            return;
        }

        ToAffine(in _scissorInverse, framebufferScale, out transform, out translation);
        float inv = 1f / framebufferScale;
        extent = new Float2((_scissorExtent.X + 0.5f) * inv, (_scissorExtent.Y + 0.5f) * inv);
    }

    /// <summary>The brush gradient transform as a 2D affine with the framebuffer scale folded in.</summary>
    public void GetBrushTransform(float framebufferScale, out Float4 transform, out Float2 translation)
        => ToAffine(in _brushInverse, framebufferScale, out transform, out translation);

    /// <summary>The texture transform as a 2D affine with the framebuffer scale folded in.</summary>
    public void GetTextureTransform(float framebufferScale, out Float4 transform, out Float2 translation)
        => ToAffine(in _textureInverse, framebufferScale, out transform, out translation);

    /// <summary>
    /// Packs a Transform2D as (A, C, B, D) plus (E, F), so the shader evaluates it as two dot
    /// products and an add. Dividing the linear part by the framebuffer scale folds in the
    /// pixel-to-logical conversion the shader used to do per fragment.
    /// </summary>
    private static void ToAffine(in Transform2D t, float framebufferScale, out Float4 transform, out Float2 translation)
    {
        float inv = 1f / framebufferScale;
        transform = new Float4(t.A * inv, t.C * inv, t.B * inv, t.D * inv);
        translation = new Float2(t.E, t.F);
    }
}

/// <summary>
/// Holds custom uniform values for a shader. Used for batching - shapes with the same
/// shader and uniform values will be batched together into a single draw call.
/// </summary>
public class ShaderUniforms
{
    private readonly Dictionary<string, object> _uniforms = [];
    private int _cachedHash;
    private bool _hashDirty = true;

    /// <summary>
    /// Gets the uniform values as a read-only dictionary.
    /// </summary>
    public IReadOnlyDictionary<string, object> Values => _uniforms;

    /// <summary>
    /// Sets a uniform value. Supported types: float, int, Float2, Float3, Float4, Float4x4.
    /// </summary>
    public void Set(string name, object value)
    {
        _uniforms[name] = value;
        _hashDirty = true;
    }

    /// <summary>
    /// Removes a uniform by name.
    /// </summary>
    public void Remove(string name)
    {
        if (_uniforms.Remove(name))
            _hashDirty = true;
    }

    /// <summary>
    /// Clears all uniforms.
    /// </summary>
    public void Clear()
    {
        _uniforms.Clear();
        _hashDirty = true;
    }

    /// <summary>
    /// Creates a shallow clone of this ShaderUniforms instance.
    /// </summary>
    internal ShaderUniforms Clone()
    {
        var clone = new ShaderUniforms();
        foreach (KeyValuePair<string, object> kvp in _uniforms)
            clone._uniforms[kvp.Key] = kvp.Value;
        clone._cachedHash = _cachedHash;
        clone._hashDirty = _hashDirty;
        return clone;
    }

    internal int ComputeHash()
    {
        if (!_hashDirty) return _cachedHash;

        unchecked
        {
            // Combined order-independently, so dictionary ordering cannot change the result and
            // no sort (and no allocation) is needed.
            int hash = 17;
            foreach (KeyValuePair<string, object> kvp in _uniforms)
                hash ^= kvp.Key.GetHashCode() * 31 + (kvp.Value?.GetHashCode() ?? 0);

            _cachedHash = hash;
        }
        _hashDirty = false;
        return _cachedHash;
    }
}

/// <summary>
/// Represents a vertex in the canvas rendering system with position, UV coordinates, and color.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct Vertex
{
    // 8 bytes position + 8 bytes uv + 4 bytes color = 20 bytes
    public static int SizeInBytes => 20;

    /// <summary>Gets the position of the vertex in screen space.</summary>
    public Float2 Position => new Float2(X, Y);

    /// <summary>Gets the texture/UV coordinates of the vertex.</summary>
    public Float2 UV => new Float2(U, V);

    /// <summary>Gets the color of the vertex.</summary>
    public Color32 Color => Color32.FromArgb(A, R, G, B);

    // ---- Core fields (20 bytes) ----
    /// <summary>The X position in screen space.</summary>
    public float X;
    /// <summary>The Y position in screen space.</summary>
    public float Y;
    /// <summary>The U texture coordinate.</summary>
    public float U;
    /// <summary>The V texture coordinate.</summary>
    public float V;
    /// <summary>The red color component.</summary>
    public byte R;
    /// <summary>The green color component.</summary>
    public byte G;
    /// <summary>The blue color component.</summary>
    public byte B;
    /// <summary>The alpha (transparency) component.</summary>
    public byte A;

    /// <summary>Creates a vertex.</summary>
    public Vertex(in Float2 position, in Float2 uv, in Color32 color)
    {
        X = position.X;
        Y = position.Y;
        U = uv.X;
        V = uv.Y;
        R = color.R;
        G = color.G;
        B = color.B;
        A = color.A;
    }
}

/// <summary>
/// Represents a brush used for filling shapes with gradients, textures, or custom shaders.
/// </summary>
public struct Brush
{
    /// <summary>
    /// Gets the inverse transformation matrix for the brush gradient.
    /// </summary>
    public Float4x4 BrushMatrix => Transform.Inverse().ToMatrix();

    /// <summary>
    /// Gets the inverse transformation matrix for texture mapping.
    /// </summary>
    public Float4x4 TextureMatrix => TextureTransform.Inverse().ToMatrix();

    /// <summary>
    /// The transformation applied to the brush gradient coordinates.
    /// </summary>
    public Transform2D Transform;

    /// <summary>
    /// The transformation applied to texture coordinates.
    /// </summary>
    public Transform2D TextureTransform;

    /// <summary>
    /// The type of brush (None, Linear, Radial, or Box gradient).
    /// </summary>
    public BrushType Type;

    /// <summary>
    /// The first color of the gradient (inner color for radial, start color for linear).
    /// </summary>
    public Color32 Color1;

    /// <summary>
    /// The second color of the gradient (outer color for radial, end color for linear).
    /// </summary>
    public Color32 Color2;

    /// <summary>
    /// The first point of the gradient (center for radial, start point for linear).
    /// </summary>
    public Float2 Point1;

    /// <summary>
    /// The second point of the gradient. For linear gradients this is the end point.
    /// For radial gradients, X and Y contain inner and outer radius.
    /// For box gradients, this contains the half-size.
    /// </summary>
    public Float2 Point2;

    /// <summary>
    /// The corner radius for box gradients.
    /// </summary>
    public float CornerRadii;

    /// <summary>
    /// The feather amount for box gradients, controlling the softness of edges.
    /// </summary>
    public float Feather;

    /// <summary>
    /// Backdrop blur radius in pixels. When greater than zero, any shape filled with this brush
    /// is composited over a blurred copy of the framebuffer behind it (frosted glass). This is
    /// orthogonal to <see cref="Type"/>, so it combines with solid, gradient, or textured fills.
    /// Backends without backdrop blur support ignore it and draw the fill normally.
    /// </summary>
    public float BackdropBlur;

    /// <summary>
    /// The texture to apply to shapes, or null for no texture.
    /// </summary>
    public object? Texture;

    /// <summary>
    /// Custom shader object (backend-specific). When null, the default shader is used.
    /// When set, the renderer will use this shader and only apply user-provided uniforms.
    /// </summary>
    public object? Shader;

    /// <summary>
    /// Custom uniforms to pass to the shader. Only used when Shader is not null.
    /// </summary>
    public ShaderUniforms? Uniforms;

    /// <summary>
    /// Exact comparison of everything the shader binds, used to confirm a batch merge rather than
    /// trusting <see cref="ComputeHash"/> alone.
    /// </summary>
    /// <remarks>Fields the shader ignores for this brush type are skipped.</remarks>
    internal bool Matches(in Brush other)
    {
        if (Type != other.Type
            || !ReferenceEquals(Texture, other.Texture)
            || !ReferenceEquals(Shader, other.Shader)
            || BackdropBlur != other.BackdropBlur
            || (Shader != null && !SameUniforms(Uniforms, other.Uniforms)))
            return false;

        if (Texture != null && !DrawCall.SameTransform(in TextureTransform, in other.TextureTransform))
            return false;

        if (Type == BrushType.None)
            return true;

        return Color1.Equals(other.Color1)
            && Color2.Equals(other.Color2)
            && Point1.X == other.Point1.X && Point1.Y == other.Point1.Y
            && Point2.X == other.Point2.X && Point2.Y == other.Point2.Y
            && (Type != BrushType.Box || (CornerRadii == other.CornerRadii && Feather == other.Feather))
            && DrawCall.SameTransform(in Transform, in other.Transform);
    }

    // Compared value by value, since two different sets can share a hash and would then batch as one.
    private static bool SameUniforms(ShaderUniforms? a, ShaderUniforms? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        if (a.Values.Count != b.Values.Count) return false;
        foreach (KeyValuePair<string, object> kvp in a.Values)
        {
            if (!b.Values.TryGetValue(kvp.Key, out object? other) || !Equals(kvp.Value, other))
                return false;
        }
        return true;
    }

    internal int ComputeHash()
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + (int)Type;
            hash = hash * 31 + BackdropBlur.GetHashCode();
            hash = hash * 31 + (Texture?.GetHashCode() ?? 0);
            if (Texture != null)
                hash = hash * 31 + TextureTransform.GetHashCode();
            if (Type != BrushType.None)
            {
                hash = hash * 31 + Color1.GetHashCode();
                hash = hash * 31 + Color2.GetHashCode();
                hash = hash * 31 + Point1.GetHashCode();
                hash = hash * 31 + Point2.GetHashCode();
                hash = hash * 31 + Transform.GetHashCode();
                if (Type == BrushType.Box)
                {
                    hash = hash * 31 + CornerRadii.GetHashCode();
                    hash = hash * 31 + Feather.GetHashCode();
                }
            }
            if (Shader != null)
            {
                hash = hash * 31 + Shader.GetHashCode();
                hash = hash * 31 + (Uniforms?.ComputeHash() ?? 0);
            }
            return hash;
        }
    }
}

internal struct ProwlCanvasState
{
    internal Transform2D _transform;

    // Cached alongside transform so TransformPoint can take the cheap translate-only path with a
    // single flag read instead of recomputing IsIdentityOrTranslation per point. Kept in sync by
    // SetTransform, which is the only route that writes transform.
    internal bool _transformIsTranslationOnly;

    internal void SetTransform(Transform2D t)
    {
        _transform = t;
        _transformIsTranslationOnly = t.IsIdentityOrTranslation;
    }

    internal Color32 _strokeColor;
    internal JointStyle _strokeJoint;
    internal EndCapStyle _strokeStartCap;
    internal EndCapStyle _strokeEndCap;
    internal float _strokeWidth;
    internal float _strokeScale;
    internal float _miterLimit;
    internal float _tess_tol;
    internal float _roundingMinDistance;

    internal Transform2D _scissor;
    internal Float2 _scissorExtent;
    internal Brush _brush;

    // Gradient colors before global alpha, which is applied whenever either one changes.
    internal Color32 _gradientColor1;
    internal Color32 _gradientColor2;

    // The uniforms are also held by a saved state or snapshot, so they are cloned before a write.
    internal bool _uniformsShared;

    // The texture transform was derived from the texture size rather than set by the caller.
    internal bool _hasDefaultTextureTransform;

    internal Color32 _fillColor;
    internal WindingMode _fillMode;
    internal TextEffect _textEffect;

    internal void Reset()
    {
        SetTransform(Transform2D.Identity);
        _strokeColor = Color32.FromArgb(255, 0, 0, 0); // Default stroke color (black)
        _strokeJoint = JointStyle.Bevel; // Default joint style
        _strokeStartCap = EndCapStyle.Butt; // Default start cap style
        _strokeEndCap = EndCapStyle.Butt; // Default end cap style
        _strokeWidth = 1f; // Default stroke width
        _strokeScale = 1f; // Default stroke scale
        _miterLimit = 4; // Default miter limit
        _tess_tol = 0.5f; // Default tessellation tolerance
        _roundingMinDistance = 3; //Default _state.roundingMinDistance
        _scissor = Transform2D.Identity;
        _scissorExtent.X = -1.0f;
        _scissorExtent.Y = -1.0f;
        _brush = new Brush
        {
            Transform = Transform2D.Identity,
            TextureTransform = Transform2D.Identity,
            Texture = null,
            Shader = null,
            Uniforms = null
        };
        _uniformsShared = false;
        _hasDefaultTextureTransform = false;
        _fillColor = Color32.FromArgb(255, 0, 0, 0); // Default fill color (black)
        _fillMode = WindingMode.OddEven; // Default winding mode
        _textEffect = default;
    }
}

/// <summary>
/// A hardware-accelerated 2D vector graphics canvas for drawing shapes, text, and images.
/// Provides an API similar to HTML5 Canvas for creating paths, stroking, filling, and rendering.
/// </summary>
public partial class Canvas
{
    internal class SubPath
    {
        internal List<Float2> Points { get; }

        public SubPath(List<Float2> points)
        {
            Points = points;
        }
    }

    /// <summary>
    /// Gets the list of draw calls accumulated during rendering.
    /// </summary>
    public IReadOnlyList<DrawCall> DrawCalls => _drawCalls;

    /// <summary>
    /// Gets the triangle indices for all accumulated geometry.
    /// </summary>
    public ReadOnlySpan<uint> Indices => _indices.AsReadOnlySpan();

    /// <summary>
    /// Gets the vertices for all accumulated geometry.
    /// </summary>
    public ReadOnlySpan<Vertex> Vertices => _vertices.AsReadOnlySpan();

    /// <summary>
    /// The live vertex backing store. Only the first <see cref="VertexCount"/> entries are valid,
    /// and the array is replaced when the canvas grows. Backends upload straight from this rather
    /// than copying the geometry out every frame.
    /// </summary>
    public Span<Vertex> VertexBuffer => _vertices.AsSpan();

    /// <summary>The number of valid entries in <see cref="VertexBuffer"/>.</summary>
    public int VertexCount => _vertices.Count;

    /// <summary>
    /// The live index backing store. Only the first <see cref="IndexCount"/> entries are valid,
    /// and the array is replaced when the canvas grows.
    /// </summary>
    public Span<uint> IndexBuffer => _indices.AsSpan();

    /// <summary>The number of valid entries in <see cref="IndexBuffer"/>.</summary>
    public int IndexCount => _indices.Count;

    /// <summary>
    /// Gets the current point of the active path, or Zero if no path is active.
    /// </summary>
    public Float2 CurrentPoint => _currentSubPath != null && _currentSubPath.Points.Count > 0 ? CurrentPointInternal : Float2.Zero;

    internal Float2 CurrentPointInternal => _currentSubPath!.Points[_currentSubPath.Points.Count - 1];
    internal ICanvasRenderer _renderer;

    internal bool _isNewDrawCallRequested = false;
    internal DrawCallBuffer _drawCalls = new DrawCallBuffer();
    internal Stack<object> _textureStack = new Stack<object>();

    private int _currentDrawStateHash;
    private bool _drawStateDirty = true;

    // Index of the draw call last confirmed to carry the current state, or -1. Paired with
    // _drawStateDirty this lets the common case merge without hashing or comparing anything.
    private int _verifiedDrawCall = -1;

    // The font atlas texture bound to the dedicated font sampler unit. Persistent canvas state
    // (not per-save/restore) that only changes when the atlas is (re)allocated, so text batches
    // with shapes. Part of the draw-state hash so a change cleanly splits the batch.
    private object? _currentFontAtlas;

    // The text effect the last effect text was drawn with, in framebuffer pixels. Like the atlas it
    // persists, since plain text and shapes ignore it and can keep batching after effect text.
    private TextEffect _currentTextEffect;

    internal GeometryBuffer<uint> _indices = new GeometryBuffer<uint>();
    internal GeometryBuffer<Vertex> _vertices = new GeometryBuffer<Vertex>();

    private readonly List<SubPath> _subPaths = [];

    // Sub paths from finished paths, reused so building a path does not allocate.
    private readonly Stack<SubPath> _freeSubPaths = new Stack<SubPath>();
    private SubPath? _currentSubPath = null;

    // A plain array, so a save or restore is one struct copy and nothing is cleared on the way out.
    private ProwlCanvasState[] _savedStates = new ProwlCanvasState[16];
    private int _savedStateCount;
    private ProwlCanvasState _state;
    private float _globalAlpha;
    private bool _antiAlias = true;

    private TextRenderer _scribeRenderer;

    // Half-pixel offsets (in logical units) for edge-aligned AA.
    private float _pixelWidth = 1.0f;
    private float _pixelHalf = 0.5f;

    private float _framebufferScale = 1.0f;
    private float _width = 0.0f;
    private float _height = 0.0f;

    /// <summary>
    /// Gets the framebuffer scale (physical pixels per logical pixel). All coordinates passed
    /// to the canvas are in logical units; the canvas emits pixel-space vertices by
    /// multiplying them by this factor, and font atlases are rasterized at this density for
    /// crisp HiDPI output.
    /// </summary>
    public float FramebufferScale => _framebufferScale;

    /// <summary>
    /// Gets the canvas width in logical units (framebuffer width / FramebufferScale).
    /// </summary>
    public float Width => _width;

    /// <summary>
    /// Gets the canvas height in logical units (framebuffer height / FramebufferScale).
    /// </summary>
    public float Height => _height;

    /// <summary>
    /// Gets the size of one physical pixel in logical units (= 1 / FramebufferScale).
    /// </summary>
    public float PixelFraction => _pixelWidth;

    /// <summary>
    /// Gets the text renderer for drawing text and accessing font functionality.
    /// </summary>
    public TextRenderer Text => _scribeRenderer;

    /// <summary>
    /// Creates a new Canvas with the specified renderer backend and font settings.
    /// </summary>
    /// <param name="renderer">The renderer backend implementation for drawing.</param>
    /// <param name="fontAtlasSettings">Settings for the font atlas used for text rendering.</param>
    /// <exception cref="ArgumentNullException">Thrown when renderer is null.</exception>
    public Canvas(ICanvasRenderer renderer, FontAtlasSettings fontAtlasSettings)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer), "Renderer cannot be null.");
        _scribeRenderer = new TextRenderer(this, fontAtlasSettings);

        // Bound up front so shapes drawn before the first text already batch with it.
        _currentFontAtlas = _scribeRenderer.FontEngine.Texture;
        UpdatePixelCalculations();
        Clear();
    }

    /// <summary>
    /// Creates a canvas that shares another canvas's text renderer, and with it the glyph atlas, so text
    /// is rasterized once for every canvas. The atlas texture is created through the original canvas's
    /// renderer, so that canvas has to outlive this one.
    /// </summary>
    public Canvas(ICanvasRenderer renderer, TextRenderer sharedText)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer), "Renderer cannot be null.");
        _scribeRenderer = sharedText ?? throw new ArgumentNullException(nameof(sharedText));

        _currentFontAtlas = _scribeRenderer.FontEngine.Texture;
        UpdatePixelCalculations();
        Clear();
    }

    /// <summary>
    /// Begins a new frame.
    /// </summary>
    /// <remarks>
    /// All drawing coordinates are in logical units. The framebuffer scale tells the canvas
    /// how many physical pixels correspond to one logical unit.
    /// </remarks>
    /// <param name="width">Window width in logical units.</param>
    /// <param name="height">Window height in logical units.</param>
    /// <param name="framebufferScale">Ratio of physical pixels to logical pixels (1.0 = standard, 2.0 = Retina/HiDPI).</param>
    public void BeginFrame(float width, float height, float framebufferScale = 1.0f)
    {
        if (framebufferScale <= 0)
            throw new ArgumentOutOfRangeException(nameof(framebufferScale), "Framebuffer scale must be greater than zero.");

        _framebufferScale = framebufferScale;
        _width = width;
        _height = height;

        _scribeRenderer._canvas = this;
        _currentFontAtlas = _scribeRenderer.FontEngine.Texture;
        _currentTextEffect = default;

        UpdatePixelCalculations();
        Clear();
    }

    #region Coordinate Conversion

    /// <summary>
    /// Converts a point from physical pixel coordinates to logical units.
    /// Handy for converting mouse/touch positions supplied by the host.
    /// </summary>
    public Float2 PixelToLogical(Float2 pixelPoint) => pixelPoint / _framebufferScale;

    /// <summary>
    /// Converts a value from physical pixels to logical units.
    /// </summary>
    public float PixelToLogical(float pixelValue) => pixelValue / _framebufferScale;

    /// <summary>
    /// Converts a point from logical units to physical pixel coordinates.
    /// </summary>
    public Float2 LogicalToPixel(Float2 logicalPoint) => logicalPoint * _framebufferScale;

    /// <summary>
    /// Converts a value from logical units to physical pixels.
    /// </summary>
    public float LogicalToPixel(float logicalValue) => logicalValue * _framebufferScale;

    #endregion

    private void UpdatePixelCalculations()
    {
        _pixelWidth = 1.0f / _framebufferScale;
        _pixelHalf = _pixelWidth * 0.5f;
    }

    /// <summary>
    /// Approximate uniform scale (in logical units) of the current transform, taken from the
    /// square root of the linear part's determinant. The hardcoded "Filled" primitives inset/
    /// outset their anti-aliasing fringe in logical space before transforming, so dividing the
    /// half-pixel fringe by this keeps it a constant ~1 physical pixel on screen at any zoom
    /// (matching the polyline/stroke fringe, which is already built in pixel space).
    /// </summary>
    private float FringeHalfLogical()
    {
        if (!_antiAlias)
            return 0f;

        Transform2D t = _state._transform;
        double det = t.A * t.D - t.B * t.C;
        double scale = Math.Sqrt(Math.Abs(det));
        return scale > 1e-6 ? _pixelHalf / (float)scale : _pixelHalf;
    }

    /// <summary>
    /// Clears all accumulated geometry, draw calls, and resets the canvas state.
    /// </summary>
    internal void Clear()
    {
        _drawCalls.Clear();
        _verifiedDrawCall = -1;
        _textureStack.Clear();
        _capture = null;
        _captureStateDepth = -1;

        _indices.Clear();
        _vertices.Clear();

        _savedStateCount = 0;
        _state = new ProwlCanvasState();
        _state.Reset();

        ReleaseSubPaths();
        _currentSubPath = null;

        _globalAlpha = 1f;
        _drawStateDirty = true;
    }


    #region State

    private void InvalidateDrawState() => _drawStateDirty = true;

    private int ComputeDrawStateHash()
    {
        if (!_drawStateDirty)
            return _currentDrawStateHash;

        _currentDrawStateHash = ComputeStateHash(in _state._scissorExtent, in _state._scissor, in _state._brush, _currentFontAtlas, in _currentTextEffect);
        _drawStateDirty = false;
        return _currentDrawStateHash;
    }

    private static int ComputeStateHash(in Float2 scissorExtent, in Transform2D scissor, in Brush brush, object? fontAtlas, in TextEffect textEffect)
    {
        unchecked
        {
            int hash = 17;
            hash = hash * 31 + scissorExtent.GetHashCode();
            hash = hash * 31 + scissor.GetHashCode();
            hash = hash * 31 + brush.ComputeHash();
            hash = hash * 31 + (fontAtlas?.GetHashCode() ?? 0);
            hash = hash * 31 + textEffect.GetHashCode();
            return hash;
        }
    }

    /// <summary>
    /// Saves the current canvas state (transform, stroke, fill, scissor, brush) to a stack.
    /// </summary>
    public void SaveState()
    {
        if (_savedStateCount == _savedStates.Length)
            Array.Resize(ref _savedStates, _savedStateCount * 2);
        _state._uniformsShared = true;
        _savedStates[_savedStateCount++] = _state;
    }

    /// <summary>
    /// Restores the most recently saved canvas state from the stack.
    /// Does nothing if no state has been saved.
    /// </summary>
    public void RestoreState()
    {
        if (_savedStateCount == 0)
            return;
        if (_savedStateCount <= _captureStateDepth)
            _captureBroken = true;
        _state = _savedStates[--_savedStateCount];
        UpdateGradientColors();
        InvalidateDrawState();
    }

    /// <summary>
    /// Resets the canvas state to default values without clearing the state stack.
    /// </summary>
    public void ResetState() { _state.Reset(); _anchorVersion++; InvalidateDrawState(); }

    /// <summary>
    /// Sets the color used for stroking paths.
    /// </summary>
    /// <param name="color">The stroke color.</param>
    public void SetStrokeColor(Color32 color) => _state._strokeColor = color;

    /// <summary>
    /// Sets the joint style used when stroking paths at corners.
    /// </summary>
    /// <param name="joint">The joint style (Bevel, Miter, or Round).</param>
    public void SetStrokeJoint(JointStyle joint) => _state._strokeJoint = joint;

    /// <summary>
    /// Sets the cap style for both start and end of open paths.
    /// </summary>
    /// <param name="cap">The cap style (Butt, Square, Round, or Bevel).</param>
    public void SetStrokeCap(EndCapStyle cap)
    {
        _state._strokeStartCap = cap;
        _state._strokeEndCap = cap;
    }

    /// <summary>
    /// Sets the cap style for the start of open paths.
    /// </summary>
    /// <param name="cap">The cap style (Butt, Square, Round, or Bevel).</param>
    public void SetStrokeStartCap(EndCapStyle cap) => _state._strokeStartCap = cap;

    /// <summary>
    /// Sets the cap style for the end of open paths.
    /// </summary>
    /// <param name="cap">The cap style (Butt, Square, Round, or Bevel).</param>
    public void SetStrokeEndCap(EndCapStyle cap) => _state._strokeEndCap = cap;

    /// <summary>
    /// Sets the width of stroked paths in logical units.
    /// </summary>
    /// <param name="width">The stroke width. Default is 2.</param>
    public void SetStrokeWidth(float width = 2f) => _state._strokeWidth = width;

    /// <summary>
    /// Sets a scale factor applied to stroke width.
    /// </summary>
    /// <param name="scale">The scale factor.</param>
    public void SetStrokeScale(float scale) => _state._strokeScale = scale;


    /// <summary>
    /// Sets the miter limit for mitered joints. When the miter length would exceed this ratio of stroke width, the joint falls back to bevel.
    /// </summary>
    /// <param name="limit">The miter limit ratio. Default is 4.</param>
    public void SetMiterLimit(float limit = 4) => _state._miterLimit = limit;

    /// <summary>
    /// Sets the tessellation tolerance for curve approximation. Lower values produce smoother curves with more triangles.
    /// </summary>
    /// <param name="tolerance">The tessellation tolerance. Default is 0.5.</param>
    public void SetTessellationTolerance(float tolerance = 0.5f) => _state._tess_tol = tolerance;

    /// <summary>
    /// Sets the minimum distance between points when approximating curves and arcs.
    /// </summary>
    /// <param name="distance">The minimum distance in logical units. Default is 3.</param>
    public void SetRoundingMinDistance(float distance = 3) => _state._roundingMinDistance = distance;

    /// <summary>Spacing between generated curve points in local units. The rounding distance is meant on screen, so it shrinks as the current transform scales up.</summary>
    private float CurveSpacing
    {
        get
        {
            ref readonly Transform2D t = ref _state._transform;
            float scale = MathF.Sqrt(MathF.Max(t.A * t.A + t.B * t.B, t.C * t.C + t.D * t.D));
            return _state._roundingMinDistance / (Maths.Clamp(scale, 0.25f, 64f) * _curveDetail);
        }
    }

    /// <summary>Segments for a curve of <paramref name="length"/> local units, capped so a huge curve scaled far up cannot flood the vertex buffer.</summary>
    private int CurveSegments(float length) => (int)Maths.Min(1024f, Maths.Ceiling(length / CurveSpacing));

    /// <summary>
    /// Sets a texture on the current brush. The texture will be applied to all shapes drawn with this brush.
    /// Use SetBrushTextureTransform to control how the texture maps to world coordinates.
    /// </summary>
    /// <param name="texture">The texture to apply, or null to clear the brush texture.</param>
    public void SetBrushTexture(object? texture)
    {
        _state._brush.Type = BrushType.None;
        _state._brush.Texture = texture;
        // Default texture transform: 1 pixel = 1 texel, starting at origin
        if (texture != null && (_state._hasDefaultTextureTransform || _state._brush.TextureTransform == Transform2D.Identity))
        {
            Int2 size = _renderer.GetTextureSize(texture);
            _state._brush.TextureTransform = Transform2D.CreateScale(1.0f / size.X, 1.0f / size.Y);
            _state._hasDefaultTextureTransform = true;
            _anchorVersion++;
        }
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets the texture transform for the current brush. This controls how world coordinates map to texture coordinates.
    /// The transform is applied to world-space coordinates before sampling the texture.
    /// </summary>
    /// <param name="transform">The transformation to apply. Use scale to control texture size, rotation to rotate texture, translation to offset it.</param>
    public void SetBrushTextureTransform(Transform2D transform)
    {
        _state._brush.TextureTransform = _state._transform * transform;
        _state._hasDefaultTextureTransform = false;
        InvalidateDrawState();
    }

    /// <summary>
    /// Clears the brush texture, reverting to solid color or gradient rendering.
    /// </summary>
    public void ClearBrushTexture()
    {
        _state._brush.Type = BrushType.None;
        _state._brush.Texture = null;
        _state._brush.TextureTransform = Transform2D.Identity;
        _state._hasDefaultTextureTransform = false;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets the font atlas texture used by text draws. This is kept as a dedicated canvas-level
    /// state (bound to a separate sampler unit by the backend) rather than the brush texture, so
    /// text and shapes share a draw call and batch together. Text vertices are flagged by their
    /// UV (>= 2) and sample this atlas; shapes sample the brush texture. It only changes when the
    /// atlas is (re)allocated, so it rarely breaks a batch.
    /// </summary>
    /// <summary>
    /// Sets an outline and shadow for text drawn after this, in logical units. It is part of the
    /// saved state, so RestoreState puts back the effect that was there before.
    /// </summary>
    public void SetTextEffect(in TextEffect effect) => _state._textEffect = effect;

    /// <summary>Stops drawing text outlines and shadows.</summary>
    public void ClearTextEffect() => _state._textEffect = default;

    /// <summary>The outline and shadow text is drawn with, in logical units.</summary>
    public TextEffect TextEffect => _state._textEffect;

    /// <summary>How far, in atlas texels, a text outline and shadow can reach past the glyph before neighbours in the atlas would show through. Shaders clamp the effect to it.</summary>
    public float TextEffectReach => Math.Max(0, _scribeRenderer.FontEngine.Padding - 1);

    internal void SetDrawTextEffect(in TextEffect effect)
    {
        if (_currentTextEffect.Equals(effect))
            return;
        _currentTextEffect = effect;
        InvalidateDrawState();
    }

    internal void SetFontAtlas(object? texture)
    {
        if (ReferenceEquals(_currentFontAtlas, texture))
            return;
        _currentFontAtlas = texture;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets a custom shader on the current brush. When a custom shader is set,
    /// the default brush uniforms will NOT be set by the renderer - the user is responsible
    /// for setting all required uniforms via SetShaderUniform() or SetShaderUniforms().
    /// </summary>
    /// <param name="shader">The backend-specific shader object, or null to use the default shader.</param>
    public void SetCustomShader(object? shader)
    {
        _state._brush.Shader = shader;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets a custom uniform value for the current shader.
    /// Supported types: float, int, Float2, Float3, Float4, Float4x4.
    /// </summary>
    /// <param name="name">The uniform name in the shader.</param>
    /// <param name="value">The uniform value.</param>
    public void SetShaderUniform(string name, object value)
    {
        WritableUniforms().Set(name, value);
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets multiple shader uniforms at once.
    /// </summary>
    /// <param name="uniforms">Dictionary of uniform names to values.</param>
    public void SetShaderUniforms(Dictionary<string, object> uniforms)
    {
        ShaderUniforms target = WritableUniforms();
        foreach (KeyValuePair<string, object> kvp in uniforms)
            target.Set(kvp.Key, kvp.Value);
        InvalidateDrawState();
    }

    private ShaderUniforms WritableUniforms()
    {
        ShaderUniforms? current = _state._brush.Uniforms;
        if (current == null || _state._uniformsShared)
        {
            current = current?.Clone() ?? new ShaderUniforms();
            _state._brush.Uniforms = current;
            _state._uniformsShared = false;
        }
        return current;
    }

    /// <summary>
    /// Clears the custom shader and uniforms, reverting to the default shader.
    /// </summary>
    public void ClearCustomShader()
    {
        _state._brush.Shader = null;
        _state._brush.Uniforms = null;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets a linear gradient brush for filling shapes.
    /// </summary>
    /// <param name="x1">The X coordinate of the gradient start point.</param>
    /// <param name="y1">The Y coordinate of the gradient start point.</param>
    /// <param name="x2">The X coordinate of the gradient end point.</param>
    /// <param name="y2">The Y coordinate of the gradient end point.</param>
    /// <param name="color1">The color at the start point.</param>
    /// <param name="color2">The color at the end point.</param>
    public void SetLinearBrush(float x1, float y1, float x2, float y2, Color32 color1, Color32 color2)
    {
        _state._brush.Type = BrushType.Linear;
        SetGradientColors(color1, color2);
        _state._brush.Point1 = new Float2(x1, y1);
        _state._brush.Point2 = new Float2(x2, y2);

        _state._brush.Transform = _state._transform;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets a radial gradient brush for filling shapes.
    /// </summary>
    /// <param name="centerX">The X coordinate of the gradient center.</param>
    /// <param name="centerY">The Y coordinate of the gradient center.</param>
    /// <param name="innerRadius">The radius at which the inner color ends.</param>
    /// <param name="outerRadius">The radius at which the outer color begins.</param>
    /// <param name="innerColor">The color at the center.</param>
    /// <param name="outerColor">The color at the outer edge.</param>
    public void SetRadialBrush(float centerX, float centerY, float innerRadius, float outerRadius, Color32 innerColor, Color32 outerColor)
    {
        _state._brush.Type = BrushType.Radial;
        SetGradientColors(innerColor, outerColor);
        _state._brush.Point1 = new Float2(centerX, centerY);
        _state._brush.Point2 = new Float2(innerRadius, outerRadius); // Store radius

        _state._brush.Transform = _state._transform;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets a box gradient brush for filling shapes with rounded corners and feathered edges.
    /// </summary>
    /// <param name="centerX">The X coordinate of the box center.</param>
    /// <param name="centerY">The Y coordinate of the box center.</param>
    /// <param name="width">The width of the box.</param>
    /// <param name="height">The height of the box.</param>
    /// <param name="radi">The corner radius of the box.</param>
    /// <param name="feather">The feather amount for soft edges.</param>
    /// <param name="innerColor">The color inside the box.</param>
    /// <param name="outerColor">The color outside the box.</param>
    public void SetBoxBrush(float centerX, float centerY, float width, float height, float radi, float feather, Color32 innerColor, Color32 outerColor)
    {
        _state._brush.Type = BrushType.Box;
        SetGradientColors(innerColor, outerColor);
        _state._brush.Point1 = new Float2(centerX, centerY);
        _state._brush.Point2 = new Float2(width / 2, height / 2); // Store half-size
        _state._brush.CornerRadii = radi;
        _state._brush.Feather = feather;

        _state._brush.Transform = _state._transform;
        InvalidateDrawState();
    }

    private void SetGradientColors(Color32 color1, Color32 color2)
    {
        _state._gradientColor1 = color1;
        _state._gradientColor2 = color2;
        UpdateGradientColors();
    }

    private void UpdateGradientColors()
    {
        if (_state._brush.Type == BrushType.None)
            return;

        _state._brush.Color1 = PremultiplyColor(_state._gradientColor1);
        _state._brush.Color2 = PremultiplyColor(_state._gradientColor2);
        InvalidateDrawState();
    }

    /// <summary>
    /// Clears the current brush, reverting to solid color fills.
    /// </summary>
    public void ClearBrush()
    {
        _state._brush.Type = BrushType.None;
        InvalidateDrawState();
    }

    /// <summary>
    /// Enables backdrop blur for subsequent fills. Any shape drawn while this is active is
    /// composited over a blurred copy of the framebuffer behind it, turning the shape into
    /// frosted glass. The shape's own fill (solid, gradient, or texture) is layered on top as a
    /// tint, so use a translucent fill for glass. This is orthogonal to the brush, toggled like
    /// any other draw state, and applies to any fillable shape. Call with 0 (or
    /// <see cref="ClearBackdropBlur"/>) to disable. Backends without support draw fills normally.
    /// </summary>
    /// <param name="radius">The blur radius in pixels. Zero disables backdrop blur.</param>
    public void SetBackdropBlur(float radius)
    {
        _state._brush.BackdropBlur = radius;
        InvalidateDrawState();
    }

    /// <summary>
    /// Disables backdrop blur for subsequent fills.
    /// </summary>
    public void ClearBackdropBlur()
    {
        _state._brush.BackdropBlur = 0f;
        InvalidateDrawState();
    }

    /// <summary>
    /// Sets the color used for filling shapes.
    /// </summary>
    /// <param name="color">The fill color.</param>
    public void SetFillColor(Color32 color) => _state._fillColor = color;


    #region Scissor Methods
    /// <summary>
    /// Sets the scissor rectangle for clipping
    /// </summary>
    public void Scissor(float x, float y, float w, float h)
    {
        w = Maths.Max(0.0f, w);
        h = Maths.Max(0.0f, h);
        // Work in logical space - conversion to pixels happens in TransformPoint
        _state._scissor = _state._transform * Transform2D.CreateTranslation(x + w * 0.5f, y + h * 0.5f);
        _state._scissorExtent.X = (w * 0.5f) * _framebufferScale;
        _state._scissorExtent.Y = (h * 0.5f) * _framebufferScale;
        _anchorVersion++;
        InvalidateDrawState();
    }

    /// <summary>
    /// Intersects the current scissor rectangle with another rectangle
    /// </summary>
    public void IntersectScissor(float x, float y, float w, float h)
    {
        if (_state._scissorExtent.X < 0)
        {
            Scissor(x, y, w, h);
            return;
        }

        Transform2D pxform = _state._scissor;
        // Convert extents from pixel space back to logical space for intersection math
        float ex = _state._scissorExtent.X / _framebufferScale;
        float ey = _state._scissorExtent.Y / _framebufferScale;
        Transform2D invxorm = _state._transform.Inverse();
        pxform = invxorm * pxform;

        float tex = ex * Maths.Abs(pxform.A) + ey * Maths.Abs(pxform.C);
        float tey = ex * Maths.Abs(pxform.B) + ey * Maths.Abs(pxform.D);

        Rect rect = IntersectionOfRects(pxform.E - tex, pxform.F - tey, tex * 2, tey * 2, x, y, w, h);
        Scissor(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y);
    }

    /// <summary>
    /// Calculates the intersection of two rectangles
    /// </summary>
    private static Rect IntersectionOfRects(float ax, float ay, float aw, float ah, float bx, float by, float bw, float bh)
    {
        float minx = Maths.Max(ax, bx);
        float miny = Maths.Max(ay, by);
        float maxx = Maths.Min(ax + aw, bx + bw);
        float maxy = Maths.Min(ay + ah, by + bh);

        // Rect constructor takes (minX, minY, maxX, maxY), not (x, y, w, h)
        // Clamp so min <= max
        return new Rect(minx, miny, Maths.Max(minx, maxx), Maths.Max(miny, maxy));
    }

    /// <summary>
    /// Returns the current clip region as an axis-aligned rectangle in the active transform's
    /// local space (the same space drawing coordinates are given in). When no scissor is set the
    /// whole viewport is used. Returns false only when there is nothing to clip against (unset
    /// viewport), meaning callers should not cull. Consumers such as Paper use this to skip
    /// elements that fall entirely outside the clip.
    /// </summary>
    public bool GetCurrentClipRect(out Rect rect)
    {
        rect = default;
        Transform2D inv = _state._transform.Inverse();

        if (_state._scissorExtent.X < 0)
        {
            // No scissor: the clip is the whole viewport. Map its screen corners into local space.
            if (_width <= 0 || _height <= 0)
                return false;
            rect = LocalBounds(inv, 0, 0, _width, _height);
            return true;
        }

        // The scissor is an axis-aligned box in the space it was set in; bring it into the current
        // local space and take its extents (mirrors the IntersectScissor math above).
        Transform2D pxform = inv * _state._scissor;
        float ex = _state._scissorExtent.X / _framebufferScale;
        float ey = _state._scissorExtent.Y / _framebufferScale;
        float tex = ex * Maths.Abs(pxform.A) + ey * Maths.Abs(pxform.C);
        float tey = ex * Maths.Abs(pxform.B) + ey * Maths.Abs(pxform.D);
        rect = new Rect(pxform.E - tex, pxform.F - tey, pxform.E + tex, pxform.F + tey);
        return true;
    }

    // Axis-aligned bounds of a screen-space rectangle mapped through 'inv' into local space.
    private static Rect LocalBounds(Transform2D inv, float minX, float minY, float maxX, float maxY)
    {
        Float2 p0 = inv.TransformPoint(new Float2(minX, minY));
        Float2 p1 = inv.TransformPoint(new Float2(maxX, minY));
        Float2 p2 = inv.TransformPoint(new Float2(maxX, maxY));
        Float2 p3 = inv.TransformPoint(new Float2(minX, maxY));
        float lx = Maths.Min(Maths.Min(p0.X, p1.X), Maths.Min(p2.X, p3.X));
        float ly = Maths.Min(Maths.Min(p0.Y, p1.Y), Maths.Min(p2.Y, p3.Y));
        float hx = Maths.Max(Maths.Max(p0.X, p1.X), Maths.Max(p2.X, p3.X));
        float hy = Maths.Max(Maths.Max(p0.Y, p1.Y), Maths.Max(p2.Y, p3.Y));
        return new Rect(lx, ly, hx, hy);
    }

    /// <summary>
    /// Resets the scissor rectangle
    /// </summary>
    public void ResetScissor()
    {
        _state._scissor = Transform2D.Identity;
        _state._scissorExtent.X = -1.0f;
        _state._scissorExtent.Y = -1.0f;
        _anchorVersion++;
        InvalidateDrawState();
    }
    #endregion

    /// <summary>
    /// Sets the global alpha (transparency) applied to all subsequent drawing operations.
    /// </summary>
    /// <param name="alpha">The alpha value from 0 (fully transparent) to 1 (fully opaque).</param>
    public void SetGlobalAlpha(float alpha)
    {
        if (_globalAlpha == alpha)
            return;

        _globalAlpha = alpha;
        UpdateGradientColors();
    }

    /// <summary>The alpha currently multiplied into everything drawn.</summary>
    public float GlobalAlpha => _globalAlpha;

    /// <summary>
    /// Enables or disables anti-aliasing for all vector geometry (fills, strokes, rounded rects,
    /// circles and arcs). When disabled the one-pixel AA fringe is collapsed, giving hard,
    /// pixel-crisp edges. Persists until changed; it is not reset per frame. Text uses an SDF
    /// atlas and is unaffected by this setting.
    /// </summary>
    public void SetAntiAlias(bool enabled) => _antiAlias = enabled;

    /// <summary>Whether vector anti-aliasing is currently enabled (default true).</summary>
    public bool AntiAlias => _antiAlias;

    private float _curveDetail = 1f;

    /// <summary>
    /// How finely curves, arcs and round joins are cut into segments, over the state's tessellation tolerance and
    /// rounding distance. 1 suits a canvas seen at its own size, higher for one drawn larger, as on a canvas placed in a
    /// scene and seen up close. Persists until changed; it is not reset per frame.
    /// </summary>
    public float CurveDetail
    {
        get => _curveDetail;
        set => _curveDetail = Maths.Clamp(value, 0.05f, 64f);
    }

    #endregion

    #region Transformation

    /// <summary>
    /// Multiplies the current transformation matrix by the specified transform.
    /// </summary>
    /// <param name="t">The transformation to apply.</param>
    public void TransformBy(Transform2D t) => _state.SetTransform(_state._transform * t);

    /// <summary>
    /// Resets the current transformation to the identity matrix.
    /// </summary>
    public void ResetTransform() { _state.SetTransform(Transform2D.Identity); _anchorVersion++; }

    /// <summary>
    /// Sets the current transformation matrix directly.
    /// </summary>
    /// <param name="xform">The transformation matrix to set.</param>
    public void CurrentTransform(Transform2D xform) { _state.SetTransform(xform); _anchorVersion++; }

    /// <summary>
    /// Transforms a point from logical units to pixel coordinates, applying the current transformation.
    /// </summary>
    /// <param name="unitPoint">The point in logical units.</param>
    /// <returns>The transformed point in pixel coordinates.</returns>
    public Float2 TransformPoint(in Float2 unitPoint)
    {
        // Cheap path when there's no rotation/scale/skew (the common UI case): the affine reduces
        // to a translate, so skip the full matrix evaluation. The flag is cached on the state, so
        // this is a single read rather than a per-point IsIdentityOrTranslation check.
        if (_state._transformIsTranslationOnly)
            return new Float2((unitPoint.X + _state._transform.E) * _framebufferScale, (unitPoint.Y + _state._transform.F) * _framebufferScale);

        // Apply transform in logical space, then convert to pixels
        Float2 transformedUnitPoint = _state._transform.TransformPoint(unitPoint);
        return transformedUnitPoint * _framebufferScale;
    }

    /// <summary>
    /// Gets the current transformation matrix.
    /// </summary>
    /// <returns>The current transformation matrix.</returns>
    public Transform2D GetTransform() => _state._transform;

    #endregion

    #region Draw Calls

    /// <summary>
    /// Ensure that future commands are not batched as part of any existing draw call.
    /// </summary>
    public void RequestNewDrawCall()
    {
        _isNewDrawCallRequested = true;
        _newDrawCallRequests++;
    }

    /// <summary>
    /// Adds a vertex to the vertex buffer, applying global alpha and premultiplied alpha.
    /// </summary>
    /// <param name="vertex">The vertex to add.</param>
    public void AddVertex(Vertex vertex)
    {
        _vertices.Add(Premultiply(vertex, _globalAlpha));
    }

    /// <summary>
    /// Adds a batch of vertices at once, applying global alpha and premultiplied alpha to each.
    /// Reserves the buffer once so large meshes (strokes, glyph runs) don't grow it repeatedly.
    /// </summary>
    public void AddVertices(List<Vertex> verts)
    {
        float globalAlpha = _globalAlpha;
        _vertices.Reserve(verts.Count);
        for (int i = 0; i < verts.Count; i++)
            _vertices.Add(Premultiply(verts[i], globalAlpha));
    }

    private static Vertex Premultiply(Vertex vertex, float globalAlpha)
    {
        if (globalAlpha != 1.0f)
            vertex.A = (byte)(vertex.A * globalAlpha);

        if (vertex.A != 255)
        {
            float alpha = vertex.A / 255f;
            vertex.R = (byte)(vertex.R * alpha);
            vertex.G = (byte)(vertex.G * alpha);
            vertex.B = (byte)(vertex.B * alpha);
        }

        return vertex;
    }

    // Premultiplies one colour (folding in global alpha) so a uniform-colour mesh can be
    // premultiplied once up front instead of per vertex.
    private Color32 PremultiplyColor(Color32 c)
    {
        int a = _globalAlpha != 1.0f ? (int)(c.A * _globalAlpha) : c.A;
        if (a >= 255)
            return new Color32(c.R, c.G, c.B, (byte)a);
        float alpha = a / 255f;
        return new Color32((byte)(c.R * alpha), (byte)(c.G * alpha), (byte)(c.B * alpha), (byte)a);
    }

    // Appends already-premultiplied vertices (a uniform-colour stroke mesh) in bulk, skipping the
    // per-vertex premultiply that AddVertices performs.
    private void AddVerticesRaw(List<Vertex> verts)
    {
        _vertices.AddRange(verts);
    }

    /// <summary>
    /// Adds a triangle using the last three vertices added to the vertex buffer.
    /// </summary>
    public void AddTriangle() => AddTriangle(_vertices._count - 3, _vertices._count - 2, _vertices._count - 1);

    /// <summary>
    /// Adds a triangle with the specified vertex indices.
    /// </summary>
    /// <param name="v1">Index of the first vertex.</param>
    /// <param name="v2">Index of the second vertex.</param>
    /// <param name="v3">Index of the third vertex.</param>
    public void AddTriangle(int v1, int v2, int v3) => AddTriangle((uint)v1, (uint)v2, (uint)v3);

    /// <summary>
    /// Adds a triangle with the specified vertex indices.
    /// </summary>
    /// <param name="v1">Index of the first vertex.</param>
    /// <param name="v2">Index of the second vertex.</param>
    /// <param name="v3">Index of the third vertex.</param>
    public void AddTriangle(uint v1, uint v2, uint v3)
    {
        // Add the triangle indices to the list
        _indices.Add(v1);
        _indices.Add(v2);
        _indices.Add(v3);

        AddTriangleCount(1);
    }

    /// <summary>
    /// Appends a batch of triangle indices in one go, updating the draw call once for the whole
    /// batch. Pair with <see cref="AddVertices"/> so external mesh producers (glyph runs, custom
    /// geometry) batch into a single draw-state check instead of one per triangle.
    /// The index count must be a multiple of three.
    /// </summary>
    public void AddTriangles(List<uint> indices)
    {
        if (indices.Count == 0)
            return;

        _indices.Reserve(indices.Count);
        for (int i = 0; i < indices.Count; i++)
            _indices.Add(indices[i]);

        AddTriangleCount(indices.Count / 3);
    }

    internal void AddTriangleCount(int count)
    {
        // Fast path: the state has not been touched since it was last verified against the draw
        // call still on the end of the list, so nothing can have changed and no hash or field
        // comparison is needed. This is what the overwhelming majority of shapes hit.
        if (!_drawStateDirty && !_isNewDrawCallRequested && _verifiedDrawCall == _drawCalls.Count - 1)
        {
            _drawCalls[_verifiedDrawCall].ElementCount += count * 3;
            return;
        }

        int currentHash = ComputeDrawStateHash();

        if (_drawCalls.Count == 0)
            _drawCalls.Add();

        ref DrawCall lastDrawCall = ref _drawCalls.Last;

        // The hash is the cheap rejection; the field comparison is what makes the merge correct.
        // On a collision the old code would silently fold two different brushes into one batch.
        bool isDrawStateSame = lastDrawCall._stateHash == currentHash
                            && lastDrawCall.MatchesState(in _state, _currentFontAtlas, in _currentTextEffect);

        if (!isDrawStateSame || _isNewDrawCallRequested)
        {
            // If draw state has changed and the last draw call has already been used, add a new draw call
            if (lastDrawCall.ElementCount != 0)
                lastDrawCall = ref _drawCalls.Add();

            lastDrawCall._scissor = _state._scissor;
            lastDrawCall._scissorExtent = _state._scissorExtent;
            lastDrawCall.Brush = _state._brush;
            lastDrawCall._fontAtlas = _currentFontAtlas;
            lastDrawCall._textEffect = _currentTextEffect;

            // Invert once here rather than on every backend property read.
            lastDrawCall._scissorInverse = _state._scissor.Inverse();
            lastDrawCall._brushInverse = _state._brush.Transform.Inverse();
            lastDrawCall._textureInverse = _state._brush.TextureTransform.Inverse();
            // Clone uniforms to avoid reference sharing between draw calls
            if (lastDrawCall.Brush.Uniforms != null)
                lastDrawCall.Brush.Uniforms = lastDrawCall.Brush.Uniforms.Clone();
            lastDrawCall._stateHash = currentHash;

            _isNewDrawCallRequested = false;
        }

        lastDrawCall.ElementCount += count * 3;

        // This draw call now provably carries the current state, so the fast path above can take
        // over until something invalidates it.
        _verifiedDrawCall = _drawCalls.Count - 1;
    }

    /// <summary>
    /// Renders all accumulated draw calls using the renderer backend.
    /// Call this at the end of each frame after all drawing operations are complete.
    /// </summary>
    public void Render()
    {
        _renderer.RenderCalls(this, _drawCalls);
        _scribeRenderer.ReleaseRetiredTextures();
    }

    #endregion

    #region Path

    /// <summary>
    /// Begins a new path by emptying the list of sub-paths. Call this method when you want to create a new path.
    /// </summary>
    /// <remarks>
    /// When you call <see cref="BeginPath"/>, all previous paths are cleared and a new path is started.
    /// </remarks>
    public void BeginPath()
    {
        ReleaseSubPaths();
        _currentSubPath = null;
    }

    private void ReleaseSubPaths()
    {
        for (int i = 0; i < _subPaths.Count; i++)
        {
            _subPaths[i].Points.Clear();
            _freeSubPaths.Push(_subPaths[i]);
        }
        _subPaths.Clear();
    }

    /// <summary>
    /// Moves the current position to the specified point without drawing a line.
    /// </summary>
    /// <param name="x">The x-coordinate of the point to move to.</param>
    /// <param name="y">The y-coordinate of the point to move to.</param>
    /// <remarks>
    /// This method moves the "pen" to the specified point without drawing anything.
    /// It begins a new sub-path if one doesn't already exist. Subsequent calls to
    /// <see cref="LineTo"/> will draw lines from this position.
    /// </remarks>
    public void MoveTo(float x, float y)
    {
        _currentSubPath = _freeSubPaths.Count > 0 ? _freeSubPaths.Pop() : new SubPath([]);
        _currentSubPath.Points.Add(new Float2(x, y));
        _subPaths.Add(_currentSubPath);
    }

    /// <summary>
    /// Draws a line from the current position to the specified point.
    /// </summary>
    /// <param name="x">The x-coordinate of the ending point.</param>
    /// <param name="y">The y-coordinate of the ending point.</param>
    /// <remarks>
    /// This method draws a straight line from the current position to the specified position.
    /// After the line is drawn, the current position is updated to the ending point.
    /// If no position has been set previously, this method act as <see cref="MoveTo"/> with the specified coordinates.
    /// </remarks>
    public void LineTo(float x, float y)
    {
        if (_currentSubPath == null)
        {
            // HTML Canvas spec: If no current point exists, it's equivalent to a moveTo(x, y)
            MoveTo(x, y);
        }
        else
        {
            _currentSubPath.Points.Add(new Float2(x, y));
        }
    }

    /// <summary>
    /// Closes the current path by drawing a straight line from the current position to the starting point.
    /// </summary>
    /// <remarks>
    /// This method attempts to draw a line from the current position to the first point in the current path.
    /// If the path contains fewer than two points, no action is taken.
    /// After closing the path, the current position is updated to the starting point of the path.
    /// </remarks>
    public void ClosePath()
    {
        if (_currentSubPath != null && _currentSubPath.Points.Count >= 2)
        {
            // Move to the first point of the current subpath to start a new one
            Float2 firstPoint = _currentSubPath.Points[0];
            //MoveTo(firstPoint.X, firstPoint.Y);
            LineTo(firstPoint.X, firstPoint.Y);
        }
    }

    /// <summary>
    /// Sets the solidity order for the currently active path.
    /// </summary>
    public void SetSolidity(WindingMode solidity) => _state._fillMode = solidity;

    /// <summary>
    /// Adds an arc to the current path.
    /// </summary>
    /// <param name="x">The x-coordinate of the center of the arc.</param>
    /// <param name="y">The y-coordinate of the center of the arc.</param>
    /// <param name="radius">The radius of the arc.</param>
    /// <param name="startAngle">The starting angle of the arc, in radians.</param>
    /// <param name="endAngle">The ending angle of the arc, in radians.</param>
    /// <param name="counterclockwise">If true, draws the arc counter-clockwise; otherwise, draws it clockwise.</param>
    /// <remarks>
    /// This method adds an arc to the current path, centered at the specified position with the given radius.
    /// The arc starts at startAngle and ends at endAngle, measured in radians.
    /// By default, the arc is drawn clockwise, but can be drawn counter-clockwise by setting the counterclockwise parameter to true.
    /// If no path has been started, this method will first move to the starting point of the arc.
    /// </remarks>
    public void Arc(float x, float y, float radius, float startAngle, float endAngle, bool counterclockwise = false)
    {
        Float2 center = new Float2(x, y);

        if (counterclockwise && startAngle < endAngle)
        {
            startAngle += Maths.PI * 2;
        }
        else if (!counterclockwise && startAngle > endAngle)
        {
            endAngle += Maths.PI * 2;
        }

        // Calculate number of segments based on the length actually swept
        float distance = radius * Maths.Abs(endAngle - startAngle);
        int segments = Maths.Max(1, CurveSegments(distance));

        float step = counterclockwise ?
            (startAngle - endAngle) / segments :
            (endAngle - startAngle) / segments;

        float startX = x + Maths.Cos(startAngle) * radius;
        float startY = y + Maths.Sin(startAngle) * radius;
        LineTo(startX, startY);

        // Add arc points
        for (int i = 1; i <= segments; i++)
        {
            float angle = counterclockwise ?
                startAngle - i * step :
                startAngle + i * step;

            float pointX = x + Maths.Cos(angle) * radius;
            float pointY = y + Maths.Sin(angle) * radius;

            LineTo(pointX, pointY);
        }
    }

    /// <summary>
    /// Adds an arc to the path with the specified control points and radius.
    /// </summary>
    /// <param name="x1">The x-coordinate of the first control point.</param>
    /// <param name="y1">The y-coordinate of the first control point.</param>
    /// <param name="x2">The x-coordinate of the second control point.</param>
    /// <param name="y2">The y-coordinate of the second control point.</param>
    /// <param name="radius">The radius of the arc.</param>
    /// <remarks>
    /// This method creates an arc that is tangent to both the line from the current position to (x1,y1)
    /// and the line from (x1,y1) to (x2,y2) with the specified radius.
    /// If the path has not been started, this method will move to the position (x1,y1).
    /// </remarks>
    public void ArcTo(float x1, float y1, float x2, float y2, float radius)
    {
        if (_currentSubPath == null)
        {
            MoveTo(x1, y1);
            return;
        }

        Float2 p0 = CurrentPointInternal;
        Float2 p1 = new Float2(x1, y1);
        Float2 p2 = new Float2(x2, y2);

        // Calculate direction vectors
        Float2 v1 = p0 - p1;
        Float2 v2 = p2 - p1;

        // Normalize vectors
        float len1 = Maths.Sqrt(v1.X * v1.X + v1.Y * v1.Y);
        float len2 = Maths.Sqrt(v2.X * v2.X + v2.Y * v2.Y);

        if (len1 < 0.0001 || len2 < 0.0001)
        {
            LineTo(x1, y1);
            return;
        }

        v1 /= len1;
        v2 /= len2;

        // Calculate angle and tangent points
        float angle = Maths.Acos(v1.X * v2.X + v1.Y * v2.Y);
        float tan = radius * Maths.Tan(angle / 2);

        if (float.IsNaN(tan) || tan < 0.0001)
        {
            LineTo(x1, y1);
            return;
        }

        // Calculate tangent points
        Float2 t1 = p1 + v1 * tan;
        Float2 t2 = p1 + v2 * tan;

        // Draw line to first tangent point
        LineTo(t1.X, t1.Y);

        // Calculate arc center and angles
        float d = radius / Maths.Sin(angle / 2);
        Float2 middle = (v1 + v2);
        middle /= Maths.Sqrt(middle.X * middle.X + middle.Y * middle.Y);
        Float2 center = p1 + middle * d;

        // Calculate angles for the arc
        Float2 a1 = t1 - center;
        Float2 a2 = t2 - center;
        float startAngle = Maths.Atan2(a1.Y, a1.X);
        float endAngle = Maths.Atan2(a2.Y, a2.X);

        // Draw the arc
        Arc(center.X, center.Y, radius, startAngle, endAngle, (v1.X * v2.Y - v1.Y * v2.X) < 0);
    }

    /// <summary>
    /// Adds an elliptical arc to the path with the specified control points and radius.
    /// </summary>
    /// <param name="rx">The x-axis radius of the ellipse.</param>
    /// <param name="ry">The y-axis radius of the ellipse.</param>
    /// <param name="xAxisRotationDegrees">The rotation of the ellipse around its x axis in degrees.</param>
    /// <param name="largeArcFlag">If largeArcFlag is '1', then one of the two larger arc sweeps will be chosen; otherwise, if largeArcFlag is '0', one of the smaller arc sweeps will be chosen.</param>
    /// <param name="sweepFlag">If sweepFlag is '1', then the arc will be drawn in a "positive-angle" direction. A value of 0 causes the arc to be drawn in a "negative-angle" direction</param>
    /// <param name="x_end">The x-coordinate of the endpoint.</param>
    /// <param name="y_end">The y-coordinate of the endpoint.</param>
    /// <remarks>
    /// This method creates an elliptical arc with radii (rx,ry) from current point to (x_end,y_end)
    /// If no current position exists, this method will move to the end point without drawing an arc.
    /// </remarks>
    public void EllipticalArcTo(float rx, float ry, float xAxisRotationDegrees, bool largeArcFlag, bool sweepFlag, float x_end, float y_end)
    {
        if (_currentSubPath == null)
        {
            MoveTo(x_end, y_end);
            return;
        }

        float x = CurrentPointInternal.X;
        float y = CurrentPointInternal.Y;

        // Ensure radii are positive
        float rx_abs = Maths.Abs(rx);
        float ry_abs = Maths.Abs(ry);

        // If rx or ry is zero, or if start and end points are the same, treat as a line segment (or do nothing if start=end)
        if (rx_abs == 0 || ry_abs == 0)
        {
            LineTo(x_end, y_end);
            return;
        }

        if (x == x_end && y == y_end)
        {
            // No arc to draw, points are identical
            return;
        }

        float phi = xAxisRotationDegrees * (Maths.PI / 180.0f); // Convert degrees to radians
        float cosPhi = Maths.Cos(phi);
        float sinPhi = Maths.Sin(phi);

        // Step 1: Compute (x1', y1') - coordinates of p1 transformed relative to p_end
        float dx_half = (x - x_end) / 2.0f;
        float dy_half = (y - y_end) / 2.0f;

        float x1_prime = cosPhi * dx_half + sinPhi * dy_half;
        float y1_prime = -sinPhi * dx_half + cosPhi * dy_half;

        // Step 2: Ensure radii are large enough
        float rx_sq = rx_abs * rx_abs;
        float ry_sq = ry_abs * ry_abs;
        float x1_prime_sq = x1_prime * x1_prime;
        float y1_prime_sq = y1_prime * y1_prime;

        float radii_check = (x1_prime_sq / rx_sq) + (y1_prime_sq / ry_sq);
        if (radii_check > 1.0)
        {
            float scaleFactor = Maths.Sqrt(radii_check);
            rx_abs *= scaleFactor;
            ry_abs *= scaleFactor;
            rx_sq = rx_abs * rx_abs; // Update squared radii
            ry_sq = ry_abs * ry_abs;
        }

        // Step 3: Compute (cx', cy') - center of ellipse in transformed (prime) coordinates
        float term_numerator = (rx_sq * ry_sq) - (rx_sq * y1_prime_sq) - (ry_sq * x1_prime_sq);
        float term_denominator = (rx_sq * y1_prime_sq) + (ry_sq * x1_prime_sq);

        float term_sqrt_arg = 0;
        if (term_denominator != 0) // Avoid division by zero
            term_sqrt_arg = term_numerator / term_denominator;

        term_sqrt_arg = Maths.Max(0, term_sqrt_arg); // Clamp to avoid issues with floating point inaccuracies

        float sign_coef = (largeArcFlag == sweepFlag) ? -1.0f : 1.0f;
        float coef = sign_coef * Maths.Sqrt(term_sqrt_arg);

        float cx_prime = coef * ((rx_abs * y1_prime) / ry_abs);
        float cy_prime = coef * -((ry_abs * x1_prime) / rx_abs);

        // Step 4: Compute (cx, cy) - center of ellipse in original coordinates
        float x_mid = (x + x_end) / 2.0f;
        float y_mid = (y + y_end) / 2.0f;

        float cx = cosPhi * cx_prime - sinPhi * cy_prime + x_mid;
        float cy = sinPhi * cx_prime + cosPhi * cy_prime + y_mid;

        // Step 5: Compute startAngle (theta1) and extentAngle (deltaTheta)
        float vec_start_x = (x1_prime - cx_prime) / rx_abs;
        float vec_start_y = (y1_prime - cy_prime) / ry_abs;
        float vec_end_x = (-x1_prime - cx_prime) / rx_abs;
        float vec_end_y = (-y1_prime - cy_prime) / ry_abs;

        float theta1 = CalculateVectorAngle(1, 0, vec_start_x, vec_start_y);
        float deltaTheta = CalculateVectorAngle(vec_start_x, vec_start_y, vec_end_x, vec_end_y);

        if (!sweepFlag && deltaTheta > 0)
        {
            deltaTheta -= 2 * Maths.PI;
        }
        else if (sweepFlag && deltaTheta < 0)
        {
            deltaTheta += 2 * Maths.PI;
        }

        // Step 6: Draw the arc using line segments
        float estimatedArcLength = Maths.Abs(deltaTheta) * (rx_abs + ry_abs) / 2.0f;
        int segments = Maths.Max(1, CurveSegments(estimatedArcLength));
        if (Maths.Abs(deltaTheta) > 1e-9 && segments == 0) segments = 1; // Ensure at least one segment for tiny arcs

        for (int i = 1; i <= segments; i++)
        {
            float t = (float)i / segments;
            float angle = theta1 + deltaTheta * t;

            float cosAngle = Maths.Cos(angle);
            float sinAngle = Maths.Sin(angle);

            float ellipse_pt_x_prime = rx_abs * cosAngle;
            float ellipse_pt_y_prime = ry_abs * sinAngle;

            float final_x = cosPhi * ellipse_pt_x_prime - sinPhi * ellipse_pt_y_prime + cx;
            float final_y = sinPhi * ellipse_pt_x_prime + cosPhi * ellipse_pt_y_prime + cy;

            if (i == segments)
            {
                LineTo(x_end, y_end); // Ensure final point is exact
            }
            else
            {
                LineTo(final_x, final_y);
            }
        }
    }

    /// <summary>
    /// Adds a cubic Bézier curve to the path from the current position to the specified end point.
    /// </summary>
    /// <param name="cp1x">The x-coordinate of the first control point.</param>
    /// <param name="cp1y">The y-coordinate of the first control point.</param>
    /// <param name="cp2x">The x-coordinate of the second control point.</param>
    /// <param name="cp2y">The y-coordinate of the second control point.</param>
    /// <param name="x">The x-coordinate of the end point.</param>
    /// <param name="y">The y-coordinate of the end point.</param>
    /// <remarks>
    /// This method adds a cubic Bézier curve to the current path, using the specified control points.
    /// The curve starts at the current position and ends at (x,y).
    /// If no current position exists, this method will move to the end point without drawing a curve.
    /// </remarks>
    public void BezierCurveTo(float cp1x, float cp1y, float cp2x, float cp2y, float x, float y)
    {
        if (_currentSubPath == null)
        {
            MoveTo(x, y);
            return;
        }

        //Float2 p1 = _currentSubPath!.Points[^1];
        Float2 p1 = CurrentPointInternal;
        Float2 p2 = new Float2(cp1x, cp1y);
        Float2 p3 = new Float2(cp2x, cp2y);
        Float2 p4 = new Float2(x, y);

        PathBezierToCasteljau(p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y, p4.X, p4.Y, _state._tess_tol / _curveDetail, 0);
    }

    private void PathBezierToCasteljau(float x1, float y1, float x2, float y2, float x3, float y3, float x4, float y4, float tess_tol, int level)
    {
        float dx = x4 - x1;
        float dy = y4 - y1;
        float d2 = (x2 - x4) * dy - (y2 - y4) * dx;
        float d3 = (x3 - x4) * dy - (y3 - y4) * dx;

        d2 = d2 >= 0 ? d2 : -d2;
        d3 = d3 >= 0 ? d3 : -d3;
        if ((d2 + d3) * (d2 + d3) < tess_tol * (dx * dx + dy * dy))
        {
            _currentSubPath!.Points.Add(new Float2(x4, y4));
        }
        else if (level < 10)
        {
            float x12 = (x1 + x2) * 0.5f, y12 = (y1 + y2) * 0.5f;
            float x23 = (x2 + x3) * 0.5f, y23 = (y2 + y3) * 0.5f;
            float x34 = (x3 + x4) * 0.5f, y34 = (y3 + y4) * 0.5f;
            float x123 = (x12 + x23) * 0.5f, y123 = (y12 + y23) * 0.5f;
            float x234 = (x23 + x34) * 0.5f, y234 = (y23 + y34) * 0.5f;
            float x1234 = (x123 + x234) * 0.5f, y1234 = (y123 + y234) * 0.5f;

            PathBezierToCasteljau(x1, y1, x12, y12, x123, y123, x1234, y1234, tess_tol, level + 1);
            PathBezierToCasteljau(x1234, y1234, x234, y234, x34, y34, x4, y4, tess_tol, level + 1);
        }
    }

    /// <summary>
    /// Adds a quadratic Bézier curve to the path from the current position to the specified end point.
    /// </summary>
    /// <param name="cpx">The x-coordinate of the control point.</param>
    /// <param name="cpy">The y-coordinate of the control point.</param>
    /// <param name="x">The x-coordinate of the end point.</param>
    /// <param name="y">The y-coordinate of the end point.</param>
    /// <remarks>
    /// This method adds a quadratic Bézier curve to the current path, using the specified control point.
    /// The curve starts at the current position and ends at (x,y).
    /// If no current position exists, this method will move to the end point without drawing a curve.
    /// Internally, this method converts the quadratic Bézier curve to a cubic Bézier curve.
    /// </remarks>
    public void QuadraticCurveTo(float cpx, float cpy, float x, float y)
    {
        if (_currentSubPath == null)
        {
            MoveTo(x, y);
            return;
        }

        Float2 p1 = CurrentPointInternal;
        Float2 p2 = new Float2(cpx, cpy);
        Float2 p3 = new Float2(x, y);

        // Convert quadratic curve to cubic bezier
        float cp1x = p1.X + 2.0f / 3.0f * (p2.X - p1.X);
        float cp1y = p1.Y + 2.0f / 3.0f * (p2.Y - p1.Y);
        float cp2x = p3.X + 2.0f / 3.0f * (p2.X - p3.X);
        float cp2y = p3.Y + 2.0f / 3.0f * (p2.Y - p3.Y);

        BezierCurveTo(cp1x, cp1y, cp2x, cp2y, x, y);
    }

    #endregion

    /// <summary>
    /// Fills the current path using the current fill color.
    /// Uses a simple fan-based fill algorithm suitable for convex shapes.
    /// </summary>
    public void Fill()
    {
        if (_subPaths.Count == 0)
            return;

        // Fill all sub-paths individually
        foreach (SubPath subPath in _subPaths)
            FillSubPath(subPath);
    }

    /// <summary>
    /// Fills complex paths with anti-aliasing using tessellation.
    /// Combines FillComplex with an outline stroke for smooth edges.
    /// </summary>
    public void FillComplexAA()
    {
        FillComplex();

        if (!_antiAlias)
            return;

        // Stroke with same color as Fill
        SaveState();
        SetStrokeColor(_state._fillColor);
        SetStrokeWidth(1);
        SetStrokeScale(1f);
        SetStrokeJoint(JointStyle.Bevel);
        SetStrokeCap(EndCapStyle.Butt);

        Stroke();

        RestoreState();
    }

    // Scratch Buffers for FillComplex
    private readonly ScratchBuffer<Float2> _fillPoints = new();
    private readonly ScratchBuffer<ContourVertex> _fillContours = new();
    private readonly Tess _tess = new Tess() { UsePooling = true };

    /// <summary>
    /// Fills complex or self-intersecting paths using LibTess tessellation.
    /// Supports both OddEven and NonZero winding rules.
    /// </summary>
    public void FillComplex()
    {
        if (_subPaths.Count == 0)
            return;

        _tessellations++;
        var tess = _tess;
    
        foreach (SubPath path in _subPaths)
        {
            var points = _fillPoints.GetSpanFrom(path.Points);
            var contours = _fillContours.GetSpan(points.Length);

            for (int i = 0; i < points.Length; i++)
            {
                // True pixel-space positions: geometric-fringe AA centres coverage on the real
                // edge, so no half-pixel grid nudge is needed (and it would offset the fill
                // relative to strokes and convex fills, which use true positions too).
                var v = TransformPoint(points[i]);
                contours[i] = new ContourVertex() { Position = new Vec3() { X = v.X, Y = v.Y } };
            }

            tess.AddContour(contours, ContourOrientation.Original);
        }
        tess.Tessellate(_state._fillMode == WindingMode.OddEven ? WindingRule.EvenOdd : WindingRule.NonZero, ElementType.Polygons, 3);

        var indices = tess.Elements;
        var vertices = tess.Vertices;

        // Create vertices and triangles
        uint startVertexIndex = (uint)_vertices._count;
        _vertices.Reserve(vertices.Length);
        _indices.Reserve(indices.Length);
        for (int i = 0; i < vertices.Length; i++)
        {
            ContourVertex vertex = vertices[i];
            Float2 pos = new Float2(vertex.Position.X, vertex.Position.Y);
            // uv.x = 1 -> full coverage. FillComplex itself has no fringe; FillComplexAA adds a
            // fringed outline via Stroke().
            AddVertex(new Vertex(pos, new Float2(1f, 1f), _state._fillColor));
        }
        // Create triangles
        for (int i = 0; i < indices.Length; i += 3)
        {
            uint v1 = (uint)(startVertexIndex + indices[i]);
            uint v2 = (uint)(startVertexIndex + indices[i + 1]);
            uint v3 = (uint)(startVertexIndex + indices[i + 2]);
            AddTriangle(v1, v3, v2);
        }
    }


    private void FillSubPath(SubPath subPath)
    {
        if (subPath.Points.Count < 3)
            return;

        var fillRing = _fillRing.GetSpan(subPath.Points.Count);
        for (int i = 0; i < subPath.Points.Count; i++)
            fillRing[i] = TransformPoint(subPath.Points[i]);

        EmitConvexFillAA(fillRing, _state._fillColor);
    }

    // Reusable scratch buffers for the convex fringe-fill helper (avoid per-call allocation).
    private readonly ScratchBuffer<Float2> _fillRing = new();
    private readonly ScratchBuffer<Float2> _fillMiters = new();
    private readonly ScratchBuffer<Float2> _fillEdges = new();

    /// <summary>
    /// Emits an anti-aliased convex (star-convex) fill for a ring of points already in
    /// physical-pixel space. The solid core is inset by half a pixel (coverage 1) and a
    /// one-pixel fringe ribbon fades to coverage 0 at the outer edge. Coverage is carried in
    /// uv.x and multiplied in by the shader after the brush, so gradient and textured fills
    /// stay anti-aliased.
    /// </summary>
    private void EmitConvexFillAA(Span<Float2> ring, Color32 color)
    {
        int n = ring.Length;
        // Drop any duplicated closing point(s) the caller left in.
        while (n >= 2 && Float2.LengthSquared(ring[0] - ring[n - 1]) < 1e-6f)
            n--;
        if (n < 3)
            return;

        float halfPixel = _antiAlias ? 0.5f : 0f; // inset/outset -> 1px fringe centred on the nominal edge

        Float2 centroid = Float2.Zero;
        for (int i = 0; i < n; i++)
            centroid += ring[i];
        centroid /= (float)n;

        // Precompute each edge's unit direction once (edge i goes from ring[i] to ring[i+1]),
        // so each vertex reuses its two adjacent edges instead of normalizing both afresh.
        var edges = _fillEdges.GetSpan(n);

        for (int i = 0; i < n; i++)
            edges[i] = NormalizeSafe(ring[(i + 1) % n] - ring[i]);

        // Per-vertex outward miter offset. miter = (nPrev + nNext) / (1 + dot(nPrev, nNext))
        // keeps a constant perpendicular offset along both adjacent edges (nPrev/nNext are unit
        // edge normals).
        var miters = _fillMiters.GetSpan(n);

        for (int i = 0; i < n; i++)
        {
            Float2 dPrev = edges[(i - 1 + n) % n];
            Float2 dNext = edges[i];
            Float2 nPrev = new Float2(-dPrev.Y, dPrev.X);
            Float2 nNext = new Float2(-dNext.Y, dNext.X);

            Float2 m = nPrev + nNext;
            double denom = 1.0 + (nPrev.X * nNext.X + nPrev.Y * nNext.Y);
            if (denom > 1e-3)
                m /= (float)denom;
            else
                m = nPrev; // near 180deg fold: fall back to a single edge normal

            double mLen = Float2.Length(m);
            if (mLen > 4.0)
                m *= (float)(4.0 / mLen); // clamp so sharp corners don't spike the fringe
            miters[i] = m;
        }

        // Orient the miters outward (consistent handedness across the convex ring): test the
        // vertex farthest from the centroid, where outward unambiguously points away from it.
        int far = 0; double farDist = -1;
        for (int i = 0; i < n; i++)
        {
            double d = Float2.LengthSquared(ring[i] - centroid);
            if (d > farDist) { farDist = d; far = i; }
        }
        if (miters[far].X * (ring[far].X - centroid.X) + miters[far].Y * (ring[far].Y - centroid.Y) < 0)
            for (int i = 0; i < n; i++)
                miters[i] = -miters[i];

        uint baseIndex = (uint)_vertices._count;
        Float2 coreUV = new Float2(1f, 0f);
        Float2 fringeUV = new Float2(0f, 0f);

        // Centroid fan apex (full coverage), then per-vertex inner (core) and outer (fringe).
        AddVertex(new Vertex(centroid, coreUV, color));
        for (int i = 0; i < n; i++)
        {
            Float2 offset = miters[i] * halfPixel;
            AddVertex(new Vertex(ring[i] - offset, coreUV, color));   // inner: base + 1 + 2i
            AddVertex(new Vertex(ring[i] + offset, fringeUV, color)); // outer: base + 2 + 2i
        }

        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            uint inner0 = baseIndex + 1 + (uint)(i * 2);
            uint outer0 = baseIndex + 2 + (uint)(i * 2);
            uint inner1 = baseIndex + 1 + (uint)(next * 2);
            uint outer1 = baseIndex + 2 + (uint)(next * 2);

            // Core fan triangle.
            _indices.Add(baseIndex);
            _indices.Add(inner1);
            _indices.Add(inner0);

            // Fringe ribbon quad (inner0 -> outer0 -> outer1 -> inner1).
            _indices.Add(inner0);
            _indices.Add(outer1);
            _indices.Add(outer0);
            _indices.Add(inner0);
            _indices.Add(inner1);
            _indices.Add(outer1);
        }

        AddTriangleCount(n * 3);
    }

    private static Float2 NormalizeSafe(Float2 v)
    {
        double len2 = v.X * v.X + v.Y * v.Y;
        if (len2 < 1e-12)
            return Float2.Zero;
        double inv = 1.0 / Maths.Sqrt(len2);
        return new Float2((float)(v.X * inv), (float)(v.Y * inv));
    }

    /// <summary>
    /// Strokes the current path using the current stroke color, width, and style settings.
    /// </summary>
    public void Stroke()
    {
        if (_subPaths.Count == 0)
            return;

        // Stroke all sub-paths
        foreach (SubPath subPath in _subPaths)
            StrokeSubPath(subPath);
    }

    private void StrokeSubPath(SubPath subPath)
    {
        if (subPath.Points.Count < 2)
            return;

        _strokePoints.Clear();
        for (int i = 0; i < subPath.Points.Count; i++)
            _strokePoints.Add(TransformPoint(subPath.Points[i]));

        // Geometry is in physical pixels, so the fringe is one physical pixel wide.
        float pixelStrokeWidth = (_state._strokeWidth * _state._strokeScale) * _framebufferScale;
        // The whole stroke mesh is one colour, so premultiply it once and append the vertices raw
        // (skips the per-vertex premultiply). Also skips meshing entirely when fully transparent.
        Color32 pmColor = PremultiplyColor(_state._strokeColor);
        PolylineMesher.Create(_strokePoints, pixelStrokeWidth, _antiAlias ? 1.0f : 0.0f, pmColor,
            _state._strokeJoint, _state._miterLimit, _state._strokeStartCap, _state._strokeEndCap,
            _state._roundingMinDistance * _framebufferScale / _curveDetail, out List<Vertex>? verts, out List<uint>? idxs);

        if (idxs.Count == 0)
            return;

        uint startVertexIndex = (uint)_vertices._count;
        AddVerticesRaw(verts);
        _indices.Reserve(idxs.Count);
        for (int i = 0; i < idxs.Count; i++)
            _indices.Add(startVertexIndex + idxs[i]);

        AddTriangleCount(idxs.Count / 3);
    }

    // Reusable scratch buffer for stroke points in physical-pixel space.
    private readonly List<Float2> _strokePoints = [];

    /// <summary>
    /// Fills and then strokes the current path using the current fill and stroke settings.
    /// </summary>
    public void FillAndStroke()
    {
        Fill();
        Stroke();
    }

    #region Primitives (Path-Based)

    /// <summary>
    /// Creates a Closed Rect Path
    /// </summary>
    /// <param name="x">The x-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="y">The y-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="width">The width of the rectangle.</param>
    /// <param name="height">The height of the rectangle.</param>
    public void Rect(float x, float y, float width, float height)
    {
        BeginPath();

        if (width <= 0 || height <= 0)
            return;

        MoveTo(x, y);
        LineTo(x + width, y);
        LineTo(x + width, y + height);
        LineTo(x, y + height);
        ClosePath();
    }

    /// <summary>
    /// Creates a Closed Rounded Rect Path
    /// </summary>
    /// <param name="x">The x-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="y">The y-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="width">The width of the rectangle.</param>
    /// <param name="height">The height of the rectangle.</param>
    /// <param name="radius">The radius of the corners.</param>
    public void RoundedRect(float x, float y, float width, float height, float radius)
    {
        RoundedRect(x, y, width, height, radius, radius, radius, radius);
    }

    /// <summary>
    /// Creates a Closed Rounded Rect Path
    /// </summary>
    /// <param name="x">The x-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="y">The y-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="width">The width of the rectangle.</param>
    /// <param name="height">The height of the rectangle.</param>
    /// <param name="tlRadii">The radius of the top-left corner.</param>
    /// <param name="trRadii">The radius of the top-right corner.</param>
    /// <param name="brRadii">The radius of the bottom-right corner.</param>
    /// <param name="blRadii">The radius of the bottom-left corner.</param>
    public void RoundedRect(float x, float y, float width, float height, float tlRadii, float trRadii, float brRadii, float blRadii)
    {
        BeginPath();

        if (width <= 0 || height <= 0)
            return;

        // Clamp radii to half of the smaller dimension to prevent overlap
        float maxRadius = Maths.Min(width, height) / 2;
        tlRadii = Maths.Min(tlRadii, maxRadius);
        trRadii = Maths.Min(trRadii, maxRadius);
        brRadii = Maths.Min(brRadii, maxRadius);
        blRadii = Maths.Min(blRadii, maxRadius);

        // Top-left corner
        MoveTo(x + tlRadii, y);
        // Top edge and top-right corner
        LineTo(x + width - trRadii, y);
        Arc(x + width - trRadii, y + trRadii, trRadii, -Maths.PI / 2, 0, false);
        // Right edge and bottom-right corner
        LineTo(x + width, y + height - brRadii);
        Arc(x + width - brRadii, y + height - brRadii, brRadii, 0, Maths.PI / 2, false);
        // Bottom edge and bottom-left corner
        LineTo(x + blRadii, y + height);
        Arc(x + blRadii, y + height - blRadii, blRadii, Maths.PI / 2, Maths.PI, false);
        // Left edge and top-left corner
        LineTo(x, y + tlRadii);
        Arc(x + tlRadii, y + tlRadii, tlRadii, Maths.PI, 3 * Maths.PI / 2, false);
        ClosePath();
    }

    /// <summary>
    /// Creates a Closed Circle Path
    /// </summary>
    /// <param name="x">The x-coordinate of the center of the circle.</param>
    /// <param name="y">The y-coordinate of the center of the circle.</param>
    /// <param name="radius">The radius of the circle.</param>
    /// <param name="segments">The number of segments used to approximate the circle. Higher values create smoother circles.</param>
    public void Circle(float x, float y, float radius, int segments = -1)
    {
        if (segments == -1)
        {
            // Calculate number of segments based on radius size
            float distance = Maths.PI * 2 * radius;
            segments = Maths.Max(1, CurveSegments(distance));
        }

        BeginPath();

        if (radius <= 0 || segments < 3)
            return;

        for (int i = 0; i <= segments; i++)
        {
            float angle = 2 * Maths.PI * i / segments;
            float vx = x + radius * Maths.Cos(angle);
            float vy = y + radius * Maths.Sin(angle);

            LineTo(vx, vy);
        }

        ClosePath();
    }

    /// <summary>
    /// Creates a Closed Ellipse Path
    /// </summary>
    /// <param name="x">The x-coordinate of the center of the circle.</param>
    /// <param name="y">The y-coordinate of the center of the circle.</param>
    /// <param name="rx">The x-axis radius of the ellipse.</param>
    /// <param name="ry">The y-axis radius of the ellipse.</param>
    /// <param name="segments">The number of segments used to approximate the circle. Higher values create smoother circles.</param>
    public void Ellipse(float x, float y, float rx, float ry, int segments = -1)
    {
        if (segments == -1)
        {
            // Calculate number of segments based on radius size
            float distance = Maths.PI * 2 * Maths.Max(rx, ry);
            segments = Maths.Max(1, CurveSegments(distance));
        }

        BeginPath();

        if (rx <= 0 || ry <= 0 || segments < 3)
            return;

        for (int i = 0; i <= segments; i++)
        {
            float angle = 2 * Maths.PI * i / segments;
            float vx = x + rx * Maths.Cos(angle);
            float vy = y + ry * Maths.Sin(angle);

            LineTo(vx, vy);
        }

        ClosePath();
    }

    /// <summary>
    /// Creates a Closed Pie Path
    /// </summary>
    /// <param name="x">The x-coordinate of the center of the pie.</param>
    /// <param name="y">The y-coordinate of the center of the pie.</param>
    /// <param name="radius">The radius of the pie.</param>
    /// <param name="startAngle">The starting angle in radians.</param>
    /// <param name="endAngle">The ending angle in radians.</param>
    /// <param name="segments">The number of segments used to approximate the curved edge. Higher values create smoother curves.</param>
    public void Pie(float x, float y, float radius, float startAngle, float endAngle, int segments = -1)
    {
        if (segments == -1)
        {
            float distance = CalculateArcLength(radius, startAngle, endAngle);
            segments = Maths.Max(1, CurveSegments(distance));
        }

        BeginPath();

        if (radius <= 0 || segments < 1)
            return;

        // Ensure angles are ordered correctly
        if (endAngle < startAngle)
            endAngle += 2 * Maths.PI;

        // Calculate angle range
        float angleRange = endAngle - startAngle;
        float segmentAngle = angleRange / segments;

        // Start path
        MoveTo(x, y);

        // Generate vertices around the arc plus the two radial endpoints
        for (int i = 0; i <= segments; i++)
        {
            float angle = startAngle + i * segmentAngle;
            float vx = x + radius * Maths.Cos(angle);
            float vy = y + radius * Maths.Sin(angle);

            LineTo(vx, vy);
        }

        ClosePath();
    }

    #endregion


    #region Primitives (Shader-Based AA)

    /// <summary>
    /// Paints a Hardware-accelerated rectangle on the canvas.
    /// This does not modify or use the current path.
    /// </summary>
    /// <param name="x">The x-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="y">The y-coordinate of the top-left corner of the rectangle.</param>
    /// <param name="width">The width of the rectangle.</param>
    /// <param name="height">The height of the rectangle.</param>
    /// <param name="color">The color of the rectangle.</param>
    /// <remarks>This is significantly faster than using the path API to draw a rectangle.</remarks>
    public void RectFilled(float x, float y, float width, float height, Color32 color)
    {
        if (width <= 0 || height <= 0)
            return;

        // Dedicated fast path (no sqrt/centroid/scratch lists): an inset solid core plus a
        // one-pixel fringe frame. The core is inset half a pixel and the fringe extends half a
        // pixel outside the edge; coverage rides in uv.x (1 = core, 0 = outer fringe). The inset
        // is clamped to the rect's half-extent so sub-pixel rects collapse instead of inverting.
        // The fringe is expressed in logical units scaled down by the transform so it stays ~1
        // physical pixel on screen at any zoom (see FringeHalfLogical).
        float hp = FringeHalfLogical();
        float hpx = Maths.Min(hp, width * 0.5f);
        float hpy = Maths.Min(hp, height * 0.5f);

        Float2 i0 = TransformPoint(new Float2(x + hpx, y + hpy));
        Float2 i1 = TransformPoint(new Float2(x + width - hpx, y + hpy));
        Float2 i2 = TransformPoint(new Float2(x + width - hpx, y + height - hpy));
        Float2 i3 = TransformPoint(new Float2(x + hpx, y + height - hpy));
        Float2 o0 = TransformPoint(new Float2(x - hp, y - hp));
        Float2 o1 = TransformPoint(new Float2(x + width + hp, y - hp));
        Float2 o2 = TransformPoint(new Float2(x + width + hp, y + height + hp));
        Float2 o3 = TransformPoint(new Float2(x - hp, y + height + hp));

        uint b = (uint)_vertices._count;
        Float2 core = new Float2(1f, 0f);
        Float2 fringe = new Float2(0f, 0f);
        AddVertex(new Vertex(i0, core, color));
        AddVertex(new Vertex(i1, core, color));
        AddVertex(new Vertex(i2, core, color));
        AddVertex(new Vertex(i3, core, color));
        AddVertex(new Vertex(o0, fringe, color));
        AddVertex(new Vertex(o1, fringe, color));
        AddVertex(new Vertex(o2, fringe, color));
        AddVertex(new Vertex(o3, fringe, color));

        // Solid core (2 triangles).
        _indices.Add(b); _indices.Add(b + 2); _indices.Add(b + 1);
        _indices.Add(b); _indices.Add(b + 3); _indices.Add(b + 2);
        // Fringe frame (4 edges, 2 triangles each).
        for (uint e = 0; e < 4; e++)
        {
            uint nx = (e + 1) & 3;
            uint inE = b + e, inN = b + nx, outE = b + 4 + e, outN = b + 4 + nx;
            _indices.Add(inE); _indices.Add(outN); _indices.Add(outE);
            _indices.Add(inE); _indices.Add(inN); _indices.Add(outN);
        }

        AddTriangleCount(10);
    }

    /// <summary>
    /// Paints a Hardware-accelerated rounded rectangle on the canvas.
    /// This does not modify or use the current path.
    /// </summary>
    /// <param name="x">The x-coordinate of the top-left corner of the rounded rectangle.</param>
    /// <param name="y">The y-coordinate of the top-left corner of the rounded rectangle.</param>
    /// <param name="width">The width of the rounded rectangle.</param>
    /// <param name="height">The height of the rounded rectangle.</param>
    /// <param name="radius">The radius of the corners.</param>
    /// <param name="color">The color of the rounded rectangle.</param>
    /// <remarks>This is significantly faster than using the path API to draw a rounded rectangle.</remarks>
    public void RoundedRectFilled(float x, float y, float width, float height,
                                 float radius, Color32 color)
    {
        RoundedRectFilled(x, y, width, height, radius, radius, radius, radius, color);
    }

    /// <summary>
    /// Paints a Hardware-accelerated rounded rectangle on the canvas.
    /// This does not modify or use the current path.
    /// </summary>
    /// <param name="x">The x-coordinate of the top-left corner of the rounded rectangle.</param>
    /// <param name="y">The y-coordinate of the top-left corner of the rounded rectangle.</param>
    /// <param name="width">The width of the rounded rectangle.</param>
    /// <param name="height">The height of the rounded rectangle.</param>
    /// <param name="tlRadii">The radius of the top-left corner.</param>
    /// <param name="trRadii">The radius of the top-right corner.</param>
    /// <param name="brRadii">The radius of the bottom-right corner.</param>
    /// <param name="blRadii">The radius of the bottom-left corner.</param>
    /// <param name="color">The color of the rounded rectangle.</param>
    /// <remarks>This is significantly faster than using the path API to draw a rounded rectangle.</remarks>
    public void RoundedRectFilled(float x, float y, float width, float height,
                                 float tlRadii, float trRadii, float brRadii, float blRadii,
                                 Color32 color)
    {
        if (width <= 0 || height <= 0)
            return;

        // Clamp radii to half of the smaller dimension to prevent overlap
        float maxRadius = Maths.Min(width, height) / 2;
        tlRadii = Maths.Min(tlRadii, maxRadius);
        trRadii = Maths.Min(trRadii, maxRadius);
        brRadii = Maths.Min(brRadii, maxRadius);
        blRadii = Maths.Min(blRadii, maxRadius);

        // Dedicated fast path. Every outline vertex sits on a corner arc whose outward direction
        // is its radial (cos, sin) - or, for a square corner, the diagonal - so no per-vertex
        // normalize is needed. The solid core is inset half a pixel and a one-pixel fringe ribbon
        // fades to coverage 0 (carried in uv.x). Positions use a precomputed transformed basis, so
        // only a few full matrix transforms are needed. The fringe is scaled down by the transform
        // so it stays ~1 physical pixel on screen at any zoom (see FringeHalfLogical).
        float hp = FringeHalfLogical();

        int tlSegments = tlRadii > 0 ? Maths.Max(1, CurveSegments(Maths.PI * tlRadii / 2)) : 0;
        int trSegments = trRadii > 0 ? Maths.Max(1, CurveSegments(Maths.PI * trRadii / 2)) : 0;
        int brSegments = brRadii > 0 ? Maths.Max(1, CurveSegments(Maths.PI * brRadii / 2)) : 0;
        int blSegments = blRadii > 0 ? Maths.Max(1, CurveSegments(Maths.PI * blRadii / 2)) : 0;

        // Transform basis about the rect centre (affine: T(p) = c + (p - centre) . [ex, ey]).
        float ccx = x + width / 2, ccy = y + height / 2;
        Float2 c = TransformPoint(new Float2(ccx, ccy));
        Float2 ex = TransformPoint(new Float2(ccx + 1, ccy)) - c;
        Float2 ey = TransformPoint(new Float2(ccx, ccy + 1)) - c;

        // One colour for the whole shape, so it is premultiplied once and written straight to the buffer.
        Color32 pm = PremultiplyColor(color);
        int ringMax = (tlSegments + trSegments + brSegments + blSegments) + 4;
        _vertices.Reserve(1 + ringMax * 2);
        Vertex[] verts = _vertices._array;
        int first = _vertices._count;
        int n = first;
        uint b = (uint)first;
        int ringCount = 0;

        void Put(double px, double py, float u)
        {
            float dx = (float)(px - ccx), dy = (float)(py - ccy);
            ref Vertex v = ref verts[n++];
            v.X = c.X + ex.X * dx + ey.X * dy;
            v.Y = c.Y + ex.Y * dx + ey.Y * dy;
            v.U = u;
            v.V = 0f;
            v.R = pm.R;
            v.G = pm.G;
            v.B = pm.B;
            v.A = pm.A;
        }

        // Appends one corner's (inner core, outer fringe) vertex pairs and advances ringCount.
        void EmitCorner(double cxc, double cyc, double radius, int quarter, int segs,
                        double sharpX, double sharpY, float sgnX, float sgnY)
        {
            if (radius > 0)
            {
                double innerR = radius - hp; if (innerR < 0) innerR = 0;
                double outerR = radius + hp;
                double dgx = s_quarterCos[quarter], dgy = s_quarterSin[quarter];
                double cda, sda;
                if (segs < s_stepCos.Length)
                {
                    cda = s_stepCos[segs];
                    sda = s_stepSin[segs];
                }
                else
                {
                    double da = (Math.PI / 2) / segs;
                    cda = Math.Cos(da);
                    sda = Math.Sin(da);
                }

                for (int j = 0; j <= segs; j++)
                {
                    Put(cxc + innerR * dgx, cyc + innerR * dgy, 1f);
                    Put(cxc + outerR * dgx, cyc + outerR * dgy, 0f);
                    ringCount++;
                    double ndgx = dgx * cda - dgy * sda, ndgy = dgx * sda + dgy * cda;
                    dgx = ndgx; dgy = ndgy;
                }
            }
            else
            {
                // Square corner: half a pixel along each axis gives a 0.5px offset to both edges.
                Put(sharpX - sgnX * hp, sharpY - sgnY * hp, 1f);
                Put(sharpX + sgnX * hp, sharpY + sgnY * hp, 0f);
                ringCount++;
            }
        }

        Put(ccx, ccy, 1f); // index 0: fan apex

        // Corners in ring order (TL -> TR -> BR -> BL), each arc sweeping +90 degrees.
        EmitCorner(x + tlRadii, y + tlRadii, tlRadii, 0, tlSegments, x, y, -1f, -1f);
        EmitCorner(x + width - trRadii, y + trRadii, trRadii, 1, trSegments, x + width, y, 1f, -1f);
        EmitCorner(x + width - brRadii, y + height - brRadii, brRadii, 2, brSegments, x + width, y + height, 1f, 1f);
        EmitCorner(x + blRadii, y + height - blRadii, blRadii, 3, blSegments, x, y + height, -1f, 1f);
        _vertices._count = n;

        _indices.Reserve(ringCount * 9);
        uint[] idx = _indices._array;
        int io = _indices._count;
        for (int k = 0; k < ringCount; k++)
        {
            int next = k + 1 == ringCount ? 0 : k + 1;
            uint inner0 = b + 1 + (uint)(k * 2);
            uint outer0 = b + 2 + (uint)(k * 2);
            uint inner1 = b + 1 + (uint)(next * 2);
            uint outer1 = b + 2 + (uint)(next * 2);

            idx[io] = b; idx[io + 1] = inner1; idx[io + 2] = inner0;          // core fan
            idx[io + 3] = inner0; idx[io + 4] = outer1; idx[io + 5] = outer0; // fringe
            idx[io + 6] = inner0; idx[io + 7] = inner1; idx[io + 8] = outer1;
            io += 9;
        }
        _indices._count = io;

        AddTriangleCount(ringCount * 3);
    }

    // Direction each corner arc starts in (TL, TR, BR, BL) and the rotation per segment for small
    // segment counts, so a rounded rect needs no trig of its own.
    private static readonly double[] s_quarterCos = { Math.Cos(Maths.PI), Math.Cos(Maths.PI * 1.5f), Math.Cos(0f), Math.Cos(Maths.PI * 0.5f) };
    private static readonly double[] s_quarterSin = { Math.Sin(Maths.PI), Math.Sin(Maths.PI * 1.5f), Math.Sin(0f), Math.Sin(Maths.PI * 0.5f) };
    private static readonly double[] s_stepCos = BuildSteps(true);
    private static readonly double[] s_stepSin = BuildSteps(false);

    private static double[] BuildSteps(bool cos)
    {
        double[] steps = new double[65];
        for (int segs = 1; segs < steps.Length; segs++)
        {
            double da = (Math.PI / 2) / segs;
            steps[segs] = cos ? Math.Cos(da) : Math.Sin(da);
        }
        return steps;
    }

    /// <summary>
    /// Fills the band between two rounded rectangles sharing the same corner radii, straight from
    /// vertices instead of tessellating a path. Meant for shadows and outlines, where the inner
    /// rectangle is punched out of the outer one. The edges are not anti-aliased, matching
    /// <see cref="FillComplex"/>.
    /// This does not modify or use the current path.
    /// </summary>
    /// <returns>
    /// False, drawing nothing, when the inner rectangle is not fully inside the outer one, since
    /// the band is then not a ring. Callers fall back to an even-odd path fill for that case.
    /// </returns>
    public bool RoundedRectRingFilled(float outerX, float outerY, float outerWidth, float outerHeight,
                                      float innerX, float innerY, float innerWidth, float innerHeight,
                                      float tlRadii, float trRadii, float brRadii, float blRadii,
                                      Color32 color)
    {
        if (outerWidth <= 0 || outerHeight <= 0 || innerWidth <= 0 || innerHeight <= 0)
            return false;

        float outerMax = Maths.Min(outerWidth, outerHeight) / 2;
        float innerMax = Maths.Min(innerWidth, innerHeight) / 2;

        // Both outlines take the same number of points per corner so they pair up into quads.
        int Segments(float r) => r > 0 ? Maths.Max(1, CurveSegments(Maths.PI * r / 2)) : 0;
        float tlO = Maths.Min(tlRadii, outerMax), tlI = Maths.Min(tlRadii, innerMax);
        float trO = Maths.Min(trRadii, outerMax), trI = Maths.Min(trRadii, innerMax);
        float brO = Maths.Min(brRadii, outerMax), brI = Maths.Min(brRadii, innerMax);
        float blO = Maths.Min(blRadii, outerMax), blI = Maths.Min(blRadii, innerMax);
        int tlS = Segments(tlO), trS = Segments(trO), brS = Segments(brO), blS = Segments(blO);

        int count = (tlS + 1) + (trS + 1) + (brS + 1) + (blS + 1);
        Span<Float2> outer = count <= 256 ? stackalloc Float2[count] : new Float2[count];
        Span<Float2> inner = count <= 256 ? stackalloc Float2[count] : new Float2[count];

        int n = 0;
        void Corner(Span<Float2> points, float cx, float cy, float r, float startAngle, int segs)
        {
            if (segs == 0)
            {
                points[n] = new Float2(cx, cy);
                return;
            }

            float step = Maths.PI / 2 / segs;
            for (int j = 0; j <= segs; j++)
            {
                float angle = startAngle + j * step;
                points[n + j] = new Float2(cx + r * MathF.Cos(angle), cy + r * MathF.Sin(angle));
            }
        }

        // Ring order TL, TR, BR, BL, each arc sweeping +90 degrees. A square corner is one point.
        void Outline(Span<Float2> points, float x, float y, float w, float h, float tl, float tr, float br, float bl)
        {
            n = 0;
            Corner(points, x + tl, y + tl, tl, Maths.PI, tlS); n += tlS + 1;
            Corner(points, x + w - tr, y + tr, tr, Maths.PI * 1.5f, trS); n += trS + 1;
            Corner(points, x + w - br, y + h - br, br, 0f, brS); n += brS + 1;
            Corner(points, x + bl, y + h - bl, bl, Maths.PI * 0.5f, blS); n += blS + 1;
        }

        Outline(outer, outerX, outerY, outerWidth, outerHeight, tlO, trO, brO, blO);
        Outline(inner, innerX, innerY, innerWidth, innerHeight, tlI, trI, brI, blI);

        // With every triangle wound the same way the strip covers exactly the outer shape minus the
        // inner one. An inner rectangle reaching outside the outer one always flips at least one.
        float ox = outerX + outerWidth / 2, oy = outerY + outerHeight / 2;
        for (int k = 0; k < count; k++)
        {
            int next = (k + 1) % count;
            if (Cross(inner[k], outer[next], outer[k]) > 1e-4 || Cross(inner[k], inner[next], outer[next]) > 1e-4)
                return false;
        }

        // Measured about the outer centre so large canvas coordinates do not swamp the sign.
        double Cross(Float2 a, Float2 b, Float2 c)
        {
            double ax = a.X - ox, ay = a.Y - oy;
            return ((double)b.X - ox - ax) * ((double)c.Y - oy - ay) - ((double)b.Y - oy - ay) * ((double)c.X - ox - ax);
        }

        uint b = (uint)_vertices._count;
        Float2 uv = new Float2(1f, 1f);
        _vertices.Reserve(count * 2);
        for (int k = 0; k < count; k++)
        {
            AddVertex(new Vertex(TransformPoint(inner[k]), uv, color));
            AddVertex(new Vertex(TransformPoint(outer[k]), uv, color));
        }

        _indices.Reserve(count * 6);
        for (int k = 0; k < count; k++)
        {
            int next = (k + 1) % count;
            uint inner0 = b + (uint)(k * 2), outer0 = inner0 + 1;
            uint inner1 = b + (uint)(next * 2), outer1 = inner1 + 1;
            _indices.Add(inner0); _indices.Add(outer1); _indices.Add(outer0);
            _indices.Add(inner0); _indices.Add(inner1); _indices.Add(outer1);
        }

        AddTriangleCount(count * 2);
        return true;
    }

    /// <summary>
    /// Paints a circle on the canvas.
    /// This does not modify or use the current path.
    /// </summary>
    /// <param name="x">The x-coordinate of the center of the circle.</param>
    /// <param name="y">The y-coordinate of the center of the circle.</param>
    /// <param name="radius">The radius of the circle.</param>
    /// <param name="color">The color of the circle.</param>
    /// <param name="segments">The number of segments used to approximate the circle. Higher values create smoother circles.</param>
    /// <remarks>This is significantly faster than using the path API to draw a circle.</remarks>
    public void CircleFilled(float x, float y, float radius, Color32 color, int segments = -1)
    {
        if (segments == -1)
        {
            // Calculate number of segments based on radius size
            float distance = Maths.PI * 2 * radius;
            segments = Maths.Max(1, CurveSegments(distance));
        }

        if (radius <= 0 || segments < 3)
            return;

        // Dedicated fast path: the outward direction at each vertex is just the radial unit
        // vector, so no per-vertex normalize is needed. The solid core is inset half a pixel and
        // a one-pixel fringe ribbon fades to coverage 0 (carried in uv.x). Positions use a
        // precomputed transformed basis, so only the centre needs a full matrix transform. The
        // fringe is scaled down by the transform so it stays ~1 physical pixel at any zoom.
        float hp = FringeHalfLogical();
        float innerR = Maths.Max(0f, radius - hp);
        float outerR = radius + hp;

        Float2 center = TransformPoint(new Float2(x, y));
        Float2 ex = TransformPoint(new Float2(x + 1, y)) - center; // transformed +X axis (px/unit)
        Float2 ey = TransformPoint(new Float2(x, y + 1)) - center; // transformed +Y axis (px/unit)

        uint b = (uint)_vertices._count;
        Float2 coreUV = new Float2(1f, 0f);
        Float2 fringeUV = new Float2(0f, 0f);

        AddVertex(new Vertex(center, coreUV, color)); // index 0: fan apex

        double step = 2 * Math.PI / segments;
        double cs = Math.Cos(step), sn = Math.Sin(step);
        double dx = 1.0, dy = 0.0;
        for (int i = 0; i < segments; i++)
        {
            Float2 radial = ex * (float)dx + ey * (float)dy; // outward direction in pixel space
            AddVertex(new Vertex(center + radial * innerR, coreUV, color));   // 1 + 2i
            AddVertex(new Vertex(center + radial * outerR, fringeUV, color)); // 2 + 2i
            double ndx = dx * cs - dy * sn;
            double ndy = dx * sn + dy * cs;
            dx = ndx; dy = ndy;
        }

        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;
            uint inner0 = b + 1 + (uint)(i * 2);
            uint outer0 = b + 2 + (uint)(i * 2);
            uint inner1 = b + 1 + (uint)(next * 2);
            uint outer1 = b + 2 + (uint)(next * 2);

            _indices.Add(b); _indices.Add(inner1); _indices.Add(inner0);          // core fan
            _indices.Add(inner0); _indices.Add(outer1); _indices.Add(outer0);     // fringe
            _indices.Add(inner0); _indices.Add(inner1); _indices.Add(outer1);
        }

        AddTriangleCount(segments * 3);
    }

    /// <summary>
    /// Paints a Hardware-accelerated pie (circle sector) on the canvas.
    /// This does not modify or use the current path.
    /// </summary>
    /// <param name="x">The x-coordinate of the center of the pie.</param>
    /// <param name="y">The y-coordinate of the center of the pie.</param>
    /// <param name="radius">The radius of the pie.</param>
    /// <param name="startAngle">The starting angle in radians.</param>
    /// <param name="endAngle">The ending angle in radians.</param>
    /// <param name="color">The color of the pie.</param>
    /// <param name="segments">The number of segments used to approximate the curved edge. Higher values create smoother curves.</param>
    public void PieFilled(float x, float y, float radius, float startAngle, float endAngle, Color32 color, int segments = -1)
    {
        if (segments == -1)
        {
            float distance = CalculateArcLength(radius, startAngle, endAngle);
            segments = Maths.Max(1, CurveSegments(distance));
        }

        if (radius <= 0 || segments < 1)
            return;

        // Ensure angles are ordered correctly
        if (endAngle < startAngle)
        {
            endAngle += 2 * Maths.PI;
        }

        // Calculate angle range and segment size
        float angleRange = endAngle - startAngle;
        float segmentAngle = angleRange / segments;

        // Outline ring = apex (circle centre) followed by the arc points. The fringe (half a
        // pixel inside and outside the edge) is added by EmitConvexFillAA.
        var fillRing = _fillRing.GetSpan(segments + 2);
        fillRing[0] = TransformPoint(new Float2(x, y));
        for (int i = 0; i <= segments; i++)
        {
            float angle = startAngle + i * segmentAngle;
            float vx = x + radius * Maths.Cos(angle);
            float vy = y + radius * Maths.Sin(angle);
            fillRing[i + 1] = TransformPoint(new Float2(vx, vy));
        }

        EmitConvexFillAA(fillRing, color);
    }
    #endregion

    #region Image

    /// <summary>
    /// Draws a textured rectangle on the canvas. Respects the current transform, scissor, and global alpha.
    /// </summary>
    /// <param name="texture">The texture to draw (backend-specific texture object).</param>
    /// <param name="x">The x-coordinate of the top-left corner.</param>
    /// <param name="y">The y-coordinate of the top-left corner.</param>
    /// <param name="width">The width of the image rectangle.</param>
    /// <param name="height">The height of the image rectangle.</param>
    /// <param name="tint">Optional tint color. Defaults to white (no tint).</param>
    public void DrawImage(object texture, float x, float y, float width, float height, Color32? tint = null)
    {
        if (width <= 0 || height <= 0 || texture == null)
            return;

        Color32 color = tint ?? new Color32(255, 255, 255, 255);

        // Save current brush state
        Brush savedBrush = _state._brush;

        // Configure brush to draw the texture mapped to this rectangle
        _state._brush.Texture = texture;
        _state._brush.TextureTransform = _state._transform * Transform2D.CreateTranslation(x, y) * Transform2D.CreateScale(width, height);
        _state._brush.Type = BrushType.None;
        _state._brush.Shader = null;
        _state._brush.Uniforms = null;
        InvalidateDrawState();

        // Draw the rectangle (handles transforms, AA, scissor, etc.)
        RectFilled(x, y, width, height, color);

        // Restore previous brush state
        _state._brush = savedBrush;
        InvalidateDrawState();
    }

    /// <summary>
    /// Draws a textured rectangle with rounded corners. Same brush setup as <see cref="DrawImage(object, float, float, float, float, System.Nullable{Prowl.Vector.Color32})"/>
    /// but filled with a rounded rect, so image thumbnails clip to the given corner radius.
    /// </summary>
    public void DrawImageRounded(object texture, float x, float y, float width, float height, float radius, Color32? tint = null)
    {
        if (width <= 0 || height <= 0 || texture == null)
            return;

        Color32 color = tint ?? new Color32(255, 255, 255, 255);

        Brush savedBrush = _state._brush;
        _state._brush.Texture = texture;
        _state._brush.TextureTransform = _state._transform * Transform2D.CreateTranslation(x, y) * Transform2D.CreateScale(width, height);
        _state._brush.Type = BrushType.None;
        _state._brush.Shader = null;
        _state._brush.Uniforms = null;
        InvalidateDrawState();

        RoundedRectFilled(x, y, width, height, radius, color);

        _state._brush = savedBrush;
        InvalidateDrawState();
    }

    /// <summary>
    /// Draws a textured rectangle on the canvas, using the texture's native size.
    /// Respects the current transform, scissor, and global alpha.
    /// </summary>
    /// <param name="texture">The texture to draw (backend-specific texture object).</param>
    /// <param name="x">The x-coordinate of the top-left corner.</param>
    /// <param name="y">The y-coordinate of the top-left corner.</param>
    /// <param name="tint">Optional tint color. Defaults to white (no tint).</param>
    public void DrawImage(object texture, float x, float y, Color32? tint = null)
    {
        if (texture == null)
            return;

        Int2 size = _renderer.GetTextureSize(texture);
        DrawImage(texture, x, y, size.X, size.Y, tint);
    }

    #endregion

    #region Text

    /// <summary>
    /// Adds a fallback font to use when glyphs are missing from the primary font.
    /// </summary>
    /// <param name="font">The fallback font to add.</param>
    public void AddFallbackFont(FontFile font) => _scribeRenderer.FontEngine.AddFallbackFont(font);

    /// <summary>
    /// Enumerates all fonts available on the system.
    /// </summary>
    /// <returns>An enumerable of system fonts.</returns>
    public IEnumerable<FontFile> EnumerateSystemFonts() => _scribeRenderer.FontEngine.EnumerateSystemFonts();

    /// <summary>
    /// Scales dimensional fields of TextLayoutSettings from logical units to physical pixels
    /// so they can be fed to the font engine (which always works in physical pixels).
    /// </summary>
    private TextLayoutSettings ScaleSettings(TextLayoutSettings settings)
    {
        settings.PixelSize *= _framebufferScale;
        settings.LetterSpacing *= _framebufferScale;
        settings.WordSpacing *= _framebufferScale;
        if (settings.MaxWidth > 0)
            settings.MaxWidth *= _framebufferScale;
        return settings;
    }

    /// <summary>
    /// Measures text. <paramref name="pixelSize"/> and <paramref name="letterSpacing"/> are in
    /// logical units; the returned size is also in logical units.
    /// </summary>
    public Float2 MeasureText(string text, float pixelSize, FontFile font, float letterSpacing = 0f)
    {
        float actualPixelSize = pixelSize * _framebufferScale;
        float actualLetterSpacing = letterSpacing * _framebufferScale;
        Float2 pixelResult = (Float2)_scribeRenderer.FontEngine.MeasureText(text, actualPixelSize, font, actualLetterSpacing);
        return pixelResult / _framebufferScale;
    }

    /// <summary>
    /// Measures text using custom layout settings. All dimensional fields in
    /// <paramref name="settings"/> are in logical units; the returned size is in logical units.
    /// </summary>
    public Float2 MeasureText(string text, TextLayoutSettings settings)
    {
        TextLayoutSettings scaled = ScaleSettings(settings);
        Float2 pixelResult = (Float2)_scribeRenderer.FontEngine.MeasureText(text, scaled);
        return pixelResult / _framebufferScale;
    }

    /// <summary>
    /// Draws text at the specified logical-space position. <paramref name="pixelSize"/> and
    /// <paramref name="letterSpacing"/> are in logical units; internally the canvas rasterizes
    /// glyphs at <c>size × FramebufferScale</c> for HiDPI crispness.
    /// </summary>
    public void DrawText(string text, float x, float y, Color32 color, float pixelSize, FontFile font, float letterSpacing = 0f, Float2? origin = null, FontQuality quality = FontQuality.Normal)
    {
        // Route through the settings-based overload so the atlas quality threads down to glyph
        // creation (the simple FontEngine.DrawText overload is quality-independent / Normal).
        TextLayoutSettings settings = TextLayoutSettings.Default;
        settings.PixelSize = pixelSize;
        settings.Font = font;
        settings.LetterSpacing = letterSpacing;
        settings.Quality = quality;
        DrawText(text, x, y, color, settings, origin);
    }

    /// <summary>
    /// Draws text using custom TextLayoutSettings. All coordinates and dimensional fields are
    /// in logical units.
    /// </summary>
    public void DrawText(string text, float x, float y, Color32 color, TextLayoutSettings settings, Float2? origin = null)
    {
        TextLayoutSettings scaled = ScaleSettings(settings);
        Float2 position = new Float2(x, y);
        if (origin.HasValue)
        {
            Float2 textSize = _scribeRenderer.FontEngine.MeasureText(text, scaled);
            position.X -= (textSize.X / _framebufferScale) * origin.Value.X;
            position.Y -= (textSize.Y / _framebufferScale) * origin.Value.Y;
        }
        Float2 pixelPosition = position * _framebufferScale;
        _scribeRenderer._canvas = this;
        _scribeRenderer.FontEngine.DrawText(text, pixelPosition, new FontColor(color.R, color.G, color.B, color.A), scaled);
    }

    /// <summary>
    /// Creates a text layout. Input settings are in logical units; the returned layout
    /// is in pixel space (use <see cref="PixelToLogical(Float2)"/> to convert cursor positions
    /// back to logical units).
    /// </summary>
    public TextLayout CreateLayout(string text, TextLayoutSettings settings) => _scribeRenderer.FontEngine.CreateLayout(text, ScaleSettings(settings));

    /// <summary>
    /// Draws a pre-created text layout at the given logical-space position.
    /// The layout must have been created via <see cref="CreateLayout"/>.
    /// </summary>
    public void DrawLayout(TextLayout layout, float x, float y, Color32 color, Float2? origin = null)
    {
        Float2 position = new Float2(x, y);
        if (origin.HasValue)
        {
            Float2 layoutSize = layout.Size;
            position.X -= (layoutSize.X / _framebufferScale) * origin.Value.X;
            position.Y -= (layoutSize.Y / _framebufferScale) * origin.Value.Y;
        }
        Float2 pixelPosition = position * _framebufferScale;
        _scribeRenderer._canvas = this;
        _scribeRenderer.FontEngine.DrawLayout(layout, pixelPosition, new FontColor(color.R, color.G, color.B, color.A));
    }

    #endregion

    #region Helpers

    internal static float CalculateArcLength(float radius, float startAngle, float endAngle)
    {
        // Make sure end angle is greater than start angle
        if (endAngle < startAngle)
            endAngle += 2 * Maths.PI;
        return radius * (endAngle - startAngle);
    }

    // Helper function to calculate the signed angle from vector u to vector v
    internal static float CalculateVectorAngle(float ux, float uy, float vx, float vy)
    {
        float dot = ux * vx + uy * vy;
        float det = ux * vy - uy * vx; // 2D cross product
        return Maths.Atan2(det, dot); // Returns angle in radians from -PI to PI
    }

    #endregion

    /// <summary>
    /// Disposes the canvas and releases its scratch buffers and renderer resources.
    /// </summary>
    public void Dispose()
    {
        _fillPoints.Dispose();
        _fillContours.Dispose();
        _fillRing.Dispose();
        _fillMiters.Dispose();
        _fillEdges.Dispose();
        _renderer?.Dispose();
    }
}
