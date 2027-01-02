// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

using Jitter2.Collision.Shapes;
using Jitter2.LinearMath;

using Prowl.Echo;
using Prowl.Editor.Colliders;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Test;
using Prowl.Vector;

using Xunit;

using Shape = Prowl.Editor.Test.ConvexPrimitiveDecompositionTests.Shape;

namespace Prowl.Editor.Test;

/// <summary>The colliders a model import adds, checked on the shapes the physics engine really gets.</summary>
public class ColliderModelImportTests : RuntimeTestBase
{
    static ColliderModelImportTests() => RuntimeImporters.AddModelExtension(new ColliderModelImport());

    // ---- importing ---------------------------------------------------------------------------

    /// <summary>A glTF file with one mesh per shape. <paramref name="nodes"/> is the JSON of the nodes, the first the root.</summary>
    private static string Gltf(string nodes, Shape[] shapes, int morphed = -1)
    {
        var bytes = new List<byte>();
        var views = new List<string>();
        var accessors = new List<string>();
        var meshes = new List<string>();
        int Add<T>(T[] data, int component, string type, int count, string extra = "") where T : struct
        {
            byte[] raw = MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
            accessors.Add($$"""{ "bufferView": {{views.Count}}, "componentType": {{component}}, "count": {{count}}, "type": "{{type}}"{{extra}} }""");
            views.Add($$"""{ "buffer": 0, "byteOffset": {{bytes.Count}}, "byteLength": {{raw.Length}} }""");
            bytes.AddRange(raw);
            return accessors.Count - 1;
        }

        for (int i = 0; i < shapes.Length; i++)
        {
            float[] positions = [.. shapes[i].Vertices.SelectMany(v => new[] { (float)v.X, (float)v.Y, (float)v.Z })];
            int count = positions.Length / 3;
            string Corner(Func<IEnumerable<double>, double> pick)
                => string.Join(", ", new[] { pick(shapes[i].Vertices.Select(v => v.X)), pick(shapes[i].Vertices.Select(v => v.Y)), pick(shapes[i].Vertices.Select(v => v.Z)) }
                    .Select(v => ((float)v).ToString("R", CultureInfo.InvariantCulture)));
            string bounds = $", \"min\": [{Corner(Enumerable.Min)}], \"max\": [{Corner(Enumerable.Max)}]";
            int position = Add(positions, 5126, "VEC3", count, bounds);
            int index = Add([.. shapes[i].Indices.Select(k => (uint)k)], 5125, "SCALAR", shapes[i].Indices.Count);
            string targets = i == morphed ? $$""", "targets": [ { "POSITION": {{position}} } ]""" : "";
            meshes.Add($$"""{ "name": "Mesh{{i}}", "primitives": [ { "attributes": { "POSITION": {{position}} }, "indices": {{index}}, "mode": 4{{targets}} } ] }""");
        }

        return $$"""
        {
          "asset": { "version": "2.0" }, "scene": 0, "scenes": [ { "nodes": [ 0 ] } ],
          "nodes": [ {{nodes}} ],
          "meshes": [ {{string.Join(", ", meshes)}} ],
          "accessors": [ {{string.Join(", ", accessors)}} ],
          "bufferViews": [ {{string.Join(", ", views)}} ],
          "buffers": [ { "byteLength": {{bytes.Count}}, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String([.. bytes])}}" } ]
        }
        """;
    }

    private static GameObject Import(string gltf, ColliderImportSettings? settings = null) => ImportAll(gltf, settings).RootGO!;

