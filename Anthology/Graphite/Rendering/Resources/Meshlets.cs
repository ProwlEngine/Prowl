using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>A run of a chunk's triangles culled on its own: its first index relative to the chunk's, its triangles and object space box.</summary>
internal readonly record struct Meshlet(uint FirstIndex, uint TriangleCount, AABB Bounds);

/// <summary>A meshlet table entry as std430 sees it, 32 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MeshletRecord
{
    public Float3 Center;
    public uint FirstIndex;
    public Float3 Extents;
    public uint TriangleCount;
}

/// <summary>
/// Splits a chunk's triangle list into meshlets of up to <see cref="MaxTriangles"/> triangles touching at most
/// <see cref="MaxVertices"/> vertices, reordering its indices so each meshlet is one run of them. Vertices are never
/// copied and every triangle keeps its corner order. Deterministic.
/// </summary>
internal static class MeshletBuilder
{
    public const int MaxTriangles = 124;
    public const int MaxVertices = 64;

    // The working room of one thread, kept between chunks
    private sealed class Scratch
    {
        public readonly Dictionary<uint, int> Local = [];
        public readonly List<int> Candidates = [];
        public readonly List<int> Members = new(MaxTriangles);
        public int[] Corners = [], AroundStart = [], Around = [], Fill = [], InMeshlet = [], Listed = [];
        public Float3[] Centroids = [];
        public bool[] Used = [];
        public uint[] Ordered = [];

        public static Span<T> Room<T>(ref T[] room, int count)
        {
            if (room.Length < count)
                room = new T[Math.Max(count, room.Length * 2)];
            return room.AsSpan(0, count);
        }
    }

    [ThreadStatic] private static Scratch? s_scratch;

