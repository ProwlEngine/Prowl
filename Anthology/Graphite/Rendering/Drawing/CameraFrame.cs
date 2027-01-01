using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>The id and render size of a camera's view. Kept per camera so a frame allocates nothing.</summary>
internal sealed class CameraView
{
    public uint PixelWidth { get; set; } = 1;
    public uint PixelHeight { get; set; } = 1;
    public int ViewId { get; set; }
}

/// <summary>Everything a camera pipeline draws in one frame, prepared before dispatch.</summary>
internal sealed class CameraFrame : IDisposable
{
    public readonly DrawList Prepass = new();

    /// <summary>The prepass of renderables the late cull finds in view, in a view that culls what is hidden.</summary>
    public readonly DrawList PrepassLate = new();

    /// <summary>The same of the GBuffer pass, in a view whose GBuffer pass is what hides.</summary>
    public readonly DrawList GBufferLate = new();
    public readonly DrawList Forward = new();
    public readonly DrawList Transparent = new();
    public readonly SceneDrawer Drawer;

    /// <summary>The features this frame's pick runs on the view.</summary>
    public readonly List<RenderFeature> Selected = [];

    /// <summary>The colours and scene a feature drew onto this frame, so the first to draw one clears it.</summary>
    public readonly HashSet<RenderResourceID> Written = [];

    /// <summary>Whether a feature before the one recording encoded the colour for display, as tonemappers do.</summary>
    public bool DisplayEncoded;

    /// <summary>
    /// The opaque colour with its mips that passes tagged "SceneColor" = "Read" sample, made the first time the view's
    /// transparent list holds one. Used says whether this frame's list holds one.
    /// </summary>
    public Texture? SceneColor;
    public bool SceneColorUsed;

    /// <summary>Whether the view's GBuffer list draws a surface that keeps a height this frame.</summary>
    public bool Displaces;
    private TextureView? _sceneColorView;

    /// <summary>
    /// The opaque depth that passes tagged "SceneDepth" = "Read" fetch, copied after the opaque surfaces the first time the
    /// view's transparent list holds one. Used says whether this frame's list holds one.
    /// </summary>
    public Texture? SceneDepth;
    public bool SceneDepthUsed;
    private TextureView? _sceneDepthView;

    /// <summary>
    /// The volumetric fog's grid, a cell per 8 by 8 pixels and its depth slices, a slice set per layer one after another:
    /// its light this frame blended over last frame's, last frame's, and the volume, this frame's light as lit, then the
    /// light and transmittance integrated toward the camera that draws read.
    /// Written says whether a feature wrote it this frame, so draws read it.
    /// </summary>
    public Texture? FogLight, FogLightHistory, FogVolume;
    public bool FogWritten;

    /// <summary>Makes the fog's grid for a size, true when it was made anew and has no history. Render thread.</summary>
    public bool EnsureVolumetricFog(uint width, uint height, uint depth)
    {
        if (FogVolume is { } existing && existing.Width == width && existing.Height == height && existing.Depth == depth)
            return false;
        ReleaseVolumetricFog();
        Texture Make(string name)
        {
            Texture texture = _device.ResourceFactory.CreateTexture(TextureDescription.Texture3D(width, height, depth, 1, PixelFormat.R16_G16_B16_A16_Float, TextureUsage.Storage | TextureUsage.Sampled));
            texture.Name = $"Graphite.{name} {View.ViewId}";
            return texture;
        }
        FogLight = Make("FogLight");
        FogLightHistory = Make("FogLightHistory");
        FogVolume = Make("FogVolume");
        return true;
    }

    /// <summary>Makes last frame's light the history and the history this frame's to write. Render thread.</summary>
    public void SwapFogHistory() => (FogLight, FogLightHistory) = (FogLightHistory, FogLight);

    public void ReleaseVolumetricFog()
    {
        foreach (Texture? texture in new[] { FogLight, FogLightHistory, FogVolume })
        {
            if (texture != null)
                _frame.Retired.Add(texture);
        }
        (FogLight, FogLightHistory, FogVolume) = (null, null, null);
    }

    /// <summary>
    /// The far side of the view's transmissive volumes, made the first time its transparent list holds a pass tagged
    /// "BackDepth" = "Read": their back faces' distance along the view ray in R32 float, 0 where there is none, over a
    /// depth target of its own. Used says whether this frame's list holds one.
    /// </summary>
    public RenderTexture? BackDepth;
    public bool BackDepthUsed;
    private (RenderTexture? Texture, TextureView? View) _backDepthView;

    /// <summary>Makes the back depth for the view's size. Render thread.</summary>
    public void EnsureBackDepth(uint width, uint height, uint layers, PixelFormat depthFormat)
    {
        layers = layers > 1 ? layers : 0;
        if (BackDepth is { } existing && existing.Desc.Width == width && existing.Desc.Height == height && existing.Desc.ArrayLayers == layers && existing.Desc.DepthFormat == depthFormat)
            return;
        ReleaseBackDepth();
        GraphTextureDesc desc = new()
        {
            Width = (int)width,
            Height = (int)height,
            ColorFormats = [PixelFormat.R32_Float],
            EnableDepth = true,
            DepthFormat = depthFormat,
            ArrayLayers = layers,
        };
        BackDepth = new RenderTexture(_device, PersistentTexture.Describe(desc))
        {
            Name = $"Graphite.BackDepth {View.ViewId}"
        };
    }

    public void ReleaseBackDepth()
    {
        if (BackDepth != null)
            _frame.Store.Retire(BackDepth);
        BackDepth = null;
    }

    public TextureView? BackDepthView() => ArrayView(ref _backDepthView, BackDepth);

    /// <summary>The cube a capture view presents into.</summary>
    public RenderTexture? CaptureCube;

    /// <summary>The screen lighting a producer in the view writes, kept across frames and made again when the view's size changes.</summary>
    public RenderTexture? ScreenVisibility, ScreenIrradiance;
    private (RenderTexture? Texture, TextureView? View) _visibilityView, _irradianceView;

