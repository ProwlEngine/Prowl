// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Quill.External.LibTessDotNet;
using Prowl.Vector;

namespace Prowl.Quill;

// Fills for paths of any shape. The path is first cut into triangles over a list of points, where the
// boundary corners come first and link to the next corner along the edge with the inside on the left.
// A point the outline passes through more than once holds one corner per pass. The mesh is then
// written with the corners pulled in half a pixel and a ribbon fading out to half a pixel past the edge.
public partial class Canvas
{
    private const float MaxMiterLength = 4f;
    private const float MaxMiterCos = 2f / (MaxMiterLength * MaxMiterLength) - 1f;

    // Twice the area, in square pixels, a core triangle may flip by before its corners are moved back.
    private const float FlipTolerance = 0.02f;

    private readonly GeometryBuffer<Float2> _meshPoints = new();
    private readonly GeometryBuffer<int> _meshNext = new();
    private readonly GeometryBuffer<int> _meshTriangles = new();
    private int _meshCorners;

    private readonly ScratchBuffer<Float2> _cornerDirections = new();
    private readonly ScratchBuffer<Float2> _cornerMiters = new();
    private readonly ScratchBuffer<Float2> _corePoints = new();
    private readonly ScratchBuffer<int> _sweepOrder = new();
    private readonly ScratchBuffer<int> _sweepStack = new();
    private readonly Tess _tess = new Tess();

    /// <summary>
    /// Fills paths of any shape, including concave, self-intersecting and multi-part ones, with
    /// anti-aliased edges. Supports both OddEven and NonZero winding rules.
    /// </summary>
    public void FillComplexAA() => FillAnyShape(_antiAlias);

    /// <summary>
    /// Fills paths of any shape, including concave, self-intersecting and multi-part ones, without
    /// anti-aliasing. Supports both OddEven and NonZero winding rules.
    /// </summary>
    public void FillComplex() => FillAnyShape(false);

    private void FillAnyShape(bool antiAlias)
    {
        if (_subPaths.Count == 0)
            return;

        _tessellations++;
        if (_subPaths.Count != 1 || !TriangulateOutline(_subPaths[0].Points))
            TessellatePath();

        if (_meshTriangles._count > 0)
            EmitMesh(antiAlias);
    }

    /// <summary>Loads a contour in pixels without repeated points, and returns how many are left.</summary>
    private int LoadContour(List<Float2> points)
    {
        _meshPoints.Clear();
        _meshPoints.Reserve(points.Count + 1);
        Float2[] ring = _meshPoints._array;
        int count = 0;
        for (int i = 0; i < points.Count; i++)
        {
            Float2 p = TransformPoint(points[i]);
            if (count == 0 || Float2.LengthSquared(p - ring[count - 1]) > 1e-6f)
                ring[count++] = p;
        }
        while (count > 1 && Float2.LengthSquared(ring[0] - ring[count - 1]) <= 1e-6f)
            count--;

        _meshPoints._count = count;
        return count;
    }

    private void TessellatePath()
    {
        foreach (SubPath path in _subPaths)
        {
            if (LoadContour(path.Points) >= 3)
                _tess.AddContour(_meshPoints.AsReadOnlySpan());
        }

        WindingRule rule = _state._fillMode == WindingMode.OddEven ? WindingRule.EvenOdd : WindingRule.NonZero;
        _meshCorners = _tess.TessellateFill(rule, _meshPoints, _meshNext, _meshTriangles);
    }

    /// <summary>
    /// Triangulates the common single outlines in linear time. Returns false when the outline needs the
    /// full tessellator, which includes every outline that crosses itself.
    /// </summary>
    private bool TriangulateOutline(List<Float2> points)
    {
        _meshTriangles.Clear();
        int count = LoadContour(points);
        if (count < 3)
            return true;

        Span<Float2> ring = _meshPoints._array.AsSpan(0, count);
        Float2 origin = ring[0];
        float area = 0;
        for (int i = 2; i < count; i++)
            area += Cross(origin, ring[i - 1], ring[i]);
        if (area < 0)
            ring.Reverse();

        if (!FanFromCenter(count) && !SweepMonotone(count))
            return false;

        _meshCorners = count;
        _meshNext.Clear();
        _meshNext.Reserve(count);
        for (int i = 0; i < count; i++)
            _meshNext._array[i] = i + 1 == count ? 0 : i + 1;
        _meshNext._count = count;
        return true;
    }

