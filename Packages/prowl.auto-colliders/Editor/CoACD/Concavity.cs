// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// Ported from CoACD (https://github.com/SarahWeiii/CoACD), Copyright (c) 2022 Xinyue Wei, Minghua Liu.
// Licensed under the MIT License. See the LICENSE file in this folder.

using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Editor.Colliders;

/// <summary>Measures how far a mesh is from being convex.</summary>
internal static class Concavity
{
    private const double JustOutside = 1e-4;

    /// <summary>
    /// A quick estimate from volumes alone, which the search uses. It is part of the radius of a sphere that would fill the
    /// space between the mesh and its hull.
    /// </summary>
    /// <remarks>
    /// The mesh can only be the larger one if solids in it overlap, as that counts twice. CoACD takes the difference then
    /// too, so it would cut such places into dust.
    /// </remarks>
    public static double FromVolumes(double mesh, double hull) => 0.3 * Math.Cbrt(3 * Math.Max(0, hull - mesh) / (4 * Math.PI));

    /// <summary>
    /// The larger of the estimate and the farthest that the surfaces of the mesh and the hull are from each other. Stops
    /// at the first value over <paramref name="limit"/>.
    /// </summary>
    public static double Measure(MeshPart mesh, ConvexHull hull, int resolution, double limit = double.PositiveInfinity)
    {
        double concavity = FromVolumes(mesh.Volume, hull.Volume);
        if (concavity > limit) return concavity;

        int[] meshIndices = new int[3 * mesh.Triangles.Length];
        bool[] skipped = new bool[mesh.Triangles.Length];
        for (int i = 0; i < mesh.Triangles.Length; i++)
        {
            MeshPart.Triangle t = mesh.Triangles[i];
            (meshIndices[3 * i], meshIndices[3 * i + 1], meshIndices[3 * i + 2]) = (t.A, t.B, t.C);

            // Where parts were cut from each other is not on the surface of the mesh. CoACD does count these, which keeps
            // it from merging parts even if their hull is exactly the shape they were cut from.
            skipped[i] = t.IsCap;
        }

        var meshTree = new TriangleTree(mesh.Points, meshIndices);
        concavity = Math.Max(concavity, Farthest(hull.Vertices, hull.Indices, null, null, meshTree, resolution, limit));
        if (concavity > limit) return concavity;
        return Math.Max(concavity, Farthest(mesh.Points, meshIndices, skipped, meshTree, new TriangleTree(hull.Vertices, hull.Indices), resolution, limit));
    }

    /// <summary>
    /// The farthest that any of the points spread over a surface is from another. Leaves out the parts of the surface that
    /// are inside <paramref name="solid"/>, which are where solids overlap. CoACD expects meshes without those.
    /// </summary>
    private static double Farthest(Double3[] points, int[] indices, bool[]? skipped, TriangleTree? solid, TriangleTree other, int resolution, double limit)
    {
        int count = indices.Length / 3;
        double[] areas = new double[count];
        double total = 0;
        for (int i = 0; i < count; i++)
        {
            Double3 a = points[indices[3 * i]];
            areas[i] = 0.5 * Double3.Length(Double3.Cross(points[indices[3 * i + 1]] - a, points[indices[3 * i + 2]] - a));
            total += areas[i];
        }
        if (!(total > 0)) return 0;

        int samples = Math.Max(1000, (int)(resolution * total));
        int every = count > samples ? count / samples : 2;
        double farthest = 0, u = 0.5, v = 0.5;
        for (int i = 0; i < count; i++)
        {
            if (skipped != null && skipped[i]) continue;
            Double3 a = points[indices[3 * i]], b = points[indices[3 * i + 1]], c = points[indices[3 * i + 2]];
            for (int left = Math.Max(i % every == 0 ? 1 : 0, (int)(samples / total * areas[i])); left > 0; left--)
            {
                // Roberts' R2 sequence, which spreads points evenly.
                u = (u + 0.7548776662466927) % 1;
                v = (v + 0.5698402909980532) % 1;
                double root = Math.Sqrt(u);
                Double3 point = a * (1 - root) + b * (root * (1 - v)) + c * (root * v);
                double distance = other.Distance(point);
                if (distance <= farthest) continue;
                if (solid != null && solid.IsInside(point + Double3.Normalize(Double3.Cross(b - a, c - a)) * JustOutside)) continue;

                farthest = distance;
                if (farthest > limit) return farthest;
            }
        }
        return farthest;
    }
}
