// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Vector.Geometry;

using Xunit;

using Edge = Prowl.Vector.Geometry.GeometryData.Edge;
using Face = Prowl.Vector.Geometry.GeometryData.Face;
using Vertex = Prowl.Vector.Geometry.GeometryData.Vertex;

namespace Prowl.Vector.Tests;

/// <summary>The mesh operators that the other geometry tests leave out.</summary>
public class GeometryEditingTests
{
    private static GeometryData Box() => GeometryGenerator.Box(new Float3(2));

    private static GeometryData Quad(out Vertex[] v)
    {
        var mesh = new GeometryData();
        v = [mesh.AddVertex(new Float3(0, 0, 0)), mesh.AddVertex(new Float3(0, 0, 1)), mesh.AddVertex(new Float3(1, 0, 1)), mesh.AddVertex(new Float3(1, 0, 0))];
        mesh.AddFace(v);
        return mesh;
    }

    private static Face Side(GeometryData mesh, Float3 normal) => mesh.Faces.First(f => Float3.Dot(f.Normal(), normal) > 0.99f);

    private static (int, int, int) Counts(GeometryData mesh) => (mesh.Vertices.Count, mesh.Edges.Count, mesh.Faces.Count);

    [Fact]
    public void GeneratorsMakeClosedOutwardSolids()
    {
        void Check(GeometryData mesh, float volume, float share)
        {
            Assert.All(mesh.Edges, e => Assert.Equal(2, e.NeighborFaces().Count));
            Assert.InRange(TestUtil.SignedVolume(mesh) / volume, share, 1.0001f);
        }

        var center = new Float3(1, 2, 3);
        Check(GeometryGenerator.Cone(1, 3, center, 24), Maths.PI, 0.97f);
        Check(GeometryGenerator.Torus(3, 1, center, 24, 24), 6 * Maths.PI * Maths.PI, 0.97f);
        Check(GeometryGenerator.Dodecahedron(1, center), 2.7852f, 0.999f);
        Check(GeometryGenerator.Box(new Float3(1, 2, 3), center, new Int3(1, 2, 3)), 6, 0.999f);
        // Its poles are a ring of vertices in one place, so that every face is a quad, which leaves it open there
        Assert.InRange(TestUtil.SignedVolume(GeometryGenerator.Sphere(1, center)), 4f, 4 / 3f * Maths.PI);
        Check(GeometryGenerator.Icosphere(1, center), 4 / 3f * Maths.PI, 0.95f);
        Check(GeometryGenerator.Cylinder(1, 2, center), 2 * Maths.PI, 0.97f);
        Check(GeometryGenerator.Octahedron(1, center), 0.4714f, 0.999f);
        Assert.True(TestUtil.SignedVolume(GeometryGenerator.Tetrahedron(1, center)) > 0.1f);
        Assert.Equal(24, GeometryGenerator.Cone(1, 3, center, 24, capBottom: false).Faces.Count);
        Assert.All(GeometryGenerator.Dodecahedron(2, center).Vertices, v => TestUtil.AssertClose(2f, Float3.Distance(v.Point, center)));
    }

    [Fact]
    public void MovingFacesAndVertices()
    {
        GeometryData mesh = Box();
        Face top = Side(mesh, Float3.UnitY);
        GeometryOperators.TransformFaces(mesh, [top], Float4x4.CreateTranslation(Float3.UnitY));
        TestUtil.AssertClose(12f, TestUtil.SignedVolume(mesh));

        GeometryOperators.TransformVertices(mesh, [.. mesh.Vertices], p => p * 2);
        TestUtil.AssertClose(96f, TestUtil.SignedVolume(mesh), 1e-3f);
        GeometryOperators.ScaleVertices(mesh, [.. mesh.Vertices], Float3.One, new Float3(0.5f, 1, 1), Quaternion.RotateY(Maths.PI / 2));
        TestUtil.AssertClose(48f, TestUtil.SignedVolume(mesh), 1e-3f);
        TestUtil.AssertClose(2f, mesh.Vertices.Max(v => v.Point.Z) - mesh.Vertices.Min(v => v.Point.Z), 1e-3f);
    }