    /// <summary>Fans an outline from its center, for outlines whose every point is visible from there.</summary>
    private bool FanFromCenter(int count)
    {
        Float2[] ring = _meshPoints._array;
        Float2 center = Float2.Zero;
        for (int i = 0; i < count; i++)
            center += ring[i];
        center /= (float)count;

        // Turning the same way all along, and only once around.
        int turns = 0;
        Float2 a = ring[count - 1];
        for (int i = 0; i < count; i++)
        {
            Float2 b = ring[i];
            if (!(Cross(center, a, b) > 1e-3f))
                return false;
            if (a.Y < center.Y && b.Y >= center.Y && ++turns > 1)
                return false;
            a = b;
        }

        _meshPoints._array[count] = center;
        _meshPoints._count = count + 1;

        _meshTriangles.Reserve(count * 3);
        int[] triangles = _meshTriangles._array;
        int t = 0;
        for (int i = 0; i < count; i++)
        {
            triangles[t++] = count;
            triangles[t++] = i;
            triangles[t++] = i + 1 == count ? 0 : i + 1;
        }
        _meshTriangles._count = t;
        return true;
    }

    /// <summary>
    /// Triangulates an outline made of a lower and an upper side that both run left to right, like the
    /// area under a curve. Lower means smaller Y here, the side the outline follows rightwards.
    /// </summary>
    private bool SweepMonotone(int count)
    {
        ReadOnlySpan<Float2> ring = _meshPoints._array.AsSpan(0, count);
        int left = 0, right = 0;
        for (int i = 1; i < count; i++)
        {
            if (IsBefore(ring[i], ring[left])) left = i;
            if (IsBefore(ring[right], ring[i])) right = i;
        }
        for (int i = left; i != right;)
        {
            int next = i + 1 == count ? 0 : i + 1;
            if (!IsBefore(ring[i], ring[next])) return false;
            i = next;
        }
        for (int i = right; i != left;)
        {
            int next = i + 1 == count ? 0 : i + 1;
            if (!IsBefore(ring[next], ring[i])) return false;
            i = next;
        }

        // Merge both sides into sweep order, upper points stored as their complement, checking that the sides never cross.
        Span<int> order = _sweepOrder.GetSpan(count);
        order[0] = left;
        int lowerLast = left, upperLast = left;
        int lower = left + 1 == count ? 0 : left + 1;
        int upper = left == 0 ? count - 1 : left - 1;
        for (int i = 1; i < count - 1; i++)
        {
            bool takeLower = upper == right || (lower != right && IsBefore(ring[lower], ring[upper]));
            if (takeLower)
            {
                if (SideOf(ring[upperLast], ring[upper], ring[lower]) > 0) return false;
                order[i] = lower;
                lowerLast = lower;
                lower = lower + 1 == count ? 0 : lower + 1;
            }
            else
            {
                if (SideOf(ring[lowerLast], ring[lower], ring[upper]) < 0) return false;
                order[i] = ~upper;
                upperLast = upper;
                upper = upper == 0 ? count - 1 : upper - 1;
            }
        }

        _meshTriangles.Reserve((count - 2) * 3);
        Span<int> stack = _sweepStack.GetSpan(count);
        int depth = 0;
        stack[depth++] = left;
        stack[depth++] = order[1] < 0 ? ~order[1] : order[1];
        bool stackIsUpper = order[1] < 0;
        for (int i = 2; i < count - 1; i++)
        {
            bool isUpper = order[i] < 0;
            int point = isUpper ? ~order[i] : order[i];
            int top = stack[depth - 1];
            if (isUpper != stackIsUpper)
            {
                FanStack(stack[..depth], point, stackIsUpper);
                depth = 0;
                stack[depth++] = top;
                stackIsUpper = isUpper;
            }
            else
            {
                while (depth > 1)
                {
                    int before = stack[depth - 2];
                    float turn = Cross(ring[before], ring[stack[depth - 1]], ring[point]);
                    if (isUpper ? turn >= 0 : turn <= 0)
                        break;
                    AddMeshTriangle(before, stack[depth - 1], point, isUpper);
                    depth--;
                }
            }
            stack[depth++] = point;
        }
        FanStack(stack[..depth], right, stackIsUpper);
        return true;
    }

    private void FanStack(ReadOnlySpan<int> stack, int point, bool isUpper)
    {
        for (int i = 1; i < stack.Length; i++)
            AddMeshTriangle(stack[i - 1], stack[i], point, isUpper);
    }

    private void AddMeshTriangle(int a, int b, int c, bool flip)
    {
        _meshTriangles.Add(flip ? b : a);
        _meshTriangles.Add(flip ? a : b);
        _meshTriangles.Add(c);
    }

    private static bool IsBefore(Float2 a, Float2 b) => a.X < b.X || (a.X == b.X && a.Y <= b.Y);

