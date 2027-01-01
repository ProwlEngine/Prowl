// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime.Resources;
using Prowl.Unwrapper;
using Prowl.Vector;

namespace Prowl.Runtime.AssetImporting;

/// <summary>
/// Generates a second UV set (UV2) suitable for lightmapping by running Prowl.Unwrapper over a
/// mesh and baking the resulting atlas UVs into <see cref="Mesh.UV2"/>.
///
/// <para>The unwrapper produces <b>per-corner</b> UVs (one per triangle corner) with seams between
/// charts, whereas a Mesh stores <b>per-vertex</b> attributes. So we split vertices wherever corners
/// that share an original vertex disagree on their lightmap UV, duplicating every other attribute
/// (position, normal, uv, tangent, color, bone data) onto the new vertices. The index buffer keeps
/// the same length and triangle order, so existing submesh ranges stay valid.</para>
/// </summary>
public static class LightmapUVGenerator
{
    /// <summary>Unwrap <paramref name="mesh"/> and write the result into its UV2 channel. Best-effort:
    /// on failure (degenerate geometry, etc.) it logs a warning and leaves the mesh unchanged.</summary>
    public static void Generate(Mesh mesh)
    {
        if (mesh.IsNotValid() || mesh.MeshTopology != Topology.Triangles) return;

        Float3[] verts = mesh.Vertices;
        uint[] indices = mesh.Indices;
        if (verts.Length == 0 || indices.Length < 3 || indices.Length % 3 != 0) return;

        Double3[] positions = Array.ConvertAll(verts, v => new Double3(v.X, v.Y, v.Z));
        int[] tris = Array.ConvertAll(indices, i => (int)i);

        UnwrapResult result;
        try
        {
            var builder = new UnwrapMesh(positions, tris);

            // Normals act as a welding guard so coincident points with opposing normals stay apart.
            if (mesh.HasNormals)
            {
                Float3[] ns = mesh.Normals;
                if (ns.Length == positions.Length)
                    builder.WithNormals(Array.ConvertAll(ns, n => new Double3(n.X, n.Y, n.Z)));
            }

            result = builder.Unwrap(new UnwrapOptions());
        }
        catch (Exception ex)
        {
            // UnwrapException (collapsed geometry) or arg errors must not fail the whole import.
            Debug.LogWarning($"[Lightmap UV] Unwrap failed for mesh '{mesh.Name}': {ex.Message}");
            return;
        }

        if (result.PerCornerUVs.Length != indices.Length)
        {
            Debug.LogWarning($"[Lightmap UV] Unexpected UV count for mesh '{mesh.Name}'; skipping.");
            return;
        }

        BakePerCornerUVs(mesh, verts, indices, result.PerCornerUVs);
    }

    private static void BakePerCornerUVs(Mesh mesh, Float3[] verts, uint[] indices, Double2[] perCorner)
    {
        // A new vertex is unique per (original vertex, lightmap UV). UVs are quantized so corners
        // that are continuous within a chart weld, while corners across a seam stay split.
        var map = new Dictionary<(int orig, int qu, int qv), uint>(verts.Length * 2);
        var sources = new List<int>(verts.Length);
        var newUV2 = new List<Float2>(verts.Length);
        uint[] newIndices = new uint[indices.Length];

        const double Q = 65536.0;

        for (int corner = 0; corner < indices.Length; corner++)
        {
            int orig = (int)indices[corner];
            Double2 uvd = perCorner[corner];
            (int orig, int, int) key = (orig, (int)Math.Round(uvd.X * Q), (int)Math.Round(uvd.Y * Q));

            if (!map.TryGetValue(key, out uint ni))
            {
                ni = (uint)sources.Count;
                map[key] = ni;
                sources.Add(orig);
                newUV2.Add(new Float2((float)uvd.X, (float)uvd.Y));
            }
            newIndices[corner] = ni;
        }

        // Copy every source per-vertex attribute onto the split vertices before the mesh changes.
        Float3[] newVerts = Remap(verts, sources);
        Float3[]? normals = mesh.HasNormals ? Remap(mesh.Normals, sources) : null;
        Float2[]? uv = mesh.HasUV ? Remap(mesh.UV, sources) : null;
        Float4[]? tangents = mesh.HasTangents ? Remap(mesh.Tangents, sources) : null;
        Color[]? colors = mesh.HasColors ? Remap(mesh.Colors, sources) : null;
        Color32[]? colors32 = mesh.HasColors32 ? Remap(mesh.Colors32, sources) : null;
        Float4[]? boneIdx = mesh.HasBoneIndices ? Remap(mesh.BoneIndices, sources) : null;
        Float4[]? boneW = mesh.HasBoneWeights ? Remap(mesh.BoneWeights, sources) : null;
        BlendShape[] shapes = Array.ConvertAll(mesh.BlendShapes, s => Remap(s, sources));

        // Vertices first: when the count changes the setter resets the dependent channels, so the
        // assignments below must follow. Index/topology length is unchanged so submeshes stay valid.
        mesh.Vertices = newVerts;
        if (normals != null) mesh.Normals = normals;
        if (uv != null) mesh.UV = uv;
        mesh.UV2 = [.. newUV2];
        if (tangents != null) mesh.Tangents = tangents;
        if (colors != null) mesh.Colors = colors;
        else if (colors32 != null) mesh.Colors32 = colors32;
        if (boneIdx != null) mesh.BoneIndices = boneIdx;
        if (boneW != null) mesh.BoneWeights = boneW;
        if (shapes.Length > 0) mesh.BlendShapes = shapes;

        if (sources.Count > ushort.MaxValue)
            mesh.IndexFormat = IndexFormat.UInt32;
        mesh.Indices = newIndices;
    }

    private static BlendShape Remap(BlendShape shape, List<int> sources) => new()
    {
        Name = shape.Name,
        Frames = Array.ConvertAll(shape.Frames, f => new BlendShapeFrame
        {
            Weight = f.Weight,
            DeltaVertices = RemapDeltas(f.DeltaVertices, sources) ?? [],
            DeltaNormals = RemapDeltas(f.DeltaNormals, sources),
            DeltaTangents = RemapDeltas(f.DeltaTangents, sources),
        }),
    };

    // Vertices past the end of the deltas do not move
    private static Float3[]? RemapDeltas(Float3[]? deltas, List<int> sources)
        => deltas is { Length: > 0 } ? [.. sources.ConvertAll(i => i < deltas.Length ? deltas[i] : Float3.Zero)] : null;

    // The source attribute of every new vertex, in new vertex order.
    private static T[] Remap<T>(T[] source, List<int> sources)
    {
        var result = new T[sources.Count];
        for (int i = 0; i < result.Length; i++)
            result[i] = source[sources[i]];
        return result;
    }
}
