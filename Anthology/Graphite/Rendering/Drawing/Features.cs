using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>Where in a view's frame a feature runs, in this order. Spec 6.3 lists what each holds.</summary>
public enum RenderSlot : byte
{
    Clear,
    Setup,
    Culling,
    Shadows,
    Prepass,
    GBuffer,
    AfterPrepass,
    Opaque,
    Sky,
    OpaqueColor,
    AfterOpaques,
    Atmosphere,
    Transparent,
    AfterTransparents,
    Upscale,
    HdrPost,
    Tonemap,
    DisplayPost,
    Ui,
    Overlay,
    Present,
}

public enum ViewKind : byte
{
    Game,
    SceneView,
    Preview,
    RenderTexture,

    /// <summary>A reflection probe capture.</summary>
    ReflectionProbe,

    /// <summary>The sky probe capture, the sky alone.</summary>
    SkyCapture,
    Shadow,
    ObjectId,
}

[Flags]
public enum ViewKinds : ushort
{
    None = 0,
    Game = 1 << ViewKind.Game,
    SceneView = 1 << ViewKind.SceneView,
    Preview = 1 << ViewKind.Preview,
    RenderTexture = 1 << ViewKind.RenderTexture,
    ReflectionProbe = 1 << ViewKind.ReflectionProbe,
    SkyCapture = 1 << ViewKind.SkyCapture,
    Shadow = 1 << ViewKind.Shadow,
    ObjectId = 1 << ViewKind.ObjectId,

    /// <summary>Views people look at.</summary>
    Cameras = Game | SceneView | Preview | RenderTexture,

    /// <summary>The probe and sky captures.</summary>
    Captures = ReflectionProbe | SkyCapture,
    All = 0xFFFF,
}

/// <summary>What a feature knows about the view it runs on.</summary>
public readonly struct FeatureView
{
    internal FeatureView(in ViewDesc desc, uint width, uint height)
    {
        World = desc.World;
        Kind = desc.Kind;
        Path = desc.Path;
        RenderView = desc.Owner;
        LayerCount = desc.LayerCount;
        Width = width;
        Height = height;
        RenderScale = desc.RenderScale;
        DisplacementCell = desc.DisplacementCell;
        DisplacementCreaseBlend = desc.DisplacementCreaseBlend;
        Position = desc.Layers[0].Position;
        OutputWidth = desc.Target is { } target ? Math.Max(1u, (uint)MathF.Round(target.Width * desc.Viewport.Z)) : width;
        OutputHeight = desc.Target is { } output ? Math.Max(1u, (uint)MathF.Round(output.Height * desc.Viewport.W)) : height;
        Viewport = desc.Viewport;
        ClearColor = desc.ClearColor;
        ClearTarget = desc.ClearTarget;
        Overlay = desc.Overlay;
    }

    /// <summary>The view as features after an upscale see it, its colour at the output resolution.</summary>
    internal FeatureView AtOutput() => this with { Width = OutputWidth, Height = OutputHeight, RenderScale = 1, Upscaled = true };

    /// <summary>The view once it is culled, with what its draws read this frame.</summary>
    internal FeatureView Culled(bool sceneColor, bool sceneDepth, bool backDepth, bool cascades, bool decals, bool displacement)
        => this with
        {
            HasSceneColor = sceneColor, HasSceneDepth = sceneDepth, HasBackDepth = backDepth, HasCascades = cascades, HasDecals = decals,
            HasDisplacement = displacement,
        };

    public RenderWorld World { get; }
    public ViewKind Kind { get; }

    /// <summary>The world's environment as the render thread has it this frame.</summary>
    public EnvironmentDesc Environment => World.Lighting.Environment;

    internal IReadOnlyDictionary<string, string>? Keywords { get; init; }

    /// <summary>The pixels a cell of the view's screen space displacement spans, 0 for none.</summary>
    public int DisplacementCell { get; }

    /// <summary>The pixels over which the way the view's displacement lifts blends across a surface's hard creases.</summary>
    public int DisplacementCreaseBlend { get; }

    /// <summary>The value of a global keyword axis as the view draws with it, the world's or the view's own, null when neither sets it.</summary>
    public string? Keyword(string axis) => Keywords != null && Keywords.TryGetValue(axis, out string? value) ? value : null;

    /// <summary>How the view lights its opaque surfaces.</summary>
    public RenderPath Path { get; }

    /// <summary>The host's view, null on the renderer's own capture and shadow views.</summary>
    public RenderView? RenderView { get; }

    /// <summary>1 for mono, 2 for stereo, 6 for a cube capture. Textures of layered views are arrays drawn through multiview.</summary>
    public int LayerCount { get; }

    /// <summary>
    /// The resolution the colour is at: the render resolution, the target's size within the viewport times the render
    /// scale, until an upscaler wrote the output resolution.
    /// </summary>
    public uint Width { get; private init; }
    public uint Height { get; private init; }
    public float RenderScale { get; private init; }

    /// <summary>The target's size within the viewport, what an upscaler writes and the present draws to.</summary>
    public uint OutputWidth { get; }
    public uint OutputHeight { get; }

    /// <summary>Whether an earlier feature upscaled the colour to the output resolution, which Width and Height then are.</summary>
    public bool Upscaled { get; private init; }

    /// <summary>The first layer's camera position.</summary>
    public Double3 Position { get; }

    /// <summary>The part of the target the view presents into, as x, y, width and height from 0 to 1.</summary>
    public Float4 Viewport { get; }

    /// <summary>The colour the view clears its scene and, when <see cref="ClearTarget"/>, its target to.</summary>
    public Float4 ClearColor { get; }

    /// <summary>Whether the present clears the whole target before it draws the viewport.</summary>
    public bool ClearTarget { get; }

    /// <summary>Whether the view blends over what its target holds, its scene cleared to transparent black.</summary>
    public bool Overlay { get; }

    // Whether the view has its scene colour, scene depth and back depth copies this frame, which their producers fill
    internal bool HasSceneColor { get; init; }
    internal bool HasSceneDepth { get; init; }
    internal bool HasBackDepth { get; init; }

    /// <summary>Whether the view has directional cascades this frame. Known from HasWork on, not in IsActive.</summary>
    public bool HasCascades { get; private init; }

    /// <summary>Whether a decal of the world reaches into the view this frame. Known from HasWork on, not in IsActive.</summary>
    public bool HasDecals { get; private init; }

    /// <summary>
    /// Whether the view displaces its GBuffer this frame: it has a <see cref="DisplacementCell"/> and draws a surface
    /// that keeps a height. Known from HasWork on, not in IsActive.
    /// </summary>
    public bool HasDisplacement { get; private init; }

    /// <summary>Whether the view culls what is hidden this frame, drawing its prepass in an early and a late part.</summary>
    internal bool Occludes { get; init; }

    /// <summary>Whether it is the GBuffer pass that such a view draws in two parts.</summary>
    internal bool OccludesInGBuffer { get; init; }

    /// <summary>A texture sized as a part of the colour's resolution, an array on layered views.</summary>
    public GraphTextureDesc Texture(PixelFormat format, float scale = 1)
        => SharedTexture(format, scale) with { ArrayLayers = LayerCount > 1 ? (uint)LayerCount : 0 };

    /// <summary>A texture of one layer whatever the view, sized by a scale like <see cref="Texture"/>, for state the view's layers share.</summary>
    public GraphTextureDesc SharedTexture(PixelFormat format, float scale = 1)
        => GraphTextureDesc.Sized(Math.Max(1, (int)(Width * scale)), Math.Max(1, (int)(Height * scale)), format);

    /// <summary>A texture of one layer whatever the view, for state the view's layers share.</summary>
    public static GraphTextureDesc Shared(int width, int height, PixelFormat format) => GraphTextureDesc.Sized(width, height, format);
}

/// <summary>
/// Scene targets past colour and depth that a feature reads. A view allocates the ones its features read: motion as the
/// second target, then the reactive mask, then normals and material together, each also bringing the ones before it.
/// </summary>
[Flags]
public enum SceneTargets
{
    None = 0,
    Motion = 1,
    Normals = 2,
    Material = 4,

    /// <summary>
    /// How much of each pixel transmissive surfaces drew from what is behind them, 0 to 1, see
    /// <see cref="FeatureContext.Reactive"/>. A view has it only on frames it draws a transmissive surface, else null.
    /// </summary>
    Reactive = 8,
}

/// <summary>The copies of a view's scene that renderables read: its colour, its depth and its volumes' back depth.</summary>
[Flags]
internal enum SceneCopies : byte
{
    None = 0,
    Color = 1,
    Depth = 2,
    BackDepth = 4,
}

/// <summary>
/// A group of features of which one runs. Of view features sharing a group the view's wins over the world's, which wins
/// over the built in one, so a feature replaces a built in one by taking its group. Of frame features sharing a group in
/// one set the last added runs, and any replaces the built in one.
/// </summary>
public sealed class FeatureGroup(string name)
{
    public string Name { get; } = name;

    public override string ToString() => Name;

    /// <summary>The built in view features' groups.</summary>
    public static readonly FeatureGroup SceneClear = new("SceneClear"), Cascades = new("Cascades"), Prepass = new("Prepass"),
        Opaque = new("Opaque"), Sky = new("Sky"), SceneColor = new("SceneColor"), SceneDepth = new("SceneDepth"),
        BackDepth = new("BackDepth"), Transparent = new("Transparent"), Present = new("Present"), VolumetricFog = new("VolumetricFog"),
        VolumetricFogSky = new("VolumetricFogSky"), HiZ = new("HiZ"), HiZAfterOpaques = new("HiZAfterOpaques"), GBuffer = new("GBuffer"),
        GBufferDecals = new("GBufferDecals"), Displacement = new("Displacement"), DeferredLighting = new("DeferredLighting");

    /// <summary>The stock effects' groups, of which a view runs one each.</summary>
    public static readonly FeatureGroup ScreenLighting = new("ScreenLighting"), Tonemap = new("Tonemap"), AntiAliasing = new("AntiAliasing");

    /// <summary>The built in frame features' groups.</summary>
    public static readonly FeatureGroup Deform = new("Deform"), LightProbes = new("LightProbes"), LocalShadows = new("LocalShadows"),
        SceneSdf = new("SceneSdf"), CaptureFill = new("CaptureFill"), Readback = new("Readback");
}

/// <summary>
/// What a host adds to a world, a view or the renderer: a <see cref="RenderFeature"/>, a <see cref="FrameFeature"/> or a
/// <see cref="RenderProvider"/>. What it is is fixed when it is made, Enabled and its settings are copied every SubmitFrame.
/// </summary>
public abstract class RenderExtension
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Keeps a provider or feature out of the views a renderable with these flags stays out of, as
    /// <see cref="RenderableFlags.SceneViewHidden"/> leaves it out of scene views. Only the flags
    /// <see cref="RenderableFlagsExtensions.HiddenIn"/> names count.
    /// </summary>
    public RenderableFlags ViewFlags { get; set; }

    /// <summary>Copies settings the render thread reads. Host thread, at SubmitFrame, while enabled.</summary>
    public virtual void Extract() { }

    internal bool _enabledSnapshot;
    internal RenderableFlags _viewFlagsSnapshot;

    /// <summary>Copies what the render thread reads of the extension itself. Host thread, at SubmitFrame.</summary>
    internal virtual void Snapshot()
    {
        _enabledSnapshot = Enabled;
        _viewFlagsSnapshot = ViewFlags;
    }

    /// <summary>Called as the extension joins or leaves a set, for extensions that belong to one.</summary>
    protected internal virtual void Attach(object set) { }

    protected internal virtual void Detach(object set) { }
}

/// <summary>Extensions added to a world, a view or the renderer. Host thread.</summary>
public sealed class ExtensionSet<T> : IEnumerable<T> where T : RenderExtension
{
    private readonly List<T> _items = [];
    private T[] _snapshot = [];
    private int _version, _snapshotVersion = -1;

    public ExtensionSet() { }

    internal ExtensionSet(RenderWorld? world) => World = world;

    /// <summary>The world the set belongs to, null for a view's or the renderer's.</summary>
    public RenderWorld? World { get; }

    public int Count => _items.Count;

    public void Add(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_items.Contains(item))
            return;
        item.Attach(this);
        _items.Add(item);
        _version++;
    }

    public bool Remove(T item)
    {
        if (!_items.Remove(item))
            return false;
        item.Detach(this);
        _version++;
        return true;
    }

    public bool Contains(T item) => _items.Contains(item);

    public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The extensions as of this call, each snapshot, the same array while the set does not change. Host thread.</summary>
    internal T[] Snapshot()
    {
        if (_snapshotVersion != _version)
        {
            _snapshot = [.. _items];
            _snapshotVersion = _version;
        }
        foreach (T item in _snapshot)
            item.Snapshot();
        return _snapshot;
    }
}

