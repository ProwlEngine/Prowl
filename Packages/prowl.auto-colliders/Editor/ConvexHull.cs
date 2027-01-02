// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>The smallest convex shape around a set of points.</summary>
public sealed class ConvexHull
{
    /// <summary>The corners. Every one is used by a triangle.</summary>
    public Double3[] Vertices { get; }

    /// <summary>Three per triangle, wound so that normals point outwards.</summary>
    public int[] Indices { get; }

    public double Volume { get; }

    internal ConvexHull(Double3[] vertices, int[] indices, double volume)
    {
        Vertices = vertices;
        Indices = indices;
        Volume = volume;
    }

    /// <summary>The hull of <paramref name="points"/>, or null if they are all in one plane. Safe to call from any thread.</summary>
    public static ConvexHull? Of(ReadOnlySpan<Double3> points)
    {
        ConvexHullBuilder builder = ConvexHullBuilder.ForThisThread;
        while (builder.Build(points))
        {
            if (builder.WithoutNeedlessCorners(points) is not { } fewer) return builder.ToHull(points);
            points = fewer;
        }
        return null;
    }

    /// <summary>Only the volume of the hull of <paramref name="points"/>, which is 0 if they are all in one plane.</summary>
    internal static double VolumeOf(ReadOnlySpan<Double3> points)
    {
        ConvexHullBuilder builder = ConvexHullBuilder.ForThisThread;
        return builder.Build(points) ? builder.Volume() : 0;
    }
}

/// <summary>
/// Quickhull. Points are moved to a grid of whole numbers, where which side of a face a point is on can be worked out
/// exactly. Points in a plane or a line then need no special care, and rounding can't tear the hull open.
/// <para>
/// Where points are equally far out, the one farthest from some fixed point is used. That is always a corner, while the
/// others may be in the middle of a side or an edge.
/// </para>
/// </summary>
internal sealed class ConvexHullBuilder
{
    // Differences between coordinates stay below 2^25 and so a face's normal below 2^51, which a double holds exactly.
    private const double GridHalfSize = 1 << 24;

    // Points no further out than this are left out, in grid steps. About a millionth of the size of the hull. Otherwise a
    // flat side of a turned mesh would keep most of its vertices because of rounding.
    private const double Tolerance = 16;

    // Corners that stick out less than this are removed. The faces next to them can be so thin that their normals could
    // point anywhere.
    private const double Needless = 4 * Tolerance;

    // What rounding can add to a sum of three products that are each below 2^76, with room to spare.
    private const double SignCertain = 1 << 28;

    [ThreadStatic] private static ConvexHullBuilder? s_instance;

    public static ConvexHullBuilder ForThisThread => s_instance ??= new ConvexHullBuilder();

    private struct Face
    {
        public int A, B, C;
        /// <summary>The faces across AB, BC and CA.</summary>
        public int AcrossAB, AcrossBC, AcrossCA;
        public Double3 Normal;
        public double MinHeight;
        /// <summary>The first of the points outside this face, linked by <see cref="_nextPoint"/>, or -1.</summary>
        public int FirstPoint;
        public int Farthest;
        public double FarthestHeight;
        public bool Removed;
    }

    private Double3[] _grid = [];
    private int[] _nextPoint = [];
    private Face[] _faces = new Face[64];
    private int _faceCount;
    private double _step;

    private readonly Stack<int> _pending = new();
    private readonly Stack<int> _visiting = new();
    private readonly List<int> _visible = [];
    private readonly List<(int From, int To, int Outside)> _horizon = [];
    private readonly Dictionary<int, int> _faceFrom = [];

