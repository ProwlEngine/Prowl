// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>
/// Fills the area inside closed loops of edges with triangles, using a constrained Delaunay triangulation. Loops can have
/// others inside them as holes, and can touch or cross.
/// </summary>
/// <remarks>
/// Points are moved to a grid of whole numbers, so that every test is exact. The triangles always have exactly the loops as
/// their outline: each edge of a loop is on one triangle, and any other edge is on as many one way round as the other. A
/// mesh with a hole in the shape of the loops is therefore closed by them.
/// </remarks>
internal sealed class LoopTriangulator
{
    // Coordinates stay within 2^27 with the corners around them, so that differences are below 2^29.
    private const double GridHalfSize = 1 << 26;
    private const long Corner = 1 << 27;

    /// <summary>The first four vertices are a square around everything.</summary>
    private const int Corners = 4;

    // Half-edges, three in a row per triangle. Each runs from its vertex to that of the next one.
    private readonly List<int> _from = [];
    /// <summary>The half-edge the other way, or -1 on the outside.</summary>
    private readonly List<int> _twin = [];
    /// <summary>How many times the loops run along it, less how many times they run the other way.</summary>
    private readonly List<int> _loops = [];

    private readonly List<(long X, long Y)> _vertices = [];
    private readonly List<int> _anyEdge = [];
    private readonly Stack<int> _toCheck = new();
    private readonly Stack<(int A, int B, int Count)> _edges = new();

    private readonly List<int> _triangles = [];
    private readonly List<Double2> _added = [];
    /// <summary>The vertex for each point.</summary>
    private readonly int[] _pointOf;
    private readonly Double2 _center;
    private readonly double _step;
    private int _last;

    /// <summary>
    /// Fills the area to the left of loops of edges, so triangles are counter-clockwise where a loop is.
    /// </summary>
    /// <param name="points">The corners of the loops.</param>
    /// <param name="edges">Each runs from A to B and counts as that many.</param>
    /// <param name="triangles">Three indices per triangle. Those past the end of <paramref name="points"/> are <paramref name="added"/>.</param>
    /// <param name="added">Points where loops cross.</param>
    /// <param name="sameAs">For each point, the one that is used in its place. They differ when points are in the same place.</param>
    /// <returns>False if the loops cross too often.</returns>
    public static bool Fill(ReadOnlySpan<Double2> points, List<(int A, int B, int Count)> edges, out List<int> triangles, out List<Double2> added, out int[] sameAs)
    {
        var triangulator = new LoopTriangulator(points);
        bool filled = triangulator.AddEdges(edges);
        if (filled) triangulator.Collect();
        triangles = triangulator._triangles;
        added = triangulator._added;
        sameAs = triangulator._pointOf;
        return filled;
    }

    private static (Double2 Center, double Step) Grid(ReadOnlySpan<Double2> points)
    {
        double minX = double.PositiveInfinity, minY = minX, maxX = double.NegativeInfinity, maxY = maxX;
        foreach (Double2 p in points)
        {
            (minX, maxX) = (Math.Min(minX, p.X), Math.Max(maxX, p.X));
            (minY, maxY) = (Math.Min(minY, p.Y), Math.Max(maxY, p.Y));
        }
        double size = Math.Max(maxX - minX, maxY - minY);
        return (new Double2((minX + maxX) / 2, (minY + maxY) / 2), size > 0 ? size / (2 * GridHalfSize) : 1);
    }

    private static (long X, long Y) ToGrid(Double2 p, Double2 center, double step)
        => ((long)Math.Round((p.X - center.X) / step), (long)Math.Round((p.Y - center.Y) / step));

    private LoopTriangulator(ReadOnlySpan<Double2> points)
    {
        (_center, _step) = Grid(points);
        _vertices.AddRange([(-Corner, -Corner), (Corner, -Corner), (Corner, Corner), (-Corner, Corner)]);
        _anyEdge.AddRange([0, 1, 2, 5]);
        _from.AddRange([0, 1, 2, 0, 2, 3]);
        _twin.AddRange([-1, -1, 3, 2, -1, -1]);
        _loops.AddRange([0, 0, 0, 0, 0, 0]);

        // In rows of cells, each going the other way to the last, so that the search for a point starts near it.
        var place = new (long X, long Y)[points.Length];
        var order = new int[points.Length];
        var key = new (long, long)[points.Length];
        double rows = Math.Max(1, Math.Sqrt(points.Length / 2.0));
        for (int i = 0; i < points.Length; i++)
        {
            place[i] = ToGrid(points[i], _center, _step);
            long row = (long)((place[i].Y + GridHalfSize) / (2 * GridHalfSize) * rows);
            (order[i], key[i]) = (i, (row, (row & 1) == 0 ? place[i].X : -place[i].X));
        }
        Array.Sort(key, order);

        _pointOf = new int[points.Length];
        foreach (int i in order) _pointOf[i] = Insert(place[i]);
    }

