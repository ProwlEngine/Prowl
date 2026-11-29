// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Graphite;
using Prowl.Graphite.Rendering;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using GMaterial = Prowl.Graphite.Rendering.Material;
using GTexture = Prowl.Graphite.Texture;
using Material = Prowl.Runtime.Resources.Material;
using Shader = Prowl.Runtime.Resources.Shader;
using Texture2D = Prowl.Runtime.Resources.Texture2D;

namespace Prowl.Runtime.GUI;

/// <summary>Draws into the <see cref="PaperSurface"/> on the same GameObject, each frame it builds.</summary>
public interface IPaperSurfaceGui
{
    void OnSurfaceGui(Paper paper);
}

/// <summary>
/// A Paper canvas placed in the scene as real geometry, so text and shapes stay sharp at any distance. It builds in its
/// own LateUpdate, after gameplay has run, from <see cref="Gui"/> and every <see cref="IPaperSurfaceGui"/> on its
/// GameObject, then draws just before the frame is submitted, where its GameObject is by then. The canvas is
/// <see cref="Size"/> canvas pixels, <see cref="PixelsPerUnit"/> of them to a world unit, facing along the GameObject's
/// forward axis with its front toward a camera looking down it. Every surface shares one glyph atlas. Input reaches it
/// through a <see cref="PaperInput"/>.
/// </summary>
[AddComponentMenu("UI/Paper Surface")]
[ExecuteAlways]
[ExecutionOrder(1000)]
public class PaperSurface : Component
{
    /// <summary>The canvas size in canvas pixels.</summary>
    public Float2 Size = new(800, 600);

    /// <summary>Canvas pixels per world unit, so 1000 makes an 800 pixel wide canvas 0.8 units wide.</summary>
    public float PixelsPerUnit = 1000;

    /// <summary>The point of the canvas at the GameObject's position, 0 to 1 from its bottom left.</summary>
    public Float2 Pivot = new(0.5f, 0.5f);

    /// <summary>Draws the back too, mirrored, rather than only the side facing along the GameObject's forward axis.</summary>
    public bool DoubleSided;

    /// <summary>Draws over whatever is in front of it, for held tablets and tooltips.</summary>
    public bool AlwaysOnTop;

    /// <summary>Whether pointers can reach it.</summary>
    public bool ReceivesInput = true;

    /// <summary>
    /// How bright white on the canvas is, in nits. The canvas follows the camera's exposure like any lit surface, white at
    /// 20000 showing white at an exposure of EV100 14, daylight.
    /// </summary>
    public float Luminance = 20000;

    /// <summary>
    /// How finely curves and rounded corners are cut into segments. 1 matches a canvas seen at its own pixel size, raise
    /// it for one seen larger, up close or in a headset, where facets would show.
    /// </summary>
    [Range(0.25f, 8f)]
    public float CurveDetail = 2f;

    /// <summary>Keeps the last built canvas, instead of building it, while the scene's main camera cannot see it. Edit mode always builds.</summary>
    public bool PauseWhenUnseen = true;

    /// <summary>Builds the canvas outside play mode too.</summary>
    public bool RunInEditMode;

    /// <summary>Called each frame the canvas builds.</summary>
    public event Action<Paper>? Gui;

    [SerializeIgnore] private Paper? _paper;
    [SerializeIgnore] private SurfaceRenderer? _renderer;

    private static readonly List<PaperSurface> s_active = [];
    private static Canvas? s_textHost;
    private static bool s_hooked;

    /// <summary>Every enabled surface, in every scene.</summary>
    public static IReadOnlyList<PaperSurface> Active => s_active;

    /// <summary>The surface's Paper, made on first use.</summary>
    public Paper Paper
    {
        get
        {
            if (_paper != null) return _paper;
            _renderer = new SurfaceRenderer(this);
            _paper = new Paper(_renderer, Size.X, Size.Y, SharedText);
            _paper.SetPointerAbsent();
            return _paper;
        }
    }

    // One atlas for every surface, created through a renderer that lives as long as the process
    private static TextRenderer SharedText => (s_textHost ??= new Canvas(new SurfaceRenderer(null), new FontAtlasSettings())).Text;

