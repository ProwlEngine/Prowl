// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Concurrent;

using Jitter2.Collision.Shapes;
using Jitter2.LinearMath;

using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>
/// Tests for Mesh.Version and the shared, cached physics-mesh bake (PhysicsWorld.BakeMesh /
/// BakedPhysicsMesh) - so the Jitter triangle mesh is built once per mesh and reused by every collider,
/// rebuilt only when the mesh changes.
/// </summary>
public class BakeMeshTests
{
    [Fact]
    public void MeshVersion_HasChanged_TracksAndResets()
    {
        var m = Mesh.CreateCube(Float3.One);
        uint last = m.Version;

        m.Vertices = m.Vertices;
        Assert.True(m.HasChanged(ref last));
        Assert.False(m.HasChanged(ref last)); // no change since last check
    }

    [Fact]
    public void BakeMesh_ExtractsTrianglesAndBuildsTriangleMesh()
    {
        var m = Mesh.CreateCube(Float3.One);

        BakedPhysicsMesh baked = PhysicsWorld.BakeMesh(m);

        Assert.NotNull(baked.TriangleMesh);
        Assert.True(baked.Triangles.Count > 0);
        Assert.Equal(m.Indices.Length / 3, baked.Triangles.Count);
        Assert.Equal(m.Version, baked.Version);
    }

    [Fact]
    public void BakeMesh_RebakesAfterMeshChanges()
    {
        var m = Mesh.CreateCube(Float3.One);
        BakedPhysicsMesh first = PhysicsWorld.BakeMesh(m);

        m.Vertices = m.Vertices; // bumps Version, invalidating the cached bake

        BakedPhysicsMesh second = PhysicsWorld.BakeMesh(m);
        Assert.NotSame(first, second);
        Assert.Equal(m.Version, second.Version);
    }

    [Fact]
    public void BakeMesh_ConcurrentCalls_ReturnSingleSharedInstance()
    {
        var m = Mesh.CreateCube(Float3.One);
        var results = new ConcurrentBag<BakedPhysicsMesh>();

        // Pure-CPU bake must be safe to call from many threads; all should converge on one cached bake.
        Parallel.For(0, 64, _ => results.Add(PhysicsWorld.BakeMesh(m)));

        Assert.Single(results.Distinct());
    }

    /// <summary>A mesh with its vertices spread evenly over a ball with a radius of 1, so that they are all corners of its hull.</summary>
    private static Mesh Ball(int vertices)
    {
        var points = new Float3[vertices];
        for (int i = 0; i < vertices; i++)
        {
            float z = 1 - 2 * (i + 0.5f) / vertices;
            (float sin, float cos) = MathF.SinCos(i * 2.399963f);
            points[i] = new Float3(cos * MathF.Sqrt(1 - z * z), sin * MathF.Sqrt(1 - z * z), z);
        }
        return new Mesh { Vertices = points, Indices = [.. Enumerable.Range(0, vertices - 2).SelectMany(i => new[] { (uint)i, (uint)i + 1, (uint)i + 2 })] };
    }

    private static Float3 Support(RigidBodyShape shape, Float3 direction)
    {
        shape.SupportMap(new JVector(direction.X, direction.Y, direction.Z), out JVector end);
        return new Float3(end.X, end.Y, end.Z);
    }

    /// <summary>Every corner slows down collisions, so only those that make a visible difference are kept.</summary>
    [Fact]
    public void ConvexShape_IsAccurateWithFewCorners()
    {
        Mesh mesh = Ball(3000);
        Float3[] ball = mesh.Vertices;
        var size = new Float3(1f, 0.2f, 0.05f);
        mesh.Vertices = [.. ball.Select(v => v * size)];

        PointCloudShape shape = PhysicsWorld.BakeMesh(mesh).CreateConvexShape();
        Float3[] corners = [.. ball.Select(v => Support(shape, v / size) / size)];
        Assert.All(ball.Zip(corners), p => Assert.InRange(Float3.Dot(p.First, p.Second), 0.97f, 1.0001f));
        Assert.InRange(corners.Distinct().Count(), 50, 250);
    }

    [Fact]
    public void ConvexShape_OfAThinPlate_KeepsEveryCorner()
    {
        Mesh mesh = Mesh.CreateCube(new Float3(2f, 0.001f, 1f));
        Quaternion turn = Quaternion.FromEuler(new Float3(30f, 40f, 50f));
        mesh.Vertices = [.. mesh.Vertices.Select(v => turn * v)];

        PointCloudShape shape = PhysicsWorld.BakeMesh(mesh).CreateConvexShape();
        Float3[] corners = [.. Ball(500).Vertices.Select(v => Support(shape, turn * (v * new Float3(1f, 1000f, 1f)))).Distinct()];
        Assert.Equal(mesh.Vertices.Distinct().Count(), corners.Length);
    }

    /// <summary>Working out the corners is slow, and moving colliders make their shapes again before each step.</summary>
    [Fact]
    public void ConvexShape_OnlySamplesTheMeshOnce()
    {
        BakedPhysicsMesh baked = PhysicsWorld.BakeMesh(Ball(300));
        PointCloudShape first = baked.CreateConvexShape();

        long before = GC.GetAllocatedBytesForCurrentThread();
        PointCloudShape second = baked.CreateConvexShape();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotSame(first, second); // each body needs a shape of its own
        Assert.True(allocated < 1000, $"{allocated} bytes were allocated");
    }
}
