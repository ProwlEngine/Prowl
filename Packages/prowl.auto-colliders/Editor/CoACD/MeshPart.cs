// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// Ported from CoACD (https://github.com/SarahWeiii/CoACD), Copyright (c) 2022 Xinyue Wei, Minghua Liu.
// Licensed under the MIT License. See the LICENSE file in this folder.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>A plane at right angles to an axis, <paramref name="Offset"/> along it.</summary>
internal readonly record struct CutPlane(int Axis, double Offset);

/// <summary>A closed mesh, or part of one that has been cut. Not safe to share between threads until <see cref="Close"/> is called.</summary>
internal sealed class MeshPart
{
    /// <summary><paramref name="IsCap"/> is for those that closed the hole left by a cut.</summary>
    public readonly record struct Triangle(int A, int B, int C, bool IsCap);

    /// <summary>How close to a plane a vertex has to be to count as on it.</summary>
    private const double OnPlane = 1e-6;

    public Double3[] Points { get; private set; }

    /// <summary>These leave a hole where the part was cut until <see cref="Close"/> is called.</summary>
    public Triangle[] Triangles { get; private set; }

    public double Volume { get; }

    public Double3 Min { get; }
    public Double3 Max { get; }

    private readonly CutPlane _cut;
    /// <summary>How many of the first points are on the plane that made a hole, or 0 if there is no hole.</summary>
    private int _openPoints;
    private ConvexHull? _hull;
    private double _cost = -1;

    /// <summary>The hull, or null if the part is flat.</summary>
    public ConvexHull? Hull => _hull ??= ConvexHull.Of(Points);

    /// <summary>An estimate of how concave the part is.</summary>
    public double Cost => _cost >= 0 ? _cost : _cost = Concavity.FromVolumes(Volume, ConvexHull.VolumeOf(Points));

    /// <summary>A whole mesh, which has to be closed. It is turned inside out if its normals point inwards.</summary>
    public MeshPart(Double3[] points, List<int> indices)
    {
        Points = points;
        Triangles = new Triangle[indices.Count / 3];
        for (int i = 0; i < Triangles.Length; i++) Triangles[i] = new Triangle(indices[3 * i], indices[3 * i + 1], indices[3 * i + 2], false);
        (Min, Max) = Bounds(points);
        Volume = VolumeAround((Min + Max) * 0.5);
        if (Volume >= 0) return;

        Volume = -Volume;
        for (int i = 0; i < Triangles.Length; i++) Triangles[i] = new Triangle(Triangles[i].A, Triangles[i].C, Triangles[i].B, false);
    }

    private MeshPart(Double3[] points, Triangle[] triangles, CutPlane cut, int openPoints)
    {
        Points = points;
        Triangles = triangles;
        _cut = cut;
        _openPoints = openPoints;
        (Min, Max) = Bounds(points);

        // From a point on the plane, what closes the hole would add nothing.
        Double3 origin = (Min + Max) * 0.5;
        origin[cut.Axis] = cut.Offset;
        Volume = VolumeAround(origin);
    }

    private MeshPart(Double3[] points, Triangle[] triangles, double volume)
    {
        Points = points;
        Triangles = triangles;
        Volume = volume;
        (Min, Max) = Bounds(points);
    }

    /// <summary>Two parts as one mesh, which keeps the triangles between them.</summary>
    public static MeshPart Combine(MeshPart a, MeshPart b)
    {
        a.Close();
        b.Close();
        int offset = a.Points.Length;
        return new MeshPart(
            [.. a.Points, .. b.Points],
            [.. a.Triangles, .. Array.ConvertAll(b.Triangles, t => new Triangle(t.A + offset, t.B + offset, t.C + offset, t.IsCap))],
            a.Volume + b.Volume);
    }