    /// <summary>Makes the screen lighting for this frame's size, or drops it when no producer runs. Render thread.</summary>
    public void EnsureScreenLighting(bool wanted, bool irradiance, uint width, uint height, uint layers)
    {
        ScreenVisibility = EnsureScreen(ScreenVisibility, wanted, width, height, layers, PixelFormat.R16_Float, "Graphite.ScreenVisibility");
        ScreenIrradiance = EnsureScreen(ScreenIrradiance, wanted && irradiance, width, height, layers, PixelFormat.R16_G16_B16_A16_Float, "Graphite.ScreenIrradiance");
    }

    private RenderTexture? EnsureScreen(RenderTexture? current, bool wanted, uint width, uint height, uint layers, PixelFormat format, string name)
    {
        if (current != null && wanted && current.Desc.Width == width && current.Desc.Height == height && Math.Max(current.Desc.ArrayLayers, 1u) == Math.Max(layers, 1u))
            return current;
        if (current != null)
            _frame.Store.Retire(current);
        if (!wanted)
            return null;
        RenderTexture created = new(_device, PersistentTexture.Describe(GraphTextureDesc.Sized((int)width, (int)height, format) with { ArrayLayers = layers > 1 ? layers : 0 }))
        {
            Name = $"{name} {View.ViewId}"
        };
        return created;
    }

    /// <summary>The exposure an AutoExposure measured for the view's next frame, one R32 texel, made the first time one runs on it.</summary>
    public RenderTexture? MeasuredExposure;

    /// <summary>The exposure the GPU gave the view last, kept while an AutoExposure drives it.</summary>
    public DeviceBuffer? ExposureState;

    /// <summary>Whether an AutoExposure measures the view this frame, and did the last frame it drew.</summary>
    public bool AutoExposed, WasAutoExposed;

    /// <summary>The exposure the host's EV100 gave the view last frame.</summary>
    public float HostExposure;

    /// <summary>Makes what an AutoExposure needs to drive the view's exposure. Render thread.</summary>
    public void EnsureExposure()
    {
        if (MeasuredExposure != null)
            return;
        MeasuredExposure = new RenderTexture(_device, PersistentTexture.Describe(GraphTextureDesc.Sized(1, 1, PixelFormat.R32_Float)))
        {
            Name = $"Graphite.MeasuredExposure {View.ViewId}"
        };
        ExposureState = _device.ResourceFactory.CreateBuffer(new BufferDescription(16, BufferUsage.StructuredBufferReadWrite));
        ExposureState.Name = $"Graphite.Exposure {View.ViewId}";
    }

    public TextureView? ScreenVisibilityView() => ArrayView(ref _visibilityView, ScreenVisibility);

    public TextureView? ScreenIrradianceView() => ArrayView(ref _irradianceView, ScreenIrradiance);

    private TextureView? ArrayView(ref (RenderTexture? Texture, TextureView? View) cache, RenderTexture? texture)
    {
        if (cache.Texture == texture)
            return cache.View;
        if (cache.View != null)
            _frame.Retired.Add(cache.View);
        cache = (texture, texture == null ? null : _device.ResourceFactory.CreateTextureView(new TextureViewDescription(texture.ColorTextures[0]) { Arrayed = true }));
        return cache.View;
    }

    /// <summary>The host's buffers the view's graph declares, from the world's globals.</summary>
    public DeviceBuffer[] HostBuffers = [];

    /// <summary>The world's prefiltered cubes the view's draws sample.</summary>
    public RenderTexture[] Cubes = [];

    /// <summary>Where the world's providers add this view's items.</summary>
    public readonly DrawItemSink Sink = new();

    /// <summary>The view's directional cascades, and the records its shaders read them through.</summary>
    public readonly ViewShadows Shadows = new();
    public readonly GpuArray Cascades;

    /// <summary>What the GPU cull reads of the view, and its lists' bucket to command maps.</summary>
    public readonly GpuArray CullView, CullMaps;

    /// <summary>The LOD levels the GPU cull kept for the view's renderables, 16 bytes each, for views that keep state.</summary>
    public DeviceBuffer? CullState;
    private readonly PersistentBuffer _cullState;

    /// <summary>Whether the view culls what is hidden this frame, see Graphite/Internal/CullLate.glsl.</summary>
    public bool Occludes;

    /// <summary>Whether a view that culls what is hidden does so with its GBuffer pass, as its prepass leaves surfaces out.</summary>
    public bool OccludesInGBuffer;

    /// <summary>Whether the GPU cull keeps the frustum, LOD origin and occlusion of the frame culling was frozen on.</summary>
    public bool CullFrozen;
    private bool _frozen, _occlusionValid;
    private int _lastCullFrame = -1;
    private readonly uint[] _frozenWords = new uint[FrozenWords];

    // The cull view's frustum planes, camera and LOD origin, which a frozen cull keeps
    private const int FrozenWords = 168;

    /// <summary>Whether each renderable was in view after the last late cull, and what this frame's early cull left it, 4 bytes each.</summary>
    public DeviceBuffer? Occlusion;
    private readonly PersistentBuffer _occlusion;

    /// <summary>The levels of the farthest depth pyramid occlusion culling tests against, and what its packed width is a multiple of.</summary>
    public const int OcclusionLevels = 12;

    /// <summary>
    /// The view's lights, decals and probes binned by screen tile and depth, see <see cref="SpatialBinPass"/>, null while
    /// the view bins none: shadow and voxel views, views drawing no renderables and views seeing no such item.
    /// </summary>
    public DeviceBuffer? SpatialBins;
    private readonly PersistentBuffer _spatialBins;

    /// <summary>The camera relative spheres of the binned items, each binned set's after the one before.</summary>
    public readonly GpuArray BinSpheres;
    public readonly List<System.Numerics.Vector4> BinSphereList = [];

