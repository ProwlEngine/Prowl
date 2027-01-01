// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Graphite.Rendering;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GMaterial = Prowl.Graphite.Rendering.Material;
using Material = Prowl.Runtime.Resources.Material;

namespace Prowl.Runtime;

/// <summary>
/// Draws a ribbon through <see cref="Points"/>, given in this object's space, that turns to face whichever camera draws
/// it. Widths are in world units.
/// </summary>
[AddComponentMenu("Rendering/Line Renderer")]
[ComponentIcon("\uf4d7")] // Route
public class LineRenderer : Component, IMaterialRenderer, IRenderSync, IRaycastRenderer
{
    int IMaterialRenderer.MaterialSlotCount => 1;
    Material? IMaterialRenderer.GetMaterial(int slot) { MaterialSlots.CheckSingle(slot); return Material; }
    void IMaterialRenderer.SetMaterial(int slot, Material? material) { MaterialSlots.CheckSingle(slot); Material = material; }

    public Material? Material;
    public float StartWidth = 0.1f;
    public float EndWidth = 0.1f;
    public List<Float3> Points = [];
    public bool Loop = false;
    public Color StartColor = Color.White;
    public Color EndColor = Color.White;
    public TextureWrapMode TextureMode = TextureWrapMode.Stretch;
    public float TextureTiling = 1.0f; // Controls UV tiling for Tile mode
    public ShadowCasting ShadowCasting = ShadowCasting.Off;

    /// <summary>The layer it draws in. Later layers draw in front, whatever the render queue or depth.</summary>
    public SortingLayer SortingLayer;

    /// <summary>Higher values draw in front of lower ones in the same sorting layer. Clamped to -32768 to 32767.</summary>
    public int SortingOrder;

    /// <summary>Unused: the ribbon faces the view in its shader, so it has no fixed normals.</summary>
    public bool RecalculateNormals = false;

    [System.NonSerialized, NotHeld] private Mesh? _mesh;
    [System.NonSerialized, NotHeld] private readonly RenderableState _renderable = new();
    [System.NonSerialized, NotHeld] private readonly Material?[] _materialSlot = new Material?[1];
    [System.NonSerialized, NotHeld] private GMaterial[] _gpuMaterials = [];
    [System.NonSerialized] private bool _isDirty = true;
    [System.NonSerialized] private AABB _pointBounds;

    // The mesh's own arrays, filled again in place while the point count stays the same
    [System.NonSerialized] private Float3[] _vertices = [];
    [System.NonSerialized] private Float4[] _tangents = [];
    [System.NonSerialized] private Float2[] _uvs = [];
    [System.NonSerialized] private Color[] _colors = [];
    [System.NonSerialized] private uint[] _indices = [];

    // Cached state for change detection
    [System.NonSerialized] private List<Float3> _lastPoints = [];
    [System.NonSerialized] private float _lastStartWidth;
    [System.NonSerialized] private float _lastEndWidth;
    [System.NonSerialized] private bool _lastLoop;
    [System.NonSerialized] private Color _lastStartColor;
    [System.NonSerialized] private Color _lastEndColor;
    [System.NonSerialized] private TextureWrapMode _lastTextureMode;
    [System.NonSerialized] private float _lastTextureTiling;

    /// <summary>The renderable in the scene's world, invalid while nothing draws.</summary>
    public RenderableHandle Renderable => _renderable.Handle;

    bool IRenderSync.Sync(RenderWorld world)
    {
        Material? material = Material;
        if (material.IsNotValid() || Points == null || Points.Count < 2)
        {
            _renderable.Detach(world);
            return false;
        }

        if (NeedsRebuild())
        {
            Snapshot();
            BuildMesh();
            _isDirty = false;
        }

        Mesh? mesh = _mesh;
        if (mesh.IsNotValid())
        {
            _renderable.Detach(world);
            return false;
        }
        mesh.Upload();

        _materialSlot[0] = material;
        Float4x4 matrix = Transform.LocalToWorldMatrix;
        _renderable.Sync(world, new RenderableState.Desc
        {
            Mesh = mesh.GpuIfLoaded,
            Materials = RenderableState.MaterialsFor(_materialSlot, 1, ref _gpuMaterials),
            Transform = (Double4x4)matrix,
            TransformVersion = Transform.WorldVersion,
            Flags = RenderableState.FlagsFor(GameObject, false, false) | ShadowCasting.ToFlags(),
            LayerMask = RenderableState.LayerBit(GameObject.LayerIndex),
            ObjectId = (uint)InstanceID,
            Bounds = WidenedBounds(),
            Sort = SortingGroup.OrderOf(GameObject, SortingLayer, SortingOrder),
        });
        return false;
    }