    public override void OnEnable()
    {
        if (!s_active.Contains(this)) s_active.Add(this);
        if (!s_hooked)
        {
            Graphics.BeforeSubmit += DrawAll;
            s_hooked = true;
        }
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        _renderer?.ReleaseMaterials();
    }

    public override void LateUpdate()
    {
        Scene scene = GameObject.Scene;
        if (!scene.IsPlaying && !RunInEditMode) return;
        if (scene.IsPlaying && PauseWhenUnseen && _paper != null && !SeenBy(scene.MainCamera)) return;
        try { Build(); }
        catch (Exception e) { Debug.LogErrorOnce($"PaperSurface.Build.{InstanceID}", $"Paper surface '{GameObject.Name}' threw while building: {e}"); }
    }

    // Whether the canvas's bounding sphere, grown a little for a headset's wider eyes, is in the camera's last frustum
    private bool SeenBy(Camera? camera)
    {
        if (camera.IsNotValid()) return true;
        Float4x4 projection = camera.ProjectionMatrix;
        if (projection.Equals(default(Float4x4))) return true;

        Double3 center = WorldCenter();
        Float3 scale = Transform.LossyScale;
        float radius = Float2.Length(Size) * 0.5f / Maths.Max(PixelsPerUnit, 1e-4f) * Maths.Max(scale.X, Maths.Max(scale.Y, scale.Z));
        Frustum frustum = Frustum.FromMatrix(projection * camera.ViewMatrix);
        return frustum.Intersects(new Sphere(new Float3((float)center.X, (float)center.Y, (float)center.Z), radius * 1.5f));
    }

    private void Build()
    {
        Paper paper = Paper;
        paper.SetResolution(Maths.Max(Size.X, 1f), Maths.Max(Size.Y, 1f));
        paper.BeginFrame(Time.DeltaTime, 1f);
        paper.Canvas.SetAntiAlias(false);
        paper.Canvas.CurveDetail = CurveDetail;

        Gui?.Invoke(paper);
        foreach (Component component in GameObject.GetComponents<Component>())
            if (component is IPaperSurfaceGui gui && component.EnabledInHierarchy) gui.OnSurfaceGui(paper);

        paper.EndFrame();
    }

    private static void DrawAll()
    {
        foreach (PaperSurface surface in s_active)
        {
            if (surface.IsNotValid() || !surface.EnabledInHierarchy || surface._renderer == null) continue;
            if (surface.GameObject.Scene is not { } scene || scene.IsNotValid() || scene.Rendering.World is not { } world) continue;
            try { surface._renderer.Draw(world); }
            catch (Exception e) { Debug.LogErrorOnce($"PaperSurface.Draw.{surface.InstanceID}", $"Paper surface '{surface.GameObject.Name}' failed to draw: {e}"); }
        }
    }

    /// <summary>
    /// Where a world space ray crosses the canvas plane from its front, or from either side when <see cref="DoubleSided"/>,
    /// in canvas pixels, and how far along the ray. The point may lie outside the canvas, for a drag that left it.
    /// </summary>
    public bool TryProjectRay(Ray ray, out Float2 canvasPoint, out float distance)
    {
        canvasPoint = Float2.Zero;
        distance = 0f;
        Float4x4 toLocal = Transform.LocalToWorldMatrix.Invert();
        Float3 origin = Float4x4.TransformPoint(ray.Origin, toLocal);
        Float3 direction = Float4x4.TransformPoint(ray.Origin + ray.Direction, toLocal) - origin;
        if (Maths.Abs(direction.Z) < 1e-9f || (!DoubleSided && direction.Z < 0f)) return false;

        distance = -origin.Z / direction.Z;
        if (distance < 0f) return false;

        Float3 local = origin + direction * distance;
        float unit = Maths.Max(PixelsPerUnit, 1e-4f);
        canvasPoint = new Float2(local.X * unit + Pivot.X * Size.X, (1f - Pivot.Y) * Size.Y - local.Y * unit);
        return true;
    }