    /// <summary>How many items of each binned set the view binned this frame, and its screen tiles across and down.</summary>
    public readonly int[] BinCounts = new int[SpatialBinPass.Sets];
    public uint BinTilesX, BinTilesY;

    /// <summary>Sizes the view's bins for this frame's binned items at width by height pixels, and uploads their spheres.</summary>
    public void PlanBins(Uploader uploader, uint width, uint height)
    {
        int total = 0;
        foreach (int count in BinCounts)
            total += count;
        if (total == 0)
        {
            SpatialBins = null;
            BinTilesX = BinTilesY = 0;
            return;
        }
        BinTilesX = (width + SpatialBinPass.TileSize - 1) / SpatialBinPass.TileSize;
        BinTilesY = (height + SpatialBinPass.TileSize - 1) / SpatialBinPass.TileSize;
        uint words = SpatialBinPass.Words(Math.Max(LayerCount, 1), BinTilesX * BinTilesY, BinCounts);
        SpatialBins = _spatialBins.Resolve(_device, _frame.Store, System.Numerics.BitOperations.RoundUpToPowerOf2(words * 4));
        BinSpheres.Write<System.Numerics.Vector4>(uploader, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(BinSphereList));
    }

    /// <summary>Whether this frame's lists have commands the GPU cull fills, and the stamp of that cull.</summary>
    public bool GpuCulls;
    public uint CullStamp = 1;

    /// <summary>The renderables the GPU cull tests this frame, one thread each.</summary>
    public uint CullObjects;
    private uint[] _cullWords = new uint[CullViewWords];
    private uint[] _maps = [];
    private const int CullViewWords = OcclusionWords + 60, OcclusionWords = 184 + 8 * MaxCullLists, MaxCullLists = 16;

    /// <summary>The buffers the view and its draws read, collected each frame.</summary>
    public readonly BufferSet Buffers = new();

    /// <summary>What a shadow view culls its casters against, and which of them it draws, set before it is prepared.</summary>
    public CullFrustum ShadowCull;
    public CasterFilter ShadowFilter;

    /// <summary>The flags that keep a caster out of this shadow view: those of the view it is drawn for, for a view's own cascades.</summary>
    public RenderableFlags ShadowHidden = RenderableFlags.Hidden;

    /// <summary>Where a cascade's shadow is read, which its casters must reach, null for other shadow views.</summary>
    public ShadowReceivers? ShadowReceivers;

    /// <summary>How a shadow or voxel view picks levels of detail, set before it is prepared. Other views pick by their layers.</summary>
    public LodView OwnLod = LodView.OwnMesh;

    /// <summary>The levels this view chose last frame, held under hysteresis.</summary>
    public readonly LodState LodState = new();

    /// <summary>Whether this is one of the renderer's own shadow views, drawing its casters alone.</summary>
    public bool IsShadowView { get; init; }

    /// <summary>This frame's instance counts copied from providers' buffers into the view's commands, as byte offsets.</summary>
    public readonly List<(RenderResourceID Source, uint Offset, uint Destination)> Counts = [];

    public void PlanCounts()
    {
        Counts.Clear();
        uint stride = (uint)Marshal.SizeOf<IndirectDrawIndexedArguments>();
        foreach ((BucketSet.ItemDraw item, DrawList list, RenderResourceID source, uint offset) in Sink._counts)
        {
            int at = Lists.IndexOf(list);
            if (at < 0 || item.FirstCommand < 0)
                continue;
            for (int c = 0; c < BucketSet.CommandsOf(item); c++)
                Counts.Add((source, offset, (uint)(CommandBases[at] + item.FirstCommand + c) * stride + 4));
        }
    }

    public FeatureView Info;

    /// <summary>Adds the view's passes to the frame graph.</summary>
    public readonly ViewGraph Build;

    /// <summary>What the features selected this frame ask of the view, as a shape.</summary>
    public CameraShape ShapeKey;

    /// <summary>The directional cascades the view fits.</summary>
    public CascadeSlot[] CascadeSlots = [];
    public string CascadeKey = "";

    /// <summary>This frame's time as the host gave it.</summary>
    public FrameTime Time;
    public readonly TableRing ViewTable;
    public readonly GpuArray Instances;
    public readonly GpuArray Records;
    public readonly GpuArray Commands;

    /// <summary>
    /// The meshlet culling of <see cref="MeshletLists"/>, see Graphite/Internal/MeshletCull.glsl: chunks the cull handed on, each draw call's
    /// region of run commands and their records, the region of each command, and the dispatch size and region counts.
    /// </summary>
    public readonly GpuArray MeshletWork, MeshletRegions, CommandRegions, MeshletState;

    /// <summary>
    /// The calls drawing runs of meshlets after their own commands, each list's together: the list, the call, its region's
    /// first command and room. A call's region is its index here.
    /// </summary>
    public readonly List<(DrawList List, int Call, int FirstCommand, int Capacity)> MeshletCalls = [];

    /// <summary>The lists the view culls by meshlet: its prepass and opaque colour lists, or a shadow view's casters.</summary>
    public readonly List<DrawList> MeshletLists = [];

    /// <summary>Run commands each chunk handed on may write, a run being consecutive meshlets in view.</summary>
    public const int MeshletRuns = 4;

    /// <summary>Words of <see cref="MeshletState"/> before the region counts: the dispatch size, the work capacity and count.</summary>
    public const int MeshletStateHeader = 8;

    private uint[] _meshletRegions = [], _commandRegions = [], _meshletState = [];
    public readonly GpuArray ViewBlocks;

    /// <summary>What the view builds each spatial set's trees into, by the set's slot, made the first time it sees one.</summary>
    public readonly SpatialView?[] Spatial = new SpatialView?[SpatialIndex.MaxSets];

    /// <summary>Each set's roots in this view, all empty for sets the world lacks.</summary>
    public readonly GpuArray SpatialRoots;
    public readonly SpatialRoots[] Roots = new SpatialRoots[SpatialIndex.MaxSets];

