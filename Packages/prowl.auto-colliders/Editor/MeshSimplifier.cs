// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

namespace Prowl.Editor.Colliders;

/// <summary>Takes triangles out of meshes that have too many of them for a mesh collider.</summary>
internal static class MeshSimplifier
{
    /// <summary>
    /// Removes the triangles that change the shape the least, until no more than <paramref name="maxTriangles"/> are left or
    /// the next would move the surface by more than about <paramref name="maxError"/>. Returns null when there are none to
    /// remove. Safe to call from any thread.
    /// </summary>
    /// <param name="vertices">The vertices of the mesh.</param>
    /// <param name="indices">Three for each triangle.</param>
    /// <param name="stretch">Takes the vertices to the space that <paramref name="maxError"/> is in.</param>
    /// <param name="maxTriangles">How many triangles to aim for.</param>
    /// <param name="maxError">How far the surface may move.</param>
    internal static (Float3[] Vertices, uint[] Indices)? Simplify(Double3[] vertices, int[] indices, Double3x3 stretch, int maxTriangles, double maxError)
    {
        // Only the places of the vertices are passed on, as the seams between materials and UVs would be kept otherwise. None
        // is ever moved, so each can be found again in the mesh by its place.
        var placed = new Float3[vertices.Length];
        var original = new Dictionary<Float3, Float3>(vertices.Length);
        for (int i = 0; i < vertices.Length; i++)
        {
            if (!IsUsable(i)) continue;
            placed[i] = (Float3)(stretch * vertices[i]);
            original.TryAdd(placed[i], (Float3)vertices[i]);
        }

        var used = new List<uint>(indices.Length);
        for (int i = 0; i < indices.Length; i += 3)
        {
            (int a, int b, int c) = (indices[i], indices[i + 1], indices[i + 2]);
            if (!IsUsable(a) || !IsUsable(b) || !IsUsable(c)) continue;
            if (placed[a] != placed[b] && placed[b] != placed[c] && placed[c] != placed[a]) used.AddRange([(uint)a, (uint)b, (uint)c]);
        }
        if (used.Count / 3 <= maxTriangles) return null;

        using var mesh = new Mesh { IndexFormat = IndexFormat.UInt32, Vertices = placed, Indices = [.. used] };
        GeometryData geometry = MeshGeometry.ToGeometryData(mesh);
        SimplifyResult result = GeometryOperators.Simplify(geometry, new SimplifyOptions { TargetTriangleCount = maxTriangles, MaxError = (float)maxError });
        if (result.TrianglesAfter >= result.TrianglesBefore) return null;

        var left = new List<Float3>();
        var simpler = new List<uint>();
        var indexOf = new Dictionary<GeometryData.Vertex, uint>();
        foreach (GeometryData.Face face in geometry.Faces)
        {
            foreach (GeometryData.Vertex vertex in face.NeighborVertices())
            {
                if (!indexOf.TryGetValue(vertex, out uint index))
                {
                    indexOf[vertex] = index = (uint)left.Count;
                    left.Add(original[vertex.Point]);
                }
                simpler.Add(index);
            }
        }
        return simpler.Count == 0 ? null : ([.. left], [.. simpler]);

        bool IsUsable(int index) => (uint)index < (uint)vertices.Length && double.IsFinite(vertices[index].X + vertices[index].Y + vertices[index].Z);
    }
}