    /// <summary>
    /// A world space point dropped onto the canvas plane, in canvas pixels, and how far it is in front of the canvas in
    /// world units, negative behind. The front is the side a camera looking down the GameObject's forward axis sees.
    /// </summary>
    public void ProjectPoint(Float3 point, out Float2 canvasPoint, out float depth)
    {
        Float3 local = Float4x4.TransformPoint(point, Transform.LocalToWorldMatrix.Invert());
        float unit = Maths.Max(PixelsPerUnit, 1e-4f);
        canvasPoint = new Float2(local.X * unit + Pivot.X * Size.X, (1f - Pivot.Y) * Size.Y - local.Y * unit);
        depth = Float3.Dot(point - Transform.Position, -Transform.Forward);
    }

    /// <summary>The world space point of a place on the canvas, in canvas pixels.</summary>
    public Float3 CanvasToWorld(Float2 canvasPoint)
    {
        float unit = Maths.Max(PixelsPerUnit, 1e-4f);
        Float3 local = new((canvasPoint.X - Pivot.X * Size.X) / unit, ((1f - Pivot.Y) * Size.Y - canvasPoint.Y) / unit, 0f);
        return Float4x4.TransformPoint(local, Transform.LocalToWorldMatrix);
    }

    /// <summary>Whether a place on the canvas, in canvas pixels, lies within its bounds.</summary>
    public bool Contains(Float2 canvasPoint)
        => canvasPoint.X >= 0f && canvasPoint.Y >= 0f && canvasPoint.X <= Size.X && canvasPoint.Y <= Size.Y;

    /// <summary>Whether a world space ray lands on something drawn or interactive on the canvas, as last built.</summary>
    public bool TryRaycast(Ray ray, out Float2 canvasPoint, out float distance)
    {
        if (!ReceivesInput || _paper == null || !TryProjectRay(ray, out canvasPoint, out distance))
        {
            canvasPoint = Float2.Zero;
            distance = 0f;
            return false;
        }
        return Contains(canvasPoint) && _paper.HitsElement(canvasPoint);
    }

    /// <summary>The nearest enabled surface of a scene a world space ray lands on, and where.</summary>
    public static bool Raycast(Scene scene, Ray ray, out PaperSurface? surface, out Float2 canvasPoint, out float distance)
    {
        surface = null;
        canvasPoint = Float2.Zero;
        distance = float.MaxValue;
        foreach (PaperSurface candidate in s_active)
        {
            if (candidate.IsNotValid() || !candidate.EnabledInHierarchy || !ReferenceEquals(candidate.GameObject.Scene, scene)) continue;
            if (!candidate.TryRaycast(ray, out Float2 point, out float t) || t >= distance) continue;
            surface = candidate;
            canvasPoint = point;
            distance = t;
        }
        return surface.IsValid();
    }

    // The canvas centre in world space, what the surface sorts by among other transparents
    private Double3 WorldCenter()
    {
        Float2 offset = (new Float2(0.5f, 0.5f) - Pivot) * Size / Maths.Max(PixelsPerUnit, 1e-4f);
        Float3 p = Float4x4.TransformPoint(new Float3(offset.X, offset.Y, 0), Transform.LocalToWorldMatrix);
        return new Double3(p.X, p.Y, p.Z);
    }

    /// <summary>
    /// Turns a frame of Quill draw calls into scene geometry, kept and drawn again every frame until the next build.
    /// Canvas pixels become local units here, so the shader only applies the object transform.
    /// </summary>
    private sealed class SurfaceRenderer(PaperSurface? owner) : ICanvasRenderer
    {
        private const ViewKinds DrawnIn = ViewKinds.Game | ViewKinds.SceneView | ViewKinds.RenderTexture;

        private struct Call
        {
            public int FirstVertex, VertexCount, FirstIndex, IndexCount;
            public ChildKey Key;
            public Float4 Custom0, Custom1;
            public object? FontAtlas;
        }

        private Float3[] _positions = new Float3[256];
        private uint[] _colors = new uint[256];
        private Float2[] _uv0 = new Float2[256], _uv1 = new Float2[256];
        private uint[] _indices = new uint[512];
        private readonly List<Call> _calls = [];
        private int _vertexCount, _indexCount;

        private Material? _material, _blurMaterial;
        private bool _materialOnTop;
        private readonly Dictionary<ChildKey, Child> _children = [];
        private readonly List<ChildKey> _stale = [];
        private SortGroupLevel _level;
        private SortGroupLevel[]? _groups;

