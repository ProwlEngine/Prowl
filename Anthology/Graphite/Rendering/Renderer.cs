using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

public enum RenderThreading
{
    /// <summary>The renderer's own thread prepares and records frames while the host builds the next one.</summary>
    RenderThread,

    /// <summary>Every step runs on the thread calling SubmitFrame, for tests, tools and single threaded hosts.</summary>
    Inline,
}

/// <summary>How much of a colour target's range and precision its format keeps.</summary>
public enum ColorPrecision : byte
{
    /// <summary>R11G11B10 float: half the memory of full, no alpha, a little less precise.</summary>
    Compact,

    /// <summary>RGBA16 float.</summary>
    Full,
}

/// <summary>How many bits a depth target keeps.</summary>
public enum DepthPrecision : byte
{
    /// <summary>16 bit unsigned normalized: half the memory.</summary>
    Depth16,

    /// <summary>32 bit float.</summary>
    Depth32,
}

public sealed class RendererOptions
{
    public RenderThreading Threading = RenderThreading.RenderThread;

    /// <summary>Bytes of queued resource uploads applied per frame.</summary>
    public long UploadBudgetPerFrame = 64 << 20;

    /// <summary>The hardware slope offset every shadow caster draws with.</summary>
    public float ShadowSlopeBias = 1.5f;

    /// <summary>The hardware constant offset every shadow caster draws with, in depth steps.</summary>
    public float ShadowConstantBias = 2;

    /// <summary>The depth precision of shadow maps, see <see cref="Renderer.ShadowPrecision"/>.</summary>
    public DepthPrecision ShadowPrecision = DepthPrecision.Depth16;

    /// <summary>The precision of HDR colour where no alpha is kept, see <see cref="Renderer.ColorPrecision"/>.</summary>
    public ColorPrecision ColorPrecision = ColorPrecision.Compact;

    /// <summary>Words of vertex data per geometry page.</summary>
    public uint PageVertexWords = GeometryPool.DefaultPageVertexWords;

    /// <summary>Indices per geometry page.</summary>
    public uint PageIndices = GeometryPool.DefaultPageIndices;

    /// <summary>
    /// Culls renderables and picks their levels of detail on the GPU, sparing the CPU a pass over every visible one. The
    /// CPU still culls deforming renderables, ones with transparent submeshes, and providers' items.
    /// </summary>
    public bool GpuCulling = true;

    /// <summary>
    /// Whether camera views that cull on the GPU also cull what is hidden behind what was in view last frame. Needs
    /// <see cref="GpuCulling"/>, and a view that draws its prepass, see <see cref="Renderer.OcclusionCulling"/>.
    /// </summary>
    public bool OcclusionCulling = true;

    /// <summary>
    /// Whether views that cull on the GPU also cull the meshlets of their prepass, drawing only the runs of a chunk's
    /// triangles in view. Needs <see cref="GpuCulling"/> and a device with draw indirect count.
    /// </summary>
    public bool Meshlets = true;

    /// <summary>Whether shadow views also cull their casters by meshlet, when <see cref="Meshlets"/> is on.</summary>
    public bool ShadowMeshlets = true;

    /// <summary>
    /// When shader variants compile. Sync with Inline threading never draws a stand in, for golden images and tests.
    /// Players shipping only baked shaders pass a <see cref="BakedVariants"/> without a compiler as the compiler and use BakedOnly.
    /// </summary>
    public CompilePolicy Compile = CompilePolicy.Async;

    /// <summary>The precision of reflection probe and sky probe cubes, see <see cref="Renderer.ReflectionPrecision"/>.</summary>
    public ColorPrecision ReflectionPrecision = ColorPrecision.Full;

    /// <summary>GGX samples per prefiltered texel of every mip but the sharpest.</summary>
    public int PrefilterSamples = 64;

    /// <summary>Edge length of the smallest prefiltered mip, rougher reflections turn blocky below it.</summary>
    public uint SmallestProbeMip = 4;

    /// <summary>
    /// Texels of reflection probe captures drawn per world per frame: each face's texels, plus every prefiltered mip's when
    /// a probe filters. The default fits one 128 probe with its filter. The first capture of a frame always runs.
    /// </summary>
    public long ProbeTexelsPerFrame = 256 * 1024;
}

/// <summary>
/// The skies Graphite ships, loaded the first time they are asked for: the procedural sky lit by the world's sun
/// (_SunSize, _SunGlow, intensity, _Tint, _GroundColor), a two colour gradient (_TopColor, _BottomColor, _Exponent, intensity), a
/// cube texture (_Cubemap), an equirectangular panorama (_Panorama), both with _Tint, intensity and _Rotation in degrees,
/// and a cube from six images (_CubeRight, _CubeLeft, _CubeTop, _CubeBottom, _CubeFront, _CubeBack, _Tint, intensity).
/// Each is a Surface "Sky" shader, see Graphite/Standard/Sky.shader.
/// </summary>
public sealed class BuiltInSkies(Renderer renderer)
{
    private Shader? _procedural, _gradient, _cubemap, _panorama, _sixSided;

    public Shader Procedural => _procedural ??= Load("Procedural");
    public Shader Gradient => _gradient ??= Load("Gradient");
    public Shader Cubemap => _cubemap ??= Load("Cubemap");
    public Shader Panorama => _panorama ??= Load("Panorama");
    public Shader SixSided => _sixSided ??= Load("SixSided");

    private Shader Load(string name) => renderer.LoadShader(ShaderParser.Parse(ShaderLibrary.Get($"{ShaderLibrary.Prefix}Skies/{name}.shader")!));
}

/// <summary>
/// The standard surface shaders Graphite ships, loaded the first time they are asked for: Lit, OpenPBR Surface with a
/// map for every texturable input, and Unlit. Both take <see cref="SurfaceSettings"/>.
/// </summary>
public sealed class BuiltInStandard(Renderer renderer)
{
    private Shader? _lit, _unlit, _impostor, _clearCoat, _cloth, _subsurface, _thinSubsurface, _anisotropic, _hair, _eye;

    public Shader Lit => _lit ??= Load("Lit");
    public Shader Unlit => _unlit ??= Load("Unlit");

    /// <summary>Lit under a clear coat.</summary>
    public Shader ClearCoat => _clearCoat ??= Model("ClearCoat");

    /// <summary>Lit under fuzz.</summary>
    public Shader Cloth => _cloth ??= Model("Cloth");

    /// <summary>Lit over subsurface scattering in the bulk.</summary>
    public Shader Subsurface => _subsurface ??= Model("Subsurface");

    /// <summary>Lit as a thin walled sheet light passes through, lit as it is drawn in every view.</summary>
    public Shader ThinSubsurface => _thinSubsurface ??= Model("ThinSubsurface");