    /// <summary>Whether the view's basis flips handedness, as cube captures do, so every draw's winding flips too.</summary>
    public bool Mirrored;
    public ViewDesc Desc;
    public WorldFrame World = null!;

    /// <summary>The world's global keywords with the view's own over them, what its draws pick their variants by.</summary>
    public IReadOnlyDictionary<string, string> Keywords = new Dictionary<string, string>();

    /// <summary><see cref="Keywords"/> interned, what the view's draws look their programs up by.</summary>
    public KeywordSet KeywordSet = KeywordSet.Empty;
    private IReadOnlyDictionary<string, string>? _worldKeywords;
    private Keyword[] _viewKeywords = [];

    /// <summary>
    /// Brings <see cref="Keywords"/> up to date with the world's snapshot and the view's keywords. Render thread.
    /// </summary>
    public void ResolveKeywords()
    {
        IReadOnlyDictionary<string, string> world = World.World.Globals.KeywordSnapshot;
        Keyword[] view = Desc.Keywords ?? [];
        if (ReferenceEquals(world, _worldKeywords) && view.AsSpan().SequenceEqual(_viewKeywords))
            return;
        _worldKeywords = world;
        _viewKeywords = view;
        if (view.Length == 0)
        {
            Keywords = world;
            KeywordSet = World.World.Globals.KeywordSet;
            return;
        }
        Dictionary<string, string> merged = new(world, StringComparer.Ordinal);
        foreach (Keyword keyword in view)
            merged[keyword.Name] = keyword.Value;
        Keywords = merged;
        KeywordSet = KeywordSet.Intern(merged);
    }
    public int LastFrame;
    public readonly CameraView View = new();

    /// <summary>Last frame's view block per layer, for motion: its view projection and camera position.</summary>
    public readonly ViewBlock[] Previous = new ViewBlock[6];
    public readonly ViewBlock[] Blocks = new ViewBlock[6];
    public bool HasPrevious;

    /// <summary>Whether the view had drawn before this frame, as features see it.</summary>
    public bool HadPrevious;

    /// <summary>The Halton phase of the view's jitter, and this and last frame's jitter in clip space.</summary>
    public int JitterPhase;
    public Float2 Jitter, PreviousJitter;
    public int LayerCount = 1;

    private IndirectDrawIndexedArguments[] _commands = new IndirectDrawIndexedArguments[64];
    private DrawRecord[] _records = new DrawRecord[64];
    private uint[] _instances = new uint[256];
    private readonly FramePipeline _frame;
    private readonly GraphicsDevice _device;
    private readonly TableHost _tables;

    /// <summary>The view's buffers for a set's trees.</summary>
    public SpatialView SpatialFor(int slot) => Spatial[slot] ??= new SpatialView(_tables.Scope($"Set{slot}"));

    private string? _defaultName;

    /// <summary>The name the view records under when the host gave it none.</summary>
    public string DefaultName(bool capture) => _defaultName ??= capture ? $"Capture {View.ViewId}" : $"Camera {View.ViewId}";

    public CameraFrame(GraphicsDevice device, FramePipeline frame, int viewId)
    {
        _frame = frame;
        Drawer = new SceneDrawer(frame, this);
        Build = new ViewGraph(frame, this, frame.Graph);
        View.ViewId = viewId;
        Lists = [Prepass, Forward, Transparent, PrepassLate, GBufferLate];
        _ownLists = Lists.Count;
        ViewTable = new TableRing(device, ProgramCache.ViewLayout, $"View table {viewId}");
        _tables = new TableHost(device, frame.Store, $"Graphite.Camera{viewId}");
        Instances = _tables.Array("Instances");
        Records = _tables.Array("Records");
        Commands = _tables.Array("Commands", BufferUsage.IndirectBuffer);
        MeshletWork = _tables.Array("MeshletWork");
        MeshletRegions = _tables.Array("MeshletRegions");
        CommandRegions = _tables.Array("CommandRegions");
        MeshletState = _tables.Array("MeshletState", BufferUsage.IndirectBuffer);
        ViewBlocks = _tables.Array("ViewBlocks");
        SpatialRoots = _tables.Array("SpatialRoots");
        Cascades = _tables.Array("Cascades");
        CullView = _tables.Array("CullView");
        CullMaps = _tables.Array("CullMaps");
        _cullState = new PersistentBuffer(RenderResourceID.Intern($"Graphite.Camera{viewId}.CullState"), BufferUsage.StructuredBufferReadWrite);
        _occlusion = new PersistentBuffer(RenderResourceID.Intern($"Graphite.Camera{viewId}.Occlusion"), BufferUsage.StructuredBufferReadWrite);
        BinSpheres = _tables.Array("BinSpheres");
        _spatialBins = new PersistentBuffer(RenderResourceID.Intern($"Graphite.Camera{viewId}.SpatialBins"), BufferUsage.StructuredBufferReadWrite, keepContents: false);
        _device = device;
    }

    /// <summary>Picks this frame's features.</summary>
    public void SelectFeatures(RenderFeature[] world, RenderFeature[] view)
    {
        FeatureSelection.Select(Selected, _frame.BuiltIns, world, view, Info);
    }

    /// <summary>Makes the lists of the pass types the selected features draw, the built in lists kept.</summary>
    public void ListSelectedPasses()
    {
        ResetPassLists();
        foreach (RenderFeature feature in Selected)
        {
            foreach (PassType type in feature.PassArray)
                ListFor(type);
        }
    }

    /// <summary>The scene targets the selected features read.</summary>
    public SceneTargets SceneReads
    {
        get
        {
            SceneTargets targets = SceneTargets.None;
            foreach (RenderFeature feature in Selected)
                targets |= feature.SceneReads;
            return targets;
        }
    }

