// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// Ported from CoACD (https://github.com/SarahWeiii/CoACD), Copyright (c) 2022 Xinyue Wei, Minghua Liu.
// Licensed under the MIT License. See the LICENSE file in this folder.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

public sealed class CoacdOptions
{
    /// <summary>
    /// How far the hulls may be from the mesh, which is scaled so that its longest side is 2. Lower gives more hulls that
    /// fit better. From 0.01 to 1.
    /// </summary>
    public double Threshold = 0.05;

    /// <summary><see cref="Threshold"/> is in the units of the mesh instead.</summary>
    public bool ThresholdInMeshUnits;

    /// <summary>
    /// Hulls are merged past <see cref="Threshold"/> until there are no more than this. 0 is no limit. There can still be
    /// more when the mesh is in pieces that don't touch.
    /// </summary>
    public int MaxHulls;

    /// <summary>
    /// Hulls with more vertices than this are simplified, or 0 to leave them. A simplified hull is slightly smaller, so it
    /// no longer holds all of the mesh.
    /// </summary>
    public int MaxHullVertices;

    /// <summary>How many sequences of cuts are tried before each cut.</summary>
    public int SearchIterations = 100;

    /// <summary>How many cuts ahead the search looks.</summary>
    public int SearchDepth = 3;

    /// <summary>How many places are considered for a cut along each axis.</summary>
    public int CutsPerAxis = 20;

    /// <summary>How many points are compared per unit of area, once the mesh is scaled.</summary>
    public int SampleResolution = 2000;

    /// <summary>The same seed always gives the same hulls.</summary>
    public int Seed;
}

/// <summary>Breaks a closed triangle mesh down into convex hulls that together hold all of it.</summary>
/// <remarks>
/// A C# version of CoACD: "Approximate Convex Decomposition for 3D Meshes with Collision-Aware Concavity and Tree Search"
/// by Wei et al. (2022). The mesh is cut in two along the plane that a tree search finds to be best, and so is each part
/// until it is close enough to its hull. Hulls next to each other are then merged where that keeps to the threshold.
/// <para>
/// Meshes with holes are not supported, as CoACD mends those with OpenVDB. The options for principal axes, boxes and
/// extruding are left out. Unlike CoACD, this lets separate solids in a mesh overlap, by starting with a part for each.
/// </para>
/// </remarks>
public static class CoacdDecomposition
{
    /// <summary>Whether every edge has triangles on both sides, once vertices in the same place are merged.</summary>
    public static bool IsWatertight(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices)
    {
        (_, List<int> triangles) = Weld(vertices, indices);
        return IsWatertight(triangles);
    }

    /// <summary>
    /// Finds the hulls for a mesh, largest first. <paramref name="indices"/> holds three per triangle. Safe to call from
    /// any thread, and uses several itself.
    /// </summary>
    /// <exception cref="ArgumentException">The mesh isn't watertight.</exception>
    public static List<ConvexHull> Run(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices, CoacdOptions options)
        => Run(vertices, indices, options, out _);

