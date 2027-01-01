// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;

using Prowl.Echo;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

public sealed class SpriteTests : RuntimeTestBase
{
    private const int Size = 32;

    private static byte[] Disc(float radius, float hole = 0)
    {
        byte[] alpha = new byte[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                float dx = x + 0.5f - Size / 2f, dy = y + 0.5f - Size / 2f;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                alpha[y * Size + x] = d <= radius && d >= hole ? (byte)255 : (byte)0;
            }
        return alpha;
    }

    private static Sprite Quad()
    {
        var sprite = new Sprite { Rect = new SpriteRect(0, 0, 200, 100), PixelsPerUnit = 100, Pivot = new Float2(0, 0) };
        sprite.BuildQuadGeometry(200, 100);
        return sprite;
    }

    [Fact]
    public void Renderers_DrawingOneSprite_ShareItsMesh_WhateverTheirFlip()
    {
        Sprite sprite = Quad();
        var a = CreateGameObject().AddComponent<SpriteRenderer>();
        var b = CreateGameObject().AddComponent<SpriteRenderer>();
        a.Sprite = sprite;
        b.Sprite = sprite;
        b.FlipX = true;

        Assert.Same(a.DrawnMesh(), b.DrawnMesh());
        Assert.Same(sprite.Mesh, a.DrawnMesh());
    }

    [Fact]
    public void SpriteMesh_FollowsNewGeometry_InTheSameMesh()
    {
        Sprite sprite = Quad();
        Mesh mesh = sprite.Mesh!;

        sprite.Pivot = new Float2(0.5f, 0.5f);
        sprite.BuildQuadGeometry(200, 100);

        Assert.Same(mesh, sprite.Mesh);
        Assert.Equal(new Float3(-1, -0.5f, 0), mesh.Vertices[0]);
    }

    [Fact]
    public void Flip_MirrorsTheDrawMatrix_AboutThePivot()
    {
        var renderer = CreateGameObject().AddComponent<SpriteRenderer>();
        renderer.Transform.Position = new Float3(3, 4, 0);
        renderer.FlipX = true;

        Float4x4 draw = renderer.DrawMatrix();

        Assert.Equal(new Float3(1, 4, 0), Float4x4.TransformPoint(new Float3(2, 0, 0), draw));
        renderer.FlipX = false;
        renderer.FlipY = true;
        Assert.Equal(new Float3(3, 3, 0), Float4x4.TransformPoint(new Float3(0, 1, 0), renderer.DrawMatrix()));
    }

    // SpriteRect's fields as Echo writes a fixed structure itself, which is the layout saved sprites have.
    [FixedEchoStructure]
    private struct ReflectedRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [Fact]
    public void SpriteRect_ReadsAndWritesTheFixedStructureLayout()
    {
        var rect = new SpriteRect(1, -2, 3, int.MaxValue);
        var reflected = new ReflectedRect { X = 1, Y = -2, Width = 3, Height = int.MaxValue };

        EchoObject written = Serializer.Serialize(typeof(SpriteRect), rect);
        EchoObject saved = Serializer.Serialize(typeof(ReflectedRect), reflected);

        Assert.Equal(EchoType.List, written.TagType);
        Assert.Equal([1, -2, 3, int.MaxValue], written.List.Select(value => value.IntValue));
        Assert.All(written.List, value => Assert.Equal(EchoType.Int, value.TagType));
        Assert.Equal(saved.WriteToString(), written.WriteToString());
        Assert.Equal(rect, Serializer.Deserialize<SpriteRect>(EchoObject.ReadFromString(saved.WriteToString())));
        Assert.Equal(rect, Serializer.Deserialize<SpriteRect>(EchoObject.ReadFromJson(saved.WriteToJson())));
        Assert.Equal(reflected, Serializer.Deserialize<ReflectedRect>(written));
    }