    /// <summary>Hair strands and cards, lit along the strand.</summary>
    public Shader Hair => _hair ??= Model("Hair");

    /// <summary>An eyeball: a cornea's highlight over an iris with a normal of its own.</summary>
    public Shader Eye => _eye ??= Model("Eye");

    /// <summary>Lit with its highlight stretched along the tangent, lit as it is drawn in every view.</summary>
    public Shader Anisotropic => _anisotropic ??= Model("Anisotropic");

    private Shader Model(string name) => renderer.LoadShader(ShaderParser.Parse($"Shader \"Graphite/{name}\"\n{{\n    Surface \"{name}\"\n    {{\n    }}\n}}\n"));

    /// <summary>The card an <see cref="ImpostorAsset"/> draws with.</summary>
    public Shader Impostor => _impostor ??= Load("Impostor");

    private Shader Load(string name) => renderer.LoadShader(ShaderParser.Parse(ShaderLibrary.Get($"{ShaderLibrary.Prefix}Standard/{name}.shader")!));
}

/// <summary>A problem the renderer reports once, raised on the host thread at SubmitFrame.</summary>
public enum RendererErrorSeverity : byte
{
    /// <summary>Something draws differently than asked: a capacity reached, a value adjusted.</summary>
    Warning,

    /// <summary>Something does not draw: a shader that failed, a frame that failed, a missing resource.</summary>
    Error,
}

/// <summary>
/// A problem the renderer reports once per <see cref="Code"/>, raised on the host thread at SubmitFrame. The code is
/// stable for filtering, the message is for people.
/// </summary>
public readonly record struct RendererError(string Code, string Message, RendererErrorSeverity Severity = RendererErrorSeverity.Error, object? Source = null)
{
    /// <summary>What the error is reported once per, the code when null.</summary>
    internal string? Key { get; init; }

    public bool Equals(RendererError other) => Code == other.Code && Message == other.Message && Severity == other.Severity && Equals(Source, other.Source);

    public override int GetHashCode() => HashCode.Combine(Code, Message, Severity, Source);
}

public struct FrameTime
{
    /// <summary>The scene's clock and its step, which stop while the host pauses.</summary>
    public double Time;
    public float DeltaTime;
    public ulong FrameIndex;

    /// <summary>
    /// Wall clock seconds since the last frame, which keep running while the scene's time is paused, for easing that
    /// follows the camera rather than the scene: exposure adaptation and focus. 0 falls back to <see cref="DeltaTime"/>.
    /// </summary>
    public float UnscaledDeltaTime;

    public readonly float RealDeltaTime => UnscaledDeltaTime > 0 ? UnscaledDeltaTime : DeltaTime;
}

public struct FrameDesc
{
    public ReadOnlyMemory<RenderView> Views;
    public FrameTime Time;

    /// <summary>Runs on the render thread before the frame is prepared, for host work its submission has to follow.</summary>
    public Action? Started;

    /// <summary>Profilers the frame's execution reports its passes to, such as GPU timers.</summary>
    public IProfiler[]? Profilers;

    /// <summary>
    /// Runs on the render thread once the frame's command buffers are on the graphics queue, with false when the frame
    /// failed. Always follows <see cref="Started"/>.
    /// </summary>
    public Action<bool>? Submitted;
}

/// <summary>A texture region read back to the host: tightly packed rows of its format, or why it could not be read.</summary>
public readonly record struct TextureReadback(byte[] Data, uint Width, uint Height, uint Depth, PixelFormat Format, string? Error = null)
{
    public bool Failed => Error != null;
}

/// <summary>A buffer range read back to the host, or why it could not be read.</summary>
public readonly record struct BufferReadback(byte[] Data, string? Error = null)
{
    public bool Failed => Error != null;
}

/// <summary>
/// Graphite's high level renderer. The host mutates worlds, materials and globals on its thread and calls
/// <see cref="SubmitFrame"/>, which extracts what changed and hands the frame to the render thread. Resources are
/// created from any thread and become resident on a later frame.
/// </summary>
public sealed class Renderer : IDisposable
{
    private readonly RendererOptions _options;
    private readonly IShaderCompiler? _compiler;
    private readonly Uploader _uploader;
    private readonly GeometryPool _geometry;
    private readonly MaterialSystem _materials;
    private readonly GlobalRegistry _globals;
    private readonly DrawPrograms _programs = new();

    // Keeps the depth caster's material table, which every material casting through it draws with
    private readonly Material _depthCasterMaterial;
    private readonly FramePipeline _frame;

    /// <summary>The frame pipeline, for tests.</summary>
    internal FramePipeline Frame => _frame;

    /// <summary>A world's local light shadows, for tests.</summary>
    internal WorldShadows? ShadowsOf(RenderWorld world) => _worlds[world].Shadows;
    private readonly Dictionary<RenderWorld, WorldFrame> _worlds = [];
    private readonly List<RenderWorld> _removedWorlds = [];

    private readonly ConcurrentQueue<RendererError> _errors = new();
    private readonly ConcurrentDictionary<string, bool> _reported = new(StringComparer.Ordinal);

    private readonly List<Material> _changedMaterials = [];
    private readonly List<Material> _shadowMaterials = [];
    private readonly List<GpuMesh> _changedMeshes = [];
    private readonly RenderStore _store;
    private ViewDesc[] _views = [];
    private FrameTime _time;
    private int _viewCount;
    private ulong _lastDispatched;

    private readonly Thread? _thread;
    private readonly SemaphoreSlim _frameQueued = new(0, 1);
    private readonly SemaphoreSlim _frameDone = new(1, 1);
    private volatile bool _stopping;
    private bool _disposed;

    /// <summary>Frame features that are not per world, with the built in Deform and Readback. Host thread.</summary>
    public ExtensionSet<FrameFeature> FrameFeatures { get; } = [with(null)];