/// <summary>
/// Work a host adds to views: a pass in a slot of every view of a world, or of one view. Its slot, group, view kinds,
/// scene reads and drawn pass types are fixed when it is made. Enabled, Order and the jitter it asks for are read at
/// SubmitFrame along with <see cref="RenderExtension.Extract"/> on the host thread, everything else runs on the render
/// thread. A feature that throws fails the frame.
/// </summary>
public abstract class RenderFeature : RenderExtension
{
    private static int s_nextId;
    private readonly PassType[] _passes;

    /// <summary>What its pass is called in the frame graph, the debugger and the profiler, its class name by default.</summary>
    public virtual string Name => GetType().Name;

    /// <param name="slot">Where in the view's frame it runs.</param>
    /// <param name="order">Its order inside the slot, built in features at 0.</param>
    /// <param name="group">The group it replaces the other features of, see <see cref="FeatureGroup"/>.</param>
    /// <param name="runsOn">The kinds of view it runs on.</param>
    /// <param name="sceneReads">The scene targets past colour and depth it reads, so its views have them.</param>
    /// <param name="passes">The pass types it draws through <see cref="FeatureContext.DrawPass"/>.</param>
    protected RenderFeature(RenderSlot slot, int order = 0, FeatureGroup? group = null, ViewKinds runsOn = ViewKinds.Cameras, SceneTargets sceneReads = SceneTargets.None, PassType[]? passes = null)
    {
        Slot = slot;
        Order = order;
        Group = group;
        RunsOn = runsOn;
        SceneReads = sceneReads;
        _passes = passes is { Length: > 0 } ? [.. passes] : [];
    }

    internal int Id { get; } = Interlocked.Increment(ref s_nextId);

    public RenderSlot Slot { get; }

    /// <summary>Order inside the slot, built in features at 0.</summary>
    public int Order { get; set; }

    public FeatureGroup? Group { get; }

    public ViewKinds RunsOn { get; }

    /// <summary>The paths the feature works in, both by default. A view on another path leaves it out, see <see cref="RenderView.SkippedFeatures"/>.</summary>
    public RenderPaths Paths { get; protected init; } = RenderPaths.All;

    /// <summary>The scene targets past colour and depth the feature reads, so its views have them.</summary>
    public SceneTargets SceneReads { get; }

    /// <summary>
    /// The pass types the feature draws through <see cref="FeatureContext.DrawPass"/>, the shader passes tagged
    /// "LightMode" = type. Every view it runs on buckets the visible renderables of each before it is culled.
    /// </summary>
    public IReadOnlyList<PassType> Passes => _passes;

    internal PassType[] PassArray => _passes;

    /// <summary>
    /// Halton phases the view's projection jitters through while the feature runs, for temporal effects, 0 for none. The
    /// host's projection stays as it gave it; shaders read the jitter from the view block.
    /// </summary>
    public virtual int JitterPhases => 0;

    /// <summary>The texture LOD bias the view's samplers take while it jitters for this feature.</summary>
    public virtual float JitterMipBias => 0;

    /// <summary>Whether the feature measures the exposure its views take next frame, through <see cref="FeatureBuilder.WriteExposure"/>.</summary>
    public virtual bool MeasuresExposure => false;

    /// <summary>Whether the feature runs on a view this frame, asked before the view is culled. Render thread.</summary>
    public virtual bool IsActive(in FeatureView view) => true;

    /// <summary>
    /// Whether the feature adds its pass to a view it runs on this frame, asked once the view is culled, so it can answer
    /// from what the view draws. Render thread.
    /// </summary>
    public virtual bool HasWork(in FeatureView view) => true;

    /// <summary>Once a frame before any view, for per frame work. Render thread.</summary>
    public virtual void PrepareFrame() { }

    /// <summary>Declares what the feature reads and writes, once for every view every frame. Render thread.</summary>
    public abstract void Setup(FeatureBuilder builder, in FeatureView view);

    /// <summary>Records the feature's work for a view. Render thread.</summary>
    public abstract void Render(FeatureContext context);

    internal int _orderSnapshot;
    internal int _jitterPhasesSnapshot;
    internal float _jitterMipBiasSnapshot;

    private FullscreenProgram[] _programs = [];

    /// <summary>Adds a fullscreen program the feature draws with, so it is left out of views until the program is ready.</summary>
    public void Uses(FullscreenProgram program)
    {
        if (Array.IndexOf(_programs, program) < 0)
            _programs = [.. _programs, program];
    }

    /// <summary>Puts a program in the place of one the feature drew with, in what it waits for.</summary>
    internal void ReplaceProgram(FullscreenProgram last, FullscreenProgram next)
    {
        int index = Array.IndexOf(_programs, last);
        if (index >= 0)
            _programs[index] = next;
    }

    /// <summary>Whether every fullscreen program the feature draws with is ready for a view of this many layers, asking for the ones that are not. Render thread.</summary>
    internal bool ProgramsReady(int layers)
    {
        bool ready = true;
        foreach (FullscreenProgram program in _programs)
            ready &= program.Ready(layers);
        return ready;
    }

    internal override void Snapshot()
    {
        base.Snapshot();
        _orderSnapshot = Order;
        _jitterPhasesSnapshot = Math.Max(JitterPhases, 0);
        _jitterMipBiasSnapshot = JitterMipBias;
    }
}

/// <summary>
/// A producer of a deferred view's screen lighting, in AfterPrepass after its GBuffer: the visibility, and optionally
/// the indirect irradiance with its confidence, that the view's lighting pass reads through Graphite_ScreenLighting.
/// Direct light is never touched. A view runs one, as they share the ScreenLighting group. Producers read the scene's
/// depth, and its normals and motion when asked through sceneReads: the GBuffer's, and the prepass's for the surfaces
/// drawn forward.
/// </summary>
public abstract class ScreenLightingFeature : RenderFeature
{
    /// <param name="order">Order among the features in its slot.</param>
    /// <param name="runsOn">The views it runs on.</param>
    /// <param name="sceneReads">Targets it reads, which the view's GBuffer fills for it.</param>
    protected ScreenLightingFeature(int order = 0, ViewKinds runsOn = ViewKinds.Cameras, SceneTargets sceneReads = SceneTargets.None)
        : base(RenderSlot.AfterPrepass, order, FeatureGroup.ScreenLighting, runsOn, sceneReads)
    {
        Paths = RenderPaths.Deferred;
    }

    /// <summary>The part of the view's render resolution the screen lighting takes, 1/16 to 1.</summary>
    public abstract float Scale { get; }

    /// <summary>Whether the feature writes indirect irradiance as well as visibility.</summary>
    public virtual bool WritesIrradiance => false;

    /// <summary>The scale as copied at SubmitFrame, which the render thread reads.</summary>
    protected internal float ScaleSnapshot = 1;
    internal bool _irradianceSnapshot;

    internal override void Snapshot()
    {
        base.Snapshot();
        ScaleSnapshot = Math.Clamp(Scale, 0.0625f, 1f);
        _irradianceSnapshot = WritesIrradiance;
    }
}

/// <summary>
/// A fullscreen effect made by <see cref="Renderer.CreateFullscreenProgram"/>, built for mono views and for layered views
/// through multiview. Under <see cref="CompilePolicy.Async"/> each form compiles on the compile queue the first time it is
/// wanted and is built on the render thread once compiled. A feature drawing one that is not ready yet is left out of
/// its views until it is, so their colour passes through it unchanged.
/// </summary>
public sealed class FullscreenProgram : IDisposable
{
    private readonly GraphicsDevice _device;
    private readonly PassVariants _variants;
    private readonly int[] _keys;
    private readonly GraphicsProgram?[] _built = new GraphicsProgram?[2];
    private readonly BlendStateDescription _blend;
    private readonly string _name;
    private readonly CompilePolicy _policy;
    private readonly CompilePriority _priority;
    private readonly Action<RendererError>? _report;
    private bool _failed;

    /// <summary>Whether a form failed to compile or build, which <see cref="Error"/> tells of.</summary>
    internal bool Failed => _failed;

    internal string? Error { get; private set; }

    /// <summary>Whether the form for a view of this many layers is built.</summary>
    internal bool Built(int layers) => _built[layers > 1 ? 1 : 0] != null;

    private FullscreenProgram(GraphicsDevice device, PassVariants variants, int[] keys, BlendStateDescription blend, string name, bool source, bool lit, bool procedural, bool depth, CompilePolicy policy, CompilePriority priority, Action<RendererError>? report)
    {
        _device = device;
        _variants = variants;
        _keys = keys;
        _blend = blend;
        _name = name;
        HasSource = source;
        Lit = lit;
        Procedural = procedural;
        WritesDepth = depth;
        _policy = policy;
        _priority = priority;
        _report = report;
    }

    /// <summary>Whether the program reads Graphite_Source.</summary>
    internal bool HasSource { get; }

    /// <summary>Whether the program reads the world's lights, shadows and textures through Graphite's library.</summary>
    public bool Lit { get; }

    /// <summary>Whether the program writes its own vertex stage, drawn through <see cref="FeatureContext.DrawProcedural(FullscreenProgram, RenderTexture, uint, PropertySet?, bool)"/>.</summary>
    public bool Procedural { get; }

    /// <summary>Whether the program tests and writes the scene's depth as opaque geometry does, its fragments giving gl_FragDepth.</summary>
    public bool WritesDepth { get; }

    /// <summary>The program to draw over a view of this many layers, for features that bind it themselves, compiled now when it is not ready. Render thread.</summary>
    public GraphicsProgram For(int layers)
    {
        int form = layers > 1 ? 1 : 0;
        return _built[form] ??= Build(_variants.Require(_keys[form]), form);
    }

    /// <summary>
    /// Whether the form for a view of this many layers is built, asking for its compile at the program's priority when
    /// it is not. A failed compile is reported once and never becomes ready. Render thread.
    /// </summary>
    internal bool Ready(int layers)
    {
        int form = layers > 1 ? 1 : 0;
        if (_built[form] != null)
            return true;
        if (_failed)
            return false;
        VariantState state = _variants.Request(_keys[form], _policy, _priority, out ShaderDescription description, out Exception? error);
        try
        {
            if (state == VariantState.Ready)
                _built[form] = Build(description, form);
        }
        catch (Exception e)
        {
            error = e;
        }
        if (state == VariantState.Failed || error != null)
        {
            _failed = true;
            Error = error?.Message;
            _report?.Invoke(new RendererError("shader.compile", $"{_name}: {error?.Message}", RendererErrorSeverity.Error, this) { Key = $"fullscreen.{_name}" });
        }
        return _built[form] != null;
    }

    public void Dispose()
    {
        foreach (GraphicsProgram? program in _built)
            program?.Dispose();
        Array.Clear(_built);
    }

    private GraphicsProgram Build(ShaderDescription description, int form)
    {
        description.BlendState = _blend;
        description.DepthStencilState = WritesDepth ? DepthStencilStateDescription.DepthOnlyGreaterEqual : DepthStencilStateDescription.Disabled;
        description.RasterizerState = RasterizerStateDescription.CullNone;
        if (Lit)
            description.ResourceLayouts = LitLayouts(description.ResourceLayouts ?? []);
        GraphicsProgram program = _device.ResourceFactory.CreateGraphicsProgram(description);
        program.Name = form == 1 ? _name + " layered" : _name;
        return program;
    }

    // The renderer's frame and view tables whole, so the camera's bind as they are, and the program's own resources in the user set
    internal static ResourceLayoutDescription[] LitLayouts(ResourceLayoutDescription[] compiled)
    {
        List<ResourceLayoutElementDescription> user = [];
        foreach (ResourceLayoutDescription layout in compiled)
        {
            if (layout.Set == GraphiteBindings.UserSet)
                user.AddRange(layout.Elements);
        }
        return [ProgramCache.FrameLayout, ProgramCache.ViewLayout, new ResourceLayoutDescription(GraphiteBindings.PassSet, []), new ResourceLayoutDescription(GraphiteBindings.UserSet, [.. user])];
    }

    /// <summary>
    /// The pass a fullscreen program compiles from. The fragment code follows Graphite/Fullscreen.glsl, which gives it vUV,
    /// outColor and Graphite_SampleSource, and its layered and sourceless forms as variants. A procedural program's code
    /// holds both stages, the vertex one under GRAPHITE_VERTEX.
    /// </summary>
    public static ShaderPass Pass(string fragment, string name, bool lit = false, bool procedural = false)
    {
        string defines = (lit ? $"#pragma resource_set {GraphiteBindings.UserSet}\n#define GRAPHITE_NO_OBJECT 1\n" : "")
            + (procedural ? "#define GRAPHITE_PROCEDURAL 1\n" : "");
        string vertex = procedural ? fragment : "";
        string text = $"Vertex\n{{\n{defines}#include \"Graphite/Fullscreen.glsl\"\n{vertex}\n}}\nFragment\n{{\n{defines}#include \"Graphite/Fullscreen.glsl\"\n{fragment}\n}}\n";
        return new ShaderPass { State = new PassState(), Source = text, SourceName = name };
    }

