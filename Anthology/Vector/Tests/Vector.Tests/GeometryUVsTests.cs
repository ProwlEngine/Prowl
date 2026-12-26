// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.Linq;

using Prowl.Vector.Geometry;

using Xunit;

using Corner = Prowl.Vector.Geometry.GeometryData.Loop;
using Face = Prowl.Vector.Geometry.GeometryData.Face;

namespace Prowl.Vector.Tests;

public class GeometryUVsTests
{
    /// <summary>A flat grid of squares one unit across, facing up from the origin.</summary>
    private static GeometryData Grid(int columns, int rows)
    {
        var mesh = new GeometryData();
        GeometryData.Vertex[] v = [.. Enumerable.Range(0, (columns + 1) * (rows + 1)).Select(i => mesh.AddVertex(new Float3(i % (columns + 1), 0, i / (columns + 1))))];
        for (int z = 0; z < rows; z++)
            for (int x = 0; x < columns; x++)
            {
                int i = z * (columns + 1) + x, up = i + columns + 1;
                mesh.AddFace(v[i], v[up], v[up + 1], v[i + 1]);
            }

        GeometryUVs.EnsureUV(mesh);
        return mesh;
    }

    /// <summary>A grid with each point's UV where it is in space, so in one island.</summary>
    private static GeometryData Mapped(int columns, int rows)
    {
        GeometryData mesh = Grid(columns, rows);
        foreach (Corner corner in Corners(mesh)) GeometryUVs.Set(corner, new Float2(corner.Vert.Point.X, corner.Vert.Point.Z));
        return mesh;
    }

    private static List<Corner> Corners(GeometryData mesh) => [.. mesh.Faces.SelectMany(f => f.Corners())];

    private static List<Corner> At(GeometryData mesh, float x, float z) => [.. Corners(mesh).Where(c => c.Vert.Point == new Float3(x, 0, z))];

    [Fact]
    public void IslandsAndSeams()
    {
        GeometryData mesh = Mapped(3, 1);
        Face last = mesh.Faces.Last();
        Assert.Single(GeometryUVs.Islands(mesh, [.. mesh.Faces]));

        GeometryUVs.MoveUVs(mesh, last.Corners(), new Float2(5, 0));
        Assert.Equal([2, 1], GeometryUVs.Islands(mesh, [.. mesh.Faces]).Select(i => i.Count));
        GeometryUVs.SeamsFromIslands(mesh);
        GeometryData.Edge seam = Assert.Single(mesh.Edges, GeometryUVs.IsSeam);
        Assert.Contains(last, seam.NeighborFaces());

        GeometryUVs.Stitch(mesh, [seam], [.. mesh.Faces]);
        Assert.Single(GeometryUVs.Islands(mesh, [.. mesh.Faces]));

        GeometryUVs.SetSeams(mesh, mesh.Edges, false);
        GeometryUVs.SeamsFromMaterials(mesh, f => f == last ? 1 : 0);
        Assert.Equal(seam, Assert.Single(mesh.Edges, GeometryUVs.IsSeam));

        GeometryData box = GeometryGenerator.Box(Float3.One);
        GeometryUVs.SeamsFromSharp(box, 80);
        Assert.All(box.Edges, e => Assert.True(GeometryUVs.IsSeam(e)));
    }

    [Fact]
    public void PinsAndClearing()
    {
        GeometryData mesh = Mapped(1, 1);
        Corner corner = Corners(mesh)[0];
        mesh.AddLoopAttribute(GeometryUVs.PinAttribute, GeometryData.AttributeBaseType.Int, 1);
        GeometryUVs.SetPinned([corner], true);
        Assert.Equal(corner, Assert.Single(Corners(mesh), GeometryUVs.IsPinned));

        GeometryUVs.Clear(mesh);
        Assert.False(mesh.HasLoopAttribute(GeometryData.UvAttribute) || GeometryUVs.IsPinned(corner));
        Assert.Equal(Float2.Zero, GeometryUVs.Get(corner));
    }

