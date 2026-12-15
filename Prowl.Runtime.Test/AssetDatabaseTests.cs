// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Echo;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>An asset for residency tests, with the kinds of field the walk has to follow.</summary>
public sealed class Crate : Asset
{
    public int Size;
    public Crate? Other;
    public List<Crate> Many = [];
    [NotHeld] public Crate? Unheld;
    public AssetRef<Crate> Later;
}

/// <summary>An asset that can be written so that setting itself up after a read throws.</summary>
public sealed class FragileCrate : Asset, ISerializationCallbackReceiver
{
    public int Size;
    public bool ThrowOnLoad;

    public void OnBeforeSerialize() { }

    public void OnAfterDeserialize()
    {
        if (ThrowOnLoad) throw new InvalidOperationException("setup");
    }
}

/// <summary>A component holding a crate, the way gameplay code holds an asset.</summary>
public sealed class CrateHolder : Component
{
    public Crate? Crate;
    public Crate? SeenOnEnable;
    public bool WasLoadedOnEnable;

    public override void OnEnable()
    {
        SeenOnEnable = Crate;
        WasLoadedOnEnable = Crate is { IsLoaded: true };
    }
}

public sealed class CrateBox
{
    public Crate? Crate;
}

/// <summary>A custom non-generic dictionary whose enumerator yields DictionaryEntry.</summary>
public sealed class CustomNonGenericDictionary : IDictionary
{
    private readonly List<DictionaryEntry> _entries = [];

    public int Count => _entries.Count;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public bool IsFixedSize => false;
    public bool IsReadOnly => false;
    public ICollection Keys => _entries.Select(e => e.Key).ToArray();
    public ICollection Values => _entries.Select(e => e.Value).ToArray();

    public object? this[object key]
    {
        get => _entries.FirstOrDefault(e => Equals(e.Key, key)).Value;
        set => Add(key, value);
    }

    public void Add(object key, object? value) => _entries.Add(new DictionaryEntry(key, value));
    public void Clear() => _entries.Clear();
    public bool Contains(object key) => _entries.Any(e => Equals(e.Key, key));
    public void CopyTo(Array array, int index) => ((ICollection)_entries).CopyTo(array, index);
    public IDictionaryEnumerator GetEnumerator() => new Enumerator(_entries);
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Remove(object key) => _entries.RemoveAll(e => Equals(e.Key, key));

    private sealed class Enumerator(List<DictionaryEntry> entries) : IDictionaryEnumerator
    {
        private int _index = -1;
        public DictionaryEntry Entry => entries[_index];
        public object Key => Entry.Key;
        public object? Value => Entry.Value;
        public object Current => Entry;
        public bool MoveNext() => ++_index < entries.Count;
        public void Reset() => _index = -1;
    }
}

/// <summary>Crates held in collections the walk cannot index or type: a grid and the base library's non-generic collections.</summary>
public sealed class CrateTables
{
    public Crate?[,] Grid = new Crate?[2, 3];
    public Array Offset = Array.CreateInstance(typeof(Crate), [3], [5]);
    public Hashtable Table = new();
    public ArrayList List = [];
    public CustomNonGenericDictionary Custom = new();
    public DictionaryEntry Entry;
}

/// <summary>A component holding crates in collections long enough for a walk to pause inside.</summary>
public sealed class CrateList : Component
{
    public List<Crate> Crates = [];
    public HashSet<CrateBox> Set = [];
}

/// <summary>A struct holding a crate, walked where it sits.</summary>
public struct CrateSlot
{
    public int Count;
    public Crate? Crate;
}

/// <summary>A struct nesting another, so the walk reads fields two levels in.</summary>
public struct CratePair
{
    public CrateSlot First;
    public Crate? Second;
}

/// <summary>Crates held inside structs, in fields and in collections.</summary>
public sealed class CrateSlots
{
    public CratePair Pair;
    public CrateSlot? Maybe;
    public CrateSlot[] Array = [];
    public List<CrateSlot> List = [];
    public Dictionary<int, CrateSlot> Map = [];
}

/// <summary>
/// The asset database's promises: one object per GUID that loading, unloading and refilling all act on, references
/// written as stubs, and everything something reaches staying loaded while what nothing reaches goes.
/// </summary>
public class AssetDatabaseTests : RuntimeTestBase
{
    private readonly MemoryAssetBackend _backend = new();
    private readonly AssetBackend? _previous = AssetDatabase.Backend;

    public AssetDatabaseTests()
    {
        AssetDatabase.ClearForTests();
        AssetDatabase.Backend = _backend;
    }

    public override void Dispose()
    {
        AssetDatabase.Backend = _previous;
        AssetDatabase.ClearForTests();
        base.Dispose();
    }

    private Guid AddCrate(int size, Action<Crate>? build = null)
    {
        var crate = new Crate { Size = size, Name = $"Crate{size}" };
        build?.Invoke(crate);
        return _backend.Add(crate, $"Crate{size}.crate");
    }

    #region Identity and state

    [Fact]
    public void Get_ReturnsOneObjectPerGuid_WithoutLoadingIt()
    {
        Guid id = AddCrate(3);

        Crate a = AssetDatabase.Get<Crate>(id)!;
        Crate b = AssetDatabase.Get<Crate>(id)!;

        Assert.Same(a, b);
        Assert.Equal(AssetState.Unloaded, a.State);
        Assert.Empty(_backend.Reads);
        Assert.Equal("Crate3", a.Name);
    }