    // Each "#define NAME 1" line as the keyword it picks: the toggle called NAME, or the value of the axis NAME starts with
    private static List<Keyword> Keywords(IReadOnlyList<VariantSpace> axes, string defines)
    {
        List<Keyword> keywords = [];
        foreach (string line in defines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0] != "#define")
                throw new ArgumentException($"Defines are #define lines, not '{line}'.", nameof(defines));
            string define = parts[1];
            Keyword? found = null;
            foreach (VariantSpace axis in axes)
            {
                if (axis.IsToggle && axis.Name == define)
                    found = new Keyword(axis.Name, "true");
                else if (!axis.IsToggle && define.StartsWith(axis.Name + "_", StringComparison.Ordinal) && System.Linq.Enumerable.Contains(axis.Values, define[(axis.Name.Length + 1)..]))
                    found = new Keyword(axis.Name, define[(axis.Name.Length + 1)..]);
            }
            keywords.Add(found ?? throw new ArgumentException($"No defines axis declares {define}.", nameof(defines)));
        }
        return keywords;
    }

    /// <summary>
    /// A program whose forms compile under the policy: Async asks for the mono form now at the priority and the layered
    /// one when a layered view first wants it, the other policies build both now.
    /// </summary>
    internal static FullscreenProgram Create(GraphicsDevice device, IShaderCompiler? compiler, string fragment, string name, bool source = true, BlendStateDescription? blend = null, bool lit = false, bool procedural = false, string defines = "", bool depth = false,
        CompilePolicy policy = CompilePolicy.Sync, CompilePriority priority = CompilePriority.Visible, Action<RendererError>? report = null)
    {
        source &= !procedural;
        PassVariants variants = Pass(fragment, name, lit, procedural).Variants(compiler, device.BackendType);
        List<Keyword> keywords = Keywords(variants.Axes, defines);
        keywords.Add(new Keyword("GRAPHITE_NO_SOURCE", source ? "false" : "true"));
        int[] keys = new int[2];
        for (int form = 0; form < 2; form++)
        {
            if (!variants.TryGetKey([.. keywords, new Keyword("GRAPHITE_LAYERED", form == 1 ? "true" : "false")], out keys[form]))
                throw new ArgumentException($"{name} has no variant for '{defines}'.", nameof(defines));
        }

        FullscreenProgram program = new(device, variants, keys, blend ?? BlendStateDescription.SingleOverrideBlend, name, source, lit, procedural, depth, compiler == null ? CompilePolicy.BakedOnly : policy, priority, report);
        if (program._policy == CompilePolicy.Async)
        {
            program.Ready(1);
            return program;
        }
        try
        {
            program.For(1);
            program.For(2);
        }
        catch
        {
            program.Dispose();
            throw;
        }
        return program;
    }
}

/// <summary>What a feature declares in its view's graph. It runs once for every view every frame.</summary>
public sealed class FeatureBuilder
{
    private readonly FeaturePass _pass;
    private readonly PassBuilder _graph;

    internal FeatureBuilder(FeaturePass pass, PassBuilder graph)
    {
        _pass = pass;
        _graph = graph;
    }

    private ViewGraph View => _pass.View;

    private FrameGraph FrameGraph => View.Graph;

    private int Scope => View.Camera.View.ViewId;

    /// <summary>The underlying pass builder, for resources the methods here do not cover.</summary>
    public PassBuilder Graph => _graph;

    /// <summary>Reads a buffer a frame feature exported.</summary>
    public BufferHandle ReadFrame(BufferHandle handle, BufferAccess usage = BufferAccess.AllReads)
    {
        if (!View.Frame.Exports.Buffers.TryGetValue(handle.Id, out BufferHandle exported))
            throw new InvalidOperationException($"{_pass.Name} reads a frame buffer that no active frame feature exported.");
        _graph.Read(exported, usage);
        return exported;
    }

    /// <summary>Reads a texture a frame feature exported.</summary>
    public TextureHandle ReadFrame(TextureHandle handle, TextureState usage = TextureState.Sampled)
    {
        if (!View.Frame.Exports.Textures.TryGetValue(handle.Id, out TextureHandle exported))
            throw new InvalidOperationException($"{_pass.Name} reads a frame texture that no active frame feature exported.");
        _graph.Read(exported, usage);
        return exported;
    }