    [Fact]
    public void FlattenPutsVerticesOnOnePlane()
    {
        GeometryData mesh = Quad(out Vertex[] v);
        v[0].Point += new Float3(0, 0.2f, 0);
        v[2].Point += new Float3(0, 0.2f, 0);
        GeometryOperators.FlattenVertices(mesh, v);

        Assert.All(v, vertex => TestUtil.AssertClose(0.1f, vertex.Point.Y));
    }

    [Fact]
    public void RemovingOneSideOfAPlane()
    {
        GeometryData above = Box(), below = Box();
        GeometryOperators.RemoveVerticesOnPlanePositiveSide(above, new Plane(Float3.UnitY, 1));
        GeometryOperators.RemoveVerticesOnPlaneNegativeSide(below, new Plane(Float3.UnitY, 1));

        Assert.Equal((8, 12, 6), Counts(above)); // Those on the plane stay
        Assert.Equal((4, 4, 1), Counts(below));
    }

    [Fact]
    public void NearpointFindsTheClosestValue()
    {
        GeometryData mesh = Quad(out Vertex[] v);
        mesh.AddVertexAttribute("heat", GeometryData.AttributeBaseType.Float, 1);
        for (int i = 0; i < 4; i++) v[i].SetAttribute("heat", new GeometryData.FloatAttributeValue(i * 10f));

        Assert.Equal(v[2], GeometryOperators.Nearpoint(mesh, new GeometryData.FloatAttributeValue(18f), "heat"));
        Assert.Null(GeometryOperators.Nearpoint(mesh, new GeometryData.FloatAttributeValue(18f), "cold"));
    }

    [Fact]
    public void WeldAtPositionsLeavesTheRest()
    {
        var mesh = new GeometryData();
        foreach (float x in (float[])[0, 0.01f, 5, 5.01f]) mesh.AddVertex(new Float3(x, 0, 0));

        Assert.Equal(1, GeometryOperators.WeldVerticesAtPositions(mesh, [Float3.Zero], 0.1f));
        Assert.Equal(3, mesh.Vertices.Count);
        TestUtil.AssertClose(0.005f, mesh.Vertices.Min(v => v.Point.X));
    }

    [Fact]
    public void FaceRegionsAreThoseThatTouch()
    {
        GeometryData mesh = Box();
        Face top = Side(mesh, Float3.UnitY), bottom = Side(mesh, -Float3.UnitY), side = Side(mesh, Float3.UnitX);

        Assert.Equal(2, GeometryOperators.FaceRegions([top, bottom]).Count);
        Assert.Single(GeometryOperators.FaceRegions([top, bottom, side]));
    }

    [Fact]
    public void IntersectingFacesAreCutWhereTheyCross()
    {
        GeometryData mesh = GeometryGenerator.Plane(new Float2(2, 2));
        Vertex[] v = [.. new Float3[] { new(-0.5f, -1, 0), new(-0.5f, 1, 0), new(0.5f, 1, 0), new(0.5f, -1, 0) }.Select(p => mesh.AddVertex(p))];
        mesh.AddFace(v);

        Assert.Equal(1, GeometryOperators.IntersectFaces(mesh));
        Vertex a = Assert.IsType<Vertex>(mesh.FindVertex(new Float3(-0.5f, 0, 0))), b = Assert.IsType<Vertex>(mesh.FindVertex(new Float3(0.5f, 0, 0)));
        Assert.NotNull(mesh.FindEdge(a, b));
        Assert.True(mesh.Faces.Count >= 3); // The upright one is in two
        Assert.Equal(0, GeometryOperators.IntersectFaces(Box()));
    }

    [Fact]
    public void AddLineJoinsVerticesAndEdges()
    {
        GeometryData mesh = Quad(out Vertex[] v);
        Edge side = mesh.FindEdge(v[2], v[3])!;
        List<Edge> line = GeometryOperators.AddLine(mesh, [v[0].Point, new Float3(0.5f, 1, 0.5f), new Float3(1, 0, 0.5f)], new LineAnchor { Vertex = v[0] }, new LineAnchor { Edge = side, Point = new Float3(1, 0, 0.5f) });

        Assert.Equal(2, line.Count);
        Assert.True(line[0].ContainsVertex(v[0]));
        Vertex split = mesh.FindVertex(new Float3(1, 0, 0.5f))!;
        Assert.True(line[1].ContainsVertex(split));
        Assert.Equal(5, mesh.Faces.Single().VertCount);
    }