    private static float Cross(Float2 a, Float2 b, Float2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    // The side of the line from a to b that p is on, counting anything within a hair of the line as on it.
    private static int SideOf(Float2 a, Float2 b, Float2 p)
    {
        float cross = Cross(a, b, p);
        float tolerance = 1e-3f * (1f + MathF.Abs(b.X - a.X) + MathF.Abs(b.Y - a.Y));
        return cross > tolerance ? 1 : cross < -tolerance ? -1 : 0;
    }

    private void EmitMesh(bool antiAlias)
    {
        int pointCount = _meshPoints._count;
        int corners = antiAlias ? _meshCorners : 0;
        ReadOnlySpan<Float2> points = _meshPoints.AsReadOnlySpan();
        ReadOnlySpan<int> next = _meshNext.AsReadOnlySpan();
        Span<int> triangles = _meshTriangles.AsSpan();
        ReadOnlySpan<Float2> core = points;
        ReadOnlySpan<Float2> miters = default;
        float coverage = 1f;
        if (antiAlias)
        {
            miters = ComputeCornerMiters(points, next, out float perimeter);
            core = InsetCore(points, miters, triangles, out float area);
            if (area < perimeter)
                coverage = ThinCoverage(points, core, miters, next, triangles, area);
        }

        Color32 color = PremultiplyColor(_state._fillColor);
        int firstVertex = _vertices._count;
        _vertices.Reserve(pointCount + corners);
        Span<Vertex> vertices = _vertices._array.AsSpan(firstVertex, pointCount + corners);
        Float2 coreUV = new Float2(coverage, 0f);
        for (int i = 0; i < pointCount; i++)
            vertices[i] = new Vertex(core[i], coreUV, color);
        for (int i = 0; i < corners; i++)
            vertices[pointCount + i] = new Vertex(points[i] + miters[i], Float2.Zero, color);
        _vertices._count += vertices.Length;

        int indexCount = triangles.Length + corners * 6;
        _indices.Reserve(indexCount);
        Span<uint> indices = _indices._array.AsSpan(_indices._count, indexCount);
        uint inner = (uint)firstVertex, outer = (uint)(firstVertex + pointCount);
        int n = 0;
        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            indices[n++] = inner + (uint)triangles[i];
            indices[n++] = inner + (uint)triangles[i + 2];
            indices[n++] = inner + (uint)triangles[i + 1];
        }
        for (int i = 0; i < corners; i++)
        {
            uint a = (uint)i, b = (uint)next[i];
            indices[n++] = inner + a; indices[n++] = outer + b; indices[n++] = outer + a;
            indices[n++] = inner + a; indices[n++] = inner + b; indices[n++] = outer + b;
        }
        _indices._count += indexCount;

        AddTriangleCount(indexCount / 3);
    }

    /// <summary>The offset from each corner to the outer edge of the fringe, half a pixel off both edges meeting there.</summary>
    private Span<Float2> ComputeCornerMiters(ReadOnlySpan<Float2> points, ReadOnlySpan<int> next, out float perimeter)
    {
        Span<Float2> directions = _cornerDirections.GetSpan(next.Length);
        perimeter = 0;
        for (int i = 0; i < next.Length; i++)
        {
            Float2 edge = points[next[i]] - points[i];
            float length = MathF.Sqrt(edge.X * edge.X + edge.Y * edge.Y);
            perimeter += length;
            directions[i] = length > 1e-6f ? edge / length : Float2.Zero;
        }

        Span<Float2> miters = _cornerMiters.GetSpan(next.Length);
        for (int i = 0; i < next.Length; i++)
        {
            int corner = next[i];
            Float2 a = directions[i], b = directions[corner];
            float cos = a.X * b.X + a.Y * b.Y;
            if (cos > MaxMiterCos)
            {
                float scale = 0.5f / (1f + cos);
                miters[corner] = new Float2((a.Y + b.Y) * scale, (-a.X - b.X) * scale);
            }
            else
            {
                // Too sharp for a full miter, so it is cut short along the way the corner points.
                Float2 tip = a - b;
                float scale = 0.5f * MaxMiterLength / Float2.Length(tip);
                miters[corner] = tip * (a.X * b.Y - a.Y * b.X >= 0 ? scale : -scale);
            }
        }
        return miters;
    }

    /// <summary>
    /// Pulls every corner in by its miter. Slivers that turn over from it trade a side with their neighbour,
    /// and where the shape is too thin to hold the inset the corners involved are pulled in less.
    /// </summary>
    /// <param name="points">The corners, then the points inside the shape.</param>
    /// <param name="miters">The offset outwards of each corner.</param>
    /// <param name="triangles">The triangles over the points.</param>
    /// <param name="area">Twice the area of the shape.</param>
    private Span<Float2> InsetCore(ReadOnlySpan<Float2> points, ReadOnlySpan<Float2> miters, Span<int> triangles, out float area)
    {
        Span<Float2> core = _corePoints.GetSpan(points.Length);
        points.CopyTo(core);
        for (int i = 0; i < miters.Length; i++)
            core[i] -= miters[i];

        area = 0;
        bool flipped = false;
        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            area += Cross(points[a], points[b], points[c]);
            flipped |= Cross(core[a], core[b], core[c]) < -FlipTolerance;
        }