    /// <summary>Declares what the late GPU cull of the view reads and the commands, instances and occlusion it writes.</summary>
    internal void WriteLateCull()
    {
        CameraFrame camera = View.Camera;
        View.Frame.Buffers.ReadWorld(FrameGraph, _graph, camera.World, BufferAccess.ShaderRead);
        _graph.Read(FrameGraph.Import(camera.CullView.Buffer), BufferAccess.ShaderRead);
        _graph.Read(FrameGraph.Import(camera.CullMaps.Buffer), BufferAccess.ShaderRead);
        _graph.Read(FrameGraph.Import(camera.Records.Buffer), BufferAccess.ShaderRead);
        _graph.Write(FrameGraph.Import(camera.Commands.Buffer), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
        _graph.Write(FrameGraph.Import(camera.Instances.Buffer), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
        if (camera.CullState != null)
            _graph.Write(FrameGraph.Import(camera.CullState), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
        _graph.Write(FrameGraph.Import(camera.Occlusion!), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
    }

    /// <summary>Reads the scene's depth, normals, and roughness and metallic.</summary>
    public void ReadScene()
    {
        if (!View.SceneWritten)
            throw new InvalidOperationException($"{_pass.Name} reads the scene, which no earlier feature drew.");
        if (_pass.Output is { } output && output == View.Scene)
            throw new InvalidOperationException($"{_pass.Name} reads the scene it draws onto.");
        _pass.SceneRead = _graph.Read(View.Scene, TextureState.Sampled, TextureState.Sampled);
        ReadPostViews();
    }

    /// <summary>Reads the current colour.</summary>
    public void ReadColor()
    {
        if (!View.CurrentWritten)
            throw new InvalidOperationException($"{_pass.Name} reads the colour, which no earlier feature drew.");
        if (_pass.Wrote)
            throw new InvalidOperationException($"{_pass.Name} reads the colour it draws onto.");
        _pass.Input = _pass.SceneRead is { } scene && View.CurrentIsScene ? scene : _graph.Read(View.Current);
    }

    /// <summary>Whether the current colour is the scene's, as before a tonemapper or any feature wrote a colour of its own.</summary>
    public bool ColorIsScene => View.CurrentIsScene;

    /// <summary>Draws onto the current colour: the scene with its depth and G-buffer, or the last colour a feature wrote.</summary>
    public void DrawToColor()
    {
        if (_pass.Input != null || _pass.SceneRead != null && View.CurrentIsScene)
            throw new InvalidOperationException($"{_pass.Name} draws onto the colour it reads.");
        Write(View.Current);
    }

    /// <summary>
    /// Draws onto the scene with its depth and G-buffer, as opaque and transparent geometry does. When a feature wrote a
    /// new colour since the scene was last drawn, that colour is copied into the scene first.
    /// </summary>
    public void DrawToScene()
    {
        if (_pass.SceneRead != null || (View.CurrentIsScene && _pass.Input != null))
            throw new InvalidOperationException($"{_pass.Name} draws onto the scene it reads.");
        if (!View.CurrentIsScene)
        {
            _pass.CopyBack = _pass.Input ?? _graph.Read(View.Current);
            View.CurrentIsScene = true;
        }
        Write(View.Scene);
    }

    /// <summary>
    /// Draws onto targets of the scene the feature picks, in a framebuffer of its own, and may sample the scene's other
    /// targets in the same pass. Returns the scene to get them from.
    /// </summary>
    public TextureHandle WriteSceneTargets()
    {
        if (!View.SceneWritten)
            throw new InvalidOperationException($"{_pass.Name} draws onto the scene, which no earlier feature drew.");
        if (_pass.SceneRead != null || _pass.Wrote)
            throw new InvalidOperationException($"{_pass.Name} draws onto the scene's targets beside another use of the scene.");
        if (!View.CurrentIsScene)
        {
            _pass.CopyBack = _graph.Read(View.Current);
            View.CurrentIsScene = true;
        }
        TextureHandle written = _graph.Write(View.Scene, TextureState.Attachment | TextureState.Sampled);
        View.Scene = View.Current = written;
        View.CurrentWritten = true;
        ReadPostViews();
        return written;
    }

    /// <summary>How many colour targets the view's scene has.</summary>
    public int SceneTargetCount => View.SceneWritten ? View.Graph.ColorTargetCount(View.Scene)
        : throw new InvalidOperationException($"{_pass.Name} asks about the scene, which no earlier feature drew.");

    /// <summary>Whether a feature of a group runs on the view this frame.</summary>
    public bool Runs(FeatureGroup group) => FeatureSelection.Has(View.Camera.Selected, group);

    /// <summary>Writes a new colour from the current one, which later features read. <see cref="FeatureContext.Fullscreen(FullscreenProgram, PropertySet?)"/> draws it.</summary>
    public void WriteColor()
    {
        ReadColor();
        ReadPostViews();
        Next(ColorFor(View.View));
    }

    /// <summary>
    /// Writes a new colour at the view's output resolution from the current one, as an upscaler does. Later features see
    /// the view at the output resolution, and the present draws it as it is. Only features in the Upscale slot can.
    /// </summary>
    public void WriteOutputColor()
    {
        if (!View.Shape.Upscales)
            throw new InvalidOperationException($"{_pass.Name} writes the output colour outside the Upscale slot.");
        ReadColor();
        ReadPostViews();
        View.Upscaled = true;
        View.View = View.View.AtOutput();
        Next(ColorFor(View.View));
    }

    /// <summary>
    /// Says the colour this feature writes or draws is display encoded, as a tonemapper's is, so the present undoes the
    /// encode for targets that take linear light, sRGB and float ones. Later features keep it so. Called before
    /// WriteColor, the new colour takes the smaller display format.
    /// </summary>
    public void EncodesForDisplay()
    {
        _pass.EncodesForDisplay = true;
        View.DisplayEncoded = true;
    }

    /// <summary>The format of the view's colour: HDR with alpha, HDR without where the view keeps none, or LDR.</summary>
    public PixelFormat ColorFormat => View.ColorFormat;

    /// <summary>A texture for this feature alone this frame, drawn and then read back in its pass by default.</summary>
    public TextureHandle Temporary(string name, GraphTextureDesc desc, TextureState usage = TextureState.Attachment | TextureState.Sampled)
        => Temporary(name, -1, desc, usage);

    /// <summary>One of a numbered run of textures for this feature alone this frame, such as the levels of a chain.</summary>
    public TextureHandle Temporary(string name, int index, GraphTextureDesc desc, TextureState usage = TextureState.Attachment | TextureState.Sampled)
        => _graph.Write(FrameGraph.Create(_pass.IdOf("Temporary", name, index), desc, Lifetime.Transient, Scope), usage);

    /// <summary>
    /// A texture for this feature that keeps its last frames, read through <see cref="FeatureContext.History"/>. It is kept
    /// for each view. Usage adds Sampled for a feature that reads it back in the same pass it draws it.
    /// </summary>
    public TextureHandle History(string name, GraphTextureDesc desc, int frames = 1, TextureState usage = TextureState.Attachment)
        => _graph.Write(FrameGraph.Create(_pass.IdOf("History", name, -1), desc, Lifetime.History(frames), Scope), usage);

    /// <summary>
    /// A texture the feature made and owns, kept across frames until it disposes it, which this pass draws and reads.
    /// Draws keep what it holds, so a feature can fill it a region at a time.
    /// </summary>
    public TextureHandle Import(RenderTexture texture, TextureState usage = TextureState.Attachment | TextureState.Sampled)
        => _graph.Write(FrameGraph.Import(texture), usage);

    /// <summary>A texture the feature made and owns, which this pass only reads.</summary>
    public TextureHandle ImportRead(RenderTexture texture, TextureState usage = TextureState.Sampled)
        => _graph.Read(FrameGraph.Import(texture), usage);

    /// <summary>
    /// Declares the feature records the view's renderables or sky through the context's Draw methods, or draws lit
    /// programs, which read the view's lights, shadows and probes.
    /// </summary>
    public void DrawsRenderables()
    {
        if (_pass.Draws)
            return;
        _pass.Draws = true;
        View.Frame.DeclareDrawReads(View, _graph, View.Camera, View.ScreenVisibilityWritten, View.ScreenIrradianceWritten);
        View.ReadCopies(_graph, DrawnCopies());
    }

    // The scene copies the lists the feature draws read: those of its passes, and from the Transparent slot on with
    // Forward the transparent list
    private SceneCopies DrawnCopies()
    {
        SceneCopies copies = SceneCopies.None;
        foreach (PassType type in _pass.Feature.PassArray)
        {
            if (View.Camera.FindList(type) is { } list)
                copies |= list.Copies;
            if (type == PassType.Forward && _pass.Feature.Slot >= RenderSlot.Transparent)
                copies |= View.Camera.Transparent.Copies;
        }
        return copies;
    }

    /// <summary>
    /// Reads the view's scene colour copy, <see cref="FeatureContext.SceneColorCopy"/>: this frame's from a feature after
    /// the copy, last frame's from one before it, which keeps the copy made every frame.
    /// </summary>
    public void ReadSceneColorCopy()
    {
        CameraFrame camera = View.Camera;
        camera.SceneColorUsed = true;
        camera.EnsureSceneColor(View.View.Width, View.View.Height, (uint)View.Shape.Layers, camera.Build.ColorFormatOf(View.Shape));
        View.View = View.View with { HasSceneColor = true };
        View.ReadCopies(_graph, SceneCopies.Color);
    }

    /// <summary>Writes one of the view's scene copies, which passes after read, so the copy is culled when none of them runs.</summary>
    internal void WriteCopy(SceneCopies copy) => View.WriteCopy(_graph, copy);

    /// <summary>
    /// Writes the view's screen lighting, which renderables drawn after read through Graphite_IndirectDiffuse and
    /// Graphite_IndirectSpecular: visibility always, irradiance with its confidence when asked. Its size is set by the
    /// feature's <see cref="ScreenLightingFeature.Scale"/>. Returns the textures to draw, irradiance null when not asked.
    /// </summary>
    public (TextureHandle Visibility, TextureHandle? Irradiance) WriteScreenLighting(bool irradiance)
    {
        if (_pass.Feature is not ScreenLightingFeature producer)
            throw new InvalidOperationException($"{_pass.Name} writes screen lighting without being a ScreenLightingFeature.");
        if (irradiance && !producer._irradianceSnapshot)
            throw new InvalidOperationException($"{_pass.Name} writes screen irradiance without saying so through WritesIrradiance.");
        CameraFrame camera = View.Camera;
        TextureHandle visibility = _graph.Write(FrameGraph.Import(camera.ScreenVisibility!), TextureState.Attachment);
        View.ScreenVisibilityWritten = true;
        if (!irradiance)
            return (visibility, null);
        View.ScreenIrradianceWritten = true;
        return (visibility, _graph.Write(FrameGraph.Import(camera.ScreenIrradiance!), TextureState.Attachment));
    }

    /// <summary>State this feature keeps for this view, made the first time it is asked for and disposed with the view.</summary>
    public T GetViewState<T>() where T : class, new() => View.Camera.State<T>(_pass.Feature);

    /// <summary>Measures the GPU time of this feature's pass, every view it runs for, into the timer.</summary>
    public void MeasureGpuTime(GpuTimer timer) => _graph.MeasureGpuTime(timer);

    /// <inheritdoc cref="PassBuilder.HasSideEffects"/>
    public void HasSideEffects() => _graph.HasSideEffects();

    /// <summary>The texel a feature that measures exposure writes the view's next exposure into, as R32 float.</summary>
    public TextureHandle WriteExposure()
    {
        if (!_pass.Feature.MeasuresExposure || View.Camera.MeasuredExposure is not { } measured)
            throw new InvalidOperationException($"{_pass.Name} writes the view's exposure without measuring it.");
        return _graph.Write(FrameGraph.Import(measured), TextureState.Attachment);
    }

    /// <summary>
    /// The view's volumetric fog grid for a size, its history swapped in: this frame's light to write, last frame's to
    /// read, and the integrated volume the view's draws read after this feature. Fresh is true when the grid was made
    /// anew, its history empty.
    /// </summary>
    public (TextureHandle Light, TextureHandle History, TextureHandle Volume, bool Fresh) WriteVolumetricFog(uint width, uint height, uint depth)
    {
        CameraFrame camera = View.Camera;
        bool fresh = camera.EnsureVolumetricFog(width, height, depth);
        if (!fresh)
            camera.SwapFogHistory();
        camera.FogWritten = true;
        return (_graph.Write(FrameGraph.Import(camera.FogLight!), TextureState.Storage),
            _graph.Read(FrameGraph.Import(camera.FogLightHistory!), TextureState.Sampled),
            _graph.Write(FrameGraph.Import(camera.FogVolume!), TextureState.Storage), fresh);
    }

    /// <summary>
    /// The view's back depth, which passes tagged "BackDepth" = "Read" read, for the BackDepth pass to be drawn into on
    /// frames a transparent pass reads it, as <see cref="TransmissionDepthFeature"/> does.
    /// </summary>
    public TextureHandle WriteBackDepth()
    {
        if (!View.Camera.BackDepthUsed || View.Camera.BackDepth is not { } target)
            throw new InvalidOperationException($"{_pass.Name} draws the view's back depth, which the view does not read this frame.");
        WriteCopy(SceneCopies.BackDepth);
        return _graph.Write(FrameGraph.Import(target, keepsWrites: false), TextureState.Attachment);
    }

    /// <summary>
    /// Makes the view's scene, its colour, depth and G-buffer in one texture, first written with the given ops, the
    /// colour the features after this one draw onto, as <see cref="SceneClearFeature"/> does in the Clear slot. Publish it
    /// as <see cref="RendererOutputs.Scene"/> for features that read it by name.
    /// </summary>
    public TextureHandle WriteScene(TargetLoadStoreOps firstWrite)
    {
        if (View.SceneWritten)
            throw new InvalidOperationException($"{_pass.Name} makes the view's scene, which an earlier feature made.");
        TextureHandle scene = FrameGraph.Create(ViewGraph.SceneId, View.SceneDesc(), Lifetime.Transient, Scope);
        TextureHandle written = _graph.Write(scene, TextureState.Attachment, firstWrite: firstWrite);
        View.Scene = View.Current = written;
        View.CurrentIsScene = View.SceneWritten = View.CurrentWritten = true;
        return written;
    }

    /// <summary>
    /// Writes the view's target, the host's framebuffer or a capture's cube, its colour first written with the given ops,
    /// as <see cref="PresentFeature"/> does.
    /// </summary>
    public TextureHandle WriteTarget(AttachmentOps color)
    {
        CameraFrame camera = View.Camera;
        TextureHandle target = View.Captures ? FrameGraph.Import(camera.CaptureCube!) : FrameGraph.ImportTarget(camera.Desc.Target!);
        return _graph.Write(target, TextureState.Attachment, firstWrite: new TargetLoadStoreOps(color, AttachmentOps.Loaded));
    }

    /// <summary>
    /// Declares the view's directional cascades that draw this frame, for <see cref="FeatureContext.DrawCascades"/> to
    /// draw, as <see cref="CascadeFeature"/> does. Returns a texture of them to publish as <see cref="RendererOutputs.Cascades"/>,
    /// which the view's draws read. The view has cascades when <see cref="FeatureView.HasCascades"/>.
    /// </summary>
    public TextureHandle WriteCascades()
    {
        CameraFrame camera = View.Camera;
        if (camera.Shadows.FirstCascade() is not { } first)
            throw new InvalidOperationException($"{_pass.Name} draws the view's cascades, which it has none of.");
        List<(ViewShadows.Cascade Cascade, TextureHandle Handle)> targets = _pass.Cascades;
        targets.Clear();
        View.Frame.Buffers.ReadWorld(FrameGraph, _graph, camera.World);
        List<RenderTexture> written = _pass.WrittenCascades;
        written.Clear();
        foreach (ViewShadows.CascadeLight light in camera.Shadows.Lights)
        {
            for (int c = 0; c < light.Count; c++)
            {
                if (light.Cascades[c].Draws.Count > 0)
                    written.Add(light.Cascades[c].Texture!.Texture!);
            }
        }
        View.Frame.DeclareShadowReads(FrameGraph, _graph, alsoWritten: written);
        foreach (ViewShadows.CascadeLight light in camera.Shadows.Lights)
        {
            for (int c = 0; c < light.Count; c++)
            {
                ViewShadows.Cascade cascade = light.Cascades[c];
                if (cascade.Draws.Count == 0)
                    continue;
                foreach (ShadowDraw draw in cascade.Draws)
                    draw.Camera.Buffers.Read(FrameGraph, _graph, BufferAccess.AllReads);
                targets.Add((cascade, _graph.Write(FrameGraph.Import(cascade.Texture!.Texture!), TextureState.Attachment)));
            }
        }
        return targets.Count > 0 ? targets[0].Handle : FrameGraph.Import(first.Texture!.Texture!);
    }

    /// <summary>Whether an earlier feature of the view published a texture under a name.</summary>
    public bool Has(string name) => View.Published.ContainsKey(name);

    /// <summary>Hands a texture to later features of the view by name.</summary>
    public void Publish(string name, TextureHandle texture) => View.Published[name] = texture;

    /// <summary>A texture an earlier feature of the view published.</summary>
    public TextureHandle Read(string name)
    {
        if (!View.Published.TryGetValue(name, out TextureHandle texture))
            throw new InvalidOperationException($"{_pass.Name} reads {name}, which no earlier feature published.");
        return _graph.Read(texture);
    }

    /// <summary>Draws onto a texture an earlier feature of the view published, which later ones then read.</summary>
    internal TextureHandle WritePublished(string name)
        => View.Published[name] = _graph.Write(View.Published[name], TextureState.Attachment | TextureState.Sampled);

    /// <summary>Reads the world's scene SDF, built this frame before the views, or null while the world has none. See Graphite/SceneSdf.glsl.</summary>
    public SceneSdfInputs? ReadSceneSdf()
    {
        if (View.Camera.World.World.Sdf.Inputs is not { } inputs)
            return null;
        _graph.Read(FrameGraph.Import(inputs.Distance), TextureState.Sampled);
        _graph.Read(FrameGraph.Import(inputs.Ids), TextureState.Sampled);
        _graph.Read(FrameGraph.Import(inputs.Instances), BufferAccess.AllReads);
        _graph.Read(FrameGraph.Import(inputs.Materials), BufferAccess.AllReads);
        _graph.Read(FrameGraph.Import(inputs.Cascades), BufferAccess.AllReads);
        return inputs;
    }

    /// <summary>A texture a feature keeps itself, sampled by a later feature.</summary>
    public TextureHandle ReadTexture(Texture texture) => _graph.Read(FrameGraph.Import(texture), TextureState.Sampled);

    /// <summary>A texture a feature keeps itself, written through storage bindings and sampled within its pass.</summary>
    public TextureHandle WriteStorage(Texture texture) => _graph.Write(FrameGraph.Import(texture), TextureState.Storage | TextureState.Sampled);

    /// <summary>A buffer a feature keeps itself, read and written within its pass, and used the further ways given.</summary>
    public BufferHandle WriteStorage(DeviceBuffer buffer, BufferAccess also = BufferAccess.None) => _graph.Write(FrameGraph.Import(buffer), BufferAccess.ShaderRead | BufferAccess.ShaderWrite | also);

    /// <summary>Declares the view's layers, which every fullscreen draw binds, for a feature that neither reads the scene nor writes a colour.</summary>
    public void ReadViews() => ReadPostViews();

    // The views the fullscreen programs of a new colour read
    private void ReadPostViews() => _graph.Read(FrameGraph.Import(View.Camera.ViewBlocks.Buffer), BufferAccess.AllReads);

    private TextureHandle ColorFor(in FeatureView view)
        => FrameGraph.Create(_pass.ColorId, View.ColorDesc(view), Lifetime.Transient, Scope);

    private void Write(TextureHandle target)
    {
        if (_pass.Wrote)
            throw new InvalidOperationException($"{_pass.Name} draws onto more than one colour.");
        bool scene = target == View.Scene;
        _pass.OutputIsScene = scene;
        TextureHandle written = _graph.Write(target, TextureState.Attachment);
        _pass.Output = written;
        _pass.Wrote = true;
        View.Current = written;
        if (scene)
            View.Scene = written;
        View.CurrentWritten = true;
    }

    private void Next(TextureHandle created)
    {
        if (_pass.Wrote)
            throw new InvalidOperationException($"{_pass.Name} draws onto more than one colour.");
        TextureHandle written = _graph.Write(created, TextureState.Attachment, firstWrite: new TargetLoadStoreOps(new AttachmentOps(LoadAction.DontCare, StoreAction.Store), AttachmentOps.Loaded));
        _pass.Output = written;
        _pass.Wrote = true;
        View.Current = written;
        View.CurrentIsScene = false;
        View.CurrentWritten = true;
    }
}

/// <summary>What a feature records with.</summary>
public sealed class FeatureContext
{
    private static readonly PropertyID s_source = "Graphite_Source", s_postViews = "Graphite_PostViews";

    private readonly FeaturePass _pass;
    private readonly PropertySet _properties = new();

    internal FeatureContext(FeaturePass pass) => _pass = pass;

    /// <summary>The underlying pass context, for resources the feature declared through <see cref="FeatureBuilder.Graph"/>.</summary>
    public PassContext Graph { get; internal set; } = null!;

    public CommandBuffer Command { get; internal set; } = null!;
    public FeatureView View { get; internal set; }

    /// <summary>The scene's depth target, when the feature reads the scene.</summary>
    public Texture? Depth => Scene?.DepthTexture;

    /// <summary>How far each opaque surface moved across the screen since last frame, in uv, when the feature reads the scene and declares it in SceneReads.</summary>
    public Texture? Motion => SceneTexture(SceneTarget.Motion);

    /// <summary>
    /// How much of each pixel shows what transmissive surfaces refract from behind them, 0 to 1 in R8, when the feature
    /// reads the scene, declares it in SceneReads and the view draws a transmissive surface this frame. Their motion does
    /// not move that, so temporal effects trust history less there.
    /// </summary>
    public Texture? Reactive => SceneTexture(SceneTarget.Reactive);

    /// <summary>The scene's octahedral world normals, when the feature reads the scene and declares them in SceneReads.</summary>
    public Texture? Normals => SceneTexture(SceneTarget.Normals);

    /// <summary>The scene's top layer specular reflectance in rgb and perceptual roughness in a, when the feature reads the scene and declares them in SceneReads.</summary>
    public Texture? Material => SceneTexture(SceneTarget.Material);

    private Texture? SceneTexture(int index) => Scene is { } scene && index < scene.ColorTextures.Length ? scene.ColorTextures[index] : null;

    /// <summary>The colour the feature reads, when it reads or writes colour.</summary>
    public Texture? Color => _pass.Input is { } input ? Graph.Get(input).ColorTextures[0] : null;

    private RenderTexture? Scene => _pass.SceneRead is { } scene ? Graph.Get(scene) : null;

    /// <summary>The scene the feature reads, null when it reads none.</summary>
    public RenderTexture? SceneRead => Scene;

    /// <summary>The framebuffer of the colour the feature draws onto or writes, null when it declared none.</summary>
    public Framebuffer? OutputFramebuffer => _pass.Output is { } output ? Graph.Get(output).Framebuffer : null;

    /// <summary>
    /// Copies a colour written since the scene was last drawn into the scene, for a feature that draws onto the
    /// scene's targets through <see cref="FeatureBuilder.WriteSceneTargets"/>.
    /// </summary>
    public void CopyBack(RenderTexture scene)
    {
        if (_pass.CopyBack is not { } copy)
            return;
        Command.SetFramebuffer(scene.Framebuffer, new TargetLoadStoreOps(AttachmentOps.Loaded, AttachmentOps.Loaded));
        Command.SetFullViewport();
        DrawCopyBack(copy);
    }

    /// <summary>A texture the feature declared.</summary>
    public RenderTexture Get(TextureHandle texture) => Graph.Get(texture);

    /// <summary>A buffer the feature declared or read from a frame feature.</summary>
    public DeviceBuffer Get(BufferHandle buffer) => Graph.Get(buffer);

    /// <summary>The view's first layer as shaders read it this frame, jittered when the view jitters.</summary>
    public ViewBlock Block => _pass.Camera.Blocks[0];

    /// <summary>Whether the view drew last frame, so motion and history from then mean something.</summary>
    public bool HasPreviousFrame => _pass.Camera.HadPrevious;

    /// <summary>The frame's time as the host gave it.</summary>
    public FrameTime Time => _pass.Camera.Time;

    /// <summary>Whether a feature before this one in the view encoded the colour for display, as tonemappers do.</summary>
    public bool DisplayEncoded => _pass.Camera.DisplayEncoded;

    /// <summary>The renderer's noise: blue noise in red, white noise in green, voronoi in blue, 256 square, mipmapped.</summary>
    public Texture Noise => _pass.Frame.Resources.Noise;

    /// <summary>Point sampling clamped to the edge, for depth, normals and other values that must not blend.</summary>
    public Sampler PointClamp => _pass.Frame.Resources.PointClamp;

    /// <summary>Bilinear sampling clamped to the edge.</summary>
    public Sampler LinearClamp => _pass.Frame.Resources.LinearClamp;

    /// <summary>Bilinear sampling that wraps, for tiling textures such as <see cref="Noise"/>.</summary>
    public Sampler LinearRepeat => _pass.Frame.Resources.LinearRepeat;

    /// <summary>The direction the world's sun shines, its chosen sun or else its brightest directional light, or null without one.</summary>
    public Float3? SunDirection
    {
        get
        {
            WorldLighting lighting = _pass.Camera.World.World.Lighting;
            return lighting.DirectionalOrder.Count > 0 ? lighting.Light(lighting.DirectionalOrder[0]).Direction : null;
        }
    }

    /// <summary>The view's layers as shaders read them this frame, jittered when the view jitters.</summary>
    public ReadOnlySpan<ViewBlock> Blocks => _pass.Camera.Blocks.AsSpan(0, View.LayerCount);

    /// <summary>A history texture as it was some frames ago, or null before it holds one or after a cut.</summary>
    public RenderTexture? History(TextureHandle texture, int framesAgo = 1)
        => _pass.Camera.HadPrevious ? Graph.History(texture, framesAgo) : null;

    /// <summary>State this feature keeps for this view, made the first time it is asked for and disposed with the view.</summary>
    public T GetViewState<T>() where T : class, new() => _pass.Camera.State<T>(_pass.Feature);

    /// <summary>Draws the visible opaque renderables' depth prepass onto the current output.</summary>
    public void DrawPrepass() => Drawer.DrawList(Command, _pass.Camera.Prepass);

    /// <summary>Draws the prepass of the renderables the late cull found in view onto the current output.</summary>
    internal void DrawPrepassLate() => Drawer.DrawList(Command, _pass.Camera.PrepassLate);

    /// <summary>Draws the GBuffer pass of the renderables the late cull found in view onto the current output.</summary>
    internal void DrawGBufferLate() => Drawer.DrawList(Command, _pass.Camera.GBufferLate);

    /// <summary>Records the view's late GPU cull against its farthest depth pyramid.</summary>
    internal void CullLate(Texture hiZ, Sampler point) => _pass.Frame.GpuCull.RecordLate(Command, _pass.Camera, hiZ, point);

    /// <summary>Draws the visible opaque renderables' forward pass onto the current output.</summary>
    public void DrawOpaque() => Drawer.DrawList(Command, AfterLateCull(_pass.Camera.Forward));

    /// <summary>Draws the visible transparent renderables back to front onto the current output.</summary>
    public void DrawTransparent() => Drawer.DrawList(Command, AfterLateCull(_pass.Camera.Transparent));

    // In a view that culls what is hidden, the lists but those of its early part are complete once its late part is drawn
    private DrawList AfterLateCull(DrawList list)
    {
        CameraFrame camera = _pass.Camera;
        if (camera.Occludes && LateDrawFeature.RunsBefore(_pass.Feature, camera) && list != camera.Prepass && !(camera.OccludesInGBuffer && list == camera.FindList(PassType.GBuffer)))
            throw new InvalidOperationException($"{_pass.Name} draws renderables before a view that culls what is hidden drew the ones its late cull finds, which it would miss. Draw them after {(camera.OccludesInGBuffer ? RenderSlot.GBuffer : RenderSlot.Prepass)} order {LateDrawFeature.LateOrder}.");
        return list;
    }

    /// <summary>Draws the world's sky material onto the current output.</summary>
    public void DrawSky() => Drawer.DrawSky(Command);

    /// <summary>
    /// Draws the visible renderables with a pass of a type the feature declared in <see cref="RenderFeature.Passes"/>:
    /// opaque ones in bucket order, then transparent ones back to front. Prepass and Forward are the opaque lists.
    /// </summary>
    public void DrawPass(PassType type)
    {
        if (Array.IndexOf(_pass.Feature.PassArray, type) < 0 || _pass.Camera.FindList(type) is not { } list)
            throw new InvalidOperationException($"{_pass.Name} draws the {type.Name} pass without declaring it in its Passes.");
        Drawer.DrawList(Command, AfterLateCull(list));
    }

    /// <summary>Draws the cascades <see cref="FeatureBuilder.WriteCascades"/> declared into their depth textures.</summary>
    public void DrawCascades()
    {
        foreach ((ViewShadows.Cascade cascade, TextureHandle handle) in _pass.Cascades)
            ShadowRecorder.Record(Command, Get(handle), cascade.Draws, _pass.Frame.TileClearProgram, Graph.Task.RingSlot);
    }

    /// <summary>
    /// The view's scene colour, which passes tagged "SceneColor" = "Read" sample, on frames one of the view's lists does,
    /// for a feature in the OpaqueColor slot to copy the colour into and fill the mips of, as <see cref="SceneColorFeature"/> does.
    /// </summary>
    public Texture? SceneColorCopy => _pass.Camera.SceneColorUsed ? _pass.Camera.SceneColor : null;

    /// <summary>
    /// The view's scene depth, which passes tagged "SceneDepth" = "Read" fetch, on frames one of the view's lists does,
    /// for a feature in the OpaqueColor slot to copy the depth into, as <see cref="SceneDepthFeature"/> does.
    /// </summary>
    public Texture? SceneDepthCopy => _pass.Camera.SceneDepthUsed ? _pass.Camera.SceneDepth : null;

    private void BindLighting(FullscreenProgram program)
    {
        if (!program.Lit)
            return;
        if (!_pass.Draws)
            throw new InvalidOperationException($"{_pass.Name} draws a lit fullscreen program without declaring DrawsRenderables in Setup.");
        _pass.Camera.Drawer.BindTables(Command);
    }

    /// <summary>
    /// Binds the view's lights, shadows and probes for a lit compute program, the one set by SetComputeShader, its
    /// Graphite_View the view's layer given. Needs DrawsRenderables in Setup.
    /// </summary>
    public void BindLighting(int layer = 0) => Drawer.BindTables(Command, (uint)layer);

    private SceneDrawer Drawer => _pass.Draws ? _pass.Camera.Drawer
        : throw new InvalidOperationException($"{_pass.Name} draws renderables without declaring DrawsRenderables in Setup.");

    /// <summary>
    /// Binds the colour the feature draws onto or writes, as the graph's first write clears or loads it, and copies a
    /// colour written since into the scene.
    /// </summary>
    public void BeginOutput()
    {
        if (_pass.Output is not { } output)
            throw new InvalidOperationException($"{_pass.Name} declared no colour to draw onto or write.");
        Command.SetFramebuffer(Graph.Get(output).Framebuffer);
        Command.SetFullViewport();
        if (_pass.CopyBack is { } copy)
            DrawCopyBack(copy);
    }

    private void DrawCopyBack(TextureHandle copy)
    {
        Command.SetShader(_pass.Frame.Resources.CopyBackProgram.For(View.LayerCount));
        Command.SetVertexSource(VertexSource.None);
        _properties.SetTexture(s_source, Graph.Get(copy).ColorTextures[0], _pass.Frame.Resources.LinearRepeat);
        Command.SetProperties(_properties);
        Command.Draw(3);
    }

    // Binds a program with the view, lighting, the source colour when given and the properties, then draws
    private void Draw(GraphicsProgram shader, FullscreenProgram program, Texture? source, PropertySet? properties, uint vertexCount)
    {
        Command.SetShader(shader);
        Command.SetVertexSource(VertexSource.None);
        BindLighting(program);
        _properties.SetBuffer(s_postViews, _pass.Camera.ViewBlocks.Buffer);
        if (source != null)
            _properties.SetTexture(s_source, source, _pass.Frame.Resources.LinearClamp);
        Command.SetProperties(_properties);
        if (properties != null)
            Command.SetProperties(properties);
        Command.Draw(vertexCount);
    }

    /// <summary>
    /// Draws a fullscreen program over a texture the feature declared, Temporary, History or imported, the colour it reads bound as
    /// Graphite_Source, with any properties given. Clear first clears it to transparent black, for programs that discard.
    /// Shared draws once over a texture of one layer, for state a layered view's layers share, with the program's layered
    /// form on a layered view so the view sized textures it reads give their first layer.
    /// </summary>
    public void Fullscreen(FullscreenProgram program, RenderTexture target, PropertySet? properties = null, bool clear = false, bool shared = false)
        => DrawFullscreen(program, target.Framebuffer, properties, shared ? 1 : View.LayerCount, new TargetLoadStoreOps(clear ? AttachmentOps.Clear(new Color(0f, 0f, 0f, 0f)) : new AttachmentOps(LoadAction.DontCare, StoreAction.Store), AttachmentOps.Loaded), null);

    /// <summary>
    /// Draws a fullscreen program over a framebuffer of targets the feature declared, keeping what they hold unless
    /// the ops say how each is loaded.
    /// </summary>
    public void Fullscreen(FullscreenProgram program, Framebuffer framebuffer, PropertySet? properties = null, TargetLoadStoreOps? ops = null)
        => DrawFullscreen(program, framebuffer, properties, View.LayerCount, ops ?? new TargetLoadStoreOps(AttachmentOps.Loaded, AttachmentOps.Loaded), null);

    /// <summary>
    /// Draws a fullscreen program over one region of a texture the feature declared, keeping the rest of what it holds,
    /// for a texture filled a region at a time. Shared as for <see cref="Fullscreen(FullscreenProgram, RenderTexture, PropertySet?, bool, bool)"/>.
    /// </summary>
    public void Fullscreen(FullscreenProgram program, RenderTexture target, int x, int y, int width, int height, PropertySet? properties = null, bool shared = false)
        => DrawFullscreen(program, target.Framebuffer, properties, shared ? 1 : View.LayerCount, new TargetLoadStoreOps(AttachmentOps.Loaded, AttachmentOps.Loaded), (x, y, width, height));

    /// <summary>
    /// Draws a procedural program's vertices over a texture the feature declared, for geometry made in the shader such as
    /// particles, blending over what the texture holds unless cleared to transparent black first.
    /// </summary>
    public void DrawProcedural(FullscreenProgram program, RenderTexture target, uint vertexCount, PropertySet? properties = null, bool clear = false)
        => DrawProcedural(program, target.Framebuffer, vertexCount, properties,
            new TargetLoadStoreOps(clear ? AttachmentOps.Clear(new Color(0f, 0f, 0f, 0f)) : AttachmentOps.Loaded, AttachmentOps.Loaded));

    /// <summary>Draws a procedural program's vertices over a framebuffer of targets the feature declared, each loaded as the ops say.</summary>
    public void DrawProcedural(FullscreenProgram program, Framebuffer framebuffer, uint vertexCount, PropertySet? properties, TargetLoadStoreOps ops)
    {
        if (!program.Procedural)
            throw new InvalidOperationException($"{_pass.Name} draws a fullscreen program procedurally; create it with CreateProceduralProgram.");
        if (Program(program) is not { } shader)
            return;
        Command.SetFramebuffer(framebuffer, ops);
        Command.SetFullViewport();
        Draw(shader, program, null, properties, vertexCount);
    }

    private void DrawFullscreen(FullscreenProgram program, Framebuffer framebuffer, PropertySet? properties, int layers, TargetLoadStoreOps ops, (int X, int Y, int Width, int Height)? region)
    {
        if (program.Procedural)
            throw new InvalidOperationException($"{_pass.Name} draws a procedural program as a fullscreen one; draw it with DrawProcedural.");
        if (layers == 1 && View.LayerCount > 1 && program.HasSource)
            throw new InvalidOperationException($"{_pass.Name} draws a program reading the view's colour once for every layer; create it with source: false and bind what it reads.");
        if (Program(program) is not { } shader)
            return;
        Command.SetFramebuffer(framebuffer, ops);
        Command.SetFullViewport();
        if (region is { } r)
        {
            int width = (int)framebuffer.Width, height = (int)framebuffer.Height;
            int x = Math.Clamp(r.X, 0, width), y = Math.Clamp(r.Y, 0, height);
            Command.SetScissor((uint)x, (uint)y, (uint)Math.Clamp(r.Width, 0, width - x), (uint)Math.Clamp(r.Height, 0, height - y));
        }
        Draw(shader, program, program.HasSource ? Color : null, properties, 3);
        if (region != null)
            Command.SetScissor(0, 0, framebuffer.Width, framebuffer.Height);
    }

    /// <summary>
    /// Draws a fullscreen program over the colour the feature writes, the colour it reads bound as Graphite_Source, with
    /// any properties given.
    /// </summary>
    public void Fullscreen(FullscreenProgram program, PropertySet? properties = null)
    {
        if (Color is not { } source || _pass.OutputIsScene)
            throw new InvalidOperationException($"{_pass.Name} draws a fullscreen program without writing a new colour, declare WriteColor.");
        if (Program(program) is not { } shader)
            return;
        BeginOutput();
        Draw(shader, program, source, properties, 3);
    }

    /// <summary>
    /// Draws a fullscreen program onto the scene, declared with <see cref="FeatureBuilder.DrawToScene"/>, for surfaces made
    /// in the shader: a program that writes depth is tested against the scene's and writes its own, and may write the
    /// G-buffer targets at the locations Graphite/Passes.glsl gives them. It reads no source colour.
    /// </summary>
    public void FullscreenScene(FullscreenProgram program, PropertySet? properties = null)
    {
        if (!_pass.OutputIsScene)
            throw new InvalidOperationException($"{_pass.Name} draws a fullscreen program onto the scene without drawing to it, declare DrawToScene.");
        if (program.HasSource || program.Procedural)
            throw new InvalidOperationException($"{_pass.Name} draws a program onto the scene it reads; create it with source: false.");
        if (Program(program) is not { } shader)
            return;
        BeginOutput();
        Draw(shader, program, null, properties, 3);
    }

    // A program the feature draws with, or null once a program it draws with first turned out not ready this frame
    private GraphicsProgram? Program(FullscreenProgram program)
    {
        _pass.Feature.Uses(program);
        if (!_pass.PassedThrough && program.Ready(View.LayerCount))
            return program.For(View.LayerCount);
        PassThrough();
        return null;
    }

    // The new colour the pass writes is the colour it reads, unchanged, and the rest of its fullscreen draws are skipped
    private void PassThrough()
    {
        if (_pass.PassedThrough)
            return;
        _pass.PassedThrough = true;
        if (_pass.Output is not { } output || _pass.OutputIsScene || Color is not { } source)
            return;
        Command.SetFramebuffer(Graph.Get(output).Framebuffer, new TargetLoadStoreOps(new AttachmentOps(LoadAction.DontCare, StoreAction.Store), AttachmentOps.Loaded));
        Command.SetFullViewport();
        Command.SetShader(_pass.Frame.Resources.CopyBackProgram.For(View.LayerCount));
        Command.SetVertexSource(VertexSource.None);
        _properties.SetTexture(s_source, source, _pass.Frame.Resources.LinearClamp);
        Command.SetProperties(_properties);
        Command.Draw(3);
    }
}

/// <summary>Runs one feature as a pass of the views that selected it.</summary>
internal sealed class FeaturePass
{
    private readonly FeatureContext _context;
    private readonly FeatureBuilder _builder;
    private readonly Dictionary<(string Kind, string Name, int Index), RenderResourceID> _ids = [];
    private RenderResourceID _colorId;

    public FeaturePass(RenderFeature feature, ViewGraph view)
    {
        Feature = feature;
        View = view;
        Name = feature.Name;
        _context = new FeatureContext(this);
        _builder = new FeatureBuilder(this, view.Graph.Builder);
    }

    public RenderFeature Feature { get; }
    public ViewGraph View { get; }
    public CameraFrame Camera => View.Camera;
    public FramePipeline Frame => View.Frame;
    public string Name { get; }

    public bool AfterUpscale;

    /// <summary>The cascades the feature declared this frame, with their textures.</summary>
    public readonly List<(ViewShadows.Cascade Cascade, TextureHandle Handle)> Cascades = [];
    public readonly List<RenderTexture> WrittenCascades = [];
    public bool Draws;
    public bool PassedThrough;
    public bool EncodesForDisplay;
    public bool Wrote;
    public bool OutputIsScene;
    public TextureHandle? Input;
    public TextureHandle? SceneRead;
    public TextureHandle? CopyBack;
    public TextureHandle? Output;

    /// <summary>The id of the colour this feature writes in the view.</summary>
    public RenderResourceID ColorId => _colorId.IsValid ? _colorId : _colorId = ViewGraph.IdOf(Feature, "Color");

    /// <summary>The id of a texture this feature declares in the view, interned the first time it is asked for.</summary>
    public RenderResourceID IdOf(string kind, string name, int index)
    {
        if (!_ids.TryGetValue((kind, name, index), out RenderResourceID id))
            _ids[(kind, name, index)] = id = ViewGraph.IdOf(Feature, index < 0 ? $"{kind}.{name}" : $"{kind}.{name}{index}");
        return id;
    }

    public void Add()
    {
        if (!Feature.HasWork(View.View))
        {
            View.Frame.NoteNoWork(Name);
            return;
        }
        View.Graph.AddPass(Name, this, static (_, pass) => pass.Setup(), static (context, pass) => pass.Render(context));
    }

    private void Setup()
    {
        Input = null;
        SceneRead = null;
        CopyBack = null;
        Output = null;
        EncodesForDisplay = false;
        Draws = false;
        PassedThrough = false;
        Wrote = false;
        OutputIsScene = false;
        Cascades.Clear();
        AfterUpscale = View.Upscaled;
        Feature.Setup(_builder, View.View);
    }

    private void Render(PassContext context)
    {
        View.BeginRecording(context);
        _context.Graph = context;
        _context.Command = context.Command;
        _context.View = AfterUpscale ? Camera.Info.AtOutput() : Camera.Info;
        if (EncodesForDisplay)
            Camera.DisplayEncoded = true;
        Feature.Render(_context);
    }
}

/// <summary>
/// Clears the scene's colour, depth and G-buffer first, so a view whose features draw nothing still presents its clear
/// colour. Publishes the scene as <see cref="RendererOutputs.Scene"/>. Group <see cref="FeatureGroup.SceneClear"/>.
/// </summary>
public sealed class SceneClearFeature : RenderFeature
{
    internal SceneClearFeature() : base(RenderSlot.Clear, group: FeatureGroup.SceneClear, runsOn: ViewKinds.All) { }

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        Float4 clear = view.Overlay ? default : view.ClearColor with { W = 1 };
        TargetLoadStoreOps ops = new(AttachmentOps.Clear(new Color(clear.X, clear.Y, clear.Z, clear.W)), AttachmentOps.Clear(0f));
        for (int target = SceneTarget.Color + 1; target <= SceneTarget.Material; target++)
            ops = ops.WithColorLoad(target, LoadAction.Clear);
        builder.Publish(RendererOutputs.Scene, builder.WriteScene(ops));
    }

    public override void Render(FeatureContext context) { }
}

/// <summary>
/// A view's last pass: the colour the features left, copied into the view's viewport of its target. Group
/// <see cref="FeatureGroup.Present"/>.
/// </summary>
public sealed class PresentFeature : RenderFeature
{
    private static readonly PropertyID s_source = "Graphite_Source", s_mode = "Graphite_PresentMode";

    private readonly FullscreenProgram _present, _presentOver;
    private readonly Sampler _sampler;

    internal PresentFeature(RendererResources resources) : base(RenderSlot.Present, group: FeatureGroup.Present, runsOn: ViewKinds.All)
        => (_present, _presentOver, _sampler) = (resources.Present(false), resources.Present(true), resources.LinearRepeat);

    // sRGB targets encode what they are given and float targets hold linear light, so display encoded colour is decoded
    // for both. Other formats store display values, so linear colour is encoded for them.
    private static bool TakesLinear(PixelFormat format) => format is PixelFormat.R8_G8_B8_A8_UNorm_SRgb or PixelFormat.B8_G8_R8_A8_UNorm_SRgb
        or PixelFormat.R16_Float or PixelFormat.R16_G16_Float or PixelFormat.R16_G16_B16_A16_Float or PixelFormat.R11_G11_B10_Float
        or PixelFormat.R32_Float or PixelFormat.R32_G32_Float or PixelFormat.R32_G32_B32_A32_Float;

    private sealed class State
    {
        public readonly PropertySet Properties = new();
        public TextureHandle Target;
    }

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.ReadColor();
        Float4 clear = view.ClearColor with { W = 1 };
        bool whole = view.Viewport == new Float4(0, 0, 1, 1);
        AttachmentOps color = view.Overlay ? AttachmentOps.Loaded
            : view.ClearTarget ? AttachmentOps.Clear(new Color(clear.X, clear.Y, clear.Z, clear.W))
            : whole ? new AttachmentOps(LoadAction.DontCare, StoreAction.Store) : AttachmentOps.Loaded;
        builder.GetViewState<State>().Target = builder.WriteTarget(color);
    }

    public override void Render(FeatureContext context)
    {
        State state = context.GetViewState<State>();
        CommandBuffer cmd = context.Command;
        Framebuffer target = context.Get(state.Target).Framebuffer;
        Float4 rect = context.View.Viewport;
        cmd.SetViewport(new Viewport(rect.X * target.Width, rect.Y * target.Height, rect.Z * target.Width, rect.W * target.Height, 0, 1));
        cmd.SetVertexSource(VertexSource.None);
        bool linearTarget = TakesLinear(target.ColorTargets[0].Target.Format);
        bool decode = context.DisplayEncoded && linearTarget;
        bool encode = !context.DisplayEncoded && !linearTarget;
        cmd.SetShader((context.View.Overlay ? _presentOver : _present).For(context.View.LayerCount));
        state.Properties.SetInt(s_mode, decode ? 1 : encode ? 2 : 0);
        state.Properties.SetTexture(s_source, context.Color!, _sampler);
        cmd.SetProperties(state.Properties);
        cmd.Draw(3);
    }
}

/// <summary>
/// Draws the visible renderables' pass of one type, the shader pass tagged "LightMode" = type, onto the scene in a slot,
/// such as "Outline" after the opaques. Each pass draws with its own render state, so outlines, silhouettes seen through
/// walls and similar effects need only the pass in their shaders. The built in depth prepass, opaque pass, sky and
/// transparent pass are draw features of the Prepass, Forward and Sky passes in their groups. The Sky pass draws the
/// world's sky material. Transparent draws the Forward pass's transparent renderables back to front, as the transparent
/// pass does, rather than its opaque ones.
/// </summary>
public sealed class DrawPassFeature : RenderFeature
{
    public DrawPassFeature(PassType type, RenderSlot slot, int order = 0, FeatureGroup? group = null, ViewKinds runsOn = ViewKinds.Cameras, bool transparent = false)
        : base(slot, order, group, runsOn, passes: type == PassType.Sky ? null : [type])
    {
        if (transparent && type != PassType.Forward)
            throw new ArgumentException($"Only the Forward pass draws its transparent renderables apart, not {type.Name}.", nameof(transparent));
        Type = type;
        Transparent = transparent;
    }

    public PassType Type { get; }

    public override string Name => Group is { } group ? group.Name + "Feature" : Type.Name + "Feature";

    /// <summary>Whether it draws the Forward pass's transparent renderables back to front rather than its opaque ones.</summary>
    public bool Transparent { get; }

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.DrawsRenderables();
        builder.DrawToScene();
    }

    public override void Render(FeatureContext context)
    {
        context.BeginOutput();
        if (Type == PassType.Sky)
            context.DrawSky();
        else if (Transparent)
            context.DrawTransparent();
        else
            context.DrawPass(Type);
    }
}

/// <summary>
/// Copies the view's colour after the opaque surfaces and the sky into its scene colour and fills the mips, for passes
/// tagged "SceneColor" = "Read" to sample through Graphite/SceneColor.glsl. Adds its pass on frames such a pass is in
/// the view's transparent list. Group <see cref="FeatureGroup.SceneColor"/>.
/// </summary>
public sealed class SceneColorFeature : RenderFeature
{
    internal SceneColorFeature() : base(RenderSlot.OpaqueColor, group: FeatureGroup.SceneColor, runsOn: ViewKinds.All) { }