    /// <summary>Makes the scene colour for the view's size. Returns whether it did.</summary>
    public bool EnsureSceneColor(uint width, uint height, uint layers, PixelFormat format)
    {
        layers = Math.Max(layers, 1u);
        if (SceneColor is { } existing && existing.Width == width && existing.Height == height && existing.ArrayLayers == layers && existing.Format == format)
            return false;
        ReleaseSceneColor();
        uint mips = (uint)Math.Log2(Math.Max(width, height)) + 1;
        SceneColor = _device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(width, height, mips, layers, format, TextureUsage.Sampled));
        SceneColor.Name = $"Graphite.SceneColor {View.ViewId}";
        return true;
    }

    /// <summary>The scene colour viewed as an array whatever its layer count.</summary>
    public TextureView SceneColorView()
        => _sceneColorView ??= _device.ResourceFactory.CreateTextureView(new TextureViewDescription(SceneColor!) { Arrayed = true });

    /// <summary>Makes the scene depth for the view's size. Returns whether it did.</summary>
    public bool EnsureSceneDepth(uint width, uint height, uint layers, PixelFormat format)
    {
        layers = Math.Max(layers, 1u);
        if (SceneDepth is { } existing && existing.Width == width && existing.Height == height && existing.ArrayLayers == layers && existing.Format == format)
            return false;
        ReleaseSceneDepth();
        SceneDepth = _device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(width, height, 1, layers, format, TextureUsage.DepthStencil | TextureUsage.Sampled));
        SceneDepth.Name = $"Graphite.SceneDepth {View.ViewId}";
        return true;
    }

    /// <summary>The scene depth viewed as an array whatever its layer count.</summary>
    public TextureView SceneDepthView()
        => _sceneDepthView ??= _device.ResourceFactory.CreateTextureView(new TextureViewDescription(SceneDepth!) { Arrayed = true });

    public void ReleaseSceneDepth()
    {
        if (_sceneDepthView != null)
            _frame.Retired.Add(_sceneDepthView);
        if (SceneDepth != null)
            _frame.Retired.Add(SceneDepth);
        (SceneDepth, _sceneDepthView) = (null, null);
    }

    public void ReleaseSceneColor()
    {
        if (_sceneColorView != null)
            _frame.Retired.Add(_sceneColorView);
        if (SceneColor != null)
            _frame.Retired.Add(SceneColor);
        (SceneColor, _sceneColorView) = (null, null);
    }

    // States are kept while their feature is in the world's or view's set, so history survives toggles
    public void PruneStates(RenderFeature[] world, RenderFeature[] view)
    {
        bool Known(RenderFeature feature) => Array.IndexOf(world, feature) >= 0 || Array.IndexOf(view, feature) >= 0 || Array.IndexOf(_frame.BuiltIns, feature) >= 0;
        List<(RenderFeature, Type)>? stale = null;
        foreach ((RenderFeature feature, Type type) in States.Keys)
        {
            if (!Known(feature))
                (stale ??= []).Add((feature, type));
        }
        if (stale == null)
            return;
        foreach ((RenderFeature, Type) key in stale)
        {
            (States[key] as IDisposable)?.Dispose();
            States.Remove(key);
        }
    }

    public T State<T>(RenderFeature feature) where T : class, new()
    {
        if (!States.TryGetValue((feature, typeof(T)), out object? state))
            States[(feature, typeof(T))] = state = new T();
        return (T)state;
    }

    /// <summary>Collects the buffers the view's draws read this frame.</summary>
    public void CollectBuffers()
    {
        Buffers.Clear();
        Buffers.Add(Instances.Persistent);
        Buffers.Add(Records.Persistent);
        Buffers.Add(Commands.Persistent);
        Buffers.Add(MeshletState.Persistent);
        Buffers.Add(MeshletWork.Persistent);
        Buffers.Add(MeshletRegions.Persistent);
        Buffers.Add(CommandRegions.Persistent);
        Buffers.Add(ViewBlocks.Persistent);
        Buffers.Add(SpatialRoots.Persistent);
        Buffers.Add(Cascades.Persistent);
        Buffers.Add(CullView.Persistent);
        Buffers.Add(CullMaps.Persistent);
        if (_cullState.Buffer != null)
            Buffers.Add(_cullState);
        if (_occlusion.Buffer != null)
            Buffers.Add(_occlusion);
        Buffers.Add(BinSpheres.Persistent);
        if (SpatialBins != null)
            Buffers.Add(SpatialBins);
        foreach (SpatialView? view in Spatial)
            view?.AddBuffers(Buffers);
    }

    /// <summary>The frame's draw lists: prepass, opaque, transparent, then one per pass type a feature draws.</summary>
    public List<DrawList> Lists { get; }

    /// <summary>The pass types the view's selected features draw, each with its list.</summary>
    public readonly List<(PassType Type, DrawList List)> PassLists = [];
    private readonly Dictionary<PassType, DrawList> _passListPool = [];

    /// <summary>Where each list's commands start in the uploaded command buffer.</summary>
    public int[] CommandBases { get; private set; } = new int[3];

    /// <summary>State features keep for this view, made the first time each asks.</summary>
    public readonly Dictionary<(RenderFeature Feature, Type Type), object> States = [];

    /// <summary>The list of a pass type the view draws, made the first time it is asked for.</summary>
    public DrawList ListFor(PassType type)
    {
        if (type == PassType.Prepass)
            return Prepass;
        if (type == PassType.Forward)
            return Forward;
        foreach ((PassType known, DrawList list) in PassLists)
        {
            if (known == type)
                return list;
        }
        if (!_passListPool.TryGetValue(type, out DrawList? created))
            _passListPool[type] = created = new DrawList();
        PassLists.Add((type, created));
        Lists.Add(created);
        return created;
    }

    /// <summary>The list of a pass type the view's features asked for, or null.</summary>
    public DrawList? FindList(PassType type)
    {
        if (type == PassType.Prepass)
            return Prepass;
        if (type == PassType.Forward)
            return Forward;
        foreach ((PassType known, DrawList list) in PassLists)
        {
            if (known == type)
                return list;
        }
        return null;
    }

    private readonly int _ownLists;

    /// <summary>Forgets which pass lists the view draws, keeping what they hold for when it asks for them again.</summary>
    public void ResetPassLists()
    {
        PassLists.Clear();
        Lists.RemoveRange(_ownLists, Lists.Count - _ownLists);
    }

    /// <summary>Queues the frame's commands, draw records, instances and view blocks, the lists one after another.</summary>
    public void Upload(Uploader uploader, ReadOnlySpan<ViewBlock> blocks)
    {
        int commands = 0, instances = 0;
        foreach (DrawList list in Lists)
        {
            commands += list.CommandCount;
            instances += list.InstanceCount;
        }
        if (CommandBases.Length < Lists.Count)
            CommandBases = new int[Lists.Count];
        if (_commands.Length < commands)
        {
            Array.Resize(ref _commands, commands * 2);
            Array.Resize(ref _records, commands * 2);
        }
        if (_instances.Length < instances)
            Array.Resize(ref _instances, instances * 2);

        // The GPU cull writes each segment's instances after every list's own, each of its commands' where the segment gave it room
        int commandBase = 0, instanceBase = 0;
        uint gpuBase = (uint)instances;
        for (int l = 0; l < Lists.Count; l++)
        {
            DrawList list = Lists[l];
            CommandBases[l] = commandBase;
            Span<IndirectDrawIndexedArguments> placedCommands = _commands.AsSpan(commandBase, list.CommandCount);
            Span<DrawRecord> placedRecords = _records.AsSpan(commandBase, list.CommandCount);
            list.Commands.AsSpan(0, list.CommandCount).CopyTo(placedCommands);
            list.Records.AsSpan(0, list.CommandCount).CopyTo(placedRecords);
            if (commandBase > 0)
            {
                foreach (ref IndirectDrawIndexedArguments command in placedCommands)
                    command.FirstInstance += (uint)commandBase;
            }
            int gpuFirst = list.Gpu?.FirstCommand ?? list.CommandCount, gpuCount = list.Gpu?.CommandCount ?? 0;
            Shift(placedRecords[..gpuFirst], (uint)instanceBase);
            foreach (ref DrawRecord record in placedRecords.Slice(gpuFirst, gpuCount))
                record.FirstInstance += gpuBase;
            Shift(placedRecords[(gpuFirst + gpuCount)..], (uint)instanceBase);
            Array.Copy(list.Instances, 0, _instances, instanceBase, list.InstanceCount);
            commandBase += list.CommandCount;
            instanceBase += list.InstanceCount;
            gpuBase += list.Gpu?.Words ?? 0;
        }
        uint gpuWords = gpuBase - (uint)instances;
        (int runs, int entries) = PlanMeshlets(commands, (uint)instances + gpuWords);
        uint stride = (uint)Marshal.SizeOf<IndirectDrawIndexedArguments>();

        Commands.Write<IndirectDrawIndexedArguments>(uploader, _commands.AsSpan(0, commands), (uint)(commands + runs) * stride);
        Records.Write<DrawRecord>(uploader, _records.AsSpan(0, commands), (uint)(commands + entries) * (uint)Marshal.SizeOf<DrawRecord>());
        Instances.Write<uint>(uploader, _instances.AsSpan(0, instances), ((uint)instances + gpuWords + (uint)entries) * 4);
        if (MeshletCalls.Count > 0)
        {
            MeshletRegions.Write<uint>(uploader, _meshletRegions.AsSpan(0, MeshletCalls.Count * 8));
            CommandRegions.Write<uint>(uploader, _commandRegions.AsSpan(0, commands));
            MeshletState.Write<uint>(uploader, _meshletState.AsSpan(0, MeshletStateHeader + MeshletCalls.Count * 2));
            MeshletWork.Reserve((uint)entries * 8);
        }
        ViewBlocks.Write<ViewBlock>(uploader, blocks);
        PrepareCull(uploader);
    }

    private static void Shift(Span<DrawRecord> records, uint instances)
    {
        foreach (ref DrawRecord record in records)
        {
            if ((record.Flags & DrawRecord.SharedObject) == 0)
                record.FirstInstance += instances;
        }
    }

    // The lists a view culls by meshlet: its prepass and the opaque lists drawn over it, or a shadow view's casters when
    // shadows cull by meshlet
    private void FindMeshletLists()
    {
        MeshletLists.Clear();
        if (!_frame.Meshlets || !_device.Features.DrawIndirectCount || !_device.Features.MultiDrawIndirect)
            return;
        if (Desc.Kind == ViewKind.Shadow)
        {
            if (_frame.ShadowMeshlets && FindList(PassType.ShadowCaster) is { Gpu: not null } casters)
                MeshletLists.Add(casters);
            return;
        }
        foreach (DrawList? list in (ReadOnlySpan<DrawList?>)[Prepass, FindList(PassType.GBuffer), Forward])
        {
            if (list is { Gpu: not null })
                MeshletLists.Add(list);
        }
    }

    // Each call of a meshlet list the GPU culls whose program keeps its vertices gets a region: room for a record and an
    // instance per instance word of its commands, which the run commands of one chunk share, and MeshletRuns run commands
    // per word. Run commands follow every list's commands, records and instances the records and instances of the lists
    private (int Runs, int Entries) PlanMeshlets(int commands, uint instanceEnd)
    {
        MeshletCalls.Clear();
        FindMeshletLists();
        if (MeshletLists.Count == 0)
            return (0, 0);

        if (_commandRegions.Length < commands)
            _commandRegions = new uint[commands * 2];
        Array.Clear(_commandRegions, 0, commands);
        int runs = 0, entries = 0;
        foreach (DrawList list in MeshletLists)
            PlanMeshletList(list, commands, instanceEnd, ref runs, ref entries);

        int words = MeshletStateHeader + MeshletCalls.Count * 2;
        if (_meshletState.Length < words)
            _meshletState = new uint[words * 2];
        Array.Clear(_meshletState, 0, words);
        (_meshletState[1], _meshletState[2], _meshletState[3]) = (1, 1, (uint)entries);
        return (runs, entries);
    }

    private void PlanMeshletList(DrawList list, int commands, uint instanceEnd, ref int runs, ref int entries)
    {
        GpuSegment segment = list.Gpu!;
        int listBase = CommandBases[Lists.IndexOf(list)], segmentEnd = segment.FirstCommand + segment.CommandCount;
        for (int c = 0; c < list.Calls.Count; c++)
        {
            DrawCall call = list.Calls[c];
            if (call.FirstCommand < segment.FirstCommand || call.FirstCommand >= segmentEnd || !_frame.DrawPrograms.KeepsVertices(call.Program))
                continue;
            int room = 0;
            for (int i = call.FirstCommand; i < call.FirstCommand + call.CommandCount; i++)
            {
                uint next = i + 1 < segmentEnd ? list.Records[i + 1].FirstInstance : segment.Words;
                room += (int)(next - list.Records[i].FirstInstance);
            }
            if (room == 0)
                continue;
            for (int i = call.FirstCommand; i < call.FirstCommand + call.CommandCount; i++)
                _commandRegions[listBase + i] = (uint)MeshletCalls.Count + 1;

            int region = MeshletCalls.Count;
            if (_meshletRegions.Length < (region + 1) * 8)
                Array.Resize(ref _meshletRegions, Math.Max(64, (region + 1) * 16));
            int at = region * 8;
            (_meshletRegions[at], _meshletRegions[at + 1]) = ((uint)(commands + runs), (uint)(room * MeshletRuns));
            (_meshletRegions[at + 2], _meshletRegions[at + 3], _meshletRegions[at + 4]) = ((uint)(commands + entries), (uint)room, instanceEnd + (uint)entries);
            MeshletCalls.Add((list, c, commands + runs, room * MeshletRuns));
            runs += room * MeshletRuns;
            entries += room;
        }
    }

    // The view as the GPU cull reads it, see Graphite/Internal/Cull.glsl
    private void PrepareCull(Uploader uploader)
    {
        GpuCulls = false;
        Occlusion = null;

        // A freeze holds only over frames the view culls one after another, a gap starts a new one
        if (!CullFrozen || _lastCullFrame != LastFrame - 1)
            _frozen = false;
        _lastCullFrame = LastFrame;

        int lists = 0, maps = 0, dropped = 0;
        GpuSegment? first = null;
        foreach (DrawList list in Lists)
        {
            if (list.Gpu is not { } segment)
                continue;
            if (lists == MaxCullLists)
            {
                dropped++;
                continue;
            }
            first ??= segment;
            lists++;
            maps += segment.MapLength;
        }
        if (dropped > 0)
        {
            _frame.Report(new RendererError("cull.lists", $"View {View.ViewId} draws {lists + dropped} pass lists the GPU culls, more than the {MaxCullLists} it fills, so the last {dropped} draw none of the renderables it culls.",
                RendererErrorSeverity.Warning) { Key = $"cull.lists.{View.ViewId}" });
        }
        if (first == null)
        {
            _occlusionValid = false;
            return;
        }

        GpuCulls = true;
        CullStamp++;
        RenderWorld.RenderSide world = World.World.Render;
        GpuCullView view = first.View;
        Array.Clear(_cullWords);
        Span<float> floats = MemoryMarshal.Cast<uint, float>(_cullWords.AsSpan());
        for (int layer = 0; layer < view.Frustum.Layers; layer++)
        {
            for (int i = 0; i < view.Frustum.PlaneCount(layer); i++)
            {
                Float4 plane = view.Frustum.Plane(layer, i);
                int at = (layer * 6 + i) * 4;
                (floats[at], floats[at + 1], floats[at + 2], floats[at + 3]) = (plane.X, plane.Y, plane.Z, plane.W);
            }
            _cullWords[144 + layer] = (uint)view.Frustum.PlaneCount(layer);
        }
        (Float3 cameraHigh, Float3 cameraLow) = Precise.Split(view.Frustum.Camera);
        (Float3 lodHigh, Float3 lodLow) = Precise.Split(view.Lod.Position);
        (floats[152], floats[153], floats[154]) = (cameraHigh.X, cameraHigh.Y, cameraHigh.Z);
        (floats[156], floats[157], floats[158]) = (cameraLow.X, cameraLow.Y, cameraLow.Z);
        (floats[160], floats[161], floats[162]) = (lodHigh.X, lodHigh.Y, lodHigh.Z);
        (floats[164], floats[165], floats[166]) = (lodLow.X, lodLow.Y, lodLow.Z);
        (floats[168], floats[169], floats[170], floats[171]) = (view.Lod.Scale, view.Lod.Hysteresis, view.Lod.FadeSeconds, (float)view.Lod.Now);
        (_cullWords[172], _cullWords[173], _cullWords[174], _cullWords[175]) = ((uint)view.Lod.Offset, (uint)view.Lod.Forced, (uint)view.Lod.Finest, view.Lod.Orthographic ? 1u : 0);
        (_cullWords[176], _cullWords[177], _cullWords[178], _cullWords[179]) = (view.CullingMask, (uint)view.Hidden, (uint)view.Filter, (uint)view.Frustum.Layers);
        uint objects = Math.Min((uint)world.Capacity, world.CullObjects.Count);
        bool keeps = view.Lod.State != null;
        (_cullWords[180], _cullWords[181], _cullWords[182], _cullWords[183]) = (objects, (uint)lists, CullStamp, keeps ? 1u : 0);
        Float4x4 projection = Desc.Layers[0].Projection;
        (floats[OcclusionWords + 24], floats[OcclusionWords + 25], floats[OcclusionWords + 26], floats[OcclusionWords + 27]) =
            (view.Lod.MinSize, MathF.Abs(projection.C1.Y), projection.C2.W == 0 ? 1f : 0f, view.Lod.TexelScale);
        if (view.Receivers is { } receivers)
        {
            (floats[OcclusionWords + 28], floats[OcclusionWords + 29], floats[OcclusionWords + 30], floats[OcclusionWords + 31]) = (receivers.Center.X, receivers.Center.Y, receivers.Center.Z, receivers.Radius);
            (floats[OcclusionWords + 32], floats[OcclusionWords + 33], floats[OcclusionWords + 34]) = (receivers.Direction.X, receivers.Direction.Y, receivers.Direction.Z);
            _cullWords[OcclusionWords + 35] = (uint)receivers.PlaneCount;
            for (int i = 0; i < receivers.PlaneCount; i++)
            {
                Float4 plane = receivers.Planes[i];
                int at = OcclusionWords + 36 + i * 4;
                (floats[at], floats[at + 1], floats[at + 2], floats[at + 3]) = (plane.X, plane.Y, plane.Z, plane.W);
            }
        }
        CullObjects = objects;

        if (CullFrozen && _frozen)
            _frozenWords.CopyTo(_cullWords, 0);
        else if (CullFrozen)
            Array.Copy(_cullWords, _frozenWords, FrozenWords);
        _frozen = CullFrozen;

        if (_maps.Length < Math.Max(maps, 1))
            _maps = new uint[Math.Max(maps, Math.Max(_maps.Length * 2, 64))];
        int slot = 0, mapBase = 0;
        for (int l = 0; l < Lists.Count; l++)
        {
            if (Lists[l].Gpu is not { } segment || slot == MaxCullLists)
                continue;
            int at = 184 + slot * 8;
            uint role = !Occludes ? 0u : Lists[l] == PrepassLate || Lists[l] == GBufferLate ? 2u : Lists[l] == Prepass ? OccludesInGBuffer ? 3u : 1u
                : OccludesInGBuffer && Lists[l] == FindList(PassType.GBuffer) ? 1u : 0u;
            (_cullWords[at], _cullWords[at + 1], _cullWords[at + 2]) = ((uint)segment.Pass, (uint)(CommandBases[l] + segment.FirstCommand), role);
            _cullWords[at + 3] = MeshletCalls.Count > 0 && MeshletLists.Contains(Lists[l]) ? 1u : 0;
            (_cullWords[at + 4], _cullWords[at + 5], _cullWords[at + 6]) = ((uint)mapBase, segment.Fades ? 1u : 0, segment.Fades ? (uint)(segment.MapLength / 2) : 0);
            Array.Copy(segment.Map, 0, _maps, mapBase, segment.MapLength);
            mapBase += segment.MapLength;
            slot++;
        }

        CullState = keeps ? _cullState.Resolve(_device, _frame.Store, System.Numerics.BitOperations.RoundUpToPowerOf2(Math.Max(objects, 64)) * 16) : null;
        DeviceBuffer? before = _occlusion.Buffer;
        Occlusion = Occludes ? _occlusion.Resolve(_device, _frame.Store, System.Numerics.BitOperations.RoundUpToPowerOf2(Math.Max(objects, 64)) * 4) : null;

        // What the occlusion words say holds only after a late cull filled them, and not in a buffer just made or grown
        if (!Occludes || Occlusion != before)
            _occlusionValid = false;
        bool trusted = _occlusionValid;
        if (Occludes && !CullFrozen)
            _occlusionValid = true;

        if (Occludes)
        {
            // Whether it is on and how a frozen cull reads the words, the pyramid's levels, the screen, and this frame's view projection without jitter
            ViewBlock block = Blocks[0];
            uint frozen = !CullFrozen ? 0u : trusted ? 1u : 2u;
            (_cullWords[OcclusionWords], _cullWords[OcclusionWords + 1], _cullWords[OcclusionWords + 3]) = (1u, OcclusionLevels, frozen);
            (floats[OcclusionWords + 4], floats[OcclusionWords + 5], floats[OcclusionWords + 6], floats[OcclusionWords + 7]) = (block.Screen.X, block.Screen.Y, block.Screen.Z, block.Screen.W);
            Float4x4 viewProjection = Previous[0].ViewProjection;
            MemoryMarshal.Cast<Float4x4, float>(new Span<Float4x4>(ref viewProjection)).CopyTo(floats[(OcclusionWords + 8)..]);
        }
        CullView.Write<uint>(uploader, _cullWords);
        CullMaps.Write<uint>(uploader, _maps.AsSpan(0, Math.Max(maps, 1)));
    }

    public void Dispose()
    {
        _sceneColorView?.Dispose();
        SceneColor?.Dispose();
        _sceneDepthView?.Dispose();
        SceneDepth?.Dispose();
        _backDepthView.View?.Dispose();
        FogLight?.Dispose();
        FogLightHistory?.Dispose();
        FogVolume?.Dispose();
        BackDepth?.Dispose();
        foreach (object state in States.Values)
            (state as IDisposable)?.Dispose();
        ViewTable.Dispose();
        Shadows.Dispose();
        foreach (GpuArray array in new[] { Instances, Records, Commands, ViewBlocks, SpatialRoots, Cascades, CullView, CullMaps, BinSpheres, MeshletWork, MeshletRegions, CommandRegions, MeshletState })
            array.Release();
        _cullState.Release(_frame.Store);
        _occlusion.Release(_frame.Store);
        _spatialBins.Release(_frame.Store);
        foreach (SpatialView? view in Spatial)
            view?.Release();
        _visibilityView.View?.Dispose();
        _irradianceView.View?.Dispose();
        ScreenVisibility?.Dispose();
        ScreenIrradiance?.Dispose();
        MeasuredExposure?.Dispose();
        ExposureState?.Dispose();
    }
}