    void IRenderSync.Detach(RenderWorld world) => _renderable.Detach(world);

    /// <summary>Casts a world ray at the line, a hit passing within half its width of a segment, the distance in world units.</summary>
    public bool Raycast(Ray worldRay, out float distance)
    {
        distance = float.MaxValue;
        int count = Points.Count;
        if (count < 2) return false;

        Float4x4 toWorld = Transform.LocalToWorldMatrix;
        int segments = Loop ? count : count - 1;
        bool hit = false;
        for (int i = 0; i < segments; i++)
        {
            Float3 a = Float4x4.TransformPoint(Points[i], toWorld);
            Float3 b = Float4x4.TransformPoint(Points[(i + 1) % count], toWorld);
            (float along, float onSegment, float gap) = Closest(worldRay, a, b);
            float halfWidth = Maths.Lerp(StartWidth, EndWidth, (i + onSegment) / segments) * 0.5f;
            if (along < 0 || gap > halfWidth || along >= distance) continue;
            distance = along;
            hit = true;
        }
        return hit;
    }

    // How far along the ray it passes closest to the segment, where on the segment from 0 to 1, and the gap between them
    private static (float Along, float OnSegment, float Gap) Closest(Ray ray, Float3 a, Float3 b)
    {
        Float3 d = Float3.Normalize(ray.Direction);
        Float3 e = b - a;
        Float3 w = ray.Origin - a;
        float ee = Float3.Dot(e, e), de = Float3.Dot(d, e), dw = Float3.Dot(d, w), ew = Float3.Dot(e, w);
        float denominator = ee - de * de;
        float s = ee > 1e-8f && denominator > 1e-8f ? Math.Clamp((ew - de * dw) / denominator, 0f, 1f) : 0f;
        Float3 onSegment = a + e * s;
        float along = Float3.Dot(onSegment - ray.Origin, d);
        float gap = Float3.Distance(ray.Origin + d * along, onSegment);
        return (along, s, gap);
    }

    // The points' bounds grown by the widest width, which is in world units, so it grows by more on a shrunk object
    private AABB WidenedBounds()
    {
        Float3 scale = Transform.LossyScale;
        float smallest = Maths.Max(Maths.Min(Maths.Abs(scale.X), Maths.Min(Maths.Abs(scale.Y), Maths.Abs(scale.Z))), 0.0001f);
        float pad = Maths.Max(StartWidth, EndWidth) / smallest;
        Float3 expansion = new(pad, pad, pad);
        return new AABB(_pointBounds.Min - expansion, _pointBounds.Max + expansion);
    }

    private bool NeedsRebuild() =>
        _isDirty ||
        _mesh.IsNotValid() ||
        StartWidth != _lastStartWidth ||
        EndWidth != _lastEndWidth ||
        Loop != _lastLoop ||
        !StartColor.Equals(_lastStartColor) ||
        !EndColor.Equals(_lastEndColor) ||
        TextureMode != _lastTextureMode ||
        Maths.Abs(TextureTiling - _lastTextureTiling) > 0.001f ||
        !PointsEqual(_lastPoints, Points);

    private void Snapshot()
    {
        _lastPoints.Clear();
        _lastPoints.AddRange(Points);
        _lastStartWidth = StartWidth;
        _lastEndWidth = EndWidth;
        _lastLoop = Loop;
        _lastStartColor = StartColor;
        _lastEndColor = EndColor;
        _lastTextureMode = TextureMode;
        _lastTextureTiling = TextureTiling;
    }

    private static bool PointsEqual(List<Float3> a, List<Float3> b) =>
        CollectionsMarshal.AsSpan(a).SequenceEqual(CollectionsMarshal.AsSpan(b));

    public void MarkDirty()
    {
        _isDirty = true;
    }

    // Helper methods for point manipulation
    public void SetPosition(int index, Float3 position)
    {
        if (index >= 0 && index < Points.Count)
        {
            Points[index] = position;
            _isDirty = true;
        }
    }

    public Float3 GetPosition(int index)
    {
        if (index >= 0 && index < Points.Count)
            return Points[index];
        return Float3.Zero;
    }