    private static int Next(int edge) => edge % 3 == 2 ? edge - 2 : edge + 1;
    private static int Previous(int edge) => edge % 3 == 0 ? edge + 2 : edge - 1;

    /// <summary>Above 0 if <paramref name="c"/> is to the left of the line from <paramref name="a"/> to <paramref name="b"/>.</summary>
    private long Side(int a, int b, int c) => Side(_vertices[a], _vertices[b], _vertices[c]);

    private static long Side((long X, long Y) a, (long X, long Y) b, (long X, long Y) c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private bool InCircle(int a, int b, int c, int d)
    {
        (long x, long y) = _vertices[d];
        long ax = _vertices[a].X - x, ay = _vertices[a].Y - y;
        long bx = _vertices[b].X - x, by = _vertices[b].Y - y;
        long cx = _vertices[c].X - x, cy = _vertices[c].Y - y;
        long bc = bx * cy - by * cx, ca = cx * ay - cy * ax, ab = ax * by - ay * bx;
        long aa = ax * ax + ay * ay, bb = bx * bx + by * by, cc = cx * cx + cy * cy;

        double rough = (double)aa * bc + (double)bb * ca + (double)cc * ab;
        double largest = (double)aa * Math.Abs(bc) + (double)bb * Math.Abs(ca) + (double)cc * Math.Abs(ab);
        if (Math.Abs(rough) > 1e-14 * largest) return rough > 0;
        return (Int128)aa * bc + (Int128)bb * ca + (Int128)cc * ab > 0;
    }

    private void Link(int edge, int twin, int loops)
    {
        _twin[edge] = twin;
        _loops[edge] = loops;
        if (twin >= 0) _twin[twin] = edge;
    }

    /// <summary>Turns the edge between two triangles into the other diagonal of the shape they make.</summary>
    private void Flip(int e)
    {
        int f = _twin[e];
        int e1 = Next(e), e2 = Previous(e), f1 = Next(f), f2 = Previous(f);
        int a = _from[e], b = _from[f], c = _from[e2], d = _from[f2];
        (int twinBC, int loopsBC, int twinCA, int loopsCA) = (_twin[e1], _loops[e1], _twin[e2], _loops[e2]);
        (int twinAD, int loopsAD, int twinDB, int loopsDB) = (_twin[f1], _loops[f1], _twin[f2], _loops[f2]);

        (_from[e], _from[e1], _from[e2]) = (d, c, a);
        (_from[f], _from[f1], _from[f2]) = (c, d, b);
        Link(e, f, 0);
        Link(f, e, 0);
        Link(e1, twinCA, loopsCA);
        Link(e2, twinAD, loopsAD);
        Link(f1, twinDB, loopsDB);
        Link(f2, twinBC, loopsBC);
        (_anyEdge[a], _anyEdge[b], _anyEdge[c], _anyEdge[d]) = (e2, f2, f, e);
    }

    /// <summary>Adds a vertex, or finds the one that is already there.</summary>
    private int Insert((long X, long Y) place)
    {
        int t = Find(place);
        int on = -1;
        for (int e = t; e < t + 3; e++)
        {
            if (_vertices[_from[e]] == place) return _from[e];
            if (Side(_vertices[_from[e]], _vertices[_from[Next(e)]], place) == 0) on = e;
        }

        int p = _vertices.Count;
        _vertices.Add(place);

        if (on >= 0 && _loops[on] != 0)
        {
            SplitEdge(_from[on], _from[Next(on)], p, _loops[on]);
            _loops[_twin[on]] = 0;
            _loops[on] = 0;
        }

        // The triangle becomes three. If the point is on an edge, one of them is flat until that edge is flipped.
        int a = _from[t], b = _from[t + 1], c = _from[t + 2];
        (int twinBC, int loopsBC, int twinCA, int loopsCA) = (_twin[t + 1], _loops[t + 1], _twin[t + 2], _loops[t + 2]);
        int u = _from.Count, v = u + 3;
        _from[t + 2] = p;
        _from.AddRange([b, c, p, c, a, p]);
        _twin.AddRange([-1, -1, -1, -1, -1, -1]);
        _loops.AddRange([0, 0, 0, 0, 0, 0]);
        Link(u, twinBC, loopsBC);
        Link(v, twinCA, loopsCA);
        Link(t + 1, u + 2, 0);
        Link(u + 1, v + 2, 0);
        Link(v + 1, t + 2, 0);
        _loops[t + 2] = _loops[u + 2] = _loops[v + 2] = 0;
        (_anyEdge[a], _anyEdge[b], _anyEdge[c]) = (t, u, v);
        _anyEdge.Add(t + 2);

        if (on >= 0)
        {
            int e = on == t ? t : on == t + 1 ? u : v;
            _toCheck.Push(e == t ? u : t);
            _toCheck.Push(e == v ? u : v);
            Flip(e);
            _toCheck.Push(Previous(e));
            _toCheck.Push(Next(_twin[e]));
        }
        else
        {
            _toCheck.Push(t);
            _toCheck.Push(u);
            _toCheck.Push(v);
        }

        // Each of these is across from the new vertex.
        while (_toCheck.TryPop(out int e))
        {
            int f = _twin[e];
            if (f < 0 || _loops[e] != 0 || !InCircle(_from[e], _from[f], p, _from[Previous(f)])) continue;
            Flip(e);
            _toCheck.Push(Previous(e));
            _toCheck.Push(Next(f));
        }
        _last = _anyEdge[p] / 3 * 3;
        return p;
    }

    /// <summary>The first half-edge of the triangle a place is in.</summary>
    private int Find((long X, long Y) place)
    {
        int t = _last;
        for (int steps = 0; steps < _from.Count; steps++)
        {
            int e = t;
            while (e < t + 3 && Side(_vertices[_from[e]], _vertices[_from[Next(e)]], place) >= 0) e++;
            if (e == t + 3) return t;
            t = _twin[e] / 3 * 3;
        }

        // The walk can only go round in circles once loops have been added.
        for (t = 0; t < _from.Count; t += 3)
            if (Side(_vertices[_from[t]], _vertices[_from[t + 1]], place) >= 0
                && Side(_vertices[_from[t + 1]], _vertices[_from[t + 2]], place) >= 0
                && Side(_vertices[_from[t + 2]], _vertices[_from[t]], place) >= 0)
                return t;
        throw new InvalidOperationException("The place is outside the grid.");
    }

    private bool AddEdges(List<(int A, int B, int Count)> edges)
    {
        foreach ((int a, int b, int count) in edges)
            if (_pointOf[a] != _pointOf[b])
                _edges.Push((_pointOf[a], _pointOf[b], count));

        int left = 1000 + 100 * edges.Count;
        while (_edges.TryPop(out (int A, int B, int Count) edge))
        {
            if (left-- == 0) return false;
            AddEdge(edge.A, edge.B, edge.Count);
        }
        return true;
    }

    /// <summary>
    /// Runs an edge of a loop through another vertex. The triangle between the two ways, which has no area to speak of,
    /// makes up the difference.
    /// </summary>
    private void SplitEdge(int a, int b, int through, int count)
    {
        if (through == a || through == b)
        {
            _edges.Push((a, b, count));
            return;
        }
        _edges.Push((a, through, count));
        _edges.Push((through, b, count));
        AddTriangle(a, b, through, count);
    }

    private void AddEdge(int a, int b, int count)
    {
        // Goes round a to the edge itself or the triangle that it leaves through.
        int e = _anyEdge[a], stop = e;
        do
        {
            int x = _from[Next(e)];
            if (x == b)
            {
                _loops[e] += count;
                _loops[_twin[e]] -= count;
                return;
            }
            if (IsOn(a, b, x))
            {
                SplitEdge(a, b, x, count);
                return;
            }
            if (Side(a, x, b) > 0 && Side(a, _from[Previous(e)], b) < 0 && !IsOn(a, b, _from[Previous(e)]))
            {
                FillAlong(a, b, e, count);
                return;
            }
            e = _twin[Previous(e)];
        }
        while (e != stop);
        throw new InvalidOperationException("The triangulation is broken.");
    }

    /// <summary>
    /// Replaces the triangles between two vertices with others that have the edge between them. <paramref name="first"/>
    /// runs from <paramref name="a"/>, in the triangle that the edge leaves it through.
    /// </summary>
    private void FillAlong(int a, int b, int first, int count)
    {
        // What is on either side of the edge, from a to b.
        List<int> left = [a, _from[Previous(first)]], right = [a, _from[Next(first)]];
        List<int> replaced = [first / 3];
        for (int crossed = Next(first); left[^1] != b;)
        {
            int f = _twin[crossed];
            if (_loops[crossed] != 0)
            {
                (int c, int d, int loops) = (_from[crossed], _from[f], _loops[crossed]);
                _loops[crossed] = _loops[f] = 0;
                int x = IsOn(c, d, a) ? a : IsOn(c, d, b) ? b : Insert(Crossing(a, b, c, d));
                SplitEdge(c, d, x, loops);
                SplitEdge(a, b, x, count);
                return;
            }

            replaced.Add(f / 3);
            int far = _from[Previous(f)];
            if (far == b)
            {
                left.Add(b);
                right.Add(b);
            }
            else if (IsOn(a, b, far))
            {
                SplitEdge(a, b, far, count);
                return;
            }
            else
            {
                bool isLeft = Side(a, b, far) > 0;
                (isLeft ? left : right).Add(far);
                crossed = isLeft ? Next(f) : Previous(f);
            }
        }

        var before = new Dictionary<(int, int), (int Twin, int Loops)>();
        foreach (int t in replaced)
            for (int e = 3 * t; e < 3 * t + 3; e++)
                before[(_from[e], _from[Next(e)])] = (_twin[e], _loops[e]);

        var corners = new List<int>();
        right.Reverse();
        FillSide(left, 0, left.Count - 1, corners);
        FillSide(right, 0, right.Count - 1, corners);

        var now = new Dictionary<(int, int), int>();
        for (int i = 0; i < corners.Count; i++)
        {
            int e = 3 * replaced[i / 3] + i % 3;
            _from[e] = corners[i];
            _anyEdge[corners[i]] = e;
            now[(corners[i], corners[Next(i)])] = e;
        }
        foreach (((int from, int to), int e) in now)
        {
            (int twin, int loops) = before.GetValueOrDefault((from, to));
            Link(e, now.TryGetValue((to, from), out int inside) ? inside : twin, loops);
        }

        int along = now[(a, b)];
        _loops[along] = count;
        _loops[_twin[along]] = -count;
    }

    /// <summary>Fills between the ends of part of a chain and the vertices between them, which are left of the line from start to end.</summary>
    private void FillSide(List<int> chain, int start, int end, List<int> corners)
    {
        if (end - start < 2) return;
        int best = start + 1;
        for (int i = start + 2; i < end; i++)
            if (InCircle(chain[start], chain[end], chain[best], chain[i])) best = i;
        corners.AddRange([chain[start], chain[end], chain[best]]);
        FillSide(chain, start, best, corners);
        FillSide(chain, best, end, corners);
    }

    /// <summary>
    /// Whether an edge should run through a vertex, as it is within two grid steps of it. With an exact test, edges that
    /// nearly coincide would cross again and again, since rounding moves each crossing a little.
    /// </summary>
    private bool IsOn(int a, int b, int vertex)
    {
        ((long X, long Y) p, (long X, long Y) q, (long X, long Y) r) = (_vertices[a], _vertices[b], _vertices[vertex]);
        double length = (double)(q.X - p.X) * (q.X - p.X) + (double)(q.Y - p.Y) * (q.Y - p.Y);
        double along = (double)(r.X - p.X) * (q.X - p.X) + (double)(r.Y - p.Y) * (q.Y - p.Y);
        double side = Side(p, q, r);
        return along > 0 && along < length && side * side <= 4 * length;
    }

    private (long, long) Crossing(int a, int b, int c, int d)
    {
        double along = (double)Side(c, d, a) / ((double)Side(c, d, a) - Side(c, d, b));
        return ((long)Math.Round(_vertices[a].X + along * (_vertices[b].X - _vertices[a].X)),
                (long)Math.Round(_vertices[a].Y + along * (_vertices[b].Y - _vertices[a].Y)));
    }

    /// <summary>Keeps the triangles that the loops go around, starting from outside where there are none.</summary>
    private void Collect()
    {
        int[] around = new int[_from.Count / 3];
        Array.Fill(around, int.MinValue);
        around[_anyEdge[0] / 3] = 0;
        _toCheck.Push(_anyEdge[0] / 3);
        while (_toCheck.TryPop(out int t))
            for (int e = 3 * t; e < 3 * t + 3; e++)
            {
                if (_twin[e] < 0 || around[_twin[e] / 3] != int.MinValue) continue;
                around[_twin[e] / 3] = around[t] - _loops[e];
                _toCheck.Push(_twin[e] / 3);
            }
        for (int t = 0; t < around.Length; t++) AddTriangle(_from[3 * t], _from[3 * t + 1], _from[3 * t + 2], around[t]);

        var pointFor = new int[_vertices.Count];
        Array.Fill(pointFor, -1);
        for (int i = 0; i < _pointOf.Length; i++)
        {
            if (pointFor[_pointOf[i]] < 0) pointFor[_pointOf[i]] = i;
            _pointOf[i] = pointFor[_pointOf[i]];
        }
        for (int i = 0; i < _triangles.Count; i++)
        {
            int vertex = _triangles[i];
            if (pointFor[vertex] < 0)
            {
                pointFor[vertex] = _pointOf.Length + _added.Count;
                _added.Add(new Double2(_center.X + _vertices[vertex].X * _step, _center.Y + _vertices[vertex].Y * _step));
            }
            _triangles[i] = pointFor[vertex];
        }
    }

    private void AddTriangle(int a, int b, int c, int count)
    {
        for (; count > 0; count--) _triangles.AddRange([a, b, c]);
        for (; count < 0; count++) _triangles.AddRange([a, c, b]);
    }
}