    public override bool HasWork(in FeatureView view) => view.HasSceneColor;

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.ReadColor();
        builder.WriteCopy(SceneCopies.Color);
    }

    public override void Render(FeatureContext context)
    {
        if (context.SceneColorCopy is not { } target || context.Color is not { } source)
            return;
        context.Command.CopyTexture(source, 0, 0, 0, 0, 0, target, 0, 0, 0, 0, 0, target.Width, target.Height, 1, target.ArrayLayers);
        context.Command.GenerateMipmaps(target);
    }
}

/// <summary>
/// Builds the view's nearest depth pyramid and publishes it as <see cref="RendererOutputs.HiZ"/>, culled on frames no
/// feature of the view reads it. One runs after the prepass for readers before the opaque colour, another at the start of the
/// opaque colour for the rest, as surfaces without a prepass write their depth in between. See Graphite/HiZ.glsl.
/// </summary>
public sealed class HiZFeature : RenderFeature
{
    private const int LevelCount = 5;
    private static readonly PropertyID s_source = "_Source", s_hiZOffset = "_HiZOffset";
    private readonly RendererResources _resources;
    private readonly PropertySet _properties = new();
    private readonly bool _afterOpaques;

    private sealed class State
    {
        public readonly TextureHandle[] Levels = new TextureHandle[LevelCount];
        public TextureHandle Packed;
    }

