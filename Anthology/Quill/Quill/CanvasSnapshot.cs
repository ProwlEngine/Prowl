// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Quill;

/// <summary>
/// Finished geometry recorded by <see cref="Canvas.BeginSnapshot"/> and <see cref="Canvas.EndSnapshot"/>,
/// which <see cref="Canvas.DrawSnapshot"/> appends again without tessellating anything.
/// Keep one instance per cached item, its buffers are reused and only ever grow. A snapshot only
/// replays on the canvas that recorded it, since its text points into that canvas' font atlas.
/// </summary>
public sealed class CanvasSnapshot
{
    internal struct Segment
    {
        public int ElementCount;
        public Brush Brush;
        public Transform2D Scissor;
        public Float2 ScissorExtent;
        public object? FontAtlas;
        public TextEffect TextEffect;

        // Split from the draw call before it only because a new one was requested.
        public bool Forced;
    }

    internal Vertex[] _vertices = Array.Empty<Vertex>();
    internal uint[] _indices = Array.Empty<uint>();
    internal Segment[] _segments = Array.Empty<Segment>();
    internal int _vertexCountInternal;
    internal int _indexCountInternal;
    internal int _segmentCount;

    internal Canvas? _owner;

    // The state the geometry was baked against. Replay needs the same linear transform, scale,
    // alpha and brush, and only the translation is allowed to differ.
    internal float _originX, _originY;
    internal float _a, _b, _c, _d;
    internal float _framebufferScale;
    internal float _globalAlpha;
    internal bool _antiAlias;
    internal Brush _incomingBrush;
    internal bool _incomingBrushIsPlain;
    internal Transform2D _incomingScissor;
    internal Float2 _incomingScissorExtent;

    internal bool _hasText;

    // A tessellated fill triangulates differently at different positions, so comparisons of
    // snapshots holding one fall back to the area covered.
    internal bool _hasTessellation;
    internal int _atlasVersion;
    internal object? _endFontAtlas;
    internal TextEffect _endTextEffect;
    internal bool _hasCustomShader;
    internal bool _endsWithNewDrawCallRequest;

    // Set when the drawing replaced state outright (transform, scissor, texture mapping) instead
    // of building on what it was handed, so it only reproduces where it was recorded.
    internal bool _pinned;

    /// <summary>True when the last capture succeeded and can be replayed.</summary>
    public bool IsValid { get; internal set; }

    /// <summary>Number of vertices recorded.</summary>
    public int VertexCount => _vertexCountInternal;

    /// <summary>Number of indices recorded.</summary>
    public int IndexCount => _indexCountInternal;

    /// <summary>Discards the recorded geometry so the next <see cref="Canvas.DrawSnapshot"/> fails.</summary>
    public void Invalidate() => IsValid = false;

    internal void EnsureCapacity(int vertices, int indices)
    {
        if (_vertices.Length < vertices)
            _vertices = new Vertex[Grow(_vertices.Length, vertices)];
        if (_indices.Length < indices)
            _indices = new uint[Grow(_indices.Length, indices)];
    }

    internal void AddSegment(in Segment segment)
    {
        if (_segmentCount == _segments.Length)
            Array.Resize(ref _segments, Math.Max(4, _segments.Length * 2));
        _segments[_segmentCount++] = segment;
    }

    // Drops references to textures, shaders and atlases from segments past the current count.
    internal void TrimSegments(int previousCount)
    {
        if (previousCount > _segmentCount)
            Array.Clear(_segments, _segmentCount, previousCount - _segmentCount);
    }

    /// <summary>
    /// Checks that two recordings of the same drawing match, allowing for them having been recorded
    /// at different anchors. Returns null when they match, otherwise a description of the first
    /// difference. Positions may differ by <paramref name="tolerance"/> pixels. Recordings holding
    /// a tessellated fill are compared by the area they cover, since the triangulation depends on
    /// where the fill was drawn.
    /// </summary>
    public static string? Compare(CanvasSnapshot expected, CanvasSnapshot actual, float tolerance = 0.01f)
    {
        if (!expected.IsValid || !actual.IsValid)
            return "one of the recordings is not valid";
        if (expected._framebufferScale != actual._framebufferScale)
            return "recorded at different framebuffer scales";

        if (expected._segmentCount != actual._segmentCount)
            return $"{expected._segmentCount} draw segments against {actual._segmentCount}";
        for (int i = 0; i < expected._segmentCount; i++)
        {
            ref Segment e = ref expected._segments[i];
            ref Segment a = ref actual._segments[i];
            if (e.Brush.Type != a.Brush.Type || !ReferenceEquals(e.Brush.Texture, a.Brush.Texture) || !ReferenceEquals(e.Brush.Shader, a.Brush.Shader))
                return $"segment {i} draws with a different brush";
            if (!expected._hasTessellation && !actual._hasTessellation && e.ElementCount != a.ElementCount)
                return $"segment {i} holds {e.ElementCount} indices against {a.ElementCount}";
        }

        if (expected._hasTessellation || actual._hasTessellation)
        {
            double areaE = CoveredArea(expected), areaA = CoveredArea(actual);
            double allowed = Math.Max(1.0, Math.Max(areaE, areaA) * 1e-3);
            return Math.Abs(areaE - areaA) <= allowed ? null : $"covers {areaE:F1} square pixels against {areaA:F1}";
        }

        if (expected._vertexCountInternal != actual._vertexCountInternal)
            return $"{expected._vertexCountInternal} vertices against {actual._vertexCountInternal}";
        if (expected._indexCountInternal != actual._indexCountInternal)
            return $"{expected._indexCountInternal} indices against {actual._indexCountInternal}";

        for (int i = 0; i < expected._indexCountInternal; i++)
        {
            if (expected._indices[i] != actual._indices[i])
                return $"index {i} is {expected._indices[i]} against {actual._indices[i]}";
        }

        // Brought to the same anchor, in pixels.
        float dx = (expected._originX - actual._originX) * expected._framebufferScale;
        float dy = (expected._originY - actual._originY) * expected._framebufferScale;
        float tol = tolerance * expected._framebufferScale;
        for (int i = 0; i < expected._vertexCountInternal; i++)
        {
            ref Vertex e = ref expected._vertices[i];
            ref Vertex a = ref actual._vertices[i];
            if (Math.Abs(e.X - (a.X + dx)) > tol || Math.Abs(e.Y - (a.Y + dy)) > tol)
                return $"vertex {i} sits at ({e.X}, {e.Y}) against ({a.X + dx}, {a.Y + dy})";
            if (e.U != a.U || e.V != a.V)
                return $"vertex {i} has uv ({e.U}, {e.V}) against ({a.U}, {a.V})";
            if (e.R != a.R || e.G != a.G || e.B != a.B || e.A != a.A)
                return $"vertex {i} has a different color";
        }

        return null;
    }

    private static double CoveredArea(CanvasSnapshot s)
    {
        double area = 0;
        for (int i = 0; i + 2 < s._indexCountInternal; i += 3)
        {
            ref Vertex a = ref s._vertices[s._indices[i]];
            ref Vertex b = ref s._vertices[s._indices[i + 1]];
            ref Vertex c = ref s._vertices[s._indices[i + 2]];
            area += Math.Abs(((double)b.X - a.X) * ((double)c.Y - a.Y) - ((double)b.Y - a.Y) * ((double)c.X - a.X)) * 0.5;
        }
        return area;
    }

    private static int Grow(int current, int needed)
    {
        int capacity = Math.Max(current, 16);
        while (capacity < needed)
            capacity *= 2;
        return capacity;
    }
}