    private static ModelImportResult ImportAll(string gltf, ColliderImportSettings? settings)
    {
        var import = new ModelImporterSettings { GenerateLods = false };
        if (settings != null) import.Extensions = new() { [ColliderModelImport.SettingsKey] = settings };
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gltf));
        return ModelImporter.Import(stream, "model.gltf", import);
    }

    private static ColliderImportSettings Primitives => new() { Mode = ColliderGeneration.Primitives };

    private static ColliderImportSettings Hulls => new() { Mode = ColliderGeneration.ConvexHulls };

    private static GameObject Find(GameObject root, string name)
        => root.GetComponentsInChildren<MeshRenderer>().Select(r => r.GameObject).First(g => g.Name == name);

    private static Shape Cube => new Shape().Box(new Double3(-0.5, -0.5, -0.5), new Double3(0.5, 0.5, 0.5));

    private const string OneNode = """{ "name": "Root", "children": [ 1 ] }, { "name": "Thing", "mesh": 0 }""";

    [Fact]
    public void NothingIsAdded_UnlessAskedFor()
    {
        Assert.Empty(Import(Gltf(OneNode, [Cube])).GetComponentsInChildren<Collider>());
        Assert.Empty(Import(Gltf(OneNode, [Cube]), new ColliderImportSettings()).GetComponentsInChildren<Collider>());
    }

    [Fact]
    public void Cube_GetsAPlainBoxOnItsOwnObject()
    {
        GameObject root = Import(Gltf(OneNode, [Cube]), Primitives);
        var box = Assert.IsType<BoxCollider>(Assert.Single(root.GetComponentsInChildren<Collider>()));

        Assert.True(box.GetComponent<MeshRenderer>().IsValid());
        Assert.Equal(Float3.Zero, box.Rotation);
        Assert.True(Float3.Distance(box.Center, Float3.Zero) < 1e-4f, $"{box.Center}");
        Assert.True(Float3.Distance(box.Size, Float3.One) < 1e-3f, $"{box.Size}");
        Assert.Empty(root.GetComponentsInChildren<Rigidbody3D>());
    }

    [Fact]
    public void Mode_Mesh_AddsOneConcaveMeshCollider()
    {
        GameObject root = Import(Gltf(OneNode, [Cube]), new ColliderImportSettings { Mode = ColliderGeneration.Mesh });
        var collider = Assert.IsType<MeshCollider>(Assert.Single(root.GetComponentsInChildren<Collider>()));
        Assert.False(collider.Convex);
        Assert.Same(collider.GetComponent<MeshRenderer>()!.Mesh, collider.Mesh);
    }

    /// <summary>A hilly square, a metre across for each ten cells, with no thickness unless it is given a back.</summary>
    private static Shape Hills(int cells, bool hasBack = false)
    {
        var shape = new Shape();
        Double3 P(int x, int z) => new(x * 0.1, 0.5 * Math.Sin(x * 0.13) * Math.Cos(z * 0.17), z * 0.1);
        for (int x = 0; x < cells; x++)
        {
            for (int z = 0; z < cells; z++)
            {
                shape.Quad(P(x, z), P(x, z + 1), P(x + 1, z + 1), P(x + 1, z));
                if (hasBack) shape.Quad(P(x, z), P(x + 1, z), P(x + 1, z + 1), P(x, z + 1));
            }
        }
        return shape;
    }

    [Fact]
    public void MaxTriangles_SimplifiesOnlyTheCollidersOfMeshesOverIt()
    {
        const string Nodes = """
            { "name": "Root", "children": [ 1, 2, 3 ] }, { "name": "Hills", "mesh": 0 }, { "name": "Flipped", "mesh": 0, "scale": [ -2, 1, 1 ] },
            { "name": "Cube", "mesh": 1 }
            """;
        ModelImportResult result = ImportAll(Gltf(Nodes, [Hills(20, hasBack: true), Cube]), new() { Mode = ColliderGeneration.Mesh, MaxTriangles = 400 });
        MeshCollider ColliderOf(string name) => Find(result.RootGO!, name).GetComponent<MeshCollider>()!;
        Mesh drawn = Find(result.RootGO!, "Hills").GetComponent<MeshRenderer>()!.Mesh!, simplified = ColliderOf("Hills").Mesh!;

        Assert.Equal(1600, drawn.Indices.Length / 3);
        Assert.InRange(simplified.Indices.Length / 3, 300, 400);
        Assert.Same(simplified, Assert.Single(result.SubAssets).Asset);
        Assert.Same(simplified, ColliderOf("Flipped").Mesh);
        Assert.Same(ColliderOf("Cube").GetComponent<MeshRenderer>()!.Mesh, ColliderOf("Cube").Mesh);

        // Both sides are still there, and nothing has moved
        Float3[] normals = [.. simplified.Indices.Chunk(3).Select(t => Float3.Cross(simplified.Vertices[t[1]] - simplified.Vertices[t[0]], simplified.Vertices[t[2]] - simplified.Vertices[t[0]]))];
        Assert.InRange(normals.Count(n => n.Y > 0), normals.Length / 3, normals.Length * 2 / 3);
        Assert.Empty(simplified.Vertices.Except(drawn.Vertices));
    }

    // Open at the edges, so it can't have hulls
    [Theory]
    [InlineData(40, 1)]
    [InlineData(60, 1)]
    [InlineData(60, 0.01)]
    public void Fallback_IsSimplifiedWhenItIsTooDetailed(int cells, double scale)
    {
        string nodes = string.Create(CultureInfo.InvariantCulture, $$"""{ "name": "Root", "children": [ 1 ] }, { "name": "Thing", "mesh": 0, "scale": [ {{scale}}, {{scale}}, {{scale}} ] }""");
        var collider = Assert.IsType<MeshCollider>(Assert.Single(Import(Gltf(nodes, [Hills(cells)]), Hulls).GetComponentsInChildren<Collider>()));
        Mesh drawn = collider.GetComponent<MeshRenderer>()!.Mesh!;

        Assert.False(collider.Convex);
        if (cells * cells * 2 <= ColliderModelImport.MaxFallbackTriangles) Assert.Same(drawn, collider.Mesh);
        else Assert.InRange(collider.Mesh!.Indices.Length / 3, 4000, ColliderModelImport.MaxFallbackTriangles);
        Assert.Empty(collider.Mesh!.Vertices.Except(drawn.Vertices));
    }

    [Fact]
    public void Mode_ConvexHulls_AddsAMeshForEachHull()
    {
        Shape corner = new Shape().Box(Double3.Zero, new Double3(3, 1, 1)).Box(new Double3(0, 1, 0), new Double3(1, 3, 1));
        ModelImportResult result = ImportAll(Gltf(OneNode, [corner]), Hulls);
        MeshCollider[] colliders = [.. result.RootGO!.GetComponentsInChildren<MeshCollider>()];

        Assert.Equal(2, colliders.Length);
        Assert.All(colliders, c => Assert.True(c.Convex));
        Assert.Equal(result.SubAssets.Select(s => s.Asset), colliders.Select(c => c.Mesh));
        Assert.Equal(["Mesh0 Hull 1", "Mesh0 Hull 2"], colliders.Select(c => c.Mesh!.Name));
        Assert.All(colliders, c => Assert.Equal(8, c.Mesh!.VertexCount));
    }

    /// <summary>The hulls are found at the size they are drawn at, then put back in the space of the mesh with normals outwards.</summary>
    [Theory]
    [InlineData("[ 1, 1, 1 ]")]
    [InlineData("[ 4, 0.5, -2 ]")]
    public void HullMeshes_FaceOutwards(string scale)
    {
        ModelImportResult result = ImportAll(Gltf($$"""{ "name": "Root", "children": [ 1 ] }, { "name": "Thing", "mesh": 0, "scale": {{scale}} }""", [Cube]), Hulls);
        var mesh = (Mesh)Assert.Single(result.SubAssets).Asset;
        Assert.All(mesh.Vertices, v => Assert.Equal(1.5f, Math.Abs(v.X) + Math.Abs(v.Y) + Math.Abs(v.Z), 1e-4f));
        Assert.All((float[])[mesh.Bounds.Size.X, mesh.Bounds.Size.Y, mesh.Bounds.Size.Z], side => Assert.Equal(1f, side, 1e-4f));
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            (Float3 a, Float3 b, Float3 c) = (mesh.Vertices[mesh.Indices[i]], mesh.Vertices[mesh.Indices[i + 1]], mesh.Vertices[mesh.Indices[i + 2]]);
            Assert.True(Float3.Dot(Float3.Cross(b - a, c - a), a) > 0);
        }
    }

    [Theory]
    [InlineData("open")]
    [InlineData("flat")]
    [InlineData("too many")]
    public void ConvexHulls_ThatCantBeMade_UseTheMesh(string problem)
    {
        Shape shape = Cube;
        ColliderImportSettings settings = Hulls;
        if (problem == "open") shape.Indices.RemoveRange(0, 3);
        else if (problem == "flat") shape = new Shape().Box(Double3.Zero, new Double3(1, 1, 0));
        else
        {
            shape.Box(new Double3(3, 0, 0), new Double3(4, 1, 1));
            settings.MaxColliders = 1;
        }

        ModelImportResult result = ImportAll(Gltf(OneNode, [shape]), settings);
        var collider = Assert.IsType<MeshCollider>(Assert.Single(result.RootGO!.GetComponentsInChildren<Collider>()));
        Assert.False(collider.Convex);
        Assert.Empty(result.SubAssets);
    }

    /// <summary>A quad seen from both sides, which is watertight but has no volume.</summary>
    private static Shape Card(Shape shape, double x, double y, double z, double size) => shape
        .Quad(new Double3(x, y, z), new Double3(x + size, y, z), new Double3(x + size, y + size, z), new Double3(x, y + size, z))
        .Quad(new Double3(x, y + size, z), new Double3(x + size, y + size, z), new Double3(x + size, y, z), new Double3(x, y, z));

    [Theory]
    [InlineData(3, -0.25, 0.501, false)]
    // Joined to a corner of the cube, so it only becomes a piece of its own once it is cut off
    [InlineData(0.5, 0.5, 0.5, false)]
    // On the side of the cube, like a decal
    [InlineData(-0.25, -0.25, 0.501, true)]
    public void ConvexHulls_NeverLeaveOutAFlatPiece(double x, double y, double z, bool isCovered)
    {
        ModelImportResult result = ImportAll(Gltf(OneNode, [Card(Cube, x, y, z, 0.5)]), Hulls);
        var collider = Assert.IsType<MeshCollider>(Assert.Single(result.RootGO!.GetComponentsInChildren<Collider>()));
        Assert.Equal(isCovered, collider.Convex);
        Assert.Equal(isCovered ? 1 : 0, result.SubAssets.Count);
    }

    [Fact]
    public void Failure_OnlyMeansTheMeshIsUsed()
    {
        // Not a number is refused by the decomposition
        ColliderImportSettings settings = Primitives;
        settings.MaxErrorPercent = float.NaN;
        var collider = Assert.IsType<MeshCollider>(Assert.Single(Import(Gltf(OneNode, [Cube]), settings).GetComponentsInChildren<Collider>()));
        Assert.False(collider.Convex);
    }

    [Fact]
    public void MeshesThatChangeShape_GetNothing()
    {
        GameObject root = Import(Gltf(OneNode, [Cube], morphed: 0), Primitives);
        Assert.Single(root.GetComponentsInChildren<SkinnedMeshRenderer>());
        Assert.Empty(root.GetComponentsInChildren<Collider>());
    }

    [Fact]
    public void LowerLevelsOfDetail_AddNothing()
    {
        GameObject root = Import(Gltf("""
            { "name": "Root", "children": [ 1, 2 ] }, { "name": "Thing_LOD0", "mesh": 0 }, { "name": "Thing_LOD1", "mesh": 1 }
            """, [Cube, new Shape().Cylinder(0.5, 1)]), Primitives);
        Assert.IsType<BoxCollider>(Assert.Single(root.GetComponentsInChildren<Collider>()));
    }

    // At 5 cm the doorway-sized gap between these is far inside the limit. At 5 m it isn't.
    [Fact]
    public void SharedMesh_IsFittedOncePerScale()
    {
        Shape shape = new Shape().Box(Double3.Zero, new Double3(1, 1, 1)).Box(new Double3(1.4, 0, 0), new Double3(2.4, 1, 1));
        GameObject root = Import(Gltf("""
            { "name": "Root", "children": [ 1, 2, 3 ] }, { "name": "A", "mesh": 0 },
            { "name": "B", "mesh": 0, "translation": [ 0, 5, 0 ], "rotation": [ 0, 0.7071068, 0, 0.7071068 ] },
            { "name": "Tiny", "mesh": 0, "scale": [ 0.01, 0.01, 0.01 ] }
            """, [shape]), Primitives);

        string Describe(string name) => string.Join(";", Find(root, name).GetComponents<BoxCollider>().Select(b => $"{b.Center} {b.Rotation} {b.Size}"));
        Assert.Equal(2, Find(root, "A").GetComponents<BoxCollider>().Count());
        Assert.Equal(Describe("A"), Describe("B"));
        Assert.Single(Find(root, "Tiny").GetComponents<BoxCollider>());
    }

    [Fact]
    public void ScalesThatOnlyDifferByRounding_ShareHulls()
    {
        ModelImportResult result = ImportAll(Gltf("""
            { "name": "Root", "children": [ 1, 2, 3, 4 ] }, { "name": "A", "mesh": 0 },
            { "name": "B", "mesh": 0, "scale": [ 1.0000001, 1, 0.9999999 ] },
            { "name": "C", "mesh": 0, "scale": [ 1, 1.01, 1 ] }, { "name": "D", "mesh": 0, "scale": [ -1, 1, 1 ] }
            """, [Cube]), Hulls);
        Mesh HullOf(string name) => Find(result.RootGO!, name).GetComponent<MeshCollider>()!.Mesh!;

        Assert.Equal(3, result.SubAssets.Count);
        Assert.Same(HullOf("A"), HullOf("B"));
        Assert.NotSame(HullOf("A"), HullOf("C"));
        Assert.NotSame(HullOf("A"), HullOf("D"));
        Assert.Equal(3, result.SubAssets.Select(s => s.Key).Distinct().Count());
    }

    // Past 40 m, hulls can't be told to follow a mesh closely enough to keep its doorways open.
    [Theory]
    [InlineData(39, true)]
    [InlineData(41, false)]
    public void LongMeshes_GetNoHulls(double length, bool hasHulls)
    {
        Shape wall = new Shape().Box(Double3.Zero, new Double3(length, 3, 0.5));
        Assert.Equal(hasHulls, Assert.Single(Import(Gltf(OneNode, [wall]), Hulls).GetComponentsInChildren<MeshCollider>()).Convex);
    }

    // Colliders placed by hand refer to hulls by these keys, so they may not move to the hulls of another size.
    [Fact]
    public void HullKeys_StayTheSameWhenAnotherSizeFails()
    {
        // At 3 mm, this L is within the least error of one hull. At 30 m it takes two.
        Shape corner = new Shape().Box(Double3.Zero, new Double3(3, 1, 1)).Box(new Double3(0, 1, 0), new Double3(1, 3, 1));
        string gltf = Gltf("""
            { "name": "Root", "children": [ 1, 2 ] }, { "name": "Large", "mesh": 0, "scale": [ 10, 10, 10 ] },
            { "name": "Small", "mesh": 0, "scale": [ 0.001, 0.001, 0.001 ] }
            """, [corner]);
        string? KeyOfSmall(int maxColliders, int expectedHulls)
        {
            ColliderImportSettings settings = Hulls;
            settings.MaxColliders = maxColliders;
            ModelImportResult result = ImportAll(gltf, settings);
            Assert.Equal(expectedHulls, result.SubAssets.Count);
            Mesh hull = Assert.Single(Find(result.RootGO!, "Small").GetComponents<MeshCollider>()).Mesh!;
            return result.SubAssets.Single(s => ReferenceEquals(s.Asset, hull)).Key;
        }
        Assert.Equal(KeyOfSmall(64, expectedHulls: 3), KeyOfSmall(1, expectedHulls: 1));
    }

    [Fact]
    public void VertexThatIsntANumber_OnlyCostsItsTriangles()
    {
        Shape shape = Cube;
        shape.Vertices.Add(new Double3(double.NaN, 0, 0));
        shape.Indices.AddRange([0, 1, shape.Vertices.Count - 1]);
        var mesh = new Mesh
        {
            Vertices = [.. shape.Vertices.Select(v => (Float3)v)],
            Indices = [.. shape.Indices.Select(i => (uint)i)],
        };
        GameObject root = CreateGameObject();
        root.AddComponent<MeshRenderer>().Mesh = mesh;
        new ColliderModelImport().OnImported(new ModelImportContext(null!, [root], root, "model", new ModelImporterSettings(), Primitives, []));
        Assert.IsType<BoxCollider>(Assert.Single(root.GetComponents<Collider>()));
    }

    [Fact]
    public void TooManyPrimitives_UsesTheMesh()
    {
        var shape = new Shape();
        for (int i = 0; i < 5; i++) shape.Box(new Double3(3 * i, 0, 0), new Double3(3 * i + 1, 1, 1));
        ColliderImportSettings settings = Primitives;
        settings.MaxColliders = 4;
        Assert.IsType<MeshCollider>(Assert.Single(Import(Gltf(OneNode, [shape]), settings).GetComponentsInChildren<Collider>()));
    }

    [Fact]
    public void LargeMesh_KeepsItsDoorway()
    {
        Shape wall = new Shape().Box(Double3.Zero, new Double3(20, 3, 0.2)).Box(new Double3(21, 0, 0), new Double3(40, 3, 0.2))
            .Box(new Double3(20, 2.1, 0), new Double3(21, 3, 0.2));
        ColliderImportSettings settings = Primitives;
        settings.MaxErrorPercent = 100f;
        Assert.Equal(3, Import(Gltf(OneNode, [wall]), settings).GetComponentsInChildren<BoxCollider>().Count());
    }

    [Fact]
    public void FlattenedObject_UsesTheMesh()
    {
        GameObject root = Import(Gltf("""{ "name": "Root", "children": [ 1 ] }, { "name": "Thing", "mesh": 0, "scale": [ 1, 0, 1 ] }""", [Cube]), Primitives);
        Assert.IsType<MeshCollider>(Assert.Single(root.GetComponentsInChildren<Collider>()));
    }

    // Overrides on a model's instances find their component by its type and place, so those have to come out the same.
    [Fact]
    public void ImportingAgain_GivesTheSameColliders()
    {
        string gltf = Gltf(OneNode, [new Shape().Cylinder(0.5, 1).Box(new Double3(2, 0, 0), new Double3(3, 1, 1)).Box(new Double3(5, 0, 0), new Double3(6, 2, 1))]);
        string Describe() => string.Join("\n", Import(gltf, Primitives).GetComponentsInChildren<Collider>().Select(c => Serializer.Serialize(c)["_center"].WriteToString() + c.GetType().Name + c.Rotation));
        string first = Describe();
        Assert.Contains("Cylinder", first);
        Assert.Equal(first, Describe());
    }

    [Fact]
    public void Settings_SurviveSaving()
    {
        var settings = new ColliderImportSettings
        {
            Mode = ColliderGeneration.Primitives,
            MaxErrorPercent = 1.5f,
            MaxColliders = 12,
        };
        var read = (ColliderImportSettings)Serializer.Deserialize(Serializer.Serialize(settings), typeof(ColliderImportSettings))!;
        Assert.Equivalent(settings, read, strict: true);

        // The inspector only stores what was changed.
        EchoObject partial = EchoObject.NewCompound();
        partial[ColliderImportSettings.ModeKey] = new EchoObject((int)ColliderGeneration.Primitives);
        read = (ColliderImportSettings)Serializer.Deserialize(partial, typeof(ColliderImportSettings))!;
        Assert.Equal(ColliderGeneration.Primitives, read.Mode);
        Assert.Equal(new ColliderImportSettings().MaxColliders, read.MaxColliders);
    }

    // ---- against the physics engine ----------------------------------------------------------

    public static TheoryData<float, float, float> Scales => new()
    {
        { 1, 1, 1 }, { 100, 100, 100 }, { 0.01f, 0.01f, 0.01f }, { 4, 1, 0.5f }, { -1, 1, 1 }, { -2, 1, 1 }, { -1, -3, 2 },
    };

    private static float RandomFloat(Random random, float size) => (float)(random.NextDouble() * 2 - 1) * size;

    private static Float3 RandomFloat3(Random random, float size) => new(RandomFloat(random, size), RandomFloat(random, size), RandomFloat(random, size));

    // How far a world position is outside of a shape, by where the shape ends in many directions.
    private static float Outside(RigidBodyShape shape, Float3 position)
    {
        const int Directions = 300;
        float outside = float.NegativeInfinity;
        for (int i = 0; i < Directions; i++)
        {
            double z = 1 - 2 * (i + 0.5) / Directions, around = i * 2.399963, across = Math.Sqrt(1 - z * z);
            var direction = new JVector((float)(across * Math.Cos(around)), (float)(across * Math.Sin(around)), (float)z);
            shape.SupportMap(direction, out JVector end);
            outside = Math.Max(outside, direction.X * (position.X - end.X) + direction.Y * (position.Y - end.Y) + direction.Z * (position.Z - end.Z));
        }
        return outside;
    }

    /// <summary>How far a point is outside of a convex mesh, in the space of the mesh.</summary>
    private static float Outside(Mesh hull, Float3 point)
    {
        float outside = float.NegativeInfinity;
        for (int i = 0; i < hull.Indices.Length; i += 3)
        {
            Float3 a = hull.Vertices[hull.Indices[i]];
            Float3 normal = Float3.Normalize(Float3.Cross(hull.Vertices[hull.Indices[i + 1]] - a, hull.Vertices[hull.Indices[i + 2]] - a));
            outside = Math.Max(outside, Float3.Dot(normal, point - a));
        }
        return outside;
    }

    /// <summary>
    /// Every drawn vertex has to be in the collider as the physics engine has it. This is what would show a radius taken for
    /// a diameter, or a rotation applied the wrong way round.
    /// </summary>
    [Theory]
    [MemberData(nameof(Scales))]
    public void Components_HoldTheDrawnMesh(float x, float y, float z)
    {
        var random = new Random(11);
        var scale = new Float3(x, y, z);
        float size = Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));
        Scene scene = CreateScene(enable: true);
        foreach (ColliderShapes kind in (ColliderShapes[])[ColliderShapes.Box, ColliderShapes.Sphere, ColliderShapes.Capsule, ColliderShapes.Cylinder])
            for (int i = 0; i < 40; i++)
            {
                Float3 stretch = new(2, 1, 0.5f);
                Quaternion turn = Quaternion.FromEuler(i % 3 == 0 ? new Float3(i % 2 == 0 ? 90 : -90, RandomFloat(random, 180), 0) : RandomFloat3(random, 180));
                Float3[] vertices = [.. Enumerable.Range(0, 12).Select(_ => turn * (RandomFloat3(random, 1) * stretch) + new Float3(1, 2, 3))];
                int[] indices = [.. Enumerable.Range(0, 10).SelectMany(k => new[] { k, k + 1, k + 2 })];

                GameObject go = CreateGameObject();
                go.Transform.LocalScale = scale;
                go.Transform.LocalRotation = Quaternion.FromEuler(RandomFloat3(random, 180));
                go.Transform.Position = RandomFloat3(random, 5);
                scene.Add(go);

                var options = new DecompositionOptions { Transform = (Double3x3)go.Transform.WorldStretch, MaxError = 1000 * size, Shapes = kind };
                DecompositionResult result = ConvexPrimitiveDecomposition.Run(Array.ConvertAll(vertices, v => (Double3)v), indices, options);
                Collider collider = Assert.Single(PrimitiveCollider.From(result, options)).AddTo(go);

                // Without a rigidbody it goes on the static one, which is at the origin and has nothing else on it.
                RigidBodyShape shape = Assert.Single(collider.AttachedBody.Shapes);
                foreach (Float3 v in vertices)
                {
                    float outside = Outside(shape, go.Transform.TransformPoint(v));
                    Assert.True(outside < 1e-4f * size, $"{kind} {i}: a vertex is outside by {outside}");
                }
                scene.Remove(go);
            }
    }

    // Nested objects can skew what is on them, and a rigidbody on the root takes the colliders into its own space.
    [Theory]
    [InlineData(false, ColliderGeneration.Primitives)]
    [InlineData(true, ColliderGeneration.Primitives)]
    [InlineData(false, ColliderGeneration.ConvexHulls)]
    [InlineData(true, ColliderGeneration.ConvexHulls)]
    public void ImportedHierarchy_HoldsTheDrawnMeshes(bool withBody, ColliderGeneration mode)
    {
        GameObject root = Import(Gltf("""
            { "name": "Root", "children": [ 1 ] },
            { "name": "Outer", "scale": [ 3, 1, 1 ], "rotation": [ 0.5, 0.5, 0.5, 0.5 ], "children": [ 2 ] },
            { "name": "Skewed", "mesh": 0, "rotation": [ 0, 0, 0.3826834, 0.9238795 ], "translation": [ 1, 2, 3 ], "scale": [ 1, -2, 1 ], "children": [ 3 ] },
            { "name": "Inner", "mesh": 1, "rotation": [ 0.7071068, 0, 0, 0.7071068 ], "translation": [ 0, 3, 0 ] }
            """, [new Shape().Cylinder(0.5, 2).Box(new Double3(2, 0, 0), new Double3(3, 1, 4)), new Shape().Capsule(0.3, 1)]), new ColliderImportSettings { Mode = mode });
        root.Transform.LocalRotation = Quaternion.FromEuler(new Float3(20, 30, 40));
        root.Transform.Position = new Float3(3, 4, 5);
        if (withBody) root.AddComponent<Rigidbody3D>();
        CreateScene(enable: true).Add(root);

        // A convex MeshCollider only samples its mesh, so it can leave out some of the corners.
        float limit = mode == ColliderGeneration.ConvexHulls ? 0.1f : 1e-3f;
        foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>())
        {
            RigidBodyShape[] shapes = withBody
                ? [.. renderer.GameObject.GetComponents<Collider>().SelectMany(c => c.CreateTransformedShapes())]
                : [.. renderer.GetComponent<Collider>()!.AttachedBody.Shapes];
            Assert.NotEmpty(shapes);
            foreach (Float3 v in renderer.Mesh!.Vertices)
            {
                Float3 position = renderer.Transform.TransformPoint(v);
                if (withBody) position = Quaternion.Inverse(root.Transform.Rotation) * (position - root.Transform.Position) - root.GetComponent<Rigidbody3D>()!.AppliedCenterOfMass;
                Assert.Contains(shapes, s => Outside(s, position) < limit);
                if (mode == ColliderGeneration.ConvexHulls) Assert.Contains(renderer.GameObject.GetComponents<MeshCollider>(), c => Outside(c.Mesh!, v) < 1e-4f);
            }
        }
    }

    [Theory]
    [InlineData(ColliderGeneration.Primitives)]
    [InlineData(ColliderGeneration.ConvexHulls)]
    public void Ball_FallsThroughTheDoorwayAndStopsOnTheFloor(ColliderGeneration mode)
    {
        // A tower with a shaft down the middle, and a floor under it.
        Shape shape = new Shape()
            .Box(new Double3(-3, 0, -3), new Double3(-0.5, 4, 3)).Box(new Double3(0.5, 0, -3), new Double3(3, 4, 3))
            .Box(new Double3(-0.5, 0, -3), new Double3(0.5, 4, -0.5)).Box(new Double3(-0.5, 0, 0.5), new Double3(0.5, 4, 3))
            .Box(new Double3(-3, -1, -3), new Double3(3, 0, 3));
        GameObject root = Import(Gltf(OneNode, [shape]), new ColliderImportSettings { Mode = mode });
        Assert.All(root.GetComponentsInChildren<Collider>(), c => Assert.True(mode == ColliderGeneration.Primitives ? c is BoxCollider : c is MeshCollider { Convex: true }));
        Scene scene = CreateScene(enable: true);
        scene.Add(root);

        GameObject inside = CreateGameObject("Inside"), above = CreateGameObject("Above");
        inside.Transform.Position = new Float3(0, 6, 0);
        above.Transform.Position = new Float3(2, 6, 0);
        foreach (GameObject ball in (GameObject[])[inside, above])
        {
            ball.AddComponent<SphereCollider>().Radius = 0.25f;
            ball.AddComponent<Rigidbody3D>();
            scene.Add(ball);
        }
        Tick(scene, 240);

        Assert.Equal(0.25f, inside.Transform.Position.Y, 0.05f);
        Assert.Equal(4.25f, above.Transform.Position.Y, 0.05f);
    }

    // Things that fall come to rest on the mesh as drawn, not on something larger or smaller around it.
    [Theory]
    [InlineData("Crate", 0.5f, ColliderGeneration.Primitives)]
    [InlineData("Barrel", 1f, ColliderGeneration.Primitives)]
    [InlineData("Table", 0f, ColliderGeneration.Primitives)]
    [InlineData("Crate", 0.5f, ColliderGeneration.ConvexHulls)]
    [InlineData("Barrel", 1f, ColliderGeneration.ConvexHulls)]
    [InlineData("Table", 0f, ColliderGeneration.ConvexHulls)]
    public void ImportedObject_ComesToRestOnItsMesh(string name, float height, ColliderGeneration mode)
    {
        Shape shape = name switch
        {
            "Crate" => Cube,
            "Barrel" => new Shape().Cylinder(0.5, 2),
            _ => new Shape().Box(new Double3(-1, 1, -1), new Double3(1, 1.2, 1))
                .Box(new Double3(-1, 0, -1), new Double3(-0.8, 1, -0.8)).Box(new Double3(0.8, 0, -1), new Double3(1, 1, -0.8))
                .Box(new Double3(-1, 0, 0.8), new Double3(-0.8, 1, 1)).Box(new Double3(0.8, 0, 0.8), new Double3(1, 1, 1)),
        };
        GameObject root = Import(Gltf(OneNode, [shape]), new ColliderImportSettings { Mode = mode });
        root.AddComponent<Rigidbody3D>();
        root.Transform.Position = new Float3(0, height + 0.5f, 0);
        GameObject floor = CreateGameObject("Floor");
        floor.AddComponent<BoxCollider>().Size = new Float3(20, 1, 20);
        floor.Transform.Position = new Float3(0, -0.5f, 0);
        Scene scene = CreateScene(enable: true);
        scene.Add(floor);
        scene.Add(root);
        Tick(scene, 240);

        Float3[] drawn = [.. root.GetComponentsInChildren<MeshRenderer>().SelectMany(r => r.Mesh!.Vertices.Select(v => r.Transform.TransformPoint(v)))];
        Assert.Equal(0f, drawn.Min(v => v.Y), 0.03f);
        Assert.Equal(height, root.Transform.Position.Y, 0.03f);
        Assert.True(Float3.Distance(root.Transform.Up, Float3.UnitY) < 0.02f, $"{name} tipped over to {root.Transform.Up}");
    }
}