    internal HiZFeature(RendererResources resources, bool afterOpaques)
        : base(afterOpaques ? RenderSlot.OpaqueColor : RenderSlot.AfterPrepass, -1000, afterOpaques ? FeatureGroup.HiZAfterOpaques : FeatureGroup.HiZ, ViewKinds.All)
    {
        _resources = resources;
        _afterOpaques = afterOpaques;
    }

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.ReadScene();
        State state = builder.GetViewState<State>();
        int width = (int)view.Width, height = (int)view.Height;
        for (int level = 0; level < LevelCount; level++)
        {
            width = (width + 1) / 2;
            height = (height + 1) / 2;
            state.Levels[level] = builder.Temporary("Level", level, view.Texture(PixelFormat.R32_Float) with { Width = width, Height = height });
        }
        int padded = ((int)view.Width + 31) & ~31;
        state.Packed = builder.Temporary("Packed", view.Texture(PixelFormat.R32_Float) with { Width = padded, Height = (((int)view.Height + 31) & ~31) / 2 });
        builder.Publish(RendererOutputs.HiZ, state.Packed);
    }

    // The levels built one from the last, then laid side by side in one texture so a reader takes any with one fetch
    public override void Render(FeatureContext context)
    {
        State state = context.GetViewState<State>();
        Texture source = context.Depth!;
        for (int level = 0; level < LevelCount; level++)
        {
            RenderTexture target = context.Get(state.Levels[level]);
            _properties.SetTexture(s_source, source, _resources.PointClamp);
            context.Fullscreen(_resources.HiZProgram, target, _properties);
            source = target.ColorTextures[0];
        }
        RenderTexture packed = context.Get(state.Packed);
        int padded = (int)packed.Desc.Width;
        for (int level = 0; level < LevelCount; level++)
        {
            RenderTexture target = context.Get(state.Levels[level]);
            int offset = padded - (padded >> level);
            _properties.SetTexture(s_source, target.ColorTextures[0], _resources.PointClamp);
            _properties.SetInt(s_hiZOffset, offset);
            context.Fullscreen(_resources.HiZPackProgram, packed, offset, 0, (int)target.Desc.Width, (int)target.Desc.Height, _properties);
        }
    }
}