        if (flipped)
            flipped = !SwapFlippedSlivers(core, triangles);

        for (int pass = 0; flipped && pass < 16; pass++)
        {
            flipped = false;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                if (Cross(core[a], core[b], core[c]) >= -FlipTolerance)
                    continue;

                // The corners moved the furthest give way first, which leaves the longer edges at the tip straight.
                float insetA = Float2.LengthSquared(points[a] - core[a]);
                float insetB = Float2.LengthSquared(points[b] - core[b]);
                float insetC = Float2.LengthSquared(points[c] - core[c]);
                float limit = MathF.Max(insetA, MathF.Max(insetB, insetC)) * 0.95f;
                if (limit == 0f)
                    continue;

                if (insetA >= limit) core[a] = ReduceInset(points[a], core[a], insetA);
                if (insetB >= limit) core[b] = ReduceInset(points[b], core[b], insetB);
                if (insetC >= limit) core[c] = ReduceInset(points[c], core[c], insetC);
                flipped = true;
            }
        }
        return core;
    }

    private static Float2 ReduceInset(Float2 point, Float2 inset, float distanceSquared)
        => distanceSquared < 0.01f ? point : (point + inset) * 0.5f;

    /// <summary>Replaces each turned over triangle and the neighbour on its longest side with the two triangles across that side. Returns whether none are left.</summary>
    private static bool SwapFlippedSlivers(ReadOnlySpan<Float2> core, Span<int> triangles)
    {
        int swapsLeft = 64;
        bool clean = false;
        for (int pass = 0; pass < 4 && !clean; pass++)
        {
            clean = true;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                float area = Cross(core[a], core[b], core[c]);
                if (area >= -FlipTolerance)
                    continue;

                clean = false;
                float ab = Float2.LengthSquared(core[b] - core[a]), bc = Float2.LengthSquared(core[c] - core[b]), ca = Float2.LengthSquared(core[a] - core[c]);
                if (bc >= ab && bc >= ca) (a, b, c) = (b, c, a);
                else if (ca >= ab && ca >= bc) (a, b, c) = (c, a, b);

                if (swapsLeft-- == 0)
                    return false;
                int neighbour = FindEdge(triangles, i, b, a, out int d);
                if (neighbour < 0 || Cross(core[a], core[d], core[c]) <= area || Cross(core[d], core[b], core[c]) <= area)
                    continue;

                triangles[i] = a; triangles[i + 1] = d; triangles[i + 2] = c;
                triangles[neighbour] = d; triangles[neighbour + 1] = b; triangles[neighbour + 2] = c;
            }
        }
        return clean;
    }

    /// <summary>Finds the triangle with an edge, looking outwards from another one since neighbours tend to be close.</summary>
    private static int FindEdge(ReadOnlySpan<int> triangles, int start, int from, int to, out int opposite)
    {
        for (int step = 1; step < triangles.Length / 3 * 2; step++)
        {
            int i = start + ((step & 1) != 0 ? (step + 1) / 2 : -step / 2) * 3;
            if (i < 0 || i + 2 >= triangles.Length)
                continue;

            int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            if (a == from && b == to) { opposite = c; return i; }
            if (b == from && c == to) { opposite = a; return i; }
            if (c == from && a == to) { opposite = b; return i; }
        }
        opposite = -1;
        return -1;
    }

    /// <summary>
    /// The peak coverage for a shape thinner than a pixel, chosen so the mesh covers as much as the
    /// shape does and it fades out as it gets thinner.
    /// </summary>
    private static float ThinCoverage(ReadOnlySpan<Float2> points, ReadOnlySpan<Float2> core, ReadOnlySpan<Float2> miters,
                                      ReadOnlySpan<int> next, ReadOnlySpan<int> triangles, float area)
    {
        float covered = 0;
        for (int i = 0; i + 2 < triangles.Length; i += 3)
            covered += MathF.Abs(Cross(core[triangles[i]], core[triangles[i + 1]], core[triangles[i + 2]]));
        for (int i = 0; i < next.Length; i++)
        {
            int j = next[i];
            Float2 outerA = points[i] + miters[i], outerB = points[j] + miters[j];
            covered += MathF.Abs(Cross(core[i], outerB, outerA)) / 3f + MathF.Abs(Cross(core[i], core[j], outerB)) * 2f / 3f;
        }
        return covered > area ? MathF.Max(0f, area / covered) : 1f;
    }
}