    public Renderer(GraphicsDevice device, IShaderCompiler? compiler, RendererOptions? options = null)
    {
        Device = device;
        _compiler = compiler;
        _options = options ?? new RendererOptions();
        if (Unsupported(device) is { } unsupported)
            throw new NotSupportedException($"The renderer cannot run on '{device.DeviceName}': {unsupported}.");
        if (_options.PrefilterSamples < 1)
            throw new ArgumentException($"PrefilterSamples is {_options.PrefilterSamples}, it must be at least 1.", nameof(options));
        if (_options.SmallestProbeMip is < 1 or > 2048 || !uint.IsPow2(_options.SmallestProbeMip))
            throw new ArgumentException($"SmallestProbeMip is {_options.SmallestProbeMip}, it must be a power of two from 1 to 2048.", nameof(options));
        InternalShaders.Register();
        _fallbackShader = new Shader(ShaderParser.Parse(ShaderLibrary.Get($"{ShaderLibrary.Prefix}Fallback.shader")!), _compiler);
        if (_options.Compile == CompilePolicy.Async)
            CompileFallback(CompilePolicy.Async);

        _uploader = new Uploader(device, InternalShaders.Compute(device, compiler, "Internal/Scatter.glsl", _options.Compile));
        Resources = new RendererResources(device, compiler, _options.Compile, Report);
        if (!Resources.SupportsGBuffer)
            Report(new RendererError("device.gbuffer", $"A GBuffer has {GBufferFeature.TargetCount} targets and '{device.DeviceName}' draws to {device.Limits.MaxColorAttachments}, so deferred views draw forward.", RendererErrorSeverity.Warning));
        Textures = Resources.Textures;
        Textures.Reporter = Report;
        _store = new RenderStore();
        _geometry = new GeometryPool(device, _store, _options.PageVertexWords, _options.PageIndices);
        _materials = new MaterialSystem(device, _store, Textures) { Reporter = Report };
        _globals = new GlobalRegistry(device, _store, Textures) { Reporter = Report };
        _programs.Reporter = Report;
        _uploadBudget = _options.UploadBudgetPerFrame;
        _frame = new FramePipeline(device, _store, compiler, _uploader, _geometry, _materials, _globals, _programs, Resources, this, Report, _options.Compile) { OcclusionCulling = _options.OcclusionCulling, Meshlets = _options.Meshlets, ShadowMeshlets = _options.ShadowMeshlets };
        ColorPrecision = _options.ColorPrecision;
        ShadowPrecision = _options.ShadowPrecision;
        ReflectionPrecision = _options.ReflectionPrecision;
        ApplyPrecision();
        FrameFeatures.Add(new DeformFeature());
        FrameFeatures.Add(new ReadbackFeature());
        _frame.Programs.ShadowBias = (_options.ShadowConstantBias, _options.ShadowSlopeBias);
        _frame.ChangedMaterials = _shadowMaterials;
        Skies = new BuiltInSkies(this);
        Standard = new BuiltInStandard(this);
        _programs.DepthCaster = LoadShader(ShaderParser.Parse(ShaderLibrary.Get($"{ShaderLibrary.Prefix}DepthCaster.shader")!));
        _depthCasterMaterial = CreateMaterial(_programs.DepthCaster);
        CompileFallback(CompilePolicy.Sync);

        if (_options.Threading == RenderThreading.RenderThread)
        {
            _thread = new Thread(RenderLoop) { Name = "Graphite Render", IsBackground = true };
            // Without the caller's execution context, so the thread does not keep the caller's AsyncLocal values alive.
            _thread.UnsafeStart();
        }
    }

    private static string? Unsupported(GraphicsDevice device)
        => Unsupported(device.Features.DrawIndirectBaseInstance, device.Features.DescriptorIndexing, device.Limits);

    /// <summary>Why the renderer cannot run on a device with these features and limits, or null when it can.</summary>
    internal static string? Unsupported(bool drawIndirectBaseInstance, bool descriptorIndexing, GraphicsDeviceLimits limits)
    {
        if (!drawIndirectBaseInstance)
            return "indirect draws need a first instance, which carries each draw's record";
        if (!descriptorIndexing)
            return "the bindless tables need descriptor indexing";

        uint varyings = (GraphiteBindings.MaterialSlotLocation + 1) * 4;
        if (limits.MaxVertexOutputComponents < varyings || limits.MaxFragmentInputComponents < varyings)
            return $"material varyings reach location {GraphiteBindings.MaterialSlotLocation}, which needs {varyings} vertex output and fragment input components, the device has {limits.MaxVertexOutputComponents} and {limits.MaxFragmentInputComponents}";

        const ShaderStages Graphics = ShaderStages.Vertex | ShaderStages.Fragment;
        ResourceLayoutDescription pass = new(GraphiteBindings.PassSet,
            new ResourceLayoutElementDescription(GraphiteBindings.MaterialsName, ResourceKind.StructuredBufferReadOnly, Graphics, GraphiteBindings.Materials),
            new ResourceLayoutElementDescription(GraphiteBindings.InstancesName, ResourceKind.StructuredBufferReadOnly, Graphics, GraphiteBindings.Instances),
            new ResourceLayoutElementDescription(GraphiteBindings.DrawRecordsName, ResourceKind.StructuredBufferReadOnly, Graphics, GraphiteBindings.DrawRecords),
            new ResourceLayoutElementDescription(GraphiteBindings.VerticesName, ResourceKind.StructuredBufferReadOnly, Graphics, GraphiteBindings.Vertices));
        return limits.Exceeded([ProgramCache.FrameLayout, ProgramCache.ViewLayout, pass]) is { } exceeded
            ? $"a material program exceeds the descriptor limits, {exceeded}"
            : null;
    }

    public GraphicsDevice Device { get; }

    internal IShaderCompiler? Compiler => _compiler;

    public RendererTextures Textures { get; }

    /// <summary>The GPU resources the frames, views and effects share.</summary>
    internal RendererResources Resources { get; }

    private SharedResources? _shared;

    /// <summary>The samplers, noise and formats features share.</summary>
    public SharedResources Shared => _shared ??= new SharedResources(Resources);

    /// <summary>The shading models deferred views light their GBuffer by, which a host may add to.</summary>
    public ShadingModels ShadingModels => Resources.ShadingModels;

    /// <summary>
    /// Loads a ShadingModel document: a surface model built on another, such as Lit, that shaders name in a Surface
    /// block, lit the same in forward and deferred views. Returns the model, null for a forward only one. Host thread.
    /// </summary>
    public ShadingModel? LoadShadingModel(string source) => ShadingModels.Load(ShaderParser.ParseShadingModel(source));

    /// <summary>Values and keywords every shader can read, overridden per world.</summary>
    public GlobalProperties Globals => _globals.Renderer;

    /// <summary>Raised on the host thread at SubmitFrame, once per distinct problem.</summary>
    public event Action<RendererError>? Error;

    /// <summary>A new world. Host thread.</summary>
    public RenderWorld CreateWorld()
    {
        _frameDone.Wait();
        try
        {
            RenderWorld world = new(Device, _store, this, Textures, new ReflectionSettings(ReflectionFormat(), _options.PrefilterSamples, _options.SmallestProbeMip, _options.ProbeTexelsPerFrame));
            (GlobalProperties globals, int region) = _globals.AddWorld();
            world.Globals = globals;
            _worlds[world] = new WorldFrame(world, new BucketSet(world.Render, _programs, _options.GpuCulling), region, _programs);
            return world;
        }
        finally
        {
            _frameDone.Release();
        }
    }

    internal void RemoveWorld(RenderWorld world) => _removedWorlds.Add(world);