/// <summary>
/// Copies the view's depth after the opaque surfaces into its scene depth, for passes tagged "SceneDepth" = "Read" to
/// fetch through Graphite/SceneDepth.glsl. Adds its pass on frames such a pass is in the view's transparent list. Group
/// <see cref="FeatureGroup.SceneDepth"/>.
/// </summary>
public sealed class SceneDepthFeature : RenderFeature
{
    internal SceneDepthFeature() : base(RenderSlot.OpaqueColor, group: FeatureGroup.SceneDepth, runsOn: ViewKinds.All) { }

    public override bool HasWork(in FeatureView view) => view.HasSceneDepth;

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.ReadScene();
        builder.WriteCopy(SceneCopies.Depth);
    }

    public override void Render(FeatureContext context)
    {
        if (context.SceneDepthCopy is not { } target || context.Depth is not { } source)
            return;
        context.Command.CopyTexture(source, 0, 0, 0, 0, 0, target, 0, 0, 0, 0, 0, target.Width, target.Height, 1, target.ArrayLayers);
    }
}

/// <summary>
/// Draws the back faces of the view's transmissive volumes, their <see cref="PassType.BackDepth"/> pass, into its back
/// depth after the opaque surfaces, for Transmission passes tagged "BackDepth" = "Read" to measure the path through
/// them. Like <see cref="DrawPassFeature"/> it draws one pass of the visible renderables, onto a target of its own.
/// Adds its pass on frames such a pass is in the view's transparent list. Group <see cref="FeatureGroup.BackDepth"/>.
/// </summary>
public sealed class TransmissionDepthFeature : RenderFeature
{
    private sealed class State
    {
        public TextureHandle Target;
    }

    internal TransmissionDepthFeature() : base(RenderSlot.OpaqueColor, 1, FeatureGroup.BackDepth, ViewKinds.All, passes: [PassType.BackDepth]) { }

    public override bool HasWork(in FeatureView view) => view.HasBackDepth;

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        builder.DrawsRenderables();
        builder.GetViewState<State>().Target = builder.WriteBackDepth();
    }

    public override void Render(FeatureContext context)
    {
        RenderTexture target = context.Get(context.GetViewState<State>().Target);
        context.Command.SetFramebuffer(target.Framebuffer, TargetLoadStoreOps.Clear(new Color(0f, 0f, 0f, 0f), 0f));
        context.Command.SetFullViewport();
        context.DrawPass(PassType.BackDepth);
    }
}

/// <summary>Picks a view's features each frame: built in, world and view features, filtered and ordered.</summary>
internal static class FeatureSelection
{
    /// <summary>A renderer's own built in features, in the order they run.</summary>
    public static RenderFeature[] BuiltIns(RendererResources resources, Renderer renderer)
    {
        RenderFeature[] features =
        [
            new SceneClearFeature(),
            new CascadeFeature(),
            new VolumetricFogFeature(renderer),
            new VolumetricFogSkyFeature(renderer),
            new DrawPassFeature(PassType.Prepass, RenderSlot.Prepass, group: FeatureGroup.Prepass, runsOn: ViewKinds.All),
            new OcclusionHiZFeature(resources, inGBuffer: false),
            new OcclusionCullFeature(resources, inGBuffer: false),
            new LatePrepassFeature(),
            new GBufferFeature(resources),
            new OcclusionHiZFeature(resources, inGBuffer: true),
            new OcclusionCullFeature(resources, inGBuffer: true),
            new LateGBufferFeature(resources),
            new GBufferDecalsFeature(resources),
            new DisplacementFeature(renderer),
            new HiZFeature(resources, afterOpaques: false),
            new DeferredLightingFeature(resources),
            new DrawPassFeature(PassType.Forward, RenderSlot.Opaque, group: FeatureGroup.Opaque, runsOn: ViewKinds.All),
            new DrawPassFeature(PassType.Sky, RenderSlot.Sky, group: FeatureGroup.Sky, runsOn: ViewKinds.All),
            new HiZFeature(resources, afterOpaques: true),
            new SceneColorFeature(),
            new SceneDepthFeature(),
            new TransmissionDepthFeature(),
            new DrawPassFeature(PassType.Forward, RenderSlot.Transparent, group: FeatureGroup.Transparent, runsOn: ViewKinds.All, transparent: true),
            new PresentFeature(resources),
        ];
        foreach (RenderFeature feature in features)
            feature.Snapshot();
        return features;
    }

    public static void Select(List<RenderFeature> result, RenderFeature[] builtIns, RenderFeature[] world, RenderFeature[] view, in FeatureView info)
    {
        result.Clear();
        Add(result, builtIns, info);
        Add(result, world, info);
        Add(result, view, info);

        // Later entries win: the view's over the world's over the built in ones
        for (int i = result.Count - 1; i > 0; i--)
        {
            if (i >= result.Count || result[i].Group is not { } group)
                continue;
            for (int j = i - 1; j >= 0; j--)
            {
                if (result[j].Group == group)
                {
                    result.RemoveAt(j);
                    i--;
                }
            }
        }

        if (info.Path == RenderPath.Deferred && !LightsDeferred(result))
            result.RemoveAll(static feature => feature.Paths == RenderPaths.Deferred);

        // Stable by slot then order, so ties keep built in before world before view
        for (int i = 1; i < result.Count; i++)
        {
            RenderFeature feature = result[i];
            int j = i - 1;
            while (j >= 0 && Compare(result[j], feature) > 0)
            {
                result[j + 1] = result[j];
                j--;
            }
            result[j + 1] = feature;
        }
    }

    /// <summary>
    /// Whether a view's features draw a GBuffer and light it. A deferred view missing one of the two, as while its
    /// lighting program compiles, drops every feature of the deferred path alone and draws forward.
    /// </summary>
    public static bool LightsDeferred(List<RenderFeature> features)
        => Has(features, FeatureGroup.GBuffer) && Has(features, FeatureGroup.DeferredLighting);

    public static bool Has(List<RenderFeature> features, FeatureGroup group)
    {
        foreach (RenderFeature feature in features)
        {
            if (feature.Group == group)
                return true;
        }
        return false;
    }

    public static int Compare(RenderFeature a, RenderFeature b)
    {
        // Enum.CompareTo boxes its argument
        int slot = ((int)a.Slot).CompareTo((int)b.Slot);
        return slot != 0 ? slot : a._orderSnapshot.CompareTo(b._orderSnapshot);
    }

    private static void Add(List<RenderFeature> result, RenderFeature[] features, in FeatureView info)
    {
        ViewKinds kind = info.Kind.Flag();
        RenderPaths path = info.Path.Flag();
        RenderableFlags hidden = RenderableFlagsExtensions.HiddenIn(info.Kind);
        foreach (RenderFeature feature in features)
        {
            if (!feature._enabledSnapshot || (feature.RunsOn & kind) == 0 || (feature.Paths & path) == 0 || (feature._viewFlagsSnapshot & hidden) != 0 || result.Contains(feature))
                continue;
            if (feature.Group is { } group && info.World?.Suppresses(group, info) == true)
                continue;
            if (feature.IsActive(info) && feature.ProgramsReady(info.LayerCount))
                result.Add(feature);
        }
    }
}

/// <summary>
/// Geometry a host draws into each view without making renderables: particles, terrain patches, GPU generated draws. Its
/// items join the view's passes like renderables, opaque ones in the prepass and opaque pass, transparent ones sorted
/// with the world's, and any pass type a feature draws. <see cref="RenderExtension.Extract"/> copies what Cull reads on
/// the host thread at SubmitFrame, <see cref="Cull"/> runs on the render thread once per view.
/// </summary>
public abstract class RenderProvider : RenderExtension
{
    /// <param name="runsOn">The kinds of view it draws into.</param>
    protected RenderProvider(ViewKinds runsOn = ViewKinds.All) => RunsOn = runsOn;

    public ViewKinds RunsOn { get; }

    /// <summary>
    /// Whether what it casts only changes where <see cref="InvalidateShadows"/> says, so local lights keep its shadows as they
    /// keep those of static renderables. Otherwise every light it casts into draws each frame.
    /// </summary>
    public bool CachesShadows { get; init; }

    internal readonly List<(Double3 Center, float Radius)> _shadowChanges = [];