    /// <summary>
    /// Reorders <paramref name="indices"/>, a triangle list, into meshlet order and adds its meshlets to
    /// <paramref name="into"/>, boxes grown by <paramref name="displacement"/>. Adds none when it fits in one.
    /// </summary>
    public static void Build(Span<uint> indices, uint[] positions, Float3 displacement, List<Meshlet> into)
    {
        int triangles = indices.Length / 3;
        if (triangles <= MaxTriangles)
            return;

        // Vertices of the chunk numbered densely, and the triangles around each
        Scratch scratch = s_scratch ??= new Scratch();
        Dictionary<uint, int> local = scratch.Local;
        local.Clear();
        Span<int> corners = Scratch.Room(ref scratch.Corners, triangles * 3);
        for (int i = 0; i < corners.Length; i++)
        {
            ref int v = ref CollectionsMarshal.GetValueRefOrAddDefault(local, indices[i], out bool known);
            if (!known)
                v = local.Count - 1;
            corners[i] = v;
        }
        int vertices = local.Count;
        Span<int> aroundStart = Scratch.Room(ref scratch.AroundStart, vertices + 1);
        aroundStart.Clear();
        foreach (int v in corners)
            aroundStart[v + 1]++;
        for (int v = 0; v < vertices; v++)
            aroundStart[v + 1] += aroundStart[v];
        Span<int> around = Scratch.Room(ref scratch.Around, corners.Length);
        Span<int> fill = Scratch.Room(ref scratch.Fill, vertices + 1);
        aroundStart.CopyTo(fill);
        for (int i = 0; i < corners.Length; i++)
            around[fill[corners[i]]++] = i / 3;

        Span<Float3> centroids = Scratch.Room(ref scratch.Centroids, triangles);
        for (int t = 0; t < triangles; t++)
            centroids[t] = (Position(positions, indices[t * 3]) + Position(positions, indices[t * 3 + 1]) + Position(positions, indices[t * 3 + 2])) / 3f;

        Span<bool> used = Scratch.Room(ref scratch.Used, triangles);
        used.Clear();
        Span<int> inMeshlet = Scratch.Room(ref scratch.InMeshlet, vertices), listed = Scratch.Room(ref scratch.Listed, triangles);
        inMeshlet.Fill(-1);
        listed.Fill(-1);
        Span<uint> ordered = Scratch.Room(ref scratch.Ordered, triangles * 3);
        List<int> candidates = scratch.Candidates, members = scratch.Members;
        int written = 0, seed = 0, meshlet = 0, start = into.Count;

        while (written < triangles)
        {
            members.Clear();
            candidates.Clear();
            int vertexCount = 0;
            Float3 sum = Float3.Zero;
            while (members.Count < MaxTriangles)
            {
                int best = -1, bestNew = int.MaxValue;
                bool blocked = false;
                float bestDistance = float.MaxValue;
                Float3 centre = members.Count > 0 ? sum / members.Count : Float3.Zero;
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    int t = candidates[i];
                    if (used[t])
                    {
                        candidates[i] = candidates[^1];
                        candidates.RemoveAt(candidates.Count - 1);
                        continue;
                    }
                    int added = New(corners, inMeshlet, t, meshlet);
                    if (vertexCount + added > MaxVertices)
                    {
                        blocked = true;
                        continue;
                    }
                    Float3 d = centroids[t] - centre;
                    float distance = d.X * d.X + d.Y * d.Y + d.Z * d.Z;
                    if (added < bestNew || (added == bestNew && distance < bestDistance) || (added == bestNew && distance == bestDistance && t < best))
                        (best, bestNew, bestDistance) = (t, added, distance);
                }

                // Neighbours left that do not fit end the meshlet, an island used up goes on from the next triangle in index order
                if (best < 0 && blocked)
                    break;
                if (best < 0)
                {
                    while (seed < triangles && used[seed])
                        seed++;
                    if (seed == triangles || vertexCount + New(corners, inMeshlet, seed, meshlet) > MaxVertices)
                        break;
                    best = seed;
                }

                used[best] = true;
                members.Add(best);
                sum += centroids[best];
                for (int c = 0; c < 3; c++)
                {
                    int v = corners[best * 3 + c];
                    if (inMeshlet[v] == meshlet)
                        continue;
                    inMeshlet[v] = meshlet;
                    vertexCount++;
                    for (int a = aroundStart[v]; a < aroundStart[v + 1]; a++)
                    {
                        int t = around[a];
                        if (!used[t] && listed[t] != meshlet)
                        {
                            listed[t] = meshlet;
                            candidates.Add(t);
                        }
                    }
                }
            }

            AABB bounds = new() { Min = new Float3(float.MaxValue), Max = new Float3(float.MinValue) };
            uint first = (uint)written * 3;
            foreach (int t in members)
            {
                for (int c = 0; c < 3; c++)
                {
                    uint index = indices[t * 3 + c];
                    ordered[written * 3 + c] = index;
                    bounds.Encapsulate(Position(positions, index));
                }
                written++;
            }
            into.Add(new Meshlet(first, (uint)members.Count, new AABB(bounds.Min - displacement, bounds.Max + displacement)));
            meshlet++;
        }

        ordered.CopyTo(indices);
        if (into.Count - start == 1)
            into.RemoveAt(start);
    }

    // Vertices of triangle t not yet in the meshlet
    private static int New(ReadOnlySpan<int> corners, ReadOnlySpan<int> inMeshlet, int t, int meshlet)
    {
        int added = 0;
        for (int c = 0; c < 3; c++)
        {
            int v = corners[t * 3 + c];
            if (inMeshlet[v] != meshlet && (c == 0 || v != corners[t * 3]) && (c < 2 || v != corners[t * 3 + 1]))
                added++;
        }
        return added;
    }

    private static Float3 Position(uint[] positions, uint index)
    {
        int at = (int)index * 3;
        return new Float3(BitConverter.UInt32BitsToSingle(positions[at]), BitConverter.UInt32BitsToSingle(positions[at + 1]), BitConverter.UInt32BitsToSingle(positions[at + 2]));
    }
}
