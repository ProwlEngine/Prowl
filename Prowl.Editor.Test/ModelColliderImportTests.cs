using System.Globalization;
using System.Text;

using Prowl.Echo;
using Prowl.Editor.Colliders;
using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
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

            if (mode != ColliderGeneration.None) return;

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