    /// <summary>Builds the hull, or returns false if the points are all in one plane.</summary>
    public bool Build(ReadOnlySpan<Double3> points)
    {
        _faceCount = 0;
        _pending.Clear();
        if (points.Length < 4) return false;

        Double3 min = points[0], max = points[0];
        foreach (Double3 p in points)
        {
            min = new Double3(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
            max = new Double3(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
        }
        Double3 size = max - min, center = (min + max) * 0.5;
        double largest = Math.Max(size.X, Math.Max(size.Y, size.Z));
        if (!(largest > 0) || !double.IsFinite(largest)) return false;
        _step = largest / (2 * GridHalfSize);

        if (_grid.Length < points.Length)
        {
            _grid = new Double3[Math.Max(points.Length, 2 * _grid.Length)];
            _nextPoint = new int[_grid.Length];
        }
        for (int i = 0; i < points.Length; i++)
        {
            Double3 p = (points[i] - center) * (1 / _step);
            _grid[i] = new Double3(Math.Round(p.X), Math.Round(p.Y), Math.Round(p.Z));
        }

        if (!Start(points.Length)) return false;
        while (_pending.TryPop(out int face))
            if (!_faces[face].Removed && _faces[face].FirstPoint >= 0)
                Extend(face);
        return true;
    }

    /// <summary>Makes a tetrahedron from points that are far apart, and gives the other points to its faces.</summary>
    private bool Start(int count)
    {
        ReadOnlySpan<Double3> grid = _grid.AsSpan(0, count);

        int a = 0, b = 0;
        double farthest = 0;
        for (int axis = 0; axis < 3; axis++)
        {
            int low = 0, high = 0;
            for (int i = 1; i < count; i++)
            {
                if (Compare(grid[i], grid[low], axis) < 0) low = i;
                if (Compare(grid[i], grid[high], axis) > 0) high = i;
            }
            if (grid[high][axis] - grid[low][axis] <= farthest) continue;
            farthest = grid[high][axis] - grid[low][axis];
            (a, b) = (low, high);
        }

        int c = -1;
        farthest = 0;
        for (int i = 0; i < count; i++)
        {
            double distance = Double3.LengthSquared(Double3.Cross(grid[b] - grid[a], grid[i] - grid[a]));
            if (distance > 0 && IsFartherOut(distance, farthest, 1e-6 * farthest, i, c, grid[a])) (farthest, c) = (Math.Max(distance, farthest), i);
        }
        if (c < 0) return false;

        Double3 normal = Double3.Cross(grid[b] - grid[a], grid[c] - grid[a]);
        int d = -1;
        double tolerance = Tolerance * Double3.Length(normal);
        farthest = tolerance;
        foreach (int side in (ReadOnlySpan<int>)[1, -1])
            for (int i = 0; i < count; i++)
            {
                double height = side * Height(normal, grid[a], grid[i]);
                if (height > tolerance && IsFartherOut(height, farthest, tolerance, i, d, grid[a])) (farthest, d) = (Math.Max(height, farthest), i);
            }
        if (d < 0) return false;

        if (Height(normal, grid[a], grid[d]) > 0) (b, c) = (c, b);
        int abc = AddFace(a, b, c), adb = AddFace(a, d, b), bdc = AddFace(b, d, c), cda = AddFace(c, d, a);
        SetAcross(abc, adb, bdc, cda);
        SetAcross(adb, cda, bdc, abc);
        SetAcross(bdc, adb, cda, abc);
        SetAcross(cda, bdc, adb, abc);

        for (int i = 0; i < count; i++) GivePoint(i, 0);
        for (int i = 0; i < 4; i++) _pending.Push(i);
        return true;
    }

    private void SetAcross(int face, int ab, int bc, int ca)
        => (_faces[face].AcrossAB, _faces[face].AcrossBC, _faces[face].AcrossCA) = (ab, bc, ca);

    /// <summary>Moves the hull out to the farthest point outside a face.</summary>
    private void Extend(int start)
    {
        int point = _faces[start].Farthest;

        _visible.Clear();
        _horizon.Clear();
        _faces[start].Removed = true;
        _visible.Add(start);
        _visiting.Push(start);
        while (_visiting.TryPop(out int current))
        {
            Face face = _faces[current];
            Visit(face.A, face.B, face.AcrossAB);
            Visit(face.B, face.C, face.AcrossBC);
            Visit(face.C, face.A, face.AcrossCA);
        }

        void Visit(int from, int to, int across)
        {
            ref Face next = ref _faces[across];
            if (next.Removed) return;
            if (Height(next.Normal, _grid[next.A], _grid[point]) > 0)
            {
                next.Removed = true;
                _visible.Add(across);
                _visiting.Push(across);
            }
            else
            {
                _horizon.Add((from, to, across));
            }
        }

        // The horizon is one loop, so each of its vertices starts one edge and ends another.
        int first = _faceCount;
        _faceFrom.Clear();
        foreach ((int from, int to, int outside) in _horizon)
        {
            int added = AddFace(from, to, point);
            _faceFrom[from] = added;
            _faces[added].AcrossAB = outside;
            ref Face other = ref _faces[outside];
            if (other.A == to && other.B == from) other.AcrossAB = added;
            else if (other.B == to && other.C == from) other.AcrossBC = added;
            else other.AcrossCA = added;
        }
        for (int i = first; i < _faceCount; i++)
        {
            int next = _faceFrom[_faces[i].B];
            _faces[i].AcrossBC = next;
            _faces[next].AcrossCA = i;
        }

        foreach (int removed in _visible)
            for (int i = _faces[removed].FirstPoint; i >= 0;)
            {
                int next = _nextPoint[i];
                GivePoint(i, first);
                i = next;
            }
        for (int i = first; i < _faceCount; i++) _pending.Push(i);
    }

    /// <summary>Gives a point to a face that it is outside, from <paramref name="first"/> on. There is none if the hull holds it.</summary>
    private void GivePoint(int point, int first)
    {
        for (int i = first; i < _faceCount; i++)
        {
            ref Face face = ref _faces[i];
            double height = Height(face.Normal, _grid[face.A], _grid[point]);
            if (height <= face.MinHeight) continue;

            _nextPoint[point] = face.FirstPoint;
            face.FirstPoint = point;
            if (IsFartherOut(height, face.FarthestHeight, face.MinHeight, point, face.Farthest, _grid[face.A]))
                (face.FarthestHeight, face.Farthest) = (Math.Max(height, face.FarthestHeight), point);
            return;
        }
    }

    /// <summary>Whether to use a point over the best one so far. If they are about as far out, the distance to <paramref name="from"/> decides.</summary>
    private bool IsFartherOut(double height, double bestHeight, double tolerance, int point, int best, Double3 from)
    {
        if (best < 0 || height > bestHeight + tolerance) return true;
        return height >= bestHeight - tolerance && Double3.LengthSquared(_grid[point] - from) > Double3.LengthSquared(_grid[best] - from);
    }

    /// <summary>Compares along an axis, and along the others where that is equal.</summary>
    private static int Compare(Double3 a, Double3 b, int axis)
    {
        for (int i = 0; i < 3; i++)
        {
            int order = a[(axis + i) % 3].CompareTo(b[(axis + i) % 3]);
            if (order != 0) return order;
        }
        return 0;
    }

    private int AddFace(int a, int b, int c)
    {
        if (_faceCount == _faces.Length) Array.Resize(ref _faces, 2 * _faces.Length);
        Double3 normal = Double3.Cross(_grid[b] - _grid[a], _grid[c] - _grid[a]);
        _faces[_faceCount] = new Face { A = a, B = b, C = c, Normal = normal, MinHeight = Tolerance * Double3.Length(normal), FirstPoint = -1, Farthest = -1 };
        return _faceCount++;
    }

    /// <summary>How far a point is above a face times the length of its normal. The sign is always right.</summary>
    private static double Height(Double3 normal, Double3 corner, Double3 point)
    {
        Double3 offset = point - corner;
        double height = Double3.Dot(normal, offset);
        if (Math.Abs(height) > SignCertain) return height;
        return (double)((Int128)(long)normal.X * (long)offset.X + (Int128)(long)normal.Y * (long)offset.Y + (Int128)(long)normal.Z * (long)offset.Z);
    }

    public double Volume()
    {
        double volume = 0;
        Double3 origin = _grid[_faces[0].A];
        for (int i = 0; i < _faceCount; i++)
            if (!_faces[i].Removed)
                volume += Double3.Dot(_faces[i].Normal, _grid[_faces[i].A] - origin);
        return volume / 6 * _step * _step * _step;
    }

    /// <summary>
    /// The corners of the hull without some that are practically on an edge or a side between others, or null if there are
    /// no such corners. Never leaves out two that are next to each other, so that the hull hardly shrinks.
    /// </summary>
    public Double3[]? WithoutNeedlessCorners(ReadOnlySpan<Double3> points)
    {
        var corners = new Dictionary<int, (Double3 Normal, List<int> Neighbours)>();
        for (int i = 0; i < _faceCount; i++)
        {
            Face face = _faces[i];
            if (face.Removed) continue;
            Add(face.A, face.B, face.Normal);
            Add(face.B, face.C, face.Normal);
            Add(face.C, face.A, face.Normal);
        }

        void Add(int corner, int next, Double3 normal)
        {
            (Double3 sum, List<int> neighbours) = corners.TryGetValue(corner, out var known) ? known : (Double3.Zero, []);
            neighbours.Add(next);
            corners[corner] = (sum + normal, neighbours);
        }

        var removed = new HashSet<int>();
        foreach ((int corner, (Double3 normal, List<int> neighbours)) in corners)
            if (IsNeedless(corner, normal, neighbours) && !neighbours.Exists(removed.Contains))
                removed.Add(corner);
        if (removed.Count == 0) return null;

        var kept = new List<Double3>();
        foreach (int corner in corners.Keys)
            if (!removed.Contains(corner))
                kept.Add(points[corner]);
        return [.. kept];
    }

    private bool IsNeedless(int corner, Double3 normal, List<int> neighbours)
    {
        Double3 position = _grid[corner];
        double limit = Needless * Double3.Length(normal);
        if (limit > 0 && neighbours.TrueForAll(n => Double3.Dot(normal, position - _grid[n]) <= limit)) return true;

        for (int i = 0; i < neighbours.Count; i++)
            for (int k = 0; k < i; k++)
            {
                Double3 to = _grid[neighbours[i]] - position, from = _grid[neighbours[k]] - position;
                if (Double3.Dot(to, from) < 0 && Double3.LengthSquared(Double3.Cross(to, from)) <= Needless * Needless * Double3.LengthSquared(to - from)) return true;
            }
        return false;
    }

    public ConvexHull ToHull(ReadOnlySpan<Double3> points)
    {
        var vertices = new List<Double3>();
        var indices = new List<int>();
        var remap = new Dictionary<int, int>();
        for (int i = 0; i < _faceCount; i++)
        {
            Face face = _faces[i];
            if (face.Removed) continue;
            foreach (int corner in (ReadOnlySpan<int>)[face.A, face.B, face.C])
            {
                if (!remap.TryGetValue(corner, out int index))
                {
                    remap[corner] = index = vertices.Count;
                    vertices.Add(points[corner]);
                }
                indices.Add(index);
            }
        }
        return new ConvexHull([.. vertices], [.. indices], Volume());
    }
}
