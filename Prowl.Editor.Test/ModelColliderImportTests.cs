using System.Globalization;
using System.Text;

using Prowl.Echo;
using Prowl.Editor.Colliders;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>A model's colliders, from its import settings through to the prefab the editor saves.</summary>
public class ModelColliderImportTests : EditorTestHarness
{
    // Two crates far enough apart to need a box each.
    private Guid WriteCrates()
    {
        var obj = new StringBuilder("o Crates\n");
        for (int crate = 0; crate < 2; crate++)
            for (int i = 0; i < 8; i++)
                obj.AppendLine(string.Create(CultureInfo.InvariantCulture, $"v {crate * 3 + (i & 1)} {i >> 1 & 1} {i >> 2 & 1}"));
        foreach (int start in (int[])[1, 9])
            foreach (string face in (string[])["0 2 3 1", "4 5 7 6", "0 1 5 4", "2 6 7 3", "0 4 6 2", "1 3 7 5"])
                obj.AppendLine("f " + string.Join(" ", face.Split(' ').Select(corner => int.Parse(corner, CultureInfo.InvariantCulture) + start)));
        File.WriteAllText(AssetAbsolutePath("Crates.obj"), obj.ToString());
        Assets.Refresh();
        return Assets.GetEntry("Crates.obj")!.Guid;
    }

    private void Set(Guid guid, string key, int value)
    {
        string metaPath = AssetAbsolutePath("Crates.obj") + ".meta";
        MetaFileData meta = MetaFile.Read(metaPath)!;
        meta.Settings ??= EchoObject.NewCompound();
        if (!meta.Settings.TryGet(ColliderModelImport.SettingsKey, out EchoObject? block))
            meta.Settings[ColliderModelImport.SettingsKey] = block = EchoObject.NewCompound();
        block[key] = new EchoObject(value);
        MetaFile.Write(metaPath, meta);
        Assets.Reimport(guid);
    }

    private static Collider[] Colliders(Guid guid)
        => [.. GameObject.InstantiateDetached(Load<PrefabAsset>(guid)!)!.GetComponentsInChildren<Collider>()];

    [Fact]
    public void ImportSettingsAddColliders()
    {
        Guid guid = WriteCrates();
        Assert.Empty(Colliders(guid));
        Assert.Equal(0, ColliderImportTab.CountColliders(Load<PrefabAsset>(guid)!.GameObjectData));

        Set(guid, ColliderImportSettings.ModeKey, (int)ColliderGeneration.Primitives);
        Collider[] boxes = Colliders(guid);
        Assert.Equal(2, boxes.Length);
        Assert.All(boxes, c => Assert.IsType<BoxCollider>(c));
        Assert.Equal(2, ColliderImportTab.CountColliders(Load<PrefabAsset>(guid)!.GameObjectData));

        // The mesh collider has to refer to the mesh asset, not hold a copy of it.
        Set(guid, ColliderImportSettings.ModeKey, (int)ColliderGeneration.Mesh);
        var collider = Assert.IsType<MeshCollider>(Assert.Single(Colliders(guid)));
        Assert.Equal(collider.GetComponent<MeshRenderer>()!.Mesh!.AssetID, collider.Mesh!.AssetID);
        Assert.NotEqual(Guid.Empty, collider.Mesh.AssetID);

        // Hulls are assets of their own.
        Set(guid, ColliderImportSettings.ModeKey, (int)ColliderGeneration.ConvexHulls);
        MeshCollider[] hulls = [.. Colliders(guid).Cast<MeshCollider>()];
        Assert.Equal(2, hulls.Length);
        Assert.All(hulls, h => Assert.True(h.Convex));
        Guid[] ids = [.. hulls.Select(h => h.Mesh!.AssetID)];
        Assert.Equal(2, ids.Except([Guid.Empty, hulls[0].GetComponent<MeshRenderer>()!.Mesh!.AssetID]).Count());
        Assert.All(ids, id => Assert.Equal(8, Load<Mesh>(id)!.VertexCount));
        Assert.Equal(2, ColliderImportTab.CountColliders(Load<PrefabAsset>(guid)!.GameObjectData));

        Assets.Reimport(guid);
        Assert.Equal(ids, Colliders(guid).Cast<MeshCollider>().Select(h => h.Mesh!.AssetID));
    }