    /// <summary>Draws the kept shadows of lights that reach a sphere again. Host thread.</summary>
    public void InvalidateShadows(Double3 center, float radius) => _shadowChanges.Add((center, radius));

    /// <summary>Adds this view's items to the sink. Render thread.</summary>
    public abstract void Cull(in ProviderView view, DrawItemSink sink);
}

/// <summary>The view a provider culls for.</summary>
public readonly struct ProviderView
{
    private readonly CullFrustum _frustum;

    internal ProviderView(in FeatureView view, in CullFrustum frustum)
    {
        View = view;
        _frustum = frustum;
    }

    public FeatureView View { get; }

    /// <summary>The first layer's camera position.</summary>
    public Double3 Camera => _frustum.Camera;

    /// <summary>Whether any layer of the view sees a sphere.</summary>
    public bool Sees(Double3 center, float radius) => _frustum.Sphere(center, radius);

    /// <summary>How far back the view's transparency sort puts a point, for <see cref="DrawItem.SortDepth"/>.</summary>
    public float SortDepth(Double3 point) => _frustum.SortDepth(point);

    internal CullFrustum Frustum => _frustum;
}

/// <summary>What one of a provider's items is drawn with: its object's data, as a renderable's.</summary>
public struct DrawItem
{
    public Double4x4 Transform;

    /// <summary>Multiplies the standard surfaces' vertex colour, so their base colour and coverage. White by default.</summary>
    public Float4 Color;
    public Float4 Custom0, Custom1;
    public uint LayerMask;
    public uint ObjectId;
    public RenderableFlags Flags;

    /// <summary>How far back a transparent item sorts, larger drawn first, NaN for the view's sort of the transform's position. See <see cref="ProviderView.SortDepth"/>.</summary>
    public float SortDepth;

    /// <summary>Where a transparent item draws among the others, see <see cref="RenderableDesc.Sort"/>.</summary>
    public TransparentOrder Sort;

    /// <summary>Where the item is lit by the world's light probes, none for ambient light only.</summary>
    public ProbeAnchorHandle Probe;

    public DrawItem()
    {
        Transform = Double4x4.Identity;
        LayerMask = ~0u;
        Flags = RenderableFlags.CastShadows | RenderableFlags.ReceiveShadows;
        SortDepth = float.NaN;
        Color = Float4.One;
    }
}

/// <summary>A view list's provider items, opaque ones drawn after the list's buckets, sorted ones among its transparents.</summary>
internal sealed class ProvidedItems
{
    public readonly List<BucketSet.ItemDraw> Opaque = [];
    public readonly List<BucketSet.ItemDraw> Sorted = [];
}

/// <summary>Where a provider adds its items for a view. Valid during Cull only. Render thread.</summary>
public sealed class DrawItemSink
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshPlacement, BucketSet.ChunkRef[]?[]> s_chunks = [];
    private readonly List<BucketSet.ItemDraw> _pool = [];
    private readonly Dictionary<DrawList, ProvidedItems> _lists = [];
    private int _used;
    private CameraFrame _camera = null!;
    private WorldFrame _world = null!;
    private CullFrustum _frustum;
    private uint _cullingMask;
    private bool _shadowView;
    internal RenderableFlags _hidden = RenderableFlags.Hidden;

    /// <summary>Whether the items added next are of a provider that caches its shadows, and whether any other added a caster to a shadow view.</summary>
    internal bool _cached, _castsEveryFrame;

    /// <summary>Indirect items whose instance count is copied from the provider's buffer into the view's commands.</summary>
    internal readonly List<(BucketSet.ItemDraw Item, DrawList List, RenderResourceID Source, uint Offset)> _counts = [];

    internal void Begin(CameraFrame camera, WorldFrame world, in CullFrustum frustum, uint cullingMask, bool shadowView = false)
    {
        _shadowView = shadowView;
        (_cached, _castsEveryFrame) = (false, false);
        _hidden = shadowView ? camera.ShadowHidden : RenderableFlagsExtensions.HiddenIn(camera.Info.Kind);
        _camera = camera;
        _world = world;
        _frustum = frustum;
        _cullingMask = cullingMask;
        _used = 0;
        foreach (ProvidedItems items in _lists.Values)
        {
            items.Opaque.Clear();
            items.Sorted.Clear();
        }
        _counts.Clear();
    }

    /// <summary>The items providers added to a list this view, or null.</summary>
    internal ProvidedItems? For(DrawList list)
        => _lists.TryGetValue(list, out ProvidedItems? items) && (items.Opaque.Count > 0 || items.Sorted.Count > 0) ? items : null;

    /// <summary>One submesh of a mesh with a material, for one object.</summary>
    public void Add(GpuMesh mesh, int subMesh, Material material, in DrawItem item) => Emit(mesh, subMesh, material, item, 1, false, default, 0);

    /// <summary>Instances of one submesh sharing one object, shaders telling them apart by Graphite_InstanceIndex.</summary>
    public void AddInstanced(GpuMesh mesh, int subMesh, Material material, in DrawItem item, uint count)
    {
        if (count > 0)
            Emit(mesh, subMesh, material, item, count, true, default, 0);
    }

    /// <summary>
    /// Instances of one submesh sharing one object, as many as a 32 bit count at offset in the frame feature buffer
    /// named by instanceCount, written before the view draws.
    /// </summary>
    public void AddIndirect(GpuMesh mesh, int subMesh, Material material, in DrawItem item, RenderResourceID instanceCount, uint offset)
    {
        if (!instanceCount.IsValid)
            throw new ArgumentException("The instance count names a frame feature buffer.", nameof(instanceCount));
        if (offset % 4 != 0)
            throw new ArgumentOutOfRangeException(nameof(offset), "The instance count is a 32 bit word.");
        Emit(mesh, subMesh, material, item, 0, true, instanceCount, offset);
    }

    private void Emit(GpuMesh mesh, int subMesh, Material material, in DrawItem item, uint count, bool shared, RenderResourceID source, uint offset)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(material);
        if (mesh.Placement is { } placement)
            Emit(placement, subMesh, material, item, count, shared, source, offset);
    }

    /// <summary>One submesh of geometry placed in the pool without a mesh, for one object.</summary>
    internal void AddPlaced(MeshPlacement placement, int subMesh, Material material, in DrawItem item) => Emit(placement, subMesh, material, item, 1, false, default, 0);

    /// <summary>Where a frame's instance objects start, made by the first view that adds them and reused by the rest.</summary>
    internal struct InstanceObjects
    {
        public ulong Frame;
        public uint First;
    }

    /// <summary>
    /// Instances of one submesh, each its own object at the item's transform times its own, coloured by the item's colour
    /// times its own, in one instanced draw.
    /// </summary>
    internal void AddPlacedInstances(MeshPlacement placement, int subMesh, Material material, in DrawItem item, ref InstanceObjects objects,
        ReadOnlySpan<Float4x4> transforms, ReadOnlySpan<Float4> colors)
    {
        if (transforms.IsEmpty)
            return;
        RenderWorld.RenderSide render = _world.World.Render;
        if (objects.Frame != render.TransientFrame)
        {
            ObjectAttributes attributes = Attributes(item);
            for (int i = 0; i < transforms.Length; i++)
            {
                attributes.Color = colors.IsEmpty ? item.Color : item.Color * colors[i];
                uint index = render.AddTransientObject(item.Transform * (Double4x4)transforms[i], attributes);
                if (i == 0)
                    objects.First = index;
            }
            objects.Frame = render.TransientFrame;
        }
        Emit(placement, subMesh, material, item, (uint)transforms.Length, true, default, 0, objects.First);
    }

    private ObjectAttributes Attributes(in DrawItem item) => new()
    {
        Flags = (uint)item.Flags,
        ObjectId = item.ObjectId,
        PreviousTransform = ObjectAttributes.NoPrevious,
        LightmapTexture = ObjectAttributes.NoLightmap,
        ProbeIndex = item.Probe.IsValid ? _world.World.Probes.AnchorSlotOf(item.Probe.Index) : uint.MaxValue,
        LayerMask = item.LayerMask,
        LightmapScaleOffset = new Float4(1, 1, 0, 0),
        Color = item.Color,
        Custom0 = item.Custom0,
        Custom1 = item.Custom1,
    };

    // A first object makes each instance draw the object that many after it, else one object is made for the item
    private void Emit(MeshPlacement placement, int subMesh, Material material, in DrawItem item, uint count, bool shared, RenderResourceID source, uint offset,
        uint? firstObject = null)
    {
        ArgumentNullException.ThrowIfNull(material);
        if ((item.LayerMask & _cullingMask) == 0 || (item.Flags & _hidden) != 0)
            return;
        if (material.IsDisposed || material.Draw is not { } draw || material.Table == null)
            return;
        if ((uint)subMesh >= (uint)placement.SubMeshes.Length)
            throw new ArgumentOutOfRangeException(nameof(subMesh), $"The mesh has {placement.SubMeshes.Length} submeshes.");

        uint objectIndex = firstObject ?? _world.World.Render.AddTransientObject(item.Transform, Attributes(item));
        bool mirrored = RenderWorld.RenderSide.Determinant3(item.Transform) < 0;
        Double4x4 m = item.Transform;
        float depth = float.IsNaN(item.SortDepth) ? _frustum.SortDepth(new Double3(m.C3.X, m.C3.Y, m.C3.Z)) : item.SortDepth;
        TransparentOrder sort = item.Sort;

        BucketSet.ChunkRef[] refs = Chunks(placement, subMesh);
        PrimitiveTopology topology = placement.SubMeshes[subMesh].Topology;
        RenderableFlags flags = item.Flags;
        bool shadowsOnly = (flags & RenderableFlags.ShadowsOnly) != 0;

        void Into(DrawList list, PassType pass, bool sorted)
        {
            if (!_world.Programs.Hold(draw.Sides?.Front ?? draw, pass, out ushort program))
                return;
            BucketSet.ItemDraw entry = Next();
            entry.BackProgram = draw.Sides is { } sides && _world.Programs.Hold(sides.Back, pass, out ushort back) ? back : -1;
            entry.Provided = true;
            entry.Object = (int)objectIndex;
            entry.Program = program;
            entry.Page = placement.Page;
            entry.Topology = topology;
            entry.Mirrored = mirrored;
            entry.Queue = draw.RenderQueue;
            entry.SubMesh = (uint)subMesh;
            entry.Chunks = refs;
            entry.Depth = depth;
            entry.Sort = sort;
            entry.MaterialSlot = material.Slot;
            entry.Shared = shared;
            entry.Consecutive = firstObject.HasValue;
            entry.InstanceCount = count;
            if (!_lists.TryGetValue(list, out ProvidedItems? items))
                _lists[list] = items = new ProvidedItems();
            (sorted ? items.Sorted : items.Opaque).Add(entry);
            if (source.IsValid)
                _counts.Add((entry, list, source, offset));
        }

        // The rules renderables' buckets follow: built in passes and feature passes skip shadow only items, the shadow pass draws every caster unsorted
        if (!shadowsOnly && !_shadowView)
        {
            if (draw.Transparent)
            {
                Into(_camera.Transparent, PassType.Forward, sorted: true);
            }
            else
            {
                Into(_camera.Prepass, PassType.Prepass, sorted: false);
                Into(_camera.Forward, PassType.Forward, sorted: false);
            }
        }
        foreach ((PassType type, DrawList list) in _camera.PassLists)
        {
            bool shadows = type == PassType.ShadowCaster;
            bool skip = shadows ? (flags & RenderableFlags.CastShadows) == 0 || !draw.CastShadows : shadowsOnly;
            if (skip)
                continue;
            _castsEveryFrame |= shadows && !_cached;
            Into(list, type, sorted: draw.Transparent && !shadows);
        }
    }

    // A submesh's chunks, made once per placement
    private static BucketSet.ChunkRef[] Chunks(MeshPlacement placement, int subMesh)
    {
        BucketSet.ChunkRef[]?[] bySubMesh = s_chunks.GetValue(placement, p => new BucketSet.ChunkRef[]?[p.SubMeshes.Length]);
        if (bySubMesh[subMesh] is { } known)
            return known;
        List<BucketSet.ChunkRef> chunks = [];
        for (int c = 0; c < placement.Chunks.Length; c++)
        {
            MeshChunk chunk = placement.Chunks[c];
            if (chunk.SubMesh == subMesh)
                chunks.Add(new BucketSet.ChunkRef(placement.FirstChunk + (uint)c, c, placement.IndexBase + chunk.IndexStart, chunk.IndexCount));
        }
        return bySubMesh[subMesh] = [.. chunks];
    }

    private BucketSet.ItemDraw Next()
    {
        if (_used == _pool.Count)
        {
            _pool.Add(new BucketSet.ItemDraw
            {
                Pass = 1,
                Object = 0,
                Program = 0,
                Page = 0,
                Topology = default,
                Mirrored = false,
                Queue = 0,
                SubMesh = 0,
                Chunks = [],
            });
        }
        BucketSet.ItemDraw item = _pool[_used++];
        item.FirstCommand = -1;
        return item;
    }
}