        public bool SupportsBackdropBlur => true;

        public object CreateTexture(uint width, uint height)
        {
            var texture = new Texture2D(width, height) { Name = "Paper Surface Texture" };
            texture.SetWrap(WrapMode.Clamp);
            return texture;
        }

        public Int2 GetTextureSize(object texture)
        {
            if (texture is GTexture raw) return new Int2((int)raw.Width, (int)raw.Height);
            if (texture is not Texture2D tex) throw new ArgumentException("Invalid texture type");
            return new Int2((int)tex.Width, (int)tex.Height);
        }

        public void SetTextureData(object texture, IntRect bounds, byte[] data)
        {
            if (texture is not Texture2D tex) throw new ArgumentException("Invalid texture type");
            tex.SetData(new Memory<byte>(data), bounds.Min.X, bounds.Min.Y, (uint)bounds.Size.X, (uint)bounds.Size.Y);
        }

        public void DestroyTexture(object texture)
        {
            if (texture is Texture2D tex && tex.IsValid()) tex.Dispose();
        }

        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls)
        {
            if (owner.IsNotValid()) return;
            _calls.Clear();
            _vertexCount = 0;
            _indexCount = 0;

            float scale = canvas.FramebufferScale;
            float unit = 1f / (Maths.Max(owner.PixelsPerUnit, 1e-4f) * scale);
            float left = owner.Pivot.X * owner.Size.X * scale;
            float top = (1f - owner.Pivot.Y) * owner.Size.Y * scale;

            ReadOnlySpan<Vertex> vertices = canvas.Vertices;
            ReadOnlySpan<uint> indices = canvas.Indices;
            int indexOffset = 0;
            for (int c = 0; c < drawCalls.Count; c++)
            {
                DrawCall drawCall = drawCalls[c];
                int count = drawCall.ElementCount;
                if (count <= 0 || indexOffset + count > indices.Length)
                {
                    indexOffset += Math.Max(count, 0);
                    continue;
                }

                ReadOnlySpan<uint> callIndices = indices.Slice(indexOffset, count);
                indexOffset += count;
                uint first = uint.MaxValue, last = 0;
                foreach (uint index in callIndices)
                {
                    first = Math.Min(first, index);
                    last = Math.Max(last, index);
                }
                if (last >= vertices.Length) continue;

                int vertexCount = (int)(last - first + 1);
                EnsureCapacity(_vertexCount + vertexCount, _indexCount + count);
                for (int v = 0; v < vertexCount; v++)
                {
                    ref readonly Vertex source = ref vertices[(int)first + v];
                    int at = _vertexCount + v;
                    _positions[at] = new Float3((source.x - left) * unit, (top - source.y) * unit, 0f);
                    _colors[at] = source.r | ((uint)source.g << 8) | ((uint)source.b << 16) | ((uint)source.a << 24);
                    _uv0[at] = new Float2(source.u, source.v);
                    _uv1[at] = new Float2(source.x, source.y);
                }
                for (int i = 0; i < count; i++)
                    _indices[_indexCount + i] = callIndices[i] - first;

                drawCall.GetScissor(scale, out Float4 scissorTransform, out Float2 scissorTranslation, out Float2 scissorExtent);
                drawCall.GetBrushTransform(scale, out Float4 brushTransform, out Float2 brushTranslation);
                drawCall.GetTextureTransform(scale, out Float4 textureTransform, out Float2 textureTranslation);
                Brush brush = drawCall.Brush;
                _calls.Add(new Call
                {
                    FirstVertex = _vertexCount,
                    VertexCount = vertexCount,
                    FirstIndex = _indexCount,
                    IndexCount = count,
                    Custom0 = scissorTransform,
                    Custom1 = new Float4(scissorTranslation.X, scissorTranslation.Y, scissorExtent.X, scissorExtent.Y),
                    FontAtlas = drawCall.FontAtlas,
                    Key = new ChildKey(
                        drawCall.Texture, drawCall.FontAtlas, (int)brush.Type,
                        brushTransform, new Float4(brushTranslation.X, brushTranslation.Y, 0, 0),
                        ToFloat4(brush.Color1), ToFloat4(brush.Color2),
                        new Float4(brush.Point1.X, brush.Point1.Y, brush.Point2.X, brush.Point2.Y),
                        new Float4(brush.CornerRadii, brush.Feather, 0, 0),
                        textureTransform, new Float4(textureTranslation.X, textureTranslation.Y, 0, 0),
                        brush.BackdropBlur),
                });
                _vertexCount += vertexCount;
                _indexCount += count;
            }
        }