    /// <summary>
    /// Bytes of mesh data uploaded a frame before the rest waits for the next, at least one mesh always. Starts at
    /// <see cref="RendererOptions.UploadBudgetPerFrame"/>. Host thread.
    /// </summary>
    public long UploadBudgetPerFrame
    {
        get => Volatile.Read(ref _uploadBudget);
        set => Volatile.Write(ref _uploadBudget, value);
    }

    private long _uploadBudget;

    /// <summary>A new view of a world, drawn in the frames it is submitted in until disposed. Host thread.</summary>
    public RenderView CreateView(RenderWorld world, string? name = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(world);
        return new RenderView(this, _nextViewId++, world, name);
    }

    internal void ReleaseView(RenderView view)
    {
        lock (_releasedViews)
            _releasedViews.Add(view.Id);
    }

    private int _nextViewId;
    private readonly List<int> _releasedViews = [];
    private readonly List<int> _frameReleased = [];

    /// <summary>Creates a mesh. Any thread, resident on a later frame.</summary>
    public GpuMesh CreateMesh(MeshData data) => _geometry.Create(data);

    /// <summary>
    /// The signed distance field of each source, generated together on the GPU straight into their textures, null where
    /// a source has no triangle with an area. With <paramref name="readBack"/> each one's <see cref="GpuSdf.Volume"/>
    /// also holds its values, to save them. <see cref="SdfGenerator.Generate"/> builds the same field without a device.
    /// Any thread, blocks until done.
    /// </summary>
    public GpuSdf?[] GenerateSdfs(IReadOnlyList<SdfSource> sources, IReadOnlyList<SdfOptions> options, bool readBack = false)
        => GetShared(renderer => new SdfCompute(renderer)).Generate(sources, options, readBack);

    /// <summary>Puts a signed distance field on the GPU as a 3D texture. Any thread.</summary>
    public GpuSdf CreateSdf(SdfVolume volume)
    {
        Texture texture = SdfCompute.CreateTexture(Device, volume.Resolution);
        Device.UpdateTexture<short>(texture, volume.Values);
        Texture? subMeshes = null;
        if (volume.SubMeshes.Length > 0)
        {
            subMeshes = SdfCompute.CreateTexture(Device, volume.Resolution, PixelFormat.R8_UNorm);
            Device.UpdateTexture<byte>(subMeshes, volume.SubMeshes);
        }
        return new GpuSdf(texture, subMeshes, volume);
    }

    /// <summary>Creates a material. Any thread, setters are host thread only.</summary>
    public Material CreateMaterial(Shader shader) => _materials.Create(shader);

    /// <summary>The built in skies, each a shader for a material to set as <see cref="EnvironmentDesc.Sky"/>.</summary>
    public BuiltInSkies Skies { get; }

    public BuiltInStandard Standard { get; }

    /// <summary>A prefiltered cube from a bake, to show through <see cref="ReflectionProbeDesc.Cubemap"/>. The caller owns it. Any thread.</summary>
    public Texture CreateReflectionCubemap(BakedReflectionProbe baked)
    {
        ArgumentNullException.ThrowIfNull(baked);
        if (baked.Size <= 0 || baked.Mips <= 0 || baked.Faces.Length < 6 * baked.Mips)
            throw new ArgumentException("A baked reflection probe needs a size, mips and every face of every mip.", nameof(baked));

        uint texel = baked.Format.GetSizeInBytes();
        Texture cube = Device.ResourceFactory.CreateTexture(TextureDescription.CreateCube((uint)baked.Size, (uint)baked.Mips, 1, baked.Format, TextureUsage.Sampled));
        cube.Name = "Baked reflection probe";
        for (int face = 0; face < 6; face++)
        {
            for (int mip = 0; mip < baked.Mips; mip++)
            {
                uint size = (uint)Math.Max(baked.Size >> mip, 1);
                byte[] data = baked.Faces[face * baked.Mips + mip];
                if (data.Length != size * size * texel)
                {
                    cube.Dispose();
                    throw new ArgumentException($"Face {face} mip {mip} holds {data.Length} bytes, {size * size * texel} expected.", nameof(baked));
                }
                Device.UpdateTexture<byte>(cube, data, new TextureRegion(0, 0, 0, size, size, 1, (uint)mip, (uint)face));
            }
        }
        return cube;
    }

    /// <summary>
    /// A shader for materials, loaded through the renderer's compiler. A shader naming no Fallback, or "Graphite/Fallback",
    /// draws flat grey in its place while it compiles. Any thread.
    /// </summary>
    public Shader LoadShader(ShaderDefinition definition)
    {
        Shader shader = new(definition, _compiler, Resources.ShadingModels);
        if (string.IsNullOrEmpty(shader.Definition.Fallback) || shader.Definition.Fallback == FallbackShaderName)
            shader.Fallback = _fallbackShader;
        return shader;
    }

    public const string FallbackShaderName = "Graphite/Fallback";
    private readonly Shader _fallbackShader;

    // The grey stand in compiles before the first frame, so every frame has something to draw
    private void CompileFallback(CompilePolicy policy)
    {
        if (_compiler == null || _options.Compile == CompilePolicy.BakedOnly)
            return;
        foreach (ShaderPass pass in _fallbackShader.Definition.Passes ?? [])
            pass.Variants(_compiler, Device.BackendType).Request(0, policy, CompilePriority.Fallback, out _, out _);
    }

    /// <summary>
    /// Starts compiling the variants a material draws with at background priority, so they are ready before it first
    /// draws. Global axes take their value from the keywords, else their first value. Host thread.
    /// </summary>
    public void Prewarm(Material material, params ReadOnlySpan<GlobalKeyword> keywords)
    {
        if (_compiler == null || _options.Compile == CompilePolicy.BakedOnly)
            return;
        (Shader shader, Keyword[] combo) = Combo(material, keywords);
        foreach (ShaderPass pass in shader.Definition.Passes ?? [])
        {
            PassVariants variants = pass.Variants(_compiler, Device.BackendType);
            variants.Request(variants.KeyOf(combo), CompilePolicy.Async, CompilePriority.Background, out _, out _);
        }
    }

    /// <summary>Compiles the variant a material draws a pass type with before returning, its global axes at their first value. Host thread.</summary>
    internal void CompileNow(Material material, PassType type)
    {
        if (_compiler == null || _options.Compile == CompilePolicy.BakedOnly)
            return;
        (Shader shader, Keyword[] combo) = Combo(material, []);
        int index = shader.PassIndex(type);
        if (index < 0)
            return;
        PassVariants variants = shader.Definition.Passes![index].Variants(_compiler, Device.BackendType);
        variants.Request(variants.KeyOf(combo), CompilePolicy.Sync, CompilePriority.Visible, out _, out _);
    }