    [Fact]
    public void Projections()
    {
        GeometryData box = GeometryGenerator.Box(Float3.One);
        GeometryUVs.Cube(box, box.Faces);
        Assert.All(box.Faces, f =>
        {
            (float surface, float texture) = GeometryUVs.Areas(f);
            Assert.Equal((1f, 1f), (surface, texture));
        });

        foreach (bool round in (bool[])[true, false])
        {
            GeometryData mesh = round ? GeometryGenerator.Sphere(1, segments: 12, rings: 6) : GeometryGenerator.Cylinder(1, 1, segments: 12);
            if (round) GeometryUVs.Sphere(mesh, mesh.Faces);
            else GeometryUVs.Cylinder(mesh, mesh.Faces);
            foreach (Face face in mesh.Faces.Where(f => Maths.Abs(f.Normal().Y) < 0.7f))
            {
                List<float> us = [.. face.Corners().Select(c => GeometryUVs.Get(c).X)];
                Assert.InRange(us.Max() - us.Min(), 0f, 1 / 12f + 1e-4f);
                Assert.All(face.Corners(), c => Assert.InRange(GeometryUVs.Get(c).Y, -1e-4f, 1.0001f));
            }
        }
    }

    [Fact]
    public void FromViewAndReset()
    {
        GeometryData mesh = Grid(4, 2);
        GeometryUVs.FromView(mesh, [.. mesh.Faces], p => new Float2(p.X * 10 + 7, p.Z * 10));
        TestUtil.AssertClose(new Float2(1, 0.5f), GeometryUVs.Get(At(mesh, 4, 2)[0]));

        GeometryUVs.Reset(mesh, mesh.Faces);
        Assert.All(mesh.Faces, f => TestUtil.AssertClose(1f, GeometryUVs.Areas(f).Texture));
        Assert.All(mesh.Faces, f => Assert.Equal(f.Corners().Count(), f.Corners().Select(GeometryUVs.Get).Distinct().Count()));
    }

    [Fact]
    public void MovingPoints()
    {
        GeometryData mesh = Mapped(1, 1);
        List<Corner> corners = Corners(mesh);
        Float2 Of(float x, float z) => GeometryUVs.Get(At(mesh, x, z)[0]);

        GeometryUVs.Flip(mesh, corners, 0);
        Assert.Equal((new Float2(1, 0), new Float2(0, 1)), (Of(0, 0), Of(1, 1)));
        GeometryUVs.Flip(mesh, corners, 0);
        GeometryUVs.Rotate(mesh, corners, Maths.PI / 2);
        TestUtil.AssertClose(new Float2(1, 0), Of(0, 0));
        GeometryUVs.Transform(mesh, corners, uv => uv + new Float2(0.13f, 0.26f));
        GeometryUVs.SnapToPixels(mesh, corners, 4, 2);
        TestUtil.AssertClose(new Float2(1.25f, 0.5f), Of(0, 0));
        GeometryUVs.Align(mesh, corners, 1);
        Assert.All(corners, c => TestUtil.AssertClose(1f, GeometryUVs.Get(c).Y));
        GeometryUVs.Weld(mesh, corners);
        Assert.Single(corners.Select(GeometryUVs.Get).Distinct());
        GeometryUVs.MoveUVs(mesh, corners, Float2.One, absolute: true);
        Assert.Equal(Float2.One, GeometryUVs.Centre(corners));
    }

    [Fact]
    public void LinesOfPoints()
    {
        GeometryData mesh = Mapped(3, 1);
        List<Corner> row = [.. Corners(mesh).Where(c => c.Vert.Point.Z == 0)];
        GeometryUVs.MoveUVs(mesh, At(mesh, 1, 0), new Float2(0.5f, 0.3f));

        GeometryUVs.Straighten(mesh, row);
        TestUtil.AssertClose(new Float2(1.5f, 0), GeometryUVs.Get(At(mesh, 1, 0)[0]));
        GeometryUVs.Distribute(mesh, row);
        Assert.All(At(mesh, 1, 0), c => TestUtil.AssertClose(new Float2(1, 0), GeometryUVs.Get(c)));
    }