    [Fact]
    public void AddQuadFacesTheViewer()
    {
        Float3[] corners = [new(0, 0, 0), new(0, 0, 1), new(1, 0, 1), new(1, 0, 0)];
        foreach (Float3 view in (Float3[])[Float3.UnitY, -Float3.UnitY])
            TestUtil.AssertClose(-view, GeometryOperators.AddQuad(new GeometryData(), corners, new Vertex?[4], view).Normal());
    }

    [Fact]
    public void FillChainClosesAHole()
    {
        GeometryData mesh = Box();
        Face top = Side(mesh, Float3.UnitY);
        List<Edge> rim = [.. top.NeighborEdges()];
        mesh.RemoveFace(top);

        Assert.Throws<InvalidOperationException>(() => GeometryOperators.FillChain(mesh, [rim[0], mesh.Edges.First(e => !rim.Contains(e) && !e.ContainsVertex(rim[0].Vert1) && !e.ContainsVertex(rim[0].Vert2))]));
        TestUtil.AssertClose(Float3.UnitY, GeometryOperators.FillChain(mesh, rim).Normal());
        TestUtil.AssertClose(8f, TestUtil.SignedVolume(mesh));
    }

    [Fact]
    public void ExtrudingEdgesAndVertices()
    {
        GeometryData mesh = Quad(out Vertex[] v);
        Edge copy = Assert.Single(GeometryOperators.ExtrudeEdgesInPlace(mesh, [mesh.FindEdge(v[2], v[3])!]));
        foreach (Vertex end in (Vertex[])[copy.Vert1, copy.Vert2]) end.Point += Float3.UnitX;
        Assert.Equal((6, 7, 2), Counts(mesh));
        Assert.All(mesh.Faces, f => TestUtil.AssertClose(Float3.UnitY, f.Normal()));

        Vertex tip = Assert.Single(GeometryOperators.ExtrudeVertices(mesh, [v[0]]));
        Assert.NotNull(mesh.FindEdge(v[0], tip));
        Assert.Equal(v[0].Point, tip.Point);
    }

    [Fact]
    public void RipOpensTheSurface()
    {
        GeometryData mesh = GeometryGenerator.Plane(new Float2(2, 2), segments: new Int2(2, 1));
        Edge middle = mesh.Edges.Single(e => e.NeighborFaces().Count == 2);
        List<Vertex> side = GeometryOperators.Rip(mesh, [middle], p => Float3.Distance(p, new Float3(-5, 0, 0)));

        Assert.Equal(2, side.Count);
        Assert.All(mesh.Edges, e => Assert.Single(e.NeighborFaces()));
        Assert.All(side, s => Assert.True(Assert.Single(s.NeighborFaces()).Center().X < 0));
    }

    [Fact]
    public void BridgeFacesJoinsTwoSolids()
    {
        GeometryData mesh = Box();
        List<Vertex> second = GeometryOperators.CopyFaces(mesh, [.. mesh.Faces], [], p => p + new Float3(5, 0, 0));
        Face left = Side(mesh, Float3.UnitX), right = mesh.Faces.Single(f => f.Normal().X < -0.99f && second.Contains(f.NeighborVertices()[0]));
        List<Face> walls = GeometryOperators.BridgeFaces(mesh, left, right, 3);

        Assert.Equal(12, walls.Count);
        Assert.Equal(22, mesh.Faces.Count);
        TestUtil.AssertClose(28f, TestUtil.SignedVolume(mesh), 1e-3f);
        Assert.All(mesh.Edges, e => Assert.Equal(2, e.NeighborFaces().Count));
    }

    [Fact]
    public void ShadingAndCornerNormals()
    {
        GeometryData mesh = Box();
        Assert.Equal(8, GeometryOperators.Shade(mesh, mesh.Faces, smooth: true).Count);
        GeometryOperators.CornerNormals(mesh, "shading");
        Float3 Shaded(GeometryData.Loop c) => ((GeometryData.FloatAttributeValue)c.Attributes["shading"]).AsVector3();
        Assert.All(mesh.Faces.SelectMany(f => f.Corners()), c => TestUtil.AssertClose(Float3.Normalize(c.Vert.Point), Shaded(c)));

        GeometryOperators.Shade(mesh, mesh.Faces, smooth: false);
        GeometryOperators.CornerNormals(mesh, "shading");
        Assert.All(mesh.Faces, f => Assert.All(f.Corners(), c => TestUtil.AssertClose(f.Normal(), Shaded(c))));
    }