    /// <inheritdoc cref="Run(ReadOnlySpan{Double3}, ReadOnlySpan{int}, CoacdOptions)"/>
    /// <param name="isMissingFlatPiece">
    /// Whether the mesh has a flat piece, such as a two-sided card, that sticks out of the hulls by more than the threshold.
    /// Those have no volume, so there is no hull for them.
    /// </param>
    public static List<ConvexHull> Run(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices, CoacdOptions options, out bool isMissingFlatPiece)
    {
        isMissingFlatPiece = false;
        ArgumentNullException.ThrowIfNull(options);
        if (!(options.Threshold > 0)) throw new ArgumentOutOfRangeException(nameof(options), "Threshold must be above 0.");
        if (options.SearchIterations < 1 || options.SearchDepth < 1 || options.CutsPerAxis < 1 || options.SampleResolution < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "The search and sample settings must be above 0.");
        if (options.MaxHullVertices is > 0 and < 4) throw new ArgumentOutOfRangeException(nameof(options), "A hull has at least 4 vertices.");

        (List<Double3> points, List<int> triangles) = Weld(vertices, indices);
        if (triangles.Count == 0) return [];
        if (!IsWatertight(triangles)) throw new ArgumentException("The mesh isn't watertight.", nameof(indices));

        Double3 min = points[0], max = min;
        foreach (Double3 p in points)
        {
            min = new Double3(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
            max = new Double3(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
        }
        Double3 size = max - min, center = (min + max) * 0.5;
        double unit = Math.Max(size.X, Math.Max(size.Y, size.Z)) / 2;

        // CoACD aims a little lower when it is given a distance.
        double threshold = options.ThresholdInMeshUnits ? 0.8 * options.Threshold / unit : options.Threshold;

        List<MeshPart> solids = Solids(points.ConvertAll(p => (p - center) * (1 / unit)), triangles);
        List<ConvexHull> hulls = new HullMerger(CutUp(solids, threshold, options), threshold, options).Run();
        isMissingFlatPiece = HasUncoveredFlatPiece(solids, hulls, threshold);
        if (options.MaxHullVertices > 0) hulls = hulls.ConvertAll(h => HullMerger.Simplify(h, options.MaxHullVertices));

        return [.. hulls
            .Select(h => new ConvexHull(Array.ConvertAll(h.Vertices, v => v * unit + center), h.Indices, h.Volume * unit * unit * unit))
            .OrderByDescending(h => h.Volume)];
    }

    /// <summary>
    /// Makes a part of each piece that isn't connected to the others. Pieces that face inwards are cavities, so they go
    /// with the solid they are in.
    /// </summary>
    private static List<MeshPart> Solids(List<Double3> points, List<int> triangles)
    {
        int[] parent = new int[points.Count];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;
        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
        for (int i = 0; i < triangles.Count; i++) parent[Root(triangles[i])] = Root(triangles[i / 3 * 3]);

        var pieces = new Dictionary<int, List<int>>();
        for (int i = 0; i < triangles.Count; i++)
        {
            int root = Root(triangles[i]);
            if (!pieces.TryGetValue(root, out List<int>? piece)) pieces[root] = piece = [];
            piece.Add(triangles[i]);
        }

        var solids = new List<(List<int> Triangles, double Volume, TriangleTree Tree)>();
        var cavities = new List<List<int>>();
        bool isInsideOut = Volume(triangles) < 0;
        foreach (List<int> piece in pieces.Values)
        {
            if (isInsideOut) piece.Reverse();
            double volume = Volume(piece);
            if (volume < 0) cavities.Add(piece);
            else solids.Add((piece, volume, new TriangleTree(points.ToArray(), piece.ToArray())));
        }

        double Volume(List<int> piece)
        {
            double volume = 0;
            for (int i = 0; i < piece.Count; i += 3) volume += Double3.Dot(points[piece[i]], Double3.Cross(points[piece[i + 1]], points[piece[i + 2]]));
            return volume;
        }

        var parts = new List<MeshPart>();
        foreach (List<int> cavity in cavities)
        {
            List<int>? around = null;
            double smallest = double.PositiveInfinity;
            foreach ((List<int> solid, double volume, TriangleTree tree) in solids)
                if (volume < smallest && tree.IsInside(points[cavity[0]]))
                    (smallest, around) = (volume, solid);
            if (around != null) around.AddRange(cavity);
            else parts.Add(Part(cavity));
        }
        foreach ((List<int> solid, _, _) in solids) parts.Add(Part(solid));
        return parts;

        MeshPart Part(List<int> piece)
        {
            var remap = new Dictionary<int, int>();
            var used = new List<Double3>();
            List<int> indices = piece.ConvertAll(index =>
            {
                if (remap.TryAdd(index, used.Count)) used.Add(points[index]);
                return remap[index];
            });
            return new MeshPart(used.ToArray(), indices);
        }
    }

    /// <summary>Cuts solids into parts that are all within the threshold of their hull.</summary>
    private static List<MeshPart> CutUp(List<MeshPart> waiting, double threshold, CoacdOptions options)
    {
        var done = new List<MeshPart>();
        while (waiting.Count > 0)
        {
            var cuts = new (MeshPart Above, MeshPart Below)?[waiting.Count];
            Parallel.For(0, waiting.Count, i =>
            {
                MeshPart part = waiting[i];
                if (part.Hull != null && Concavity.Measure(part, part.Hull, options.SampleResolution, threshold) > threshold)
                    cuts[i] = new CutSearch(part, options).Run();
            });

            var next = new List<MeshPart>();
            for (int i = 0; i < cuts.Length; i++)
            {
                if (cuts[i] is (MeshPart above, MeshPart below)) next.AddRange([above, below]);
                else if (waiting[i].Hull != null) done.Add(waiting[i]);
            }
            waiting = next;
        }
        return done;
    }

    private static bool HasUncoveredFlatPiece(List<MeshPart> solids, List<ConvexHull> hulls, double threshold)
    {
        // Less than this is only a line, and has no surface to collide with.
        const double MinArea = 1e-6;

        List<MeshPart> flat = solids.FindAll(s => s.Hull == null);
        if (flat.Count == 0) return false;

        List<(Double3 Normal, double Offset)[]> planes = hulls.ConvertAll(hull =>
        {
            var sides = new (Double3 Normal, double Offset)[hull.Indices.Length / 3];
            for (int i = 0; i < sides.Length; i++)
            {
                Double3 a = hull.Vertices[hull.Indices[3 * i]];
                Double3 normal = Double3.Normalize(Double3.Cross(hull.Vertices[hull.Indices[3 * i + 1]] - a, hull.Vertices[hull.Indices[3 * i + 2]] - a));
                sides[i] = (normal, Double3.Dot(normal, a));
            }
            return sides;
        });
        return flat.Exists(piece => Array.Exists(piece.Triangles, t => !IsCovered(piece.Points[t.A], piece.Points[t.B], piece.Points[t.C])));

        bool IsCovered(Double3 a, Double3 b, Double3 c)
        {
            if (Double3.Length(Double3.Cross(b - a, c - a)) / 2 <= MinArea) return true;
            bool hasA = false, hasB = false, hasC = false;
            foreach ((Double3 Normal, double Offset)[] sides in planes)
            {
                bool holdsA = Holds(sides, a), holdsB = Holds(sides, b), holdsC = Holds(sides, c);
                if (holdsA && holdsB && holdsC) return true;
                hasA |= holdsA;
                hasB |= holdsB;
                hasC |= holdsC;
            }
            if (!hasA || !hasB || !hasC) return false;

            // It may be covered by several hulls together, so each half is tried. Turned so that a to b is the longest edge.
            double ab = Double3.LengthSquared(b - a), bc = Double3.LengthSquared(c - b), ca = Double3.LengthSquared(a - c);
            if (bc >= ab && bc >= ca) (a, b, c) = (b, c, a);
            else if (ca >= ab && ca >= bc) (a, b, c) = (c, a, b);
            if (Double3.LengthSquared(b - a) <= threshold * threshold) return false;
            Double3 middle = (a + b) * 0.5;
            return IsCovered(a, middle, c) && IsCovered(middle, b, c);
        }

        bool Holds((Double3 Normal, double Offset)[] sides, Double3 point)
            => Array.TrueForAll(sides, side => Double3.Dot(side.Normal, point) - side.Offset <= threshold);
    }

    /// <summary>
    /// Merges vertices in the same place and drops the triangles that leaves with fewer than three. Any others have to
    /// stay for the mesh to be closed, even if they have no area.
    /// </summary>
    private static (List<Double3> Points, List<int> Triangles) Weld(ReadOnlySpan<Double3> vertices, ReadOnlySpan<int> indices)
    {
        (List<Double3> points, int[] remap, _) = VertexWelder.Weld(vertices, indices);
        var triangles = new List<int>(indices.Length);
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            if ((uint)indices[i] >= (uint)remap.Length || (uint)indices[i + 1] >= (uint)remap.Length || (uint)indices[i + 2] >= (uint)remap.Length) continue;
            (int a, int b, int c) = (remap[indices[i]], remap[indices[i + 1]], remap[indices[i + 2]]);
            if (a >= 0 && b >= 0 && c >= 0 && a != b && b != c && c != a) triangles.AddRange([a, b, c]);
        }
        return (points, triangles);
    }

    private static bool IsWatertight(List<int> triangles)
    {
        var edges = new Dictionary<(int, int), int>();
        for (int i = 0; i < triangles.Count; i++)
        {
            int from = triangles[i], to = triangles[i % 3 == 2 ? i - 2 : i + 1];
            (int, int) edge = from < to ? (from, to) : (to, from);
            edges[edge] = edges.GetValueOrDefault(edge) + (from < to ? 1 : -1);
        }
        return edges.Values.All(count => count == 0);
    }
}