    // A material's variant keywords then every global axis of its shader at the given value, else its first
    private static (Shader Shader, Keyword[] Combo) Combo(Material material, ReadOnlySpan<GlobalKeyword> keywords)
    {
        MaterialDraw draw = material.SnapshotDraw();
        Shader shader = draw.Shader;
        Keyword[] combo = new Keyword[draw.Keywords.Length + shader.GlobalAxes.Count];
        draw.Keywords.CopyTo(combo, 0);
        for (int i = 0; i < shader.GlobalAxes.Count; i++)
        {
            VariantSpace axis = shader.GlobalAxes[i];
            combo[draw.Keywords.Length + i] = new Keyword(axis.Name, ValueIn(keywords, axis.Name) ?? axis.Values[0]);
        }
        return (shader, combo);
    }

    private static string? ValueIn(ReadOnlySpan<GlobalKeyword> keywords, string axis)
    {
        foreach (GlobalKeyword keyword in keywords)
        {
            if (keyword.Axis?.Name == axis)
                return keyword.Value;
        }
        return null;
    }

    /// <summary>
    /// Extracts every change since the last frame and queues the frame. Waits for the render thread to finish the
    /// previous frame's CPU work first, so at most one frame is being prepared while the host builds the next. Host thread.
    /// </summary>
    public void SubmitFrame(in FrameDesc frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ReadOnlySpan<RenderView> views = frame.Views.Span;
        for (int i = 0; i < views.Length; i++)
        {
            RenderView view = views[i];
            ArgumentNullException.ThrowIfNull(view);
            ObjectDisposedException.ThrowIf(view.IsDisposed, view);
            string name = view.Name ?? $"{i}";
            if (view.Target == null)
                throw new ArgumentException($"View {name} has no target.");
            byte layers = view.Camera.LayerCount;
            if (layers < 1 || layers > 6)
                throw new ArgumentException($"View {name} has {layers} layers, a view has 1 to 6.");
            if (Math.Max(view.Target.ViewCount, 1u) != layers)
                throw new ArgumentException($"View {name} has {layers} layers but its target has {Math.Max(view.Target.ViewCount, 1u)} views.");
            if (!(view.RenderScale > 0) || !float.IsFinite(view.RenderScale))
                throw new ArgumentException($"View {name} has a render scale of {view.RenderScale}, it must be above 0.");
            Float4 rect = view.Viewport;
            if (!(rect.X >= 0 && rect.Y >= 0 && rect.Z > 0 && rect.W > 0 && rect.X + rect.Z <= 1.0001f && rect.Y + rect.W <= 1.0001f))
                throw new ArgumentException($"View {name} has the viewport {rect}, which must lie within 0 to 1 with a size above 0.");
            for (int j = 0; j < i; j++)
            {
                if (views[j] == view)
                    throw new ArgumentException($"View {name} is submitted twice in one frame.");
            }
        }

        RaiseErrors();
        _frameDone.Wait();
        bool queued = false;
        try
        {
            ApplyPrecision();
            RaiseBakes();
            RaiseReadbacks();
            RemoveWorlds();

            if (Textures.Sweep(_lastDispatched, Device.LastCompletedExecutionId, _freedTextures))
            {
                HashSet<Texture>? freed = Textures.Overflowed ? null : _freedTextures;
                Textures.Overflowed = false;
                _materials.MarkAllRecords();
                _globals.MarkAllDirty();
                foreach (WorldFrame world in _worlds.Values)
                {
                    world.World.Lighting.RepackDecals(freed);
                    world.World.Lighting.RepackLights(freed);
                    world.World.RepackLightmaps(freed);
                    world.World.Reflections.RepackBaked(freed);
                }
            }

            _changedMaterials.Clear();
            _shadowMaterials.Clear();
            _materials.Extract(_changedMaterials, _shadowMaterials);
            _shadowMaterials.AddRange(_changedMaterials);
            _globals.Extract();
            _geometry.Extract();
            foreach (WorldFrame world in _worlds.Values)
                world.World.Extract();

            if (_views.Length < views.Length)
            {
                _views = new ViewDesc[views.Length];
                _viewFeatures = new RenderFeature[views.Length][];
            }
            for (int v = 0; v < views.Length; v++)
                _views[v] = views[v].Snapshot();
            _viewCount = views.Length;
            _frameReleased.Clear();
            lock (_releasedViews)
            {
                _frameReleased.AddRange(_releasedViews);
                _releasedViews.Clear();
            }
            ExtractFeatures(_views.AsSpan(0, _viewCount));
            _started = frame.Started;
            _submitted = frame.Submitted;
            _profilers = frame.Profilers ?? [];
            _frameReadbacks.Clear();
            while (_readbacks.TryDequeue(out ReadbackRequest? request))
                _frameReadbacks.Add(request);
            _time = frame.Time;

            if (_thread == null)
            {
                RunFrame();
            }
            else
            {
                _frameQueued.Release();
                queued = true;
            }
        }
        finally
        {
            if (!queued)
                _frameDone.Release();
        }
        RaiseErrors();
    }

    private RenderFeature[][] _viewFeatures = [];

    /// <summary>The slots of host spatial sets by name, the same in every world.</summary>
    internal SpatialSlots SpatialSlots { get; } = new();
    private Action? _started;
    private Action<bool>? _submitted;
    private IProfiler[] _profilers = [];
    private readonly ConcurrentQueue<ReadbackRequest> _readbacks = new();
    private readonly List<ReadbackRequest> _frameReadbacks = [];
    private readonly List<ReadbackRequest> _pendingReadbacks = [];