    [Fact]
    public void SofteningEdges()
    {
        GeometryData mesh = Quad(out Vertex[] v);
        GeometryOperators.SoftenPolyline(mesh, [v[0].Point, v[1].Point, v[2].Point], closed: false);
        Assert.Equal([true, true, false, false], Enumerable.Range(0, 4).Select(i => mesh.FindEdge(v[i], v[(i + 1) % 4])!.IsSoft));
        GeometryOperators.SetSoft(mesh, mesh.Edges, false);
        Assert.DoesNotContain(mesh.Edges, e => e.IsSoft);

        GeometryData cylinder = GeometryGenerator.Cylinder(1, 1, segments: 12);
        GeometryOperators.SoftenByAngle(cylinder, cylinder.Edges, 40);
        Assert.Equal(12, cylinder.Edges.Count(e => e.IsSoft));
    }

    [Fact]
    public void CopyFacesMakesASecondSolid()
    {
        GeometryData mesh = Box();
        List<Vertex> copies = GeometryOperators.CopyFaces(mesh, [.. mesh.Faces], [], p => p + new Float3(5, 0, 0));

        Assert.Equal(8, copies.Count);
        Assert.Equal((16, 24, 12), Counts(mesh));
        TestUtil.AssertClose(16f, TestUtil.SignedVolume(mesh), 1e-3f);
    }

    [Fact]
    public void DeletingVerticesAndEdges()
    {
        GeometryData mesh = Box();
        GeometryOperators.DeleteVertices(mesh, [mesh.Vertices.First()]);
        Assert.Equal((7, 9, 3), Counts(mesh));

        mesh = Box();
        GeometryOperators.DeleteEdges(mesh, [mesh.Edges.First()]);
        Assert.Equal(4, mesh.Faces.Count);

        // One in the middle of a line joins it back up
        mesh = Quad(out Vertex[] v);
        GeometryOperators.SplitEdge(mesh, mesh.FindEdge(v[0], v[1])!, v[0], 0.5f, out _);
        GeometryOperators.DeleteVertices(mesh, [mesh.FindVertex(new Float3(0, 0, 0.5f))!]);
        Assert.Equal((4, 4, 1), Counts(mesh));
    }

    [Fact]
    public void FoldingMakesTrianglesWithHiddenEdges()
    {
        GeometryData mesh = Box();
        GeometryOperators.FoldFaces(mesh, mesh.Faces.ToList());

        Assert.Equal(12, mesh.Faces.Count);
        Assert.Equal(6, mesh.Edges.Count(e => e.IsHidden));
        TestUtil.AssertClose(8f, TestUtil.SignedVolume(mesh));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SquarifyMakesASquare(bool uniform)
    {
        GeometryData mesh = Quad(out Vertex[] v);
        v[2].Point += new Float3(0.3f, 0, 0.2f);
        for (int i = 0; i < 20; i++) GeometryOperators.SquarifyQuads(mesh, 0.5f, uniform);

        float side = Float3.Distance(v[0].Point, v[1].Point);
        Assert.InRange(side, 0.8f, 1.4f);
        for (int i = 0; i < 4; i++) TestUtil.AssertClose(side, Float3.Distance(v[i].Point, v[(i + 1) % 4].Point), 1e-3f);
        TestUtil.AssertClose(side * MathF.Sqrt(2), Float3.Distance(v[0].Point, v[2].Point), 1e-3f);
    }

    [Fact]
    public void OffsetOutlineMovesInOrOut()
    {
        GeometryData mesh = Quad(out _);
        float Width(float by) => GeometryData.OffsetOutline([.. mesh.Faces], by) is { } points ? points.Max(p => p.X) - points.Min(p => p.X) : -1;

        TestUtil.AssertClose(0.6f, Width(0.2f));
        TestUtil.AssertClose(1.4f, Width(-0.2f));
        Assert.Equal(-1f, Width(0.6f));
    }
}