    [Fact]
    public void ImportNote_CountsTheMeshesAtEachLimit()
    {
        // Diagonals of 17.3, 1.73 and 0.17 metres, and the first is also drawn at another size
        List<ImportedMesh> meshes = [new(100, [new Double3(10, 10, 10), new Double3(1, 1, 1)]), new(200, [new Double3(1, 1, 1)]), new(300, [new Double3(0.1, 0.1, 0.1)])];
        void AssertNote(string limits, float percent, ColliderGeneration mode = ColliderGeneration.Primitives, int maxTriangles = 0) => Assert.Equal(
            $"The last import made 5 colliders. {limits}Importing again can replace the colliders, along with any overrides on them.",
            ColliderImportTab.ImportNote(mode, percent, maxTriangles, 5, meshes));

        AssertNote("Based on the sizes of its meshes, 1 is too large for the max error above and will use the 0.25m maximum, and 1 is too small and will use the 0.01m minimum. ", 3);
        AssertNote("Based on the sizes of its meshes, 2 are too large for the max error above and will use the 0.25m maximum instead. ", 20);
        AssertNote("Based on the sizes of its meshes, 3 are too small for the max error above and will use the 0.01m minimum instead. ", 0.05f);
        AssertNote("Based on the sizes of its meshes, 3 are too small for the max error above and will use the minimum of 0.01m or more instead. ", 0.05f, ColliderGeneration.ConvexHulls);
        AssertNote("", 3, ColliderGeneration.Mesh);
        AssertNote("2 of its meshes have more triangles than the limit above and will be simplified. ", 3, ColliderGeneration.Mesh, 100);
        AssertNote("1 of its meshes has more triangles than the limit above and will be simplified. ", 3, ColliderGeneration.Mesh, 200);
        AssertNote("", 3, ColliderGeneration.Mesh, 300);
        meshes.RemoveAt(0);
        meshes.RemoveAt(1);
        AssertNote("", 3);
    }

    [Fact]
    public void ErrorFor_KeepsToTheLimits()
    {
        static (double, ErrorLimit) Error(ColliderGeneration mode, double percent, double size)
            => (Math.Round(ColliderModelImport.ErrorFor(mode, percent, new Double3(size, 0, 0), out ErrorLimit limit), 6), limit);

        Assert.Equal((0.03, ErrorLimit.None), Error(ColliderGeneration.Primitives, 3, 1));
        Assert.Equal((0.25, ErrorLimit.Maximum), Error(ColliderGeneration.Primitives, 3, 100));
        Assert.Equal((0.01, ErrorLimit.Minimum), Error(ColliderGeneration.ConvexHulls, 3, 0.1));
        Assert.Equal((0.125, ErrorLimit.Minimum), Error(ColliderGeneration.ConvexHulls, 0.1, 20));
    }

    [Fact]
    public void MeshSizes_AreInMetres()
    {
        Guid guid = WriteCrates();
        GameObject model = GameObject.InstantiateDetached(Load<PrefabAsset>(guid)!)!;
        model.Transform.LocalScale = new Float3(2);
        Double3 size = Assert.Single(Assert.Single(ColliderModelImport.MeshesIn(model)).Sizes);
        Assert.Equal(new Double3(8, 2, 2), size);
    }

    /// <summary>A collider placed by hand may refer to a hull, so it has to stay the same one.</summary>
    [Fact]
    public void HullsKeepTheirIds_WhenAMeshIsAddedToTheFile()
    {
        Guid guid = WriteCrates();
        Set(guid, ColliderImportSettings.ModeKey, (int)ColliderGeneration.ConvexHulls);
        Guid[] HullsOfCrates() => [.. Colliders(guid).Cast<MeshCollider>().Select(c => c.Mesh!).Where(m => m.Name.StartsWith("Crates", StringComparison.Ordinal)).Select(m => m.AssetID)];
        Guid[] before = HullsOfCrates();
        Assert.Equal(2, before.Length);

        // Another crate, in an object of its own that comes first
        string path = AssetAbsolutePath("Crates.obj");
        string[] lines = File.ReadAllLines(path);
        IEnumerable<string> faces = lines.Where(l => l.StartsWith('f')).Take(6);
        File.WriteAllLines(path, [.. lines.Where(l => l.StartsWith('v')), "o Added", .. faces, .. lines.Where(l => !l.StartsWith('v'))]);
        Assets.Reimport(guid);

        Assert.Equal(3, Colliders(guid).Length);
        Assert.Equal(before, HullsOfCrates());
    }