    private static (Double3, Double3) Bounds(Double3[] points)
    {
        if (points.Length == 0) return (Double3.Zero, Double3.Zero);
        Double3 min = points[0], max = min;
        foreach (Double3 p in points)
        {
            min = new Double3(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
            max = new Double3(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
        }
        return (min, max);
    }

    private double VolumeAround(Double3 origin)
    {
        double volume = 0;
        foreach (Triangle t in Triangles)
            volume += Double3.Dot(Points[t.A] - origin, Double3.Cross(Points[t.B] - origin, Points[t.C] - origin));
        return volume / 6;
    }

    /// <summary>Cuts the part in two. Returns false if it can't be cut there.</summary>
    public bool Cut(CutPlane plane, out MeshPart above, out MeshPart below)
    {
        above = below = this;
        if (!Close()) return false;

        sbyte[] sides = new sbyte[Points.Length];
        for (int i = 0; i < sides.Length; i++)
        {
            double height = Points[i][plane.Axis] - plane.Offset;
            sides[i] = height > OnPlane ? (sbyte)1 : height < -OnPlane ? (sbyte)-1 : (sbyte)0;
        }

        var points = new List<Double3>();
        var crossings = new Dictionary<(int, int), int>();
        var trianglesAbove = new List<Triangle>(Triangles.Length);
        var trianglesBelow = new List<Triangle>(Triangles.Length);
        foreach (Triangle t in Triangles)
        {
            int low = Math.Min(sides[t.A], Math.Min(sides[t.B], sides[t.C]));
            int high = Math.Max(sides[t.A], Math.Max(sides[t.B], sides[t.C]));
            if (low == 0 && high == 0)
            {
                // In the plane, so the solid is on the side that the normal points away from.
                Double3 normal = Double3.Cross(Points[t.B] - Points[t.A], Points[t.C] - Points[t.A]);
                (normal[plane.Axis] > 0 ? trianglesBelow : trianglesAbove).Add(t);
            }
            else if (low >= 0) trianglesAbove.Add(t);
            else if (high <= 0) trianglesBelow.Add(t);
            else
            {
                // Turned so that a is alone on its side.
                (int a, int b, int c) = (t.A, t.B, t.C);
                while (sides[a] == 0 || sides[b] == sides[a] || sides[c] == sides[a]) (a, b, c) = (b, c, a);
                int ab = sides[b] == 0 ? b : Crossing(a, b), ac = sides[c] == 0 ? c : Crossing(a, c);

                (List<Triangle> alone, List<Triangle> others) = sides[a] > 0 ? (trianglesAbove, trianglesBelow) : (trianglesBelow, trianglesAbove);
                alone.Add(new Triangle(a, ab, ac, t.IsCap));
                if (ab != b) others.Add(new Triangle(ab, b, c, t.IsCap));
                if (ac != c) others.Add(new Triangle(ab, c, ac, t.IsCap));
            }
        }

        above = Extract(trianglesAbove);
        below = Extract(trianglesBelow);
        return above.Triangles.Length > 0 && below.Triangles.Length > 0;

        int Crossing(int a, int b)
        {
            if (a > b) (a, b) = (b, a);
            if (crossings.TryGetValue((a, b), out int index)) return index;

            double from = Points[a][plane.Axis], to = Points[b][plane.Axis];
            Double3 point = Points[a] + (Points[b] - Points[a]) * ((plane.Offset - from) / (to - from));
            point[plane.Axis] = plane.Offset;
            points.Add(point);
            return crossings[(a, b)] = Points.Length + points.Count - 1;
        }

        // Only takes the points that are used, those on the plane first.
        MeshPart Extract(List<Triangle> triangles)
        {
            int[] remap = new int[Points.Length + points.Count];
            var used = new List<Double3>(remap.Length);
            foreach (Triangle t in triangles) { Take(t.A, true); Take(t.B, true); Take(t.C, true); }
            int open = used.Count;
            foreach (Triangle t in triangles) { Take(t.A, false); Take(t.B, false); Take(t.C, false); }

            var remapped = new Triangle[triangles.Count];
            for (int i = 0; i < remapped.Length; i++)
            {
                Triangle t = triangles[i];
                remapped[i] = new Triangle(remap[t.A] - 1, remap[t.B] - 1, remap[t.C] - 1, t.IsCap);
            }
            return new MeshPart([.. used], remapped, plane, open);

            void Take(int index, bool onPlane)
            {
                if (remap[index] != 0 || onPlane != (index >= Points.Length || sides[index] == 0)) return;
                used.Add(index < Points.Length ? Points[index] : points[index - Points.Length]);
                remap[index] = used.Count;
            }
        }
    }

    /// <summary>Fills the hole that a cut left. Returns false if that can't be done.</summary>
    public bool Close()
    {
        if (_openPoints == 0) return true;

        // The mesh was closed before the cut, so the edges that are left over are the outline of the hole.
        var edges = new Dictionary<(int, int), int>();
        foreach (Triangle t in Triangles) { Count(t.A, t.B); Count(t.B, t.C); Count(t.C, t.A); }

        void Count(int from, int to)
        {
            if (from >= _openPoints || to >= _openPoints) return;
            (int, int) edge = from < to ? (from, to) : (to, from);
            edges[edge] = edges.GetValueOrDefault(edge) + (from < to ? 1 : -1);
        }

        var outline = new List<(int A, int B, int Count)>();
        var points = new List<int>();
        var flat = new List<Double2>();
        int[] remap = new int[_openPoints];
        foreach (((int from, int to), int count) in edges)
            if (count != 0)
                outline.Add((Flatten(to), Flatten(from), count));

        int Flatten(int index)
        {
            if (remap[index] != 0) return remap[index] - 1;
            points.Add(index);
            flat.Add(new Double2(Points[index][(_cut.Axis + 1) % 3], Points[index][(_cut.Axis + 2) % 3]));
            remap[index] = flat.Count;
            return flat.Count - 1;
        }

        if (outline.Count > 0)
        {
            if (!LoopTriangulator.Fill(flat.ToArray(), outline, out List<int> cap, out List<Double2> added, out int[] sameAs)) return false;

            var triangles = new List<Triangle>(Triangles.Length + cap.Count / 3);
            foreach (Triangle t in Triangles)
            {
                (int a, int b, int c) = (Same(t.A), Same(t.B), Same(t.C));
                if (a != b && b != c && c != a) triangles.Add(new Triangle(a, b, c, t.IsCap));
            }
            for (int i = 0; i < cap.Count; i += 3) triangles.Add(new Triangle(CapPoint(cap[i]), CapPoint(cap[i + 1]), CapPoint(cap[i + 2]), true));

            int Same(int index) => index < _openPoints && remap[index] != 0 ? points[sameAs[remap[index] - 1]] : index;
            int CapPoint(int index) => index < points.Count ? points[index] : Points.Length + index - points.Count;

            Triangles = [.. triangles];
            if (added.Count > 0)
                Points = [.. Points, .. added.ConvertAll(p =>
                {
                    Double3 point = default;
                    (point[_cut.Axis], point[(_cut.Axis + 1) % 3], point[(_cut.Axis + 2) % 3]) = (_cut.Offset, p.X, p.Y);
                    return point;
                })];
        }
        _openPoints = 0;
        return true;
    }

    /// <summary>Evenly spaced planes that the part could be cut along, which stay clear of its sides.</summary>
    public List<CutPlane> Candidates(int perAxis)
    {
        var planes = new List<CutPlane>();
        for (int axis = 0; axis < 3; axis++)
        {
            double step = Math.Max(0.01, (Max[axis] - Min[axis]) / (perAxis + 1));
            double margin = Math.Max(0.015, step);
            for (double offset = Min[axis] + margin; offset <= Max[axis] - margin + 1e-6; offset += step)
                planes.Add(new CutPlane(axis, offset));
        }
        return planes;
    }
}