    [Fact]
    public void SpriteRect_SurvivesInsideASprite()
    {
        Sprite sprite = Quad();
        sprite.Rect = new SpriteRect(4, 5, 6, 7);

        EchoObject echo = Serializer.Serialize(typeof(Sprite), sprite);

        Assert.Equal(EchoType.List, echo["Rect"].TagType);
        Assert.Equal(sprite.Rect, Serializer.Deserialize<Sprite>(echo)!.Rect);
        Assert.Equal(sprite.Rect, ObjectCopy.Clone(sprite).Rect);
    }

    [Fact]
    public void SpriteRect_RefusesTheWrongNumberOfValues()
    {
        EchoObject echo = EchoObject.NewList();
        echo.ListAdd(new EchoObject(1));

        Assert.Throws<InvalidOperationException>(() => Serializer.Deserialize<SpriteRect>(echo));
    }

    private static bool Covered(SpriteMeshTracer.TracedMesh mesh, Float2 p)
    {
        for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
        {
            Float2 a = mesh.Vertices[mesh.Indices[i]], b = mesh.Vertices[mesh.Indices[i + 1]], c = mesh.Vertices[mesh.Indices[i + 2]];
            float d1 = Cross(a, b, p), d2 = Cross(b, c, p), d3 = Cross(c, a, p);
            bool negative = d1 < -1e-4f || d2 < -1e-4f || d3 < -1e-4f;
            bool positive = d1 > 1e-4f || d2 > 1e-4f || d3 > 1e-4f;
            if (!(negative && positive)) return true;
        }
        return false;
    }

    private static float Cross(Float2 a, Float2 b, Float2 p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void TightMesh_CoversEveryOpaquePixel_EvenWithACoarseOutline(float extrude)
    {
        byte[] alpha = Disc(12);
        SpriteMeshTracer.TracedMesh mesh = SpriteMeshTracer.Generate(alpha, Size, Size, 1, simplifyTolerance: 3f, extrude: extrude);

        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                if (alpha[y * Size + x] != 0)
                    foreach (Float2 corner in (Float2[])[new(x, y), new(x + 1, y), new(x, y + 1), new(x + 1, y + 1)])
                        Assert.True(Covered(mesh, corner), $"Pixel ({x}, {y}) corner {corner} is outside the mesh");
    }

    [Fact]
    public void TightMesh_StaysInsideTheSpriteRect()
    {
        byte[] alpha = new byte[Size * Size];
        Array.Fill(alpha, (byte)255);

        SpriteMeshTracer.TracedMesh mesh = SpriteMeshTracer.Generate(alpha, Size, Size, 1, simplifyTolerance: 1.5f, extrude: 4f);

        Assert.All(mesh.Vertices, v => Assert.True(v.X >= 0 && v.Y >= 0 && v.X <= Size && v.Y <= Size, $"{v} is outside the rect"));
    }

    [Fact]
    public void TightMesh_KeepsHolesInTheOutline_WithoutTriangulatingThemTwice()
    {
        byte[] alpha = Disc(14, hole: 6);
        SpriteMeshTracer.TracedMesh mesh = SpriteMeshTracer.Generate(alpha, Size, Size);

        Assert.Equal(2, mesh.Contours.Count);
        int covering = 0;
        Float2 centre = new(Size / 2f, Size / 2f);
        for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
        {
            Float2 a = mesh.Vertices[mesh.Indices[i]], b = mesh.Vertices[mesh.Indices[i + 1]], c = mesh.Vertices[mesh.Indices[i + 2]];
            float d1 = Cross(a, b, centre), d2 = Cross(b, c, centre), d3 = Cross(c, a, centre);
            if ((d1 >= 0 && d2 >= 0 && d3 >= 0) || (d1 <= 0 && d2 <= 0 && d3 <= 0)) covering++;
        }
        Assert.True(covering <= 2, $"The hole's centre is drawn by {covering} triangles");
    }
}