    [Fact]
    public void Get_OfAnUnknownGuid_IsMissingWhenTyped_AndNothingWhenNot()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Null(AssetDatabase.Get(unknown));
        Crate missing = AssetDatabase.Get<Crate>(unknown)!;
        Assert.True(missing.IsMissing);
        Assert.Same(missing, AssetDatabase.Get<Crate>(unknown));
    }

    [Fact]
    public void Load_FillsTheObject_Once()
    {
        Guid id = AddCrate(5);
        var loadedEvents = new List<Asset>();
        void OnLoaded(Asset asset) => loadedEvents.Add(asset);
        AssetDatabase.Loaded += OnLoaded;
        try
        {
            Crate crate = AssetDatabase.Load<Crate>(id)!;
            crate.Load();

            Assert.True(crate.IsLoaded);
            Assert.Equal(5, crate.Size);
            Assert.Equal(1, crate.ContentVersion);
            Assert.Equal(1, _backend.Reads[id]);
            Assert.Equal([crate], loadedEvents);
        }
        finally
        {
            AssetDatabase.Loaded -= OnLoaded;
        }
    }

    [Fact]
    public void ADatabaseAsset_CannotBeDisposed_ButARuntimeOneCan()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        var runtime = new Crate();

        Assert.Throws<InvalidOperationException>(crate.Dispose);
        Assert.Throws<InvalidOperationException>(crate.Destroy);
        runtime.Dispose();
        Assert.True(runtime.IsDisposed);
    }

    [Fact]
    public void ARuntimeAsset_IsAlwaysLoaded_AndHasNoGuid()
    {
        var crate = new Crate();
        Assert.True(crate.IsLoaded);
        Assert.False(crate.IsFromDatabase);
    }

    [Fact]
    public void Refill_KeepsTheObject_AndMovesItsContentVersion()
    {
        Guid id = AddCrate(1);
        Crate crate = AssetDatabase.Load<Crate>(id)!;
        int version = crate.ContentVersion;
        var reasons = new List<ReloadReason>();
        void OnReloaded(Asset asset, ReloadReason reason) => reasons.Add(reason);
        AssetDatabase.Reloaded += OnReloaded;
        try
        {
            _backend.Add(id, new Crate { Size = 9 });
            AssetDatabase.Refill(crate, ReloadReason.Reimport);

            Assert.Same(crate, AssetDatabase.Get(id));
            Assert.Equal(9, crate.Size);
            Assert.True(crate.ContentVersion > version);
            Assert.Equal([ReloadReason.Reimport], reasons);
        }
        finally
        {
            AssetDatabase.Reloaded -= OnReloaded;
        }
    }

    [Fact]
    public void MeshVersion_KeepsMovingForward_AcrossARefill()
    {
        var source = new Mesh { Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)] };
        Guid id = _backend.Add(source, "Tri.mesh");
        Mesh mesh = AssetDatabase.Load<Mesh>(id)!;
        mesh.Vertices = [new(0, 0, 0), new(2, 0, 0), new(0, 2, 0)];
        mesh.Vertices = [new(0, 0, 0), new(3, 0, 0), new(0, 3, 0)];
        uint before = mesh.Version;

        AssetDatabase.Refill(mesh, ReloadReason.Revert);

        Assert.True(mesh.Version > before);
    }

    [Fact]
    public void TerrainVersion_KeepsMovingForward_AcrossARefill()
    {
        Guid id = _backend.Add(new TerrainData(), "Ground.terrain");
        TerrainData terrain = AssetDatabase.Load<TerrainData>(id)!;
        terrain.Edit(Prowl.Graphite.Rendering.TerrainBrush.Raise, new Prowl.Vector.Float2(8, 8), 4f, 1f);
        int version = terrain.Version;

        AssetDatabase.Refill(terrain, ReloadReason.Revert);

        Assert.True(terrain.Version > version);
    }

    [Fact]
    public void GraphDeepVersion_Changes_AcrossARefillThatBringsBackAnOlderEditCount()
    {
        var source = new AnimationGraph { Name = "Graph" };
        Guid id = _backend.Add(source, "G.animgraph");
        AnimationGraph graph = AssetDatabase.Load<AnimationGraph>(id)!;
        int before = graph.DeepVersion;

        AssetDatabase.Refill(graph, ReloadReason.Revert);

        Assert.NotEqual(before, graph.DeepVersion);
    }

    private void WaitForBackgroundRead(Guid id)
    {
        for (int i = 0; i < 2000 && !_backend.Reads.ContainsKey(id); i++)
            System.Threading.Thread.Sleep(1);
        Assert.True(_backend.Reads.ContainsKey(id));
    }

    private static void PumpUntil(Task load)
    {
        for (int i = 0; i < 2000 && !load.IsCompleted; i++)
        {
            AssetDatabase.Pump();
            System.Threading.Thread.Sleep(1);
        }
        Assert.True(load.IsCompleted);
    }

    [Fact]
    public void AReimportDuringABackgroundLoad_PublishesTheNewContent()
    {
        Guid id = AddCrate(1);
        Crate crate = AssetDatabase.Get<Crate>(id)!;
        AssetLoader.SetMainThread();

        Task load = crate.LoadAsync(TestContext.Current.CancellationToken);
        WaitForBackgroundRead(id);
        _backend.Add(id, new Crate { Size = 9 });
        AssetDatabase.Refill(crate, ReloadReason.Reimport);
        PumpUntil(load);

        Assert.Equal(9, crate.Size);
    }

    [Fact]
    public void AnAssetDeletedDuringABackgroundLoad_StaysMissing()
    {
        Guid id = AddCrate(1);
        Crate crate = AssetDatabase.Get<Crate>(id)!;
        AssetLoader.SetMainThread();

        Task load = crate.LoadAsync(TestContext.Current.CancellationToken);
        WaitForBackgroundRead(id);
        _backend.Remove(id);
        AssetDatabase.MarkMissing(id);
        PumpUntil(load);

        Assert.True(crate.IsMissing);
    }

    private sealed class IteratorHolder : Component
    {
        public static bool Ran;
        public IEnumerable<Crate>? Crates;

        public static IEnumerable<Crate> Endless()
        {
            Ran = true;
            while (true) yield return new Crate();
        }
    }

    [Fact]
    public void TheWalk_NeverRunsAnIteratorItFinds()
    {
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();
        scene.Add(go);
        IteratorHolder.Ran = false;
        go.AddComponent<IteratorHolder>().Crates = IteratorHolder.Endless();

        AssetDatabase.Walk();

        Assert.False(IteratorHolder.Ran);
    }

    [Fact]
    public void MeshVersion_KeepsMovingForward_AcrossAnUnloadAndReload()
    {
        var source = new Mesh { Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)] };
        Mesh mesh = AssetDatabase.Load<Mesh>(_backend.Add(source, "Tri.mesh"))!;
        mesh.Vertices = [new(0, 0, 0), new(2, 0, 0), new(0, 2, 0)];
        uint before = mesh.Version;

        AssetDatabase.UnloadUnused();
        mesh.Load();

        Assert.True(mesh.Version > before);
    }

    [Fact]
    public void AMissingGuidNothingRefersTo_LeavesTheRegistry()
    {
        Guid unknown = Guid.NewGuid();
        Assert.True(AssetDatabase.Get<Crate>(unknown)!.IsMissing);

        AssetDatabase.Walk();
        AssetDatabase.Walk();

        Assert.False(AssetDatabase.TryGetExisting(unknown, out _));
    }

    [Fact]
    public void EveryBuiltInAsset_LoadsOnTheLoaderThread_WithoutLoadingAnother()
    {
        var nested = new List<string>();
        void Capture(LogEvent e)
        {
            if (e.Message.Contains("inside another load") || e.Message.Contains("while another asset was loading")) lock (nested) nested.Add(e.Message);
        }

        Debug.OnLog += Capture;
        try
        {
            AssetLoader.SetMainThread();
            var loads = new List<Task>();
            foreach (Guid id in BuiltInAssets.Entries.Keys)
                if (AssetDatabase.Get(id) is { } builtIn)
                    loads.Add(builtIn.LoadAsync(TestContext.Current.CancellationToken));

            Task all = Task.WhenAll(loads);
            PumpUntil(all);
        }
        finally
        {
            Debug.OnLog -= Capture;
        }

        Assert.True(nested.Count == 0, string.Join("\n", nested));
    }

    [Fact]
    public void ARefilledActionMap_KeepsItsActions_WithTheirListenersAndEnabledState()
    {
        var source = new InputActionMap("Player");
        source.AddAction("Jump");
        Guid id = _backend.Add(source, "Player.inputactions");
        InputActionMap map = AssetDatabase.Load<InputActionMap>(id)!;
        InputAction jump = map.GetAction("Jump");
        jump.Performed += _ => { };
        jump.Enable();

        AssetDatabase.Refill(map, ReloadReason.Reimport);

        Assert.Same(jump, map.GetAction("Jump"));
        Assert.Same(map, jump.ActionMap);
        Assert.True(jump.Enabled);
        jump.Disable();
    }

    // What leaving play mode does, so nothing a play session attached to the map carries on.
    [Fact]
    public void AReloadedActionMap_HandsOutFreshActions()
    {
        var source = new InputActionMap("Player");
        source.AddAction("Jump");
        Guid id = _backend.Add(source, "Player.inputactions");
        InputActionMap map = AssetDatabase.Load<InputActionMap>(id)!;
        InputAction played = map.GetAction("Jump");

        AssetDatabase.Reload(map);

        Assert.NotSame(played, map.GetAction("Jump"));
        Assert.Same(map, map.GetAction("Jump").ActionMap);
    }

    [Fact]
    public void MarkMissing_KeepsTheObject_AndARestoredGuidLoadsInIt()
    {
        Guid id = AddCrate(4);
        Crate crate = AssetDatabase.Load<Crate>(id)!;

        _backend.Remove(id);
        AssetDatabase.MarkMissing(id);
        Assert.True(crate.IsMissing);
        Assert.Equal(0, crate.Size);

        _backend.Add(id, new Crate { Size = 4 });
        AssetDatabase.Refill(crate, ReloadReason.Reimport);
        crate.Load();

        Assert.True(crate.IsLoaded);
        Assert.Equal(4, crate.Size);
    }

    [Fact]
    public void AnUnreadableAsset_Fails_AndReadsAsEmpty()
    {
        Guid id = Guid.NewGuid();
        _backend.Set(id, typeof(Crate), new EchoObject("not a crate"));

        Crate crate = AssetDatabase.Load<Crate>(id)!;

        Assert.Equal(AssetState.Failed, crate.State);
        Assert.Equal(0, crate.Size);
    }

    [Fact]
    public void AnAnimationClip_LoadsWhenItsSettingsOrSkeletonAreRead()
    {
        var skeleton = new Motion.Skeleton(
            [new Motion.StringID("Root"), new Motion.StringID("Child")],
            [Motion.Skeleton.InvalidIndex, 0],
            [Vector.Spatial.Transform3D.Identity, Vector.Spatial.Transform3D.Identity]);
        Guid avatarId = _backend.Add(Avatar.CreateGeneric(skeleton, 0, "Rig"), "Rig.avatar");
        Avatar avatar = AssetDatabase.Get<Avatar>(avatarId)!;

        var pose = new Motion.Pose(skeleton);
        pose.SetToReferencePose();
        AnimationClip source = AnimationClip.FromSkeletal(new Motion.AnimationClip(skeleton, [pose, pose], 1f), avatar, "Walk");
        source.Loop = false;
        source.SourceName = "WalkTake";
        source.TakeStart = 0.25f;
        Guid clipId = _backend.Add(source, "Walk.anim");

        // Each read starts from an unloaded clip, whose shell values would otherwise be read as the clip's.
        AnimationClip clip = AssetDatabase.Get<AnimationClip>(clipId)!;
        Assert.Equal(AssetState.Unloaded, clip.State);
        Assert.False(clip.Loop);
        Assert.True(clip.IsLoaded);

        AssetDatabase.Unload(clip);
        Assert.Equal(AssetState.Unloaded, clip.State);
        Assert.Equal("WalkTake", clip.SourceName);

        AssetDatabase.Unload(clip);
        Assert.Equal(0.25f, clip.TakeStart);

        AssetDatabase.Unload(clip);
        Assert.Same(avatar, clip.Avatar);

        AssetDatabase.Unload(clip);
        Motion.Skeleton? read = clip.Skeleton;
        Assert.NotNull(read);
        Assert.Equal(2, read!.BoneCount);
    }

    [Fact]
    public void AnAssetWhoseDeserializeThrows_Fails_RatherThanLoadingEmpty()
    {
        Guid id = _backend.Add(Avatar.CreateGeneric(TwoBoneSkeleton(), 0, "Rig"), "Rig.avatar");
        _backend.Set(id, typeof(Avatar), WithUnreadableRig(), "Rig.avatar");

        Avatar avatar = AssetDatabase.Load<Avatar>(id)!;

        Assert.Equal(AssetState.Failed, avatar.State);
        Assert.Null(avatar.Skeleton);
    }

    [Fact]
    public void ALoadedAsset_KeepsItsContent_WhenItsNewContentCannotBeRead()
    {
        Guid id = _backend.Add(Avatar.CreateGeneric(TwoBoneSkeleton(), 0, "Rig"), "Rig.avatar");
        Avatar avatar = AssetDatabase.Load<Avatar>(id)!;

        _backend.Set(id, typeof(Avatar), WithUnreadableRig(), "Rig.avatar");
        AssetDatabase.Refill(avatar, ReloadReason.Reimport);

        Assert.True(avatar.IsLoaded);
        Assert.Equal(2, avatar.Skeleton!.BoneCount);
    }

    [Fact]
    public void RefillingFromATreeThatCannotBeReadWhole_KeepsTheCurrentContent()
    {
        Guid id = _backend.Add(Avatar.CreateGeneric(TwoBoneSkeleton(), 0, "Rig"), "Rig.avatar");
        Avatar avatar = AssetDatabase.Load<Avatar>(id)!;
        int reloads = 0;
        void OnReloaded(Asset asset, ReloadReason reason) { if (asset == avatar) reloads++; }
        AssetDatabase.Reloaded += OnReloaded;
        try
        {
            Assert.False(AssetDatabase.Refill(avatar, WithUnreadableRig(), ReloadReason.Undo));
        }
        finally
        {
            AssetDatabase.Reloaded -= OnReloaded;
        }

        Assert.True(avatar.IsLoaded);
        Assert.Equal(2, avatar.Skeleton!.BoneCount);
        Assert.Equal(0, reloads);
    }

    [Fact]
    public void RefillingFromATree_FillsTheAsset()
    {
        Guid id = AddCrate(1);
        Crate crate = AssetDatabase.Load<Crate>(id)!;

        Assert.True(AssetDatabase.Refill(crate, Serializer.Serialize(typeof(Crate), new Crate { Size = 6 }), ReloadReason.Undo));

        Assert.Equal(6, crate.Size);
    }

    [Fact]
    public void AnAssetWhoseSetupThrows_Fails()
    {
        Guid id = _backend.Add(new FragileCrate { Size = 3, ThrowOnLoad = true, Name = "Fragile" }, "Fragile.crate");

        FragileCrate crate = AssetDatabase.Load<FragileCrate>(id)!;

        Assert.Equal(AssetState.Failed, crate.State);
    }

    [Fact]
    public void AnAssetWithOneUnreadableField_StillLoads_WithTheRest()
    {
        Guid id = _backend.Add(new FragileCrate { Size = 3, Name = "Fragile" }, "Fragile.crate");
        EchoObject content = Serializer.Serialize(typeof(FragileCrate), new FragileCrate { Size = 3, Name = "Fragile" });
        content["ThrowOnLoad"] = new EchoObject("not a bool");
        _backend.Set(id, typeof(FragileCrate), content, "Fragile.crate");

        FragileCrate crate = AssetDatabase.Load<FragileCrate>(id)!;

        Assert.True(crate.IsLoaded);
        Assert.Equal(3, crate.Size);
        Assert.False(crate.ThrowOnLoad);
    }

    private static Motion.Skeleton TwoBoneSkeleton() => new(
        [new Motion.StringID("Root"), new Motion.StringID("Child")],
        [Motion.Skeleton.InvalidIndex, 0],
        [Vector.Spatial.Transform3D.Identity, Vector.Spatial.Transform3D.Identity]);

    // An avatar written as usual, then with its rig replaced by bytes that say a skeleton follows, but hold none.
    private static EchoObject WithUnreadableRig()
    {
        EchoObject content = Serializer.Serialize(typeof(Avatar), Avatar.CreateGeneric(TwoBoneSkeleton(), 0, "Rig"));
        content["Rig"] = new EchoObject(new byte[] { 1, 0xFF, 0xFF, 0xFF, 0xFF });
        return content;
    }

    [Fact]
    public void AFailedAsset_LoadsOnceItsSourceIsFixedAndReimported()
    {
        Guid id = Guid.NewGuid();
        _backend.Set(id, typeof(Crate), new EchoObject("not a crate"));
        Crate crate = AssetDatabase.Load<Crate>(id)!;
        Assert.Equal(AssetState.Failed, crate.State);

        _backend.Add(id, new Crate { Size = 5 });
        AssetDatabase.Refill(crate, ReloadReason.Reimport);
        Assert.Equal(AssetState.Unloaded, crate.State);

        crate.Load();
        Assert.True(crate.IsLoaded);
        Assert.Equal(5, crate.Size);
    }

    [Fact]
    public void CloneAll_CopiesEveryAssetRoot()
    {
        Crate a = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Crate b = AssetDatabase.Load<Crate>(AddCrate(2))!;

        List<Crate> copies = ObjectCopy.CloneAll([a, b]);

        Assert.NotSame(a, copies[0]);
        Assert.NotSame(b, copies[1]);
        Assert.Equal(1, copies[0].Size);
        Assert.Equal(2, copies[1].Size);
    }

    #endregion

    #region Serialization

    [Fact]
    public void ADatabaseAsset_IsWrittenAsAStub_AndReadBackAsTheSameObject()
    {
        Crate crate = AssetDatabase.Get<Crate>(AddCrate(2))!;
        var holder = new Crate { Other = crate };

        EchoObject echo = Serializer.Serialize(typeof(Crate), holder);
        Crate copy = Serializer.Deserialize<Crate>(echo)!;

        Assert.Equal(crate.AssetID.ToString(), echo["Other"]["$asset"].StringValue);
        Assert.Same(crate, copy.Other);
        Assert.Empty(_backend.Reads);
    }

    [Fact]
    public void AnAssetThatIsTheRoot_IsWrittenInFull()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(6))!;

        EchoObject echo = Serializer.Serialize(typeof(Crate), crate);

        Assert.Equal(6, echo["Size"].IntValue);
    }

    // A stub is a leaf, so loading one asset never loads another and a cycle loads without a null.
    [Fact]
    public void ACycleOfThreeAssets_LoadsWithEveryFieldSet()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        Crate shellA = AssetDatabase.Get<Crate>(a)!, shellB = AssetDatabase.Get<Crate>(b)!, shellC = AssetDatabase.Get<Crate>(c)!;
        _backend.Add(a, new Crate { Size = 1, Other = shellB });
        _backend.Add(b, new Crate { Size = 2, Other = shellC });
        _backend.Add(c, new Crate { Size = 3, Other = shellA });
        AssetDatabase.ClearForTests();

        Crate loadedA = AssetDatabase.Load<Crate>(a)!;
        Crate loadedB = loadedA.Other!;
        loadedB.Load();
        Crate loadedC = loadedB.Other!;
        loadedC.Load();

        Assert.Same(loadedA, loadedC.Other);
        Assert.Equal(1, _backend.Reads[a]);
    }

    [Fact]
    public void AStubForAnUnknownGuid_ReadsAsAMissingAsset_ThatKeepsItsGuid()
    {
        Guid unknown = Guid.NewGuid();
        var echo = EchoObject.NewCompound();
        echo["Other"] = EchoObject.NewCompound();
        echo["Other"]["$asset"] = new EchoObject(unknown.ToString());

        Crate copy = Serializer.Deserialize<Crate>(echo)!;

        Assert.True(copy.Other!.IsMissing);
        EchoObject written = Serializer.Serialize(typeof(Crate), copy);
        Assert.Equal(unknown.ToString(), written["Other"]["$asset"].StringValue);
    }

    [Fact]
    public void AssetRef_IsWrittenAsItsOwnKey_AndLoadsOnlyWhenAsked()
    {
        Guid id = AddCrate(8);
        var holder = new Crate { Later = new AssetRef<Crate>(id) };

        EchoObject echo = Serializer.Serialize(typeof(Crate), holder);
        Crate copy = Serializer.Deserialize<Crate>(echo)!;

        Assert.Equal(id.ToString(), echo["Later"]["$assetRef"].StringValue);
        Assert.Equal(AssetState.Unloaded, copy.Later.Get()!.State);
        Assert.Equal(8, copy.Later.LoadImmediate()!.Size);
    }

    #endregion

    #region Residency

    [Fact]
    public void AnAssetNothingReaches_IsUnloaded_AndLoadsInTheSameObjectAgain()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(7))!;

        Assert.Equal(1, AssetDatabase.UnloadUnused());
        Assert.Equal(AssetState.Unloaded, crate.State);

        crate.Load();
        Assert.Equal(7, crate.Size);
        Assert.Same(crate, AssetDatabase.Get(crate.AssetID));
    }

    // An accessor loads what was unloaded under it, so a reader never sees an empty payload.
    [Fact]
    public void ReadingThroughAnAccessor_AfterUnloading_LoadsItAgain()
    {
        var source = new Mesh { Vertices = [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)] };
        Mesh mesh = AssetDatabase.Load<Mesh>(_backend.Add(source, "Tri.mesh"))!;

        AssetDatabase.UnloadUnused();
        Assert.Equal(AssetState.Unloaded, mesh.State);

        Assert.Equal(3, mesh.VertexCount);
        Assert.True(mesh.IsLoaded);
    }

    [Fact]
    public void AnObjectRemovedFromASavedScene_NoLongerKeepsWhatItUsed()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();
        scene.Add(go);
        go.AddComponent<CrateHolder>().Crate = crate;
        scene.Update();
        scene.ActiveSection.CaptureTree();

        scene.Remove(go);
        go.Dispose();
        AssetDatabase.UnloadUnused();

        Assert.False(crate.IsLoaded);
    }

    private static class StaticHolder
    {
        [HeldStatic] public static Crate? Held;
        public static Crate? NotMarked;
    }

    [Fact]
    public void AStaticMarkedHeld_KeepsItsAssetLoaded_AndAnUnmarkedOneDoesNot()
    {
        Crate held = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Crate unmarked = AssetDatabase.Load<Crate>(AddCrate(2))!;
        StaticHolder.Held = held;
        StaticHolder.NotMarked = unmarked;
        try
        {
            AssetDatabase.UnloadUnused();

            Assert.True(held.IsLoaded);
            Assert.False(unmarked.IsLoaded);

            StaticHolder.Held = null;
            AssetDatabase.UnloadUnused();
            Assert.False(held.IsLoaded);
        }
        finally
        {
            StaticHolder.Held = null;
            StaticHolder.NotMarked = null;
        }
    }

    [Fact]
    public void AnAssetAComponentHolds_StaysLoaded_EvenWhileDisabled()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();
        scene.Add(go);
        go.AddComponent<CrateHolder>().Crate = crate;
        go.Enabled = false;

        AssetDatabase.UnloadUnused();

        Assert.True(crate.IsLoaded);
    }

    [Fact]
    public void AnAsset_ReachesWhatItsOwnFieldsHold()
    {
        Crate inner = AssetDatabase.Load<Crate>(AddCrate(2))!;
        Crate listed = AssetDatabase.Load<Crate>(AddCrate(3))!;
        var outer = new Crate { Other = inner, Many = { listed } };
        object owner = new();
        AssetDatabase.AddRoot(owner = new List<Crate> { outer });

        AssetDatabase.UnloadUnused();

        Assert.True(inner.IsLoaded);
        Assert.True(listed.IsLoaded);
        AssetDatabase.RemoveRoot(owner);
    }

    [Fact]
    public void CratesInATwoDimensionalArray_AndAnArrayNotFromZero_StayLoaded()
    {
        Crate cell = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Crate offset = AssetDatabase.Load<Crate>(AddCrate(2))!;
        var tables = new CrateTables();
        tables.Grid[1, 2] = cell;
        tables.Offset.SetValue(offset, 6);
        AssetDatabase.AddRoot(tables);

        AssetDatabase.UnloadUnused();

        Assert.True(cell.IsLoaded);
        Assert.True(offset.IsLoaded);
        AssetDatabase.RemoveRoot(tables);
    }

    [Fact]
    public void CratesInAHashtable_AndAnArrayList_StayLoaded()
    {
        Crate key = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Crate value = AssetDatabase.Load<Crate>(AddCrate(2))!;
        Crate listed = AssetDatabase.Load<Crate>(AddCrate(3))!;
        var tables = new CrateTables { Table = { [key] = 1, ["value"] = value }, List = { listed } };
        AssetDatabase.AddRoot(tables);

        AssetDatabase.UnloadUnused();

        Assert.True(key.IsLoaded);
        Assert.True(value.IsLoaded);
        Assert.True(listed.IsLoaded);
        AssetDatabase.RemoveRoot(tables);
    }

    [Fact]
    public void CratesInACustomIDictionary_AndADictionaryEntryField_StayLoaded()
    {
        Crate customKey = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Crate customValue = AssetDatabase.Load<Crate>(AddCrate(2))!;
        Crate entryKey = AssetDatabase.Load<Crate>(AddCrate(3))!;
        Crate entryValue = AssetDatabase.Load<Crate>(AddCrate(4))!;
        var tables = new CrateTables { Entry = new DictionaryEntry(entryKey, entryValue) };
        tables.Custom.Add(customKey, customValue);
        AssetDatabase.AddRoot(tables);

        AssetDatabase.UnloadUnused();

        Assert.True(customKey.IsLoaded);
        Assert.True(customValue.IsLoaded);
        Assert.True(entryKey.IsLoaded);
        Assert.True(entryValue.IsLoaded);
        AssetDatabase.RemoveRoot(tables);
    }

    // Enumerating the Hashtable, which boxes a DictionaryEntry per entry, allocates over 300 KB here
    [Fact]
    public void WalkingAGrid_AndNonGenericCollections_MakesNoGarbagePerElement()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        var tables = new CrateTables { Grid = new Crate?[100, 100] };
        for (int i = 0; i < 10000; i++)
        {
            tables.Grid[i / 100, i % 100] = crate;
            tables.Table[i] = crate;
            tables.List.Add(crate);
        }
        AssetDatabase.AddRoot(tables);

        AssetDatabase.Walk();
        long before = GC.GetAllocatedBytesForCurrentThread();
        AssetDatabase.Walk();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 100_000, $"The walk allocated {allocated} bytes");
        AssetDatabase.RemoveRoot(tables);
    }

    [Fact]
    public void NotHeldFields_AndAssetRefs_HoldNothing()
    {
        Crate unheld = AssetDatabase.Load<Crate>(AddCrate(2))!;
        Crate later = AssetDatabase.Load<Crate>(AddCrate(3))!;
        var outer = new Crate { Unheld = unheld, Later = later };
        var root = new List<Crate> { outer };
        AssetDatabase.AddRoot(root);

        AssetDatabase.UnloadUnused();

        Assert.False(unheld.IsLoaded);
        Assert.False(later.IsLoaded);
        AssetDatabase.RemoveRoot(root);
    }

    // Boxing each struct would allocate over a megabyte here
    [Fact]
    public void CratesInsideStructs_StayLoaded_AndWalkingThemMakesNoGarbagePerStruct()
    {
        Crate[] held = [.. Enumerable.Range(1, 6).Select(size => Assert.IsType<Crate>(AssetDatabase.Load<Crate>(AddCrate(size))))];
        Crate unheld = Assert.IsType<Crate>(AssetDatabase.Load<Crate>(AddCrate(7)));
        var slots = new CrateSlots
        {
            Pair = new CratePair { First = new CrateSlot { Crate = held[0] }, Second = held[1] },
            Maybe = new CrateSlot { Crate = held[2] },
            Array = [.. Enumerable.Repeat(new CrateSlot(), 10000), new CrateSlot { Crate = held[3] }],
            List = [.. Enumerable.Repeat(new CrateSlot(), 10000), new CrateSlot { Crate = held[4] }],
        };
        for (int i = 0; i < 10000; i++) slots.Map[i] = new CrateSlot { Count = i };
        slots.Map[-1] = new CrateSlot { Crate = held[5] };
        AssetDatabase.AddRoot(slots);

        AssetDatabase.UnloadUnused();
        long before = GC.GetAllocatedBytesForCurrentThread();
        AssetDatabase.Walk();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.All(held, crate => Assert.True(crate.IsLoaded));
        Assert.False(unheld.IsLoaded);
        Assert.True(allocated < 100_000, $"The walk allocated {allocated} bytes");
        AssetDatabase.RemoveRoot(slots);
    }

    [Fact]
    public void Hold_KeepsAnAssetLoaded_UntilReleased_AndIsIdempotent()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        object owner = new();

        AssetDatabase.Hold(crate, owner);
        AssetDatabase.Hold(crate, owner);
        AssetDatabase.UnloadUnused();
        Assert.True(crate.IsLoaded);

        AssetDatabase.Release(crate, owner);
        AssetDatabase.UnloadUnused();
        Assert.False(crate.IsLoaded);
    }

    [Fact]
    public void AnAssetStaysLoaded_ThroughTheGracePeriod()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        TimeSpan grace = AssetDatabase.GracePeriod, interval = AssetDatabase.WalkInterval;
        AssetDatabase.GracePeriod = TimeSpan.FromHours(1);
        AssetDatabase.WalkInterval = TimeSpan.Zero;
        try
        {
            for (int i = 0; i < 4; i++) AssetDatabase.EndFrame();
            Assert.True(crate.IsLoaded);

            AssetDatabase.GracePeriod = TimeSpan.Zero;
            AssetDatabase.EndFrame();
            AssetDatabase.EndFrame();
            Assert.False(crate.IsLoaded);
        }
        finally
        {
            AssetDatabase.GracePeriod = grace;
            AssetDatabase.WalkInterval = interval;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlicedWalk_PausedInsideOneCollection_StillReachesItsLastItem(bool changeWhilePaused)
    {
        Crate filler = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Crate last = AssetDatabase.Load<Crate>(AddCrate(2))!;
        Scene scene = CreateScene();
        GameObject holder = CreateGameObject();
        scene.Add(holder);
        CrateList list = holder.AddComponent<CrateList>();
        for (int i = 0; i < 5000; i++) list.Crates.Add(filler);
        list.Crates.Add(last);
        foreach (Crate crate in list.Crates) list.Set.Add(new CrateBox { Crate = crate });

        TimeSpan grace = AssetDatabase.GracePeriod, interval = AssetDatabase.WalkInterval, budget = AssetDatabase.WalkBudget;
        AssetDatabase.GracePeriod = TimeSpan.Zero;
        AssetDatabase.WalkInterval = TimeSpan.Zero;
        AssetDatabase.WalkBudget = TimeSpan.Zero;
        try
        {
            int longestWalk = 0;
            for (int walk = 0; walk < 6; walk++)
            {
                AssetDatabase.EndFrame();
                int frames = 1;
                for (; frames < 10000 && AssetDatabase.IsWalking; frames++)
                {
                    if (changeWhilePaused && frames % 3 == 0)
                    {
                        list.Crates.Insert(0, filler);
                        list.Set.Add(new CrateBox { Crate = filler });
                    }
                    AssetDatabase.EndFrame();
                }
                longestWalk = Math.Max(longestWalk, frames);
            }

            Assert.True(longestWalk > 10);
            Assert.True(filler.IsLoaded);
            Assert.True(last.IsLoaded);
        }
        finally
        {
            AssetDatabase.GracePeriod = grace;
            AssetDatabase.WalkInterval = interval;
            AssetDatabase.WalkBudget = budget;
        }
    }

    [Fact]
    public void ManyUnreachedAssets_AreFreedAFewEachFrame_UntilNoneAreLeft()
    {
        var crates = new List<Crate>();
        for (int i = 0; i < 40; i++) crates.Add(AssetDatabase.Load<Crate>(AddCrate(i))!);
        Crate kept = AssetDatabase.Load<Crate>(AddCrate(100))!;
        object owner = new();
        AssetDatabase.Hold(kept, owner);

        TimeSpan grace = AssetDatabase.GracePeriod, interval = AssetDatabase.WalkInterval, budget = AssetDatabase.WalkBudget;
        AssetDatabase.GracePeriod = TimeSpan.Zero;
        AssetDatabase.WalkBudget = TimeSpan.Zero;
        try
        {
            AssetDatabase.Walk();
            AssetDatabase.WalkInterval = TimeSpan.Zero;
            AssetDatabase.EndFrame();
            AssetDatabase.WalkInterval = TimeSpan.FromHours(1);
            Assert.Equal(39, crates.Count(c => c.IsLoaded));

            AssetDatabase.EndFrame();
            Assert.Equal(38, crates.Count(c => c.IsLoaded));

            for (int i = 0; i < 40; i++) AssetDatabase.EndFrame();
            Assert.DoesNotContain(crates, c => c.IsLoaded);
            Assert.True(kept.IsLoaded);
        }
        finally
        {
            AssetDatabase.Release(kept, owner);
            AssetDatabase.GracePeriod = grace;
            AssetDatabase.WalkInterval = interval;
            AssetDatabase.WalkBudget = budget;
        }
    }

    [Fact]
    public void SlicedWalk_SpreadOverManyFrames_StillReachesEverything()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        Scene scene = CreateScene();
        for (int i = 0; i < 2000; i++)
            scene.Add(CreateGameObject());
        GameObject holder = CreateGameObject();
        scene.Add(holder);
        holder.AddComponent<CrateHolder>().Crate = crate;

        TimeSpan grace = AssetDatabase.GracePeriod, interval = AssetDatabase.WalkInterval, budget = AssetDatabase.WalkBudget;
        AssetDatabase.GracePeriod = TimeSpan.Zero;
        AssetDatabase.WalkInterval = TimeSpan.Zero;
        AssetDatabase.WalkBudget = TimeSpan.Zero;
        try
        {
            AssetDatabase.EndFrame();
            Assert.True(AssetDatabase.IsWalking);

            int frames = 1;
            for (; frames < 10000 && AssetDatabase.IsWalking; frames++)
                AssetDatabase.EndFrame();
            Assert.True(frames > 2);

            for (int i = 0; i < 3 * frames; i++)
                AssetDatabase.EndFrame();
            Assert.True(crate.IsLoaded);
        }
        finally
        {
            AssetDatabase.GracePeriod = grace;
            AssetDatabase.WalkInterval = interval;
            AssetDatabase.WalkBudget = budget;
        }
    }

    [Fact]
    public void Explain_SaysWhatHoldsAnAsset()
    {
        Crate crate = AssetDatabase.Load<Crate>(AddCrate(1))!;
        object owner = "the test";
        AssetDatabase.Hold(crate, owner);
        AssetDatabase.RecordReachPaths = true;
        try
        {
            AssetDatabase.Walk();
            AssetResidency residency = AssetDatabase.Explain(crate);

            Assert.True(residency.Reached);
            Assert.Contains(owner, residency.HeldBy);
            Assert.Equal(AssetState.Loaded, residency.State);
        }
        finally
        {
            AssetDatabase.RecordReachPaths = false;
            AssetDatabase.ReleaseAll(owner);
        }
    }

    [Fact]
    public void AGroup_LoadsEverything_AndHoldsItUntilDisposed()
    {
        Crate a = AssetDatabase.Get<Crate>(AddCrate(1))!;
        Crate b = AssetDatabase.Get<Crate>(AddCrate(2))!;

        AssetGroup group = AssetDatabase.LoadGroup([a, b], withDependencies: false);
        group.Wait();

        Assert.True(group.IsDone);
        Assert.Equal(1f, group.Progress);
        AssetDatabase.UnloadUnused();
        Assert.True(a.IsLoaded && b.IsLoaded);

        group.Dispose();
        AssetDatabase.UnloadUnused();
        Assert.False(a.IsLoaded || b.IsLoaded);
    }

    [Fact]
    public void ABlockingLoadOnAnotherThread_FinishesOnceTheMainThreadPumps()
    {
        Crate crate = AssetDatabase.Get<Crate>(AddCrate(5))!;
        AssetLoader.SetMainThread();

        Task load = Task.Run(() => crate.Load(), TestContext.Current.CancellationToken);
        for (int i = 0; i < 1000 && !load.IsCompleted; i++)
        {
            AssetDatabase.Pump();
            System.Threading.Thread.Sleep(1);
        }

        Assert.True(load.IsCompleted);
        Assert.Equal(5, crate.Size);
    }

    [Fact]
    public async Task LoadAsync_CompletesOnceTheLoadIsPublished()
    {
        Crate crate = AssetDatabase.Get<Crate>(AddCrate(4))!;

        Task load = crate.LoadAsync(TestContext.Current.CancellationToken);
        for (int i = 0; i < 500 && !load.IsCompleted; i++)
        {
            AssetDatabase.Pump();
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }

        Assert.True(load.IsCompleted);
        Assert.Equal(4, crate.Size);
    }

    #endregion

    #region Scenes and prefabs

    // Everything a scene uses is loaded before any of it enables, so OnEnable never sees an asset still loading.
    [Fact]
    public void LoadingAStoredScene_LoadsWhatItUses_BeforeAnythingEnables()
    {
        Crate crate = AssetDatabase.Get<Crate>(AddCrate(5))!;
        var authored = new Scene();
        var go = new GameObject("Holder");
        authored.Add(go);
        go.AddComponent<CrateHolder>().Crate = crate;
        var stored = new SceneAsset { Data = authored.ActiveSection.CaptureTree() };
        authored.Dispose();
        Guid sceneId = _backend.Add(stored, "Level.scene");

        AssetDatabase.Get<SceneAsset>(sceneId)!.Load().Wait();
        Scene.ProcessPendingLoad();
        try
        {
            CrateHolder holder = Scene.Main.Objects.Single().GetComponent<CrateHolder>()!;
            Assert.Same(crate, holder.SeenOnEnable);
            Assert.True(holder.WasLoadedOnEnable);
        }
        finally
        {
            Scene.Shutdown();
        }
    }

    [Fact]
    public void APrefab_KeepsWhatItsStoredTreeUsesLoaded()
    {
        Crate crate = AssetDatabase.Get<Crate>(AddCrate(3))!;
        var go = new GameObject("Holder");
        go.AddComponent<CrateHolder>().Crate = crate;
        var stored = new PrefabAsset { GameObjectData = Serializer.Serialize(typeof(object), go) };
        go.Dispose();
        PrefabAsset prefab = AssetDatabase.Load<PrefabAsset>(_backend.Add(stored, "Holder.prefab"))!;
        crate.Load();
        object owner = new();
        AssetDatabase.Hold(prefab, owner);

        AssetDatabase.UnloadUnused();

        Assert.Contains(crate, prefab.ReferencedAssets);
        Assert.True(crate.IsLoaded);
        AssetDatabase.ReleaseAll(owner);
    }

    [Fact]
    public void AStoredScene_HeldOnItsOwn_DoesNotKeepWhatItUses()
    {
        Crate crate = AssetDatabase.Get<Crate>(AddCrate(3))!;
        var authored = new Scene();
        var go = new GameObject("Holder");
        authored.Add(go);
        go.AddComponent<CrateHolder>().Crate = crate;
        var stored = new SceneAsset { Data = authored.ActiveSection.CaptureTree() };
        authored.Dispose();
        SceneAsset level = AssetDatabase.Load<SceneAsset>(_backend.Add(stored, "Level.scene"))!;
        crate.Load();
        object owner = new();
        AssetDatabase.Hold(level, owner);

        AssetDatabase.UnloadUnused();

        Assert.True(level.IsLoaded);
        Assert.False(crate.IsLoaded);
        AssetDatabase.ReleaseAll(owner);
    }

    #endregion
}
