// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>
/// The meshes and renderers a model import produces.
/// </summary>
public class ModelGeometryImportTests
{
    private const string Vertices = "v 0 0 0\nv 1 1 0\nv 2 0 0\nv 3 1 0\n";

    // Imports the text of a model named Model, along with the warnings and errors it logs
    private static (ModelImportResult Result, List<string> Problems) Import(string extension, string text)
    {
        var problems = new List<string>();
        void Capture(LogEvent e)
        {
            if (e.Severity is LogSeverity.Warning or LogSeverity.Error) problems.Add(e.Message);
        }

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        Debug.OnLog += Capture;
        try
        {
            return (ModelImporter.Import(stream, "Model" + extension, new ModelImporterSettings { GenerateLods = true }), problems);
        }
        finally
        {
            Debug.OnLog -= Capture;
        }
    }

    [Theory]
    [InlineData("l 1 2 3 4", Topology.Lines, 6)]
    [InlineData("p 1 2 3 4", Topology.Points, 4)]
    public void LinesAndPoints_KeepTheirTopology(string elements, Topology topology, int indexCount)
    {
        (ModelImportResult result, List<string> problems) = Import(".obj", Vertices + elements);

        Mesh mesh = Assert.Single(result.Meshes);
        Assert.Equal(topology, mesh.GetSubMesh(0).Topology);
        Assert.Equal(indexCount, mesh.GetSubMesh(0).IndexCount);
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("f 1 2 3\nl 3 4")]
    [InlineData("f 1 2 3\nl 1 2 3 4")]
    public void TrianglesAndLinesInOneMesh_AreBothInTheScene(string elements)
    {
        (ModelImportResult result, _) = Import(".obj", Vertices + elements);

        IEnumerable<Topology> drawn = result.RootGO!.GetComponentsInChildren<MeshRenderer>().Select(r => r.Mesh!.MeshTopology);
        Assert.Equal([Topology.Lines, Topology.Triangles], drawn.Order());
    }

    /// <summary>Both parts of a mesh are drawn by every node using it, with the same bones and blend shape weights.</summary>
    [Fact]
    public void TrianglesAndLinesInOneSkinnedMesh_AreBothOnEveryNodeUsingIt()
    {
        float[] positions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        float[] weights = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];
        byte[] bytes = new byte[36 + 48 + 12]; // the joints are all zero
        Buffer.BlockCopy(positions, 0, bytes, 0, 36);
        Buffer.BlockCopy(weights, 0, bytes, 36, 48);
        const string Attributes = """
            "attributes": { "POSITION": 0, "WEIGHTS_0": 1, "JOINTS_0": 2 }, "targets": [ { "POSITION": 0 } ]
            """;
        (ModelImportResult result, _) = Import(".gltf", $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [ { "nodes": [ 0, 1, 2 ] } ],
          "nodes": [ { "name": "A", "mesh": 0, "skin": 0 }, { "name": "B", "mesh": 0, "skin": 0 }, { "name": "Bone" } ],
          "skins": [ { "joints": [ 2 ] } ],
          "meshes": [ { "name": "Mesh", "weights": [ 0.5 ], "primitives": [ { {{Attributes}} }, { "mode": 3, {{Attributes}} } ] } ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC4" },
            { "bufferView": 2, "componentType": 5121, "count": 3, "type": "VEC4" }
          ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 48 },
            { "buffer": 0, "byteOffset": 84, "byteLength": 12 }
          ],
          "buffers": [ { "byteLength": 96, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(bytes)}}" } ]
        }
        """);

        foreach (string name in new[] { "A", "B" })
        {
            GameObject node = Assert.Single(result.RootGO!.Children, c => c.Name == name);
            SkinnedMeshRenderer[] renderers = [.. node.GetComponentsInChildren<SkinnedMeshRenderer>()];
            Assert.Equal([Topology.Lines, Topology.Triangles], renderers.Select(r => r.SharedMesh!.MeshTopology).Order());
            Assert.All(renderers, r => Assert.Equal(50f, r.GetBlendShapeWeight(0)));
            Assert.All(renderers, r => Assert.Equal(["Bone"], r.SharedMesh!.BoneNames!));
        }
    }

    [Fact]
    public void LinesWithoutLength_AreLeftOut()
    {
        (ModelImportResult result, _) = Import(".obj", Vertices + "l 1 1");

        Assert.Empty(Assert.Single(result.Meshes).Indices);
    }

    // A triangle for each LOD in the given order, its height one more than the LOD's number
    private static string Lods(params int[] order)
    {
        var obj = new StringBuilder();
        foreach (int lod in order)
            obj.Append(FormattableString.Invariant($"o Thing_LOD{lod}\nv 0 0 0\nv 1 0 0\nv 0 {lod + 1} 0\nf -3 -2 -1\n"));
        return obj.ToString();
    }

    [Fact]
    public void AsManyAuthoredLodsAsFit_AreAllUsed()
    {
        (ModelImportResult result, List<string> problems) = Import(".obj", Lods(0, 1, 2, 3, 4, 5, 6, 7));

        Assert.Equal(7, Assert.Single(result.Meshes).Lods.Count);
        Assert.Empty(problems);
    }

    [Fact]
    public void AuthoredLodsThatDoNotFit_AreLeftOutWithAWarning()
    {
        (ModelImportResult result, List<string> problems) = Import(".obj", Lods(3, 8, 0, 9, 5, 1, 7, 2, 6, 4));

        Mesh mesh = Assert.Single(result.RootGO!.GetComponentsInChildren<MeshRenderer>()).Mesh!;
        Assert.Same(mesh, Assert.Single(result.Meshes));
        Assert.Equal(1f, mesh.Bounds.Max.Y);
        Assert.Equal([2f, 3f, 4f, 5f, 6f, 7f, 8f], mesh.Lods.Select(l => l.Mesh!.Bounds.Max.Y));

        string warning = Assert.Single(problems);
        Assert.Contains("'Model'", warning);
        Assert.Contains("'Thing'", warning);
        Assert.Contains("coarsest 2 ", warning);
    }
}