    public void SetPositions(List<Float3> positions)
    {
        Points = [.. positions];
        _isDirty = true;
    }

    public void SetPositions(Float3[] positions)
    {
        Points = [.. positions];
        _isDirty = true;
    }

    public override void OnDisable()
    {
        if (_mesh.IsValid()) _mesh.Dispose();
        _mesh = null;
    }

    // Two vertices a point, both at the point. The tangent holds the line direction and the signed half width the
    // Line shader pushes each one out by, sideways to the view.
    private void BuildMesh()
    {
        ReadOnlySpan<Float3> given = CollectionsMarshal.AsSpan(Points);
        int count = Loop && given.Length > 2 ? given.Length + 1 : given.Length;
        int segmentCount = count - 1;
        int vertexCount = count * 2;

        bool resized = _vertices.Length != vertexCount;
        if (resized)
        {
            _vertices = new Float3[vertexCount];
            _tangents = new Float4[vertexCount];
            _uvs = new Float2[vertexCount];
            _colors = new Color[vertexCount];
            _indices = new uint[segmentCount * 6];
        }

        float totalLength = 0f;
        bool tiled = TextureMode == TextureWrapMode.Tile;
        for (int i = 0; tiled && i < segmentCount; i++)
            totalLength += Float3.Distance(given[i], given[(i + 1) % given.Length]);

        Float3 min = given[0], max = given[0];
        Float3 lastDirection = new(1, 0, 0);
        float accumulatedLength = 0f;
        for (int i = 0; i < count; i++)
        {
            Float3 point = given[i % given.Length];
            min = Maths.Min(min, point);
            max = Maths.Max(max, point);

            Float3 along = i == 0 ? given[i + 1] - point
                : i == count - 1 ? point - given[i - 1]
                : given[(i + 1) % given.Length] - given[i - 1];
            float alongLength = (float)Float3.Length(along);
            Float3 direction = alongLength > 1e-6f ? along / alongLength : lastDirection;
            lastDirection = direction;

            float t = i / (float)(count - 1);
            float halfWidth = (float)Maths.Lerp(StartWidth, EndWidth, t) * 0.5f;
            float u = CalculateUCoordinate(i, count, accumulatedLength, totalLength);
            Color color = Color.Lerp(StartColor, EndColor, t);

            _vertices[i * 2] = point;
            _vertices[i * 2 + 1] = point;
            _tangents[i * 2] = new Float4(direction, -halfWidth);
            _tangents[i * 2 + 1] = new Float4(direction, halfWidth);
            _uvs[i * 2] = new Float2(u, 0);
            _uvs[i * 2 + 1] = new Float2(u, 1);
            _colors[i * 2] = color;
            _colors[i * 2 + 1] = color;

            if (tiled && i < segmentCount)
                accumulatedLength += Float3.Distance(point, given[(i + 1) % given.Length]);
        }

        int triIndex = 0;
        for (int i = 0; resized && i < segmentCount; i++)
        {
            uint baseVertex = (uint)(i * 2);

            _indices[triIndex++] = baseVertex;
            _indices[triIndex++] = baseVertex + 2;
            _indices[triIndex++] = baseVertex + 1;

            _indices[triIndex++] = baseVertex + 1;
            _indices[triIndex++] = baseVertex + 2;
            _indices[triIndex++] = baseVertex + 3;
        }

        if (_mesh.IsNotValid()) _mesh = new Mesh();
        _pointBounds = new AABB(min, max);
        _mesh.UseArrays(_vertices, _tangents, _uvs, _colors, _indices, _pointBounds);
    }

    private float CalculateUCoordinate(int index, int totalPoints, float accumulatedLength, float totalLength)
    {
        float t = index / (float)(totalPoints - 1);

        return TextureMode switch
        {
            TextureWrapMode.Stretch => t, // 0 to 1 stretched across entire line

            TextureWrapMode.Tile => totalLength > 0 ? (accumulatedLength / totalLength) * TextureTiling : t,

            TextureWrapMode.RepeatPerSegment => index, // Each segment gets 0 to 1

            _ => t
        };
    }
}

public enum TextureWrapMode
{
    /// <summary>Stretch texture from start to end (0 to 1)</summary>
    Stretch,

    /// <summary>Tile texture based on distance along the line</summary>
    Tile,

    /// <summary>Repeat texture for each point (creates 0,1,2,3... pattern)</summary>
    RepeatPerSegment
}