    /// <summary>Overrides on instances find a component by its id, so importing again has to give the same ones.</summary>
    [Fact]
    public void ImportingAgainKeepsTheIds()
    {
        Guid guid = WriteCrates();
        Set(guid, ColliderImportSettings.ModeKey, (int)ColliderGeneration.Primitives);
        string Describe() => string.Join("\n", Colliders(guid).Cast<BoxCollider>().Select(b => $"{b.SourceIdentifier} {b.Center} {b.Size}"));

        string first = Describe();
        Assert.DoesNotContain(Guid.Empty.ToString(), first);
        Assets.Reimport(guid);
        Assert.Equal(first, Describe());
    }

    private sealed class NullRenderer : Quill.ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint width, uint height) => new Int2((int)width, (int)height);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Quill.Canvas canvas, IReadOnlyList<Quill.DrawCall> drawCalls) { }
    }

    /// <summary>Looking at the settings must not count as a change to them, and one that is made must land in the collider block.</summary>
    [Theory]
    [InlineData(ColliderGeneration.None)]
    [InlineData(ColliderGeneration.Primitives)]
    [InlineData(ColliderGeneration.Mesh)]
    [InlineData(ColliderGeneration.ConvexHulls)]
    public void Inspector_ChangesOnlyWhatIsClicked(ColliderGeneration mode)
    {
        Guid guid = WriteCrates();
        if (mode != ColliderGeneration.None) Set(guid, ColliderImportSettings.ModeKey, (int)mode);
        var tab = Assert.IsType<ColliderImportTab>(Assert.Single(EditorSlots.For(typeof(ModelAssetEditor)), e => e.Attribute.Title == "Colliders").Slot);
        EchoObject settings = MetaFile.Read(AssetAbsolutePath("Crates.obj") + ".meta")!.Settings ?? EchoObject.NewCompound();
        var context = new ModelSlotContext(Assets.GetEntry(guid)!, settings, null);

        Scribe.FontFile? font = EditorTheme.DefaultFont;
        using (Stream geist = EditorApplication.GetEmbeddedResource("Geist-Regular.ttf")!)
            EditorTheme.DefaultFont = new Scribe.FontFile(geist);
        try
        {
            const int Width = 400, Height = 400, ListX = 300;
            var paper = new Paper(new NullRenderer(), Width, Height, new Quill.FontAtlasSettings()) { PointerPos = new Float2(-100, -100) };
            void Frame()
            {
                paper.BeginFrame(0.1f);
                using (paper.Column("root").Enter()) tab.Draw(paper, "tab", context);
                paper.EndFrame();
            }

            void Click(int x, int y)
            {
                paper.PointerPos = new Float2(x, y);
                Frame();
                foreach (bool down in (bool[])[true, false])
                {
                    paper.SetPointerState(PaperMouseBtn.Left, x, y, down, false);
                    Frame();
                }
            }

            string before = settings.WriteToString();
            Frame();
            Frame();
            Assert.Equal(before, settings.WriteToString());

            if (mode != ColliderGeneration.None)
            {
                // The crates are 4.2 metres across
                settings[ColliderModelImport.SettingsKey]![ColliderImportSettings.MaxErrorPercentKey] = new EchoObject(20f);
                Frame();
                bool isNoted = Enumerable.Range(0, paper.ElementCount).Any(i => new ElementHandle(paper, i).Data.Paragraph is string text
                    && text.Contains("1 is too large for the max error above and will use the 0.25m maximum", StringComparison.Ordinal));
                Assert.Equal(mode != ColliderGeneration.Mesh, isNoted);
                return;
            }

            // Opens the list of modes and clicks down it, until one of them is chosen.
            EchoObject? chosen = null;
            for (int y = 40; y < Height && chosen == null; y += 12)
            {
                Click(ListX, 15);
                Click(ListX, y);
                if (settings.TryGet(ColliderModelImport.SettingsKey, out EchoObject? block)) block.TryGet(ColliderImportSettings.ModeKey, out chosen);
            }
            Assert.NotNull(chosen);
        }
        finally
        {
            EditorTheme.DefaultFont = font;
        }
    }
}