    /// <summary>
    /// Copies a texture region to the host after this frame's views, calling <paramref name="done"/> on the host thread
    /// at a later SubmitFrame, with an error when it could not be read. The whole mip when no region is given. Compressed
    /// and depth stencil formats cannot be read back. Host thread.
    /// </summary>
    public void Readback(Texture texture, Action<TextureReadback> done, uint mip = 0, uint layer = 0, TextureRegion? region = null)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentNullException.ThrowIfNull(done);
        string format = texture.Format.ToString();
        if (format.StartsWith("BC", StringComparison.Ordinal) || format.StartsWith("ETC", StringComparison.Ordinal) || texture.Format is PixelFormat.D24_UNorm_S8_UInt or PixelFormat.D32_Float_S8_UInt)
            throw new ArgumentException($"A {texture.Format} texture cannot be read back.", nameof(texture));
        uint layers = texture.ArrayLayers * (texture.Type == TextureType.TextureCube ? 6u : 1u);
        TextureRegion r = region ?? new TextureRegion(0, 0, 0, Math.Max(texture.Width >> (int)mip, 1), Math.Max(texture.Height >> (int)mip, 1), Math.Max(texture.Depth >> (int)mip, 1), mip, layer);
        if (r.MipLevel >= texture.MipLevels || r.ArrayLayer >= layers)
            throw new ArgumentOutOfRangeException(nameof(region), $"The texture has {texture.MipLevels} mips and {layers} layers.");
        uint w = Math.Max(texture.Width >> (int)r.MipLevel, 1), h = Math.Max(texture.Height >> (int)r.MipLevel, 1), d = Math.Max(texture.Depth >> (int)r.MipLevel, 1);
        if (r.Width == 0 || r.Height == 0 || r.Depth == 0 || (long)r.X + r.Width > w || (long)r.Y + r.Height > h || (long)r.Z + r.Depth > d)
            throw new ArgumentOutOfRangeException(nameof(region), $"The region does not lie within the {w} by {h} by {d} mip.");
        if ((long)r.Width * r.Height * r.Depth * texture.Format.GetSizeInBytes() > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(region), "The region is too large to read back at once.");
        _readbacks.Enqueue(new ReadbackRequest { Texture = texture, Region = r, TextureDone = done });
    }

    /// <summary>Copies a buffer range to the host after this frame's views, the rest of the buffer when size is 0. Host thread.</summary>
    public void Readback(DeviceBuffer buffer, Action<BufferReadback> done, uint offset = 0, uint size = 0)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(done);
        if (size == 0)
            size = buffer.SizeInBytes - Math.Min(offset, buffer.SizeInBytes);
        if (size == 0 || (long)offset + size > buffer.SizeInBytes)
            throw new ArgumentOutOfRangeException(nameof(size), $"The buffer holds {buffer.SizeInBytes} bytes.");
        _readbacks.Enqueue(new ReadbackRequest { Buffer = buffer, Offset = offset, Size = size, BufferDone = done });
    }

    /// <summary>
    /// The GPU execution of the last frame dispatched, for hosts tracking their own readbacks or staging against it.
    /// Set on the render thread before <see cref="FrameDesc.Submitted"/> runs, so read it there or after SubmitFrame
    /// returns with inline threading.
    /// </summary>
    public ExecutionTask? LastExecution { get; private set; }

    /// <summary>The counts of the last frame recorded. Any thread.</summary>
    public FrameStats LastFrameStats => _frame.LastStats;

    /// <summary>Whether each frame keeps its plan in <see cref="LastFramePlan"/>, for a tool showing why passes did not run.</summary>
    public bool RecordsFramePlan
    {
        get => _frame.RecordsPlan;
        set => _frame.RecordsPlan = value;
    }

    /// <summary>The last frame's plan while <see cref="RecordsFramePlan"/> is on, else null. Any thread.</summary>
    public FramePlan? LastFramePlan => _frame.LastPlan;

    /// <summary>
    /// Whether camera views cull what is hidden: renderables in view last frame draw their depth first, the rest are
    /// tested against it on the GPU and only those in view draw. Applies to mono camera views that cull on the GPU and
    /// draw their prepass, or their GBuffer pass where the prepass leaves surfaces out. Starts at <see cref="RendererOptions.OcclusionCulling"/>.
    /// </summary>
    public bool OcclusionCulling
    {
        get => _frame.OcclusionCulling;
        set => _frame.OcclusionCulling = value;
    }

    /// <summary>
    /// Whether views that cull on the GPU cull their prepass by meshlet, drawing only the runs of a chunk's triangles in
    /// view. Starts at <see cref="RendererOptions.Meshlets"/>.
    /// </summary>
    public bool Meshlets
    {
        get => _frame.Meshlets;
        set => _frame.Meshlets = value;
    }

    /// <summary>
    /// Whether shadow views cull their casters by meshlet too, when <see cref="Meshlets"/> is on. Starts at
    /// <see cref="RendererOptions.ShadowMeshlets"/>.
    /// </summary>
    public bool ShadowMeshlets
    {
        get => _frame.ShadowMeshlets;
        set => _frame.ShadowMeshlets = value;
    }

    /// <summary>
    /// The precision of HDR colour on views that keep no alpha, and of the GBuffer's baked and emission targets. Like the
    /// other precisions it takes effect at the next SubmitFrame: pipelines are built for the new targets as they are
    /// first drawn, and targets kept over frames are made again. Starts at <see cref="RendererOptions.ColorPrecision"/>.
    /// Host thread.
    /// </summary>
    public ColorPrecision ColorPrecision { get; set; }

    /// <summary>The depth precision of shadow pages and cascades, which draw again when it changes. Host thread.</summary>
    public DepthPrecision ShadowPrecision { get; set; }

    /// <summary>The precision of reflection probe and sky probe cubes, which capture again when it changes. Host thread.</summary>
    public ColorPrecision ReflectionPrecision { get; set; }

    // Puts the precisions into effect while the render thread waits
    private void ApplyPrecision()
    {
        Resources.SetOpaqueHdr(ColorPrecision == ColorPrecision.Compact ? PixelFormat.R11_G11_B10_Float : PixelFormat.R16_G16_B16_A16_Float);
        _frame.ShadowFormat = ShadowPrecision == DepthPrecision.Depth32 ? PixelFormat.D32_Float : PixelFormat.D16_UNorm;
        PixelFormat reflection = ReflectionFormat();
        foreach (WorldFrame world in _worlds.Values)
            world.World.Reflections.Format = reflection;
    }

    // Compact where the device draws and samples it, else full
    private PixelFormat ReflectionFormat()
        => ReflectionPrecision == ColorPrecision.Compact && Device.GetPixelFormatSupport(PixelFormat.R11_G11_B10_Float, TextureType.Texture2D, TextureUsage.RenderTarget | TextureUsage.Sampled)
            ? PixelFormat.R11_G11_B10_Float : PixelFormat.R16_G16_B16_A16_Float;

    /// <summary>
    /// Freezes what camera views cull on the GPU: they keep drawing the renderables in view when it was turned on, with
    /// the levels of detail picked then, as their cameras move on, to see from elsewhere what culling leaves out.
    /// Renderables the CPU culls (deforming, transparent and providers' items) are culled as usual.
    /// </summary>
    public bool FreezeCulling
    {
        get => _frame.FreezeCulling;
        set => _frame.FreezeCulling = value;
    }

    /// <summary>Shader variants a draw waits on. Draws needing one use a stand in, or skip, until it is done. Any thread.</summary>
    public int ShaderCompilesPending => _frame.Programs.Compiling;

    /// <summary>Shader variants compiling ahead of use, like debug views. Any thread.</summary>
    public int ShaderCompilesBackground => _frame.Programs.Background;

    // Hands finished and failed readbacks to their callbacks. Host thread, render thread idle.
    private void RaiseReadbacks()
    {
        ulong completed = Device.LastCompletedExecutionId;
        for (int i = 0; i < _pendingReadbacks.Count; i++)
        {
            ReadbackRequest request = _pendingReadbacks[i];
            if (request.Error == null && (request.Execution == 0 || request.Execution > completed))
                continue;
            _pendingReadbacks.RemoveAt(i--);
            byte[] data = [];
            if (request.Staging is { } staging)
            {
                data = Device.Map<byte>(staging).ToArray();
                Device.Unmap(staging);
                staging.Dispose();
            }
            try
            {
                if (request.Texture is { } texture)
                    request.TextureDone!(new TextureReadback(data, request.Region.Width, request.Region.Height, request.Region.Depth, texture.Format, request.Error));
                else
                    request.BufferDone!(new BufferReadback(data, request.Error));
            }
            catch (Exception e)
            {
                Report(new RendererError("readback.callback", $"A readback's callback threw: {e}", RendererErrorSeverity.Error, e));
            }
        }
    }
    private readonly HashSet<Texture> _freedTextures = [];
    private readonly HashSet<RenderFeature> _extracted = [];

    // Snapshots every world's and view's features and copies their settings, each feature once
    private void ExtractFeatures(ReadOnlySpan<ViewDesc> views)
    {
        _extracted.Clear();
        foreach (WorldFrame world in _worlds.Values)
        {
            world.World._featureSnapshot = world.World.Features.Snapshot();
            Extract(world.World._featureSnapshot);
            world.World._frameFeatureSnapshot = world.World.FrameFeatures.Snapshot();
            ExtractFrame(world.World._frameFeatureSnapshot);
        }
        _frame._rendererFeatures = FrameFeatures.Snapshot();
        ExtractFrame(_frame._rendererFeatures);
        for (int i = 0; i < views.Length; i++)
        {
            _viewFeatures[i] = views[i].Features?.Snapshot() ?? [];
            Extract(_viewFeatures[i]);
        }

        static void ExtractFrame(FrameFeature[] features)
        {
            foreach (FrameFeature feature in features)
            {
                if (feature._enabledSnapshot)
                    feature.Extract();
            }
        }

        void Extract(RenderFeature[] features)
        {
            foreach (RenderFeature feature in features)
            {
                if (_extracted.Add(feature) && feature._enabledSnapshot)
                    feature.Extract();
            }
        }
    }

    /// <summary>
    /// A fullscreen program for features. The fragment code follows an include giving it vUV, outColor and
    /// Graphite_SampleSource(uv), which samples the colour the feature reads in mono and layered views alike, unless
    /// source is false. Textures the size of the view are declared GRAPHITE_SCREEN_TEXTURE and read through
    /// Graphite_Sample, arrays on layered views. Blend is one override attachment unless given. Under
    /// <see cref="CompilePolicy.Async"/> it compiles on the compile queue, and a feature drawing it sits out of its views
    /// until it is ready.
    /// </summary>
    /// <remarks>
    /// A lit program may include Graphite/Lighting.glsl and Graphite/Shadows.glsl and read the world's lights, shadows,
    /// probes and bindless textures as forward passes do; its feature declares <see cref="FeatureBuilder.DrawsRenderables"/>.
    /// A program with depth tests and writes the scene's depth through gl_FragDepth, drawn by
    /// <see cref="FeatureContext.FullscreenScene"/>.
    /// </remarks>
    public FullscreenProgram CreateFullscreenProgram(string fragment, string name = "Fullscreen", bool source = true, BlendStateDescription? blend = null, bool lit = false, string defines = "", bool depth = false)
        => FullscreenProgram.Create(Device, _compiler, fragment, name, source, blend, lit, defines: defines, depth: depth, policy: _options.Compile, report: Report);

    /// <summary>
    /// Creates a program making its own geometry from gl_VertexIndex, drawn by features through
    /// <see cref="FeatureContext.DrawProcedural(FullscreenProgram, RenderTexture, uint, PropertySet?, bool)"/>. Its code holds both stages, the vertex one under GRAPHITE_VERTEX, and
    /// reads the view through Graphite/PostView.glsl as fullscreen programs do.
    /// </summary>
    public FullscreenProgram CreateProceduralProgram(string code, string name = "Procedural", BlendStateDescription? blend = null, bool lit = false, bool depth = false)
        => FullscreenProgram.Create(Device, _compiler, code, name, false, blend, lit, procedural: true, depth: depth, policy: _options.Compile, report: Report);

    /// <summary>
    /// Creates a compute program from code holding a Compute block, as the library's compute files do. A lit one binds
    /// the renderer's frame and view tables whole, so it can read Graphite_View and the world's lights and shadows: its
    /// code declares "#pragma resource_set 3" and GRAPHITE_NO_OBJECT, and its feature declares
    /// <see cref="FeatureBuilder.DrawsRenderables"/> and calls <see cref="FeatureContext.BindLighting(int)"/> after setting it.
    /// </summary>
    public ComputeProgram CreateComputeProgram(string code, string name = "Compute", bool lit = false)
    {
        ShaderPass pass = new() { State = new PassState(), Source = code, SourceName = name };
        ComputeDescription description = pass.Variants(_compiler, Device.BackendType).RequireCompute();
        if (lit)
            description.ResourceLayouts = FullscreenProgram.LitLayouts(description.ResourceLayouts ?? []);
        ComputeProgram program = Device.ResourceFactory.CreateComputeProgram(description);
        program.Name = name;
        return program;
    }

    /// <summary>
    /// Compiles code holding a Vertex and a Fragment block into the stages of a graphics program, for a feature drawing
    /// geometry of a layout of its own: it sets the description's vertex layouts and states, then makes the program
    /// from the device.
    /// </summary>
    public ShaderDescription CompileGraphicsProgram(string code, string name = "Graphics")
    {
        ShaderPass pass = new() { State = new PassState(), Source = code, SourceName = name };
        return pass.Variants(_compiler, Device.BackendType).Require();
    }

    internal LazyCompute CreateLazyCompute(string file, bool lit) => InternalShaders.Compute(Device, _compiler, file, _options.Compile, lit);

    private int _frameCount;
    private readonly List<Double3> _cameras = [];
    private readonly List<(Action<BakedReflectionProbe> Done, BakedReflectionProbe Baked)> _bakes = [];

    // Hands finished reflection probe bakes to the host, before this frame's changes are extracted
    private void RaiseBakes()
    {
        _bakes.Clear();
        ulong completed = Device.LastCompletedExecutionId;
        foreach (WorldFrame world in _worlds.Values)
            world.World.Reflections.CollectBakes(completed, _bakes);
        foreach ((Action<BakedReflectionProbe> done, BakedReflectionProbe baked) in _bakes)
            done(baked);
    }

    private void RemoveWorlds()
    {
        foreach (RenderWorld world in _removedWorlds)
        {
            if (_worlds.Remove(world, out WorldFrame? removed))
            {
                _globals.RemoveWorld(removed.GlobalRegion);
                _frame.ForgetWorld(removed);
                removed.World.Transients.Release(_geometry, _lastDispatched);
                removed.World.DisposeRender();
                removed.Dispose();
            }
        }
        _removedWorlds.Clear();
    }

    private SharedPrograms? _sharedPrograms;

    /// <summary>The programs features build from shader library files, made the first time one asks and freed with the renderer.</summary>
    public SharedPrograms SharedPrograms
    {
        get
        {
            lock (this)
                return _sharedPrograms ??= new SharedPrograms(this);
        }
    }

    private readonly Dictionary<Type, object> _sharedObjects = [];

    /// <summary>
    /// What a kind of feature keeps once for the renderer, such as its lookup tables, made the first time it is asked
    /// for and disposed with the renderer where it is disposable.
    /// </summary>
    public T GetShared<T>(Func<Renderer, T> create) where T : class
    {
        lock (_sharedObjects)
        {
            if (!_sharedObjects.TryGetValue(typeof(T), out object? shared))
                _sharedObjects[typeof(T)] = shared = create(this);
            return (T)shared;
        }
    }

    /// <summary>
    /// Waits until the render thread has finished the CPU side of the last submitted frame, then hands readbacks and
    /// probe bakes the GPU has finished to their callbacks. Host thread.
    /// </summary>
    /// <summary>Resizes the device's main swapchain once the render thread and the GPU are done with it. Host thread.</summary>
    public void Resize(uint width, uint height)
    {
        WaitForRenderThread();
        Device.WaitForIdle();
        Device.ResizeMainWindow(width, height);
    }

    public void WaitForRenderThread()
    {
        _frameDone.Wait();
        try
        {
            RaiseBakes();
            RaiseReadbacks();
        }
        finally
        {
            _frameDone.Release();
        }
        RaiseErrors();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _frameDone.Wait();
        if (_thread != null)
        {
            _stopping = true;
            _frameQueued.Release();
            _thread.Join();
        }

        Device.WaitForIdle();
        foreach (WorldFrame world in _worlds.Values)
        {
            world.World.DisposeRender();
            world.Dispose();
        }
        _worlds.Clear();
        _frame.Dispose();
        _sharedPrograms?.Dispose();
        foreach (object shared in _sharedObjects.Values)
            (shared as IDisposable)?.Dispose();
        _sharedObjects.Clear();
        _uploader.Dispose();
        _store.Dispose();
        Resources.Dispose();
        _frameQueued.Dispose();
        _frameDone.Dispose();
    }

    internal void Report(RendererError error)
    {
        if (_reported.TryAdd(error.Key ?? error.Code, true))
            _errors.Enqueue(error);
    }

    private void RaiseErrors()
    {
        while (_errors.TryDequeue(out RendererError error))
            Error?.Invoke(error);
    }

    private void RenderLoop()
    {
        while (true)
        {
            _frameQueued.Wait();
            if (_stopping)
                return;

            try
            {
                RunFrame();
            }
            finally
            {
                _frameDone.Release();
            }
        }
    }

    // Errors never leave the render step, they are reported on the host thread.
    private void RunFrame()
    {
        Action<bool>? submitted = _submitted;
        _submitted = null;
        bool succeeded = false;
        try
        {
            Action? started = _started;
            _started = null;
            started?.Invoke();
            RenderFrame();
            succeeded = true;
        }
        catch (Exception e)
        {
            _uploader.Fence();
            _lastDispatched = Math.Max(_lastDispatched, Device.LastBegunExecutionId);
            foreach (WorldFrame world in _worlds.Values)
                world.World.Reflections.FrameFailed();
            foreach (ReadbackRequest request in _frameReadbacks)
            {
                request.Staging?.Dispose();
                request.Staging = null;
                if (++request.Attempts < 2)
                {
                    _readbacks.Enqueue(request);
                    continue;
                }
                request.Error = "The frames that would have copied it failed.";
                _pendingReadbacks.Add(request);
            }
            _frameReadbacks.Clear();
            Report(new RendererError("frame.failed", $"The frame failed: {e}", RendererErrorSeverity.Error, e) { Key = $"frame.{e.GetType().Name}.{e.Message}" });
        }

        try
        {
            submitted?.Invoke(succeeded);
        }
        catch (Exception e)
        {
            Report(new RendererError("frame.submitted", $"A frame's Submitted callback threw: {e}", RendererErrorSeverity.Error, e) { Key = $"frame.submitted.{e.GetType().Name}.{e.Message}" });
        }
    }

    // Render thread: apply resource changes, flush the tables, cull and compact, dispatch.
    private void RenderFrame()
    {
        ulong completed = Device.LastCompletedExecutionId;
        _geometry.Reclaim(completed);
        _materials.Reclaim(completed);
        _globals.Reclaim(completed);

        _changedMeshes.Clear();
        _geometry.Apply(_uploader, _lastDispatched, UploadBudgetPerFrame, _changedMeshes);
        foreach (WorldFrame world in _worlds.Values)
        {
            world.World.Render.Update(_changedMeshes, _changedMaterials);
            world.World.Render.UpdateDeformation(_geometry, _lastDispatched);
            world.World.Transients.Place(_geometry, _uploader, _lastDispatched);
            world.Buckets.Update(world.World.Render.DrawChanged, world.World.Render.BoundsChanged, _changedMaterials);
        }
        _geometry.FlushCopies(_uploader);

        _materials.Flush(_uploader, _lastDispatched);
        _globals.Flush(_uploader, _lastDispatched);
        _frameCount++;
        foreach (WorldFrame world in _worlds.Values)
        {
            world.World.Render.Flush(_uploader);
            _cameras.Clear();
            for (int v = 0; v < _viewCount; v++)
            {
                if (_views[v].World == world.World)
                    _cameras.Add(_views[v].Layers[0].Position);
            }
            world.World.Reflections.Plan(_frameCount, world.World.Lighting, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_cameras), world.World.Id);
            world.World.Reflections.Flush(_uploader);
            world.World.Lighting.Update();
            world.World.Lighting.Flush(_uploader);
            world.World.FlushHostSets(_uploader);
            world.World.Probes.Update(world.World.Render, _uploader);
        }

        ExecutionTask task = _frame.Run(_views.AsSpan(0, _viewCount), _viewFeatures.AsSpan(0, _viewCount), _frameReleased, _frameReadbacks, _worlds, _lastDispatched, _time, _profilers);
        _lastDispatched = task.Id;
        LastExecution = task;
        foreach (ReadbackRequest request in _frameReadbacks)
        {
            request.Execution = task.Id;
            _pendingReadbacks.Add(request);
        }
        _frameReadbacks.Clear();
        foreach (WorldFrame world in _worlds.Values)
            world.World.Reflections.Dispatched(task.Id);
    }
}