        private void EnsureCapacity(int vertices, int indices)
        {
            if (vertices > _positions.Length)
            {
                int size = Math.Max(vertices, _positions.Length * 2);
                Array.Resize(ref _positions, size);
                Array.Resize(ref _colors, size);
                Array.Resize(ref _uv0, size);
                Array.Resize(ref _uv1, size);
            }
            if (indices > _indices.Length)
                Array.Resize(ref _indices, Math.Max(indices, _indices.Length * 2));
        }

        private static Float4 ToFloat4(Color32 color) => new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);

        /// <summary>Draws the last built frame into a world. Main thread, before the frame is submitted.</summary>
        public void Draw(RenderWorld world)
        {
            if (owner.IsNotValid() || _calls.Count == 0) return;
            if (!ParentMaterials(out GMaterial? plain, out GMaterial? frosted)) return;

            object currentAtlas = SharedText.FontEngine.Texture;
            Double4x4 transform = (Double4x4)owner.Transform.LocalToWorldMatrix;
            uint layer = RenderableState.LayerBit(owner.GameObject.LayerIndex);
            RenderableFlags flags = RenderableState.ViewFlagsFor(owner.GameObject);
            SortGroupLevel[] groups = Groups(owner.WorldCenter());

            for (int i = 0; i < _calls.Count; i++)
            {
                Call call = _calls[i];

                // The atlas was replaced since this frame was built, its glyph UVs no longer match it
                if (call.FontAtlas != null && !ReferenceEquals(call.FontAtlas, currentAtlas)) continue;
                if (ChildFor(call.Key.BackdropBlur > 0f ? frosted! : plain!, call.Key) is not { } material) continue;

                world.DrawTransient(new TransientDraw
                {
                    Positions = _positions.AsMemory(call.FirstVertex, call.VertexCount),
                    Colors = _colors.AsMemory(call.FirstVertex, call.VertexCount),
                    UV0 = _uv0.AsMemory(call.FirstVertex, call.VertexCount),
                    UV1 = _uv1.AsMemory(call.FirstVertex, call.VertexCount),
                    Indices = _indices.AsMemory(call.FirstIndex, call.IndexCount),
                    Material = material,
                    Transform = transform,
                    LayerMask = layer,
                    Flags = flags,
                    Custom0 = call.Custom0,
                    Custom1 = call.Custom1,
                    ObjectId = (uint)owner.InstanceID,
                    Sort = new TransparentOrder(i, groups),
                    Views = DrawnIn,
                });
            }
            SweepChildren();
        }

        // The surface as one sort group at its centre, so its calls draw together in order
        private SortGroupLevel[] Groups(Double3 center)
        {
            SortGroupLevel level = new(0, (uint)owner!.InstanceID, center);
            if (_groups == null || level != _level)
            {
                _level = level;
                _groups = [level];
            }
            return _groups;
        }

        // The plain material, and the frosted glass one whose pass reads the scene colour, so only canvases with frosted
        // fills make a view copy it
        private bool ParentMaterials(out GMaterial? plain, out GMaterial? frosted)
        {
            if (_material.IsNotValid() || _blurMaterial.IsNotValid() || _materialOnTop != owner!.AlwaysOnTop)
            {
                ReleaseMaterials();
                _materialOnTop = owner!.AlwaysOnTop;
                _material = Make(owner.AlwaysOnTop ? DefaultShader.PaperSurfaceOnTop : DefaultShader.PaperSurface);
                _blurMaterial = Make(owner.AlwaysOnTop ? DefaultShader.PaperSurfaceBlurOnTop : DefaultShader.PaperSurfaceBlur);
            }
            Configure(_material);
            Configure(_blurMaterial);
            plain = _material.IsLoaded ? _material.GpuMaterial : null;
            frosted = _blurMaterial.IsLoaded ? _blurMaterial.GpuMaterial : null;
            return plain != null && frosted != null;
        }

        private static Material Make(DefaultShader shader) => new(Shader.LoadDefault(shader)) { Name = "Paper Surface" };

        private void Configure(Material material)
        {
            material.SetFloat("_Luminance", owner!.Luminance);
            material.SetFloat("_DoubleSided", owner.DoubleSided ? 1f : 0f);
            material.SetFloat("_SdfRange", SharedText.FontEngine.DistanceRange);
        }

        private GMaterial? ChildFor(GMaterial parent, in ChildKey key)
        {
            if (_children.TryGetValue(key, out Child? child) && ReferenceEquals(child.Parent, parent))
            {
                child.LastUsed = Graphics.FrameIndex;
                return child.Material;
            }
            if (child != null)
            {
                Graphics.DeferDispose(child.Material);
                _children.Remove(key);
            }

            GTexture? white = Texture2D.LoadDefault(DefaultTexture.White).GpuTexture;
            if (white == null) return null;
            SamplerDescription clamp = SamplerDescription.Linear with { AddressModeU = SamplerAddressMode.Clamp, AddressModeV = SamplerAddressMode.Clamp, AddressModeW = SamplerAddressMode.Clamp };

            GMaterial made = parent.CreateChild();
            switch (key.Texture)
            {
                case Texture2D texture when texture.IsValid() && texture.GpuTexture is { } gpu:
                    made.SetTexture("_MainTex", gpu, texture.Sampler);
                    break;
                case GTexture raw:
                    made.SetTexture("_MainTex", raw, clamp);
                    break;
                default:
                    made.SetTexture("_MainTex", white, clamp);
                    break;
            }
            GTexture? font = key.FontAtlas is Texture2D atlas && atlas.IsValid() ? atlas.GpuTexture : null;
            made.SetTexture("_FontTex", font ?? white, clamp);
            made.SetFloat("_BrushType", key.BrushType);
            made.SetFloat4("_BrushTransform", key.BrushTransform);
            made.SetFloat4("_BrushTranslation", key.BrushTranslation);
            made.SetFloat4("_BrushColor1", key.BrushColor1);
            made.SetFloat4("_BrushColor2", key.BrushColor2);
            made.SetFloat4("_BrushParams", key.BrushParams);
            made.SetFloat4("_BrushParams2", key.BrushParams2);
            made.SetFloat4("_TextureTransform", key.TextureTransform);
            made.SetFloat4("_TextureTranslation", key.TextureTranslation);
            made.SetFloat("_BackdropBlur", key.BackdropBlur);

            _children[key] = new Child(parent, made) { LastUsed = Graphics.FrameIndex };
            return made;
        }

        private void SweepChildren()
        {
            _stale.Clear();
            foreach (KeyValuePair<ChildKey, Child> pair in _children)
                if (Graphics.FrameIndex - pair.Value.LastUsed > 120) _stale.Add(pair.Key);
            foreach (ChildKey slot in _stale)
            {
                Graphics.DeferDispose(_children[slot].Material);
                _children.Remove(slot);
            }
        }

        public void ReleaseMaterials()
        {
            foreach (Child child in _children.Values) Graphics.DeferDispose(child.Material);
            _children.Clear();
            if (_material.IsValid()) _material.Dispose();
            if (_blurMaterial.IsValid()) _blurMaterial.Dispose();
            _material = null;
            _blurMaterial = null;
        }

        public void Dispose() => ReleaseMaterials();
    }

    private readonly record struct ChildKey(
        object? Texture, object? FontAtlas, int BrushType,
        Float4 BrushTransform, Float4 BrushTranslation, Float4 BrushColor1, Float4 BrushColor2,
        Float4 BrushParams, Float4 BrushParams2, Float4 TextureTransform, Float4 TextureTranslation, float BackdropBlur);

    private sealed class Child(GMaterial parent, GMaterial material)
    {
        public readonly GMaterial Parent = parent;
        public readonly GMaterial Material = material;
        public ulong LastUsed;
    }
}