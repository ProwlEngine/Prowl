// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Jitter2.Collision.Shapes;
using Jitter2.LinearMath;

using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// The CPU-baked physics representation of a <see cref="Mesh"/>: the triangle soup (mesh-local space)
/// plus a Jitter <see cref="Jitter2.Collision.Shapes.TriangleMesh"/> (the concave acceleration
/// structure). Built once per mesh via <see cref="PhysicsWorld.BakeMesh"/> and shared by every collider
/// that uses the mesh, so the (potentially expensive) bake happens a single time instead of per
/// MeshCollider instance. The convex shape is made the first time that a collider needs it.
/// </summary>
public sealed class BakedPhysicsMesh
{
    private readonly Lazy<PointCloudShape> _convexShape;

    /// <summary>The triangle soup in mesh-local space.</summary>
    public IReadOnlyList<JTriangle> Triangles { get; }

    /// <summary>
    /// The concave triangle mesh, shareable across many <see cref="TriangleShape"/>s. It holds only the
    /// non-degenerate triangles, so it can contain fewer than <see cref="Triangles"/>; index into it by
    /// its own <c>Indices.Length</c>, never by the soup count.
    /// </summary>
    public TriangleMesh TriangleMesh { get; }

    /// <summary>The <see cref="Mesh.Version"/> this was baked from, used to detect staleness.</summary>
    public uint Version { get; }

    private BakedPhysicsMesh(List<JTriangle> triangles, TriangleMesh triangleMesh, uint version)
    {
        Triangles = triangles;
        TriangleMesh = triangleMesh;
        Version = version;
        _convexShape = new Lazy<PointCloudShape>(() => new PointCloudShape(PickConvexCorners(triangleMesh.Vertices)));
    }

    /// <summary>
    /// Creates a convex shape around the mesh.
    /// </summary>
    /// <remarks><see cref="ConvexHullShape"/> can't be used, as it needs points that already lie on a valid hull.</remarks>
    /// <exception cref="InvalidOperationException">The mesh is flat.</exception>
    public PointCloudShape CreateConvexShape() => _convexShape.Value.Clone();

    /// <summary>
    /// Bake a mesh into its physics representation. This is pure CPU work (it touches no GPU or
    /// main-thread-only state), so it is safe to call from any thread. Prefer
    /// <see cref="PhysicsWorld.BakeMesh"/>, which caches and shares the result per mesh.
    /// </summary>
    public static BakedPhysicsMesh Build(Mesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);

        uint version = mesh.Version;
        Float3[] vertices = mesh.Vertices;
        uint[] indices = mesh.Indices;
        var triangles = new List<JTriangle>(indices.Length / 3);

        // i + 2 < indices.Length guards malformed meshes whose index count isn't a multiple of 3,
        // and protects the i+1/i+2 reads.
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];

            // Skip triangles whose indices are out of range.
            if (i0 >= vertices.Length || i1 >= vertices.Length || i2 >= vertices.Length)
                continue;

            triangles.Add(new JTriangle(vertices[i0].ToJitter(), vertices[i1].ToJitter(), vertices[i2].ToJitter()));
        }

        return new BakedPhysicsMesh(triangles, new TriangleMesh(triangles, true), version);
    }

    /// <summary>
    /// Picks as few vertices as possible whose convex hull is still close to that of the whole mesh, since every collision
    /// query goes through them all. It keeps adding the vertex that sticks out the most.
    /// </summary>
    private static List<JVector> PickConvexCorners(ReadOnlySpan<JVector> vertices)
    {
        // Corners can be missed with many fewer directions, while more take longer without being much more accurate.
        const int DirectionCount = 1000;

        // How far the mesh can stick out, as a fraction of its length, width or thickness.
        const float Tolerance = 0.01f;

        // Find the farthest vertex in directions that are spread evenly once the mesh is scaled to be as wide and thick as
        // it is long. The distances below are also at that scale, so thin meshes stay accurate.
        var supportMap = new VertexSupportMap(vertices);
        (JVector x, JVector y, JVector z) = MeasureAxes(vertices.ToArray(), supportMap);
        var directions = new JVector[DirectionCount];
        var farthest = new JVector[DirectionCount];
        for (int i = 0; i < DirectionCount; i++)
        {
            // Points on a spiral, turning by the golden angle each time.
            float height = 1f - (2 * i + 1f) / DirectionCount;
            float radius = MathF.Sqrt(1f - height * height);
            (float sin, float cos) = MathF.SinCos(i * 2.3999632f);
            directions[i] = x * (radius * cos) + y * (radius * sin) + z * height;
            supportMap.SupportMap(directions[i], out farthest[i]);
        }

        var corners = new List<JVector>();
        var distances = new float[DirectionCount]; // from the picked corners to the farthest vertex
        Array.Fill(distances, float.PositiveInfinity);
        JVector next = farthest[0];
        float worst;
        do
        {
            JVector corner = next;
            corners.Add(corner);
            worst = 0f;
            for (int i = 0; i < DirectionCount; i++)
            {
                distances[i] = MathF.Min(distances[i], JVector.Dot(directions[i], farthest[i] - corner));
                if (distances[i] > worst) (worst, next) = (distances[i], farthest[i]);
            }
        } while (worst > Tolerance);
        return corners;
    }

    /// <summary>
    /// Finds the directions of the mesh's length, width and thickness, each divided by the size of the mesh that way.
    /// </summary>
    private static (JVector X, JVector Y, JVector Z) MeasureAxes(JVector[] vertices, VertexSupportMap supportMap)
    {
        JVector start = vertices.MaxBy(v => (v - vertices[0]).LengthSquared());
        JVector end = vertices.MaxBy(v => (v - start).LengthSquared());
        JVector x = JVector.NormalizeSafe(end - start);
        JVector side = vertices.MaxBy(v => JVector.Cross(v - start, x).LengthSquared()) - start;
        JVector y = JVector.NormalizeSafe(side - x * JVector.Dot(side, x));
        return (DivideBySize(x), DivideBySize(y), DivideBySize(JVector.Cross(x, y)));

        JVector DivideBySize(JVector axis)
        {
            supportMap.SupportMap(axis, out JVector max);
            supportMap.SupportMap(-axis, out JVector min);
            float size = JVector.Dot(axis, max - min);
            return size > 0f ? axis * (1f / size) : axis;
        }
    }
}
