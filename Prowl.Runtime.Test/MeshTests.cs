// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>Tests for <see cref="Mesh"/> CPU-side data (bounds, serialization).</summary>
public class MeshTests
{
    // Bounds must be correct for vertices far outside the old +/-99999 seed range.
    [Fact]
    public void RecalculateBounds_HandlesVerticesBeyond99999()
    {
        var m = new Mesh { Vertices = [new Float3(200000, 200000, 200000), new Float3(200001, 200002, 200003)] };
        m.RecalculateBounds();

        Assert.Equal(200000f, m.Bounds.Min.X, 1);
        Assert.Equal(200001f, m.Bounds.Max.X, 1);
        Assert.Equal(200003f, m.Bounds.Max.Z, 1);
    }

    // Serializing a vertex-less mesh must not throw.
    [Fact]
    public void Serialize_EmptyMesh_DoesNotThrow()
    {
        Exception? ex = Record.Exception(() => Serializer.Serialize(new Mesh()));
        Assert.Null(ex);
    }

    // The seam's duplicated column shares one normal, so lighting has no hard edge there.
    [Fact]
    public void CreateSphere_SeamVerticesShareNormals()
    {
        const int Rings = 12, Slices = 16;
        Mesh sphere = Mesh.CreateSphere(2f, Rings, Slices);
        for (int ring = 1; ring < Rings; ring++)
        {
            int first = ring * (Slices + 1), last = first + Slices;
            Assert.True(Float3.Distance(sphere.Normals[first], sphere.Normals[last]) < 1e-5f, $"ring {ring}");
            Assert.True(Float4.Distance(sphere.Tangents[first], sphere.Tangents[last]) < 1e-5f, $"ring {ring}");
        }
    }

    // Away from the seam the written tangents match the ones worked out from the UVs, handedness included.
    [Fact]
    public void CreateSphere_TangentsMatchUVs()
    {
        const int Rings = 12, Slices = 16;
        Mesh sphere = Mesh.CreateSphere(1f, Rings, Slices);
        Float4[] written = sphere.Tangents;
        sphere.RecalculateTangents();
        int vertex = 6 * (Slices + 1) + 5;
        Assert.True(Float3.Dot(written[vertex].XYZ, sphere.Tangents[vertex].XYZ) > 0.99f);
        Assert.Equal(sphere.Tangents[vertex].W, written[vertex].W);
    }

    // A mesh authored in centimetres under a 0.01 scaled node gets voxels of the requested world size
    [Fact]
    public void GenerateSDFs_VoxelSizeIsInWorldUnits()
    {
        var mesh = Mesh.CreateCube(new Float3(100f));
        Mesh.GenerateSDFs([mesh], new SdfOptions { VoxelSize = 0.25f, MaxResolution = 128 }, readBack: true, worldScales: [0.01f]);

        Assert.Equal(25f, mesh.SDF!.VoxelSize, 3);
    }

    // Distances are stored over the longest side of the volume
    [Fact]
    public void GenerateSDFs_DistanceRangeIsLongestSide()
    {
        var mesh = Mesh.CreateCube(new Float3(1f, 2f, 4f));
        Mesh.GenerateSDFs([mesh], SdfOptions.Default, readBack: true);

        AABB bounds = mesh.SDF!.Bounds;
        Assert.Equal(bounds.Max.Z - bounds.Min.Z, mesh.SDF.MaxDistance, 3);
    }
}