    [Fact]
    public void RelaxMovesOnlyTheInside()
    {
        GeometryData mesh = Mapped(2, 2);
        GeometryUVs.MoveUVs(mesh, At(mesh, 1, 1), new Float2(0.4f, 0));
        GeometryUVs.Relax(mesh, Corners(mesh), [.. mesh.Faces], 0.5f);

        Assert.All(At(mesh, 1, 1), c => TestUtil.AssertClose(new Float2(1.2f, 1), GeometryUVs.Get(c)));
        Assert.Equal(new Float2(2, 1), GeometryUVs.Get(At(mesh, 2, 1)[0]));
    }

    [Fact]
    public void IslandsShareOneScale()
    {
        GeometryData mesh = Mapped(2, 1);
        GeometryUVs.Transform(mesh, mesh.Faces.Last().Corners(), uv => uv * 3 + new Float2(9, 9));
        GeometryUVs.AverageIslandScale(mesh, [.. mesh.Faces]);

        Assert.All(mesh.Faces, f => TestUtil.AssertClose(5f, GeometryUVs.Areas(f).Texture, 1e-3f));
    }

    [Fact]
    public void OverlapsAreFound()
    {
        GeometryData mesh = Mapped(3, 1);
        List<Face> faces = [.. mesh.Faces];
        Assert.Empty(GeometryUVs.OverlappingFaces(faces));

        GeometryUVs.MoveUVs(mesh, faces[2].Corners(), new Float2(-0.5f, 0));
        Assert.Equal([faces[1], faces[2]], GeometryUVs.OverlappingFaces(faces).OrderBy(faces.IndexOf));
    }

    [Fact]
    public void FollowQuadKeepsTheProportions()
    {
        GeometryData mesh = Grid(3, 1);
        foreach (GeometryData.Vertex v in mesh.Vertices.Where(v => v.Point.X == 3)) v.Point = new Float3(5, 0, v.Point.Z);
        Face first = mesh.Faces.First();
        foreach (Corner corner in first.Corners()) GeometryUVs.Set(corner, new Float2(corner.Vert.Point.X, corner.Vert.Point.Z) * 0.1f);
        GeometryUVs.FollowQuad(mesh, first, [.. mesh.Faces]);

        Assert.All(Corners(mesh), c => TestUtil.AssertClose(new Float2(c.Vert.Point.X, c.Vert.Point.Z) * 0.1f, GeometryUVs.Get(c)));
    }

    [Fact]
    public void LayoutImageDrawsTheEdges()
    {
        GeometryData mesh = Mapped(1, 1);
        GeometryUVs.Transform(mesh, Corners(mesh), uv => uv * 0.5f);
        byte[] image = GeometryUVs.LayoutImage(mesh.Faces, 8, 8);
        bool Drawn(int x, int y) => image[(y * 8 + x) * 4 + 3] == 255;

        // The bottom left quarter of the texture, with rows from the top
        Assert.True(Drawn(0, 6) && Drawn(2, 4) && Drawn(4, 6));
        Assert.False(Drawn(2, 6) || Drawn(6, 2) || Drawn(2, 2));
    }

    [Fact]
    public void PlanarMappings()
    {
        var mapping = new UvMapping(Float3.UnitX * 2, 1, Float3.UnitZ, 3);
        Assert.Equal(new Float2(9, 9), mapping.Map(new Float3(4, 5, 6)));
        Assert.True(mapping.Matches(mapping with { Uo = 1.00001f }));
        Assert.False(mapping.Matches(mapping with { Uo = 1.1f }));

        var space = SurfaceTexSpace.FromFace(Float3.UnitZ, new Float2(1, 2), new Float2(2, 4), 90);
        TestUtil.AssertClose(new Float2(6 / 2f + 1, -5 / 4f + 2), space.Project(new Float3(5, 6, 7)));
        Assert.True(space == SurfaceTexSpace.FromFace(Float3.UnitZ, new Float2(1, 2), new Float2(2, 4), 90) && space != default);
    }
}
