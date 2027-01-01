// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;

using Prowl.Graphite;
using Prowl.Graphite.Rendering;
using Prowl.Graphite.ShaderDef;
using Prowl.Graphite.ShaderDef.Compiler;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GShader = Prowl.Graphite.Rendering.Shader;
using GTexture = Prowl.Graphite.Texture;
using Material = Prowl.Runtime.Resources.Material;
using RenderTexture = Prowl.Runtime.Resources.RenderTexture;

namespace Prowl.Runtime;

/// <summary>
/// Prowl's link to the GPU: one Vulkan device and one Graphite renderer for the application, and the frame every view
/// and host pass joins before <see cref="SubmitFrame"/>. Without a window there is no device, and every GPU object
/// stays absent while its CPU state works as usual.
/// </summary>
// Script hot reload must not migrate these statics. Nothing here references user types, so there is nothing to migrate.
[Prowl.Ember.ReloadIgnore]
public static class Graphics
{
    private static GlslShaderCompiler? s_compiler;
    private static IShaderCompiler? s_shaderCompiler;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RenderView, object> s_viewIds = [];
    private static int s_nextViewId;
    private static readonly List<RenderView> s_views = [];
    private static RenderView[] s_submittedViews = [];
    private static readonly HostFrame[] s_hostFrames = [new(), new()];
    private static int s_hostFrame;
    private static FrameGraph? s_hostGraph;
    private static readonly Dictionary<SamplerDescription, Sampler> s_samplers = [];
    private static readonly List<IDisposable> s_deferred = [];
    private static double s_time;

    /// <summary>The Vulkan device, null when headless.</summary>
    public static GraphicsDevice? Device { get; private set; }

    /// <summary>The renderer every scene draws through, null when headless.</summary>
    public static Renderer? Renderer { get; private set; }

    public static bool IsHeadless => Renderer == null;

    /// <summary>The window's swapchain, null when headless.</summary>
    public static Swapchain? Swapchain
    {
        get
        {
            FinishWindowSetup();
            return Device?.MainSwapchain;
        }
    }

    /// <summary>How cameras sort transparent renderers unless they override it. Set from the project's Graphics settings.</summary>
    /// <summary>Whether scenes keep a signed distance field of their renderables around the main camera, for tracing.</summary>
    public static bool SceneSdf { get; set; } = true;

    public static TransparencySort TransparencySort { get; set; }

    /// <summary>
    /// Whether cameras skip what is hidden behind what they saw last frame. Set from the project's Graphics settings. Pays
    /// off where walls, buildings or terrain hide much of the scene. A deferred camera needs EarlyDepth All.
    /// </summary>
    public static bool OcclusionCulling
    {
        get;
        set { field = value; Renderer?.OcclusionCulling = value; }
    } = true;

    /// <summary>
    /// The precision of HDR colour on cameras that keep no alpha, and of the GBuffer's baked and emission targets. Set
    /// from the project's Graphics settings, taking effect next frame.
    /// </summary>
    public static ColorPrecision ColorPrecision
    {
        get;
        set { field = value; Renderer?.ColorPrecision = value; }
    } = ColorPrecision.Compact;

    /// <summary>The depth precision of shadow maps. Set from the project's Graphics settings, taking effect next frame.</summary>
    public static DepthPrecision ShadowPrecision
    {
        get;
        set { field = value; Renderer?.ShadowPrecision = value; }
    } = DepthPrecision.Depth16;

    /// <summary>The precision of reflection probe and sky probe cubes, which capture again when it changes.</summary>
    public static ColorPrecision ReflectionPrecision
    {
        get;
        set { field = value; Renderer?.ReflectionPrecision = value; }
    } = ColorPrecision.Full;

    /// <summary>
    /// The illuminance in lux where a local light's automatic range ends. Higher cuts lights shorter and cheaper. Set
    /// from the project's Graphics settings.
    /// </summary>
    public static float LightCutoff
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            SettingsVersion++;
        }
    } = 0.25f;

    /// <summary>Moves every time a setting that renderers sync from changes, so scenes sync them again.</summary>
    public static int SettingsVersion { get; private set; }

    /// <summary>How cameras light opaque surfaces unless they override it. Set from the project's Graphics settings.</summary>
    public static RenderPath RenderingPath { get; set; } = RenderPath.Deferred;

    /// <summary>Which surfaces deferred cameras draw depth for before their GBuffer unless they override it.</summary>
    public static EarlyDepth EarlyDepth { get; set; } = EarlyDepth.All;

    /// <summary>Whether cameras render into 16 bit float colour unless they override it.</summary>
    public static bool HDR { get; set; } = true;

    /// <summary>How every scene's local light shadows are stored and sized. Set from the project's Graphics settings.</summary>
    public static ShadowSettings Shadows { get; set; } = new();

    /// <summary>Every scene's LOD rules. Set from the project's Graphics settings.</summary>
    public static LodSettings Lod { get; set; } = new();

    /// <summary>The largest width or height a texture may have.</summary>
    public static uint MaxTextureSize => 16384;

    /// <summary>How long the last <see cref="SubmitFrame"/> waited for the render thread, in milliseconds.</summary>
    public static double LastFrameWaitMs { get; private set; }

    /// <summary>Frames submitted so far.</summary>
    public static ulong FrameIndex { get; private set; }

    /// <summary>The name shown for the backend, such as in the editor's status bar.</summary>
    public static string BackendName => Device == null ? "Headless" : $"Vulkan ({Device.DeviceName})";

    /// <summary>
    /// Resolves a shader include that is not part of Graphite's library: (name, including file) to its source, or null.
    /// Prowl's own includes resolve first, then this.
    /// </summary>
    public static Func<string, string, string?>? ResolveInclude { get; set; }

    /// <summary>How cameras become views of a frame, Prowl's standard pipeline unless replaced.</summary>
    public static CameraPipeline CameraPipeline { get; set; } = new StandardCameraPipeline();

    /// <summary>
    /// Asked on the main thread as each frame is submitted for the profilers its execution reports to, or null for none.
    /// </summary>
    public static Func<IProfiler[]?>? FrameProfilers { get; set; }

    /// <summary>Raised on the main thread just before each frame is submitted, for work that pushes state into worlds.</summary>
    public static event Action? BeforeSubmit;

    /// <summary>The shader compiler. Players have it too, compiling what their build did not bake on demand.</summary>
    public static GlslShaderCompiler Compiler => s_compiler ??= CreateCompiler();

    /// <summary>
    /// What shaders get their variants from: the variants a player's build baked, compiling the rest through
    /// <see cref="Compiler"/>, or the compiler alone.
    /// </summary>
    public static IShaderCompiler ShaderCompiler => s_shaderCompiler ??= LoadBakedShaders();

    /// <summary>
    /// Where compiled shader stages are kept between runs, keyed by their source, so each variant compiles once per
    /// machine. Set before anything compiles; null keeps them in memory only.
    /// </summary>
    public static string? ShaderCacheDirectory { get; set; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prowl", "ShaderCache");

    /// <summary>
    /// Where the driver's pipeline cache is kept between runs, so pipelines built once load fast after. Set before the
    /// device opens; null builds them fresh each run.
    /// </summary>
    public static string? PipelineCachePath { get; set; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prowl", "PipelineCache.bin");

    private static byte[]? LoadPipelineCache()
    {
        if (PipelineCachePath == null || !System.IO.File.Exists(PipelineCachePath)) return null;
        try { return System.IO.File.ReadAllBytes(PipelineCachePath); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"The pipeline cache could not be read, so pipelines build fresh: {e.Message}");
            return null;
        }
    }

    private static void SavePipelineCache()
    {
        if (PipelineCachePath == null || Device == null) return;
        byte[] data = Device.GetPipelineCacheData();
        if (data.Length == 0) return;
        string temporary = PipelineCachePath + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PipelineCachePath)!);
            System.IO.File.WriteAllBytes(temporary, data);
            System.IO.File.Move(temporary, PipelineCachePath, overwrite: true);
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"The pipeline cache could not be saved: {e.Message}");
        }
    }

    private static GlslShaderCompiler CreateCompiler()
        => new(new GlslCompilerOptions { ResolveInclude = Resolve, CacheDirectory = ShaderCacheDirectory });

    private static readonly Dictionary<string, GShader> s_libraryShaders = [with(StringComparer.Ordinal)];

    /// <summary>
    /// The renderer's one instance of a shader from Graphite's library, such as "Graphite/Standard/Lit.shader", so
    /// every Prowl material of it shares a material table. Null headless.
    /// </summary>
    internal static GShader? LibraryShader(string path)
    {
        if (Renderer == null) return null;
        lock (s_libraryShaders)
        {
            if (s_libraryShaders.TryGetValue(path, out GShader? cached)) return cached;
            GShader shader = Renderer.LoadShader(ShaderParser.Parse(ShaderLibrary.Get(path) ?? throw new ArgumentException($"Graphite's library has no shader {path}.")));
            s_libraryShaders[path] = shader;
            return shader;
        }
    }

    private static string? Resolve(string name, string from)
        => BuiltInShaders.Resolve(name) ?? ResolveInclude?.Invoke(name, from);

    // Graphite's library is registered up front, so shaders parse and list their axes headless
    static Graphics() => ShaderLibrary.Register(typeof(Renderer).Assembly);

    /// <summary>The file next to a player holding its compiled shader variants, written by the build.</summary>
    public const string BakedShadersFile = "Shaders.bin";

    private static string BakedShadersPath => System.IO.Path.Combine(AppContext.BaseDirectory, BakedShadersFile);

    private static IShaderCompiler LoadBakedShaders()
    {
        if (Application.IsEditor || !System.IO.File.Exists(BakedShadersPath)) return Compiler;
        try
        {
            BakedVariants baked = new(Compiler);
            using System.IO.FileStream file = System.IO.File.OpenRead(BakedShadersPath);
            using System.IO.Compression.ZstandardStream compressed = new(file, System.IO.Compression.CompressionMode.Decompress);
            baked.Read(compressed);
            return baked;
        }
        catch (Exception e) when (e is System.IO.IOException or System.IO.InvalidDataException or ArgumentException)
        {
            Debug.LogWarning($"{BakedShadersFile} could not be read, so shaders compile as they are first drawn: {e.Message}");
            return Compiler;
        }
    }

    // The device being opened on a worker thread by BeginOpeningDevice, until Initialize takes it.
    private static System.Threading.Tasks.Task<GraphicsDevice>? s_openingDevice;

    // The swapchain being created and first presented on a worker thread, until something that uses it waits for it.
    private static System.Threading.Tasks.Task? s_windowSetUp;

    // The present mode the swapchain is being created in, while s_windowSetUp runs.
    private static VSyncMode s_windowSetUpVSync;

    /// <summary>
    /// Starts opening the device on a worker thread. Only the swapchain needs the window: <see cref="Initialize"/>
    /// waits for the device and creates it then. Main thread, before the window is created.
    /// </summary>
    internal static void BeginOpeningDevice()
    {
        if (Device != null || s_openingDevice != null) return;

        // Read here rather than on the worker: what modules do to the options, and logging, stay on the main thread.
        (GraphicsDeviceOptions options, VulkanDeviceOptions vkOptions) = CreateDeviceOptions();
        s_openingDevice = System.Threading.Tasks.Task.Run(() => GraphicsDevice.CreateVulkan(options, null, vkOptions));
    }

    /// <summary>The options the device opens with: frames in flight, the pipeline cache from the last run, validation, and what modules need.</summary>
    private static (GraphicsDeviceOptions, VulkanDeviceOptions) CreateDeviceOptions()
    {
        // A frame runs as two executions, the views and then the UI with the present, so a third is what lets the next frame be recorded while this one draws
        GraphicsDeviceOptions options = new() { MaxFramesInFlight = 3, PipelineCacheData = LoadPipelineCache() };
#if DEBUG
        options.VulkanValidationLayers = Environment.GetEnvironmentVariable("PROWL_VULKAN_VALIDATION") == "1";
#endif
        VulkanDeviceOptions vkOptions = new([], []) { Presentable = true };
        EngineModules.ConfigureGraphics(ref options, ref vkOptions);
        return (options, vkOptions);
    }

    /// <summary>
    /// Takes the device <see cref="BeginOpeningDevice"/> opened, or opens one now if it wasn't called, starts creating
    /// the swapchain on the window's Vulkan surface, and starts the renderer.
    /// </summary>
    /// <remarks>
    /// Creating the swapchain and presenting to it the first time can take a few hundred milliseconds between them, while
    /// the driver and the window system set up presenting, so both happen on a worker thread during the rest of
    /// start-up. Only the window's surface is made on this thread. Everything that uses the swapchain waits for them first:
    /// <see cref="Swapchain"/>, <see cref="WindowTarget"/>, <see cref="VSync"/>, resizing and <see cref="SubmitFrame"/>.
    /// </remarks>
    internal static void Initialize(Silk.NET.Windowing.IWindow window, Int2 framebufferSize, VSyncMode vsync)
    {
        if (window.VkSurface == null)
            throw new InvalidOperationException("The window has no Vulkan surface.");

        System.Threading.Tasks.Task<GraphicsDevice>? opening = s_openingDevice;
        s_openingDevice = null;
        if (opening == null)
        {
            (GraphicsDeviceOptions options, VulkanDeviceOptions vkOptions) = CreateDeviceOptions();
            Device = GraphicsDevice.CreateVulkan(options, null, vkOptions);
        }
        else
        {
            // Rethrows a failure to open it here, where it would have been thrown when the device opened here.
            Device = opening.GetAwaiter().GetResult();
        }

        BeginWindowSetup(new SwapchainDescription
        {
            // The surface is made here, as the window system may want the thread that owns the window (AppKit on macOS
            // does). It takes about a millisecond, while the swapchain made from it on the worker takes far longer.
            Source = Device.CreateSurface(SwapchainSource.CreateVulkan(window.VkSurface)),
            Width = (uint)Math.Max(1, framebufferSize.X),
            Height = (uint)Math.Max(1, framebufferSize.Y),
            VSync = (Graphite.VSyncMode)vsync,
        });
        CreateRenderer();
    }

    /// <summary>
    /// Creates the main swapchain on a worker thread, then clears the window and presents it, which also shows the clear
    /// colour in the new window until the first frame.
    /// </summary>
    private static void BeginWindowSetup(SwapchainDescription description)
    {
        GraphicsDevice device = Device!;
        s_windowSetUpVSync = (VSyncMode)description.VSync;
        s_windowSetUp = System.Threading.Tasks.Task.Run(() =>
        {
            Swapchain swapchain = device.CreateMainSwapchain(description);
            try
            {
                using FrameGraph graph = new(device, "First present");
                TextureHandle target = graph.ImportTarget(swapchain.Framebuffer);
                graph.AddPass("Clear", pass => pass.Write(target, firstWrite: new TargetLoadStoreOps(AttachmentOps.Clear(new Color(0f, 0f, 0f, 1f)), AttachmentOps.Discard)), _ => { });
                graph.Execute();
            }
            catch (Exception e)
            {
                // Only reported, as the first frame presents anyway.
                Debug.LogWarning($"Presenting the window before the first frame failed: {e.Message}");
            }
        });
    }

    /// <summary>
    /// Waits for <see cref="BeginWindowSetup"/> before anything uses the swapchain, and rethrows a failure to create it.
    /// Main thread.
    /// </summary>
    private static void FinishWindowSetup()
    {
        System.Threading.Tasks.Task? setUp = s_windowSetUp;
        if (setUp == null) return;
        s_windowSetUp = null;
        setUp.GetAwaiter().GetResult();
    }

    /// <summary>Opens a device without a window, for tools and tests that draw offscreen.</summary>
    public static void InitializeOffscreen()
    {
        if (Device != null) return;
        Device = GraphicsDevice.CreateVulkan(new GraphicsDeviceOptions { MaxFramesInFlight = 2 });
        CreateRenderer();
    }

    private static void CreateRenderer()
    {
        Renderer = new Renderer(Device!, ShaderCompiler)
        {
            OcclusionCulling = OcclusionCulling,
            ColorPrecision = ColorPrecision,
            ShadowPrecision = ShadowPrecision,
            ReflectionPrecision = ReflectionPrecision,
        };
        Renderer.Error += error =>
        {
            if (error.Severity == RendererErrorSeverity.Warning) Debug.LogWarning($"[Graphite] {error.Message}");
            else Debug.LogError($"[Graphite] {error.Message}");
        };
        BuiltInShaders.RegisterDefaults(Renderer);
        QualitySettings.ApplyGlobals();
    }

    /// <summary>How presents wait for the display. Mailbox until a device with a window is open.</summary>
    public static VSyncMode VSync
    {
        get => s_windowSetUp != null ? s_windowSetUpVSync : (VSyncMode?)Device?.VSync ?? VSyncMode.Mailbox;
        set
        {
            // The swapchain being created already uses it, which is the usual case: the window opens in the mode set.
            if (s_windowSetUp != null && value == s_windowSetUpVSync) return;
            FinishWindowSetup();
            if (Device?.MainSwapchain == null || Renderer == null || VSync == value) return;

            // Left to the render thread's next acquire, the swapchain is remade for the new present
            // mode mid frame, which leaves the window blank until the next resize. So the mode is
            // set once the render thread is idle and the swapchain remade here, between frames, the
            // same way a resize does.
            Renderer.WaitForRenderThread();
            Device.VSync = (Graphite.VSyncMode)value;
            if (Window.IsCreated)
                Resize(Window.FramebufferSize.X, Window.FramebufferSize.Y);
        }
    }

    /// <summary>Gives the swapchain a new surface once the window system took its last one away. Main thread.</summary>
    private static void RestoreSurface()
    {
        if (Device!.MainSwapchain is not { HasSurface: false } swapchain || !Window.IsCreated) return;
        Int2 size = Window.FramebufferSize;
        if (size.X <= 0 || size.Y <= 0) return;
        Renderer!.WaitForRenderThread();
        try
        {
            swapchain.AttachSurface(SwapchainSource.CreateVulkan(Window.InternalWindow.VkSurface!), (uint)size.X, (uint)size.Y);
            Debug.LogWarning("The window's surface was lost and has been made again.");
        }
        catch (Exception e)
        {
            Debug.LogExceptionOnce("Graphics.RestoreSurface", "Making the window's surface again failed", e);
        }
    }

    internal static void Resize(int width, int height)
    {
        if (Device == null || width <= 0 || height <= 0) return;
        FinishWindowSetup();
        Renderer!.Resize((uint)width, (uint)height);
    }

    /// <summary>A number for a view, the same while it lives, for state kept per view. 0 for the renderer's own views. Any thread.</summary>
    public static int ViewId(RenderView? view) => view == null ? 0 : (int)s_viewIds.GetValue(view, _ => System.Threading.Interlocked.Increment(ref s_nextViewId));

    /// <summary>Adds a view to this frame, once. Main thread.</summary>
    public static void AddView(RenderView view)
    {
        if (Renderer == null || s_views.Contains(view)) return;
        s_views.Add(view);
    }

    /// <summary>
    /// Adds host passes to this frame, recorded into a graph that executes right after the renderer's views, on the render
    /// thread. Main thread.
    /// </summary>
    public static void AddHostPass(Action<FrameGraph> record)
    {
        if (Renderer == null) return;
        s_hostFrames[s_hostFrame].Passes.Add(record);
    }

    // One frame's host passes, submitted callbacks and present. Two alternate: the renderer runs a frame's Submitted before
    // the next SubmitFrame gets past its wait, so the main thread fills one while the render thread reads the other. A pass
    // added from inside Renderer.SubmitFrame, as from an error it raises, would land in the frame being read.
    private sealed class HostFrame
    {
        public readonly List<Action<FrameGraph>> Passes = [];
        public Action<bool>? External;
        public Framebuffer? PresentTarget;
        public GTexture? PresentSource;
        public readonly Action<bool> Submitted;

        public HostFrame() => Submitted = Run;

        public void Reset()
        {
            Passes.Clear();
            External = null;
            PresentTarget = null;
            PresentSource = null;
        }

        private void Run(bool succeeded)
        {
            try { RunHostPasses(this, succeeded); }
            finally { External?.Invoke(succeeded); }
        }
    }

    private static void RunHostPasses(HostFrame frame, bool succeeded)
    {
        if (!succeeded || (frame.Passes.Count == 0 && frame.PresentTarget == null) || Device == null) return;
        FrameGraph graph = s_hostGraph ??= new FrameGraph(Device, "Prowl Host");
        try
        {
            foreach (Action<FrameGraph> record in frame.Passes)
                record(graph);
            if (frame.PresentTarget != null && Device.MainSwapchain is { HasSurface: true })
                s_present!.Add(graph, frame.PresentTarget, frame.PresentSource!);
        }
        finally
        {
            graph.Execute();
        }
    }

    private static Action? s_frameStarted;
    private static Action<bool>? s_frameSubmitted;

    /// <summary>
    /// Runs <paramref name="started"/> on the render thread as this frame starts rendering, and <paramref name="submitted"/>
    /// once its command buffers are on the graphics queue, false when it failed. For work such as OpenXR's frame calls that
    /// has to wrap the frame's submission. Main thread.
    /// </summary>
    public static void AddFrameCallbacks(Action started, Action<bool> submitted)
    {
        if (Renderer == null) return;
        s_frameStarted += started;
        s_frameSubmitted += submitted;
    }

    private static RenderTexture? s_windowTarget;
    private static WindowPresent? s_present;

    /// <summary>
    /// What the window shows: cameras without a target and the game's UI draw here, and it is copied to the swapchain
    /// at the end of the frame. Null headless.
    /// </summary>
    public static RenderTexture? WindowTarget
    {
        get
        {
            FinishWindowSetup();
            if (Device?.MainSwapchain is not { } swapchain) return null;
            int width = (int)Math.Max(1, swapchain.Framebuffer.Width), height = (int)Math.Max(1, swapchain.Framebuffer.Height);
            if (s_windowTarget.IsNotValid())
                s_windowTarget = new RenderTexture(width, height, false, [TextureFormat.RGBA8]) { Name = "Window" };
            else if (s_windowTarget.Width != width || s_windowTarget.Height != height)
                s_windowTarget.Configure(width, height, false, [TextureFormat.RGBA8]);
            return s_windowTarget;
        }
    }

    /// <summary>The views added to this frame so far.</summary>
    public static IReadOnlyList<RenderView> FrameViews => s_views;

    /// <summary>Hands this frame to the renderer. Main thread, once per frame.</summary>
    internal static void SubmitFrame(float deltaTime)
    {
        if (Renderer == null)
        {
            s_views.Clear();
            s_hostFrames[s_hostFrame].Reset();
            return;
        }

        // The renderer presents this frame, so the swapchain must exist and its first present be out of the way.
        FinishWindowSetup();
        RestoreSurface();
        BeforeSubmit?.Invoke();
        Material.SyncAll();

        HostFrame host = s_hostFrames[s_hostFrame];
        if (Device!.MainSwapchain is { } swapchain && WindowTarget is { } window && window.MainTexture.GpuTexture is { } source && swapchain.Framebuffer != null)
        {
            s_present ??= new WindowPresent();
            host.PresentTarget = swapchain.Framebuffer;
            host.PresentSource = source;
        }
        host.External = s_frameSubmitted;

        // A camera disposed after it queued its view this frame, as when entering play mode swaps the scene, leaves a dead view
        s_views.RemoveAll(static view => view.IsDisposed);
        // The renderer copies the views before SubmitFrame returns, so one array serves every frame
        int viewCount = s_views.Count;
        if (s_submittedViews.Length < viewCount)
            s_submittedViews = new RenderView[viewCount];
        s_views.CopyTo(s_submittedViews);

        s_time += deltaTime;
        long start = Stopwatch.GetTimestamp();
        using (Diagnostics.FrameStats.RenderWait.Scope())
        {
            Renderer.SubmitFrame(new FrameDesc
            {
                Views = s_submittedViews.AsMemory(0, viewCount),
                Time = new FrameTime { Time = s_time, DeltaTime = deltaTime, FrameIndex = FrameIndex },
                Started = s_frameStarted,
                Profilers = FrameProfilers?.Invoke(),
                Submitted = host.Submitted,
            });
        }
        s_frameStarted = null;
        s_frameSubmitted = null;
        LastFrameWaitMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        FrameIndex++;
        Array.Clear(s_submittedViews, 0, viewCount);
        s_views.Clear();
        // The previous frame's Submitted has run, since SubmitFrame waited for that frame
        s_hostFrame ^= 1;
        s_hostFrames[s_hostFrame].Reset();
        FlushDeferred();
    }

    /// <summary>A sampler for a description, made once and kept, for host pipelines binding textures by hand.</summary>
    public static Sampler GetSampler(SamplerDescription description)
    {
        lock (s_samplers)
        {
            if (!s_samplers.TryGetValue(description, out Sampler? sampler))
            {
                sampler = Device!.ResourceFactory.CreateSampler(description);
                s_samplers[description] = sampler;
            }
            return sampler;
        }
    }

    /// <summary>Records transfer work (updates, copies, mips) and waits for the GPU to finish it.</summary>
    public static void RunNow(Action<CommandBuffer> record, string name = "Prowl")
    {
        if (Device == null) return;
        Device.Record(record, name).Wait();
    }

    /// <summary>
    /// Reads a texture region back to the CPU, waiting for the copy. Rows are tightly packed in the texture's format, top
    /// row first. Empty when headless.
    /// </summary>
    public static byte[] ReadTexture(GTexture texture, uint mip = 0, uint layer = 0, TextureRegion? region = null)
    {
        if (Device == null) return [];
        TextureRegion r = region ?? new TextureRegion(0, 0, 0, Math.Max(texture.Width >> (int)mip, 1), Math.Max(texture.Height >> (int)mip, 1), Math.Max(texture.Depth >> (int)mip, 1), mip, layer);
        uint bytes = texture.Format.GetRegionSizeInBytes(r.Width, r.Height, r.Depth);
        using DeviceBuffer staging = Device.ResourceFactory.CreateBuffer(new BufferDescription(bytes, BufferUsage.Staging));
        return Readback(staging, cmd => cmd.CopyTextureToBuffer(texture, staging, 0, r));
    }

    /// <summary>Reads a buffer range back to the CPU, waiting for the copy. Empty when headless.</summary>
    public static byte[] ReadBuffer(DeviceBuffer buffer, uint offset = 0, uint size = 0)
    {
        if (Device == null) return [];
        if (size == 0) size = buffer.SizeInBytes - offset;
        using DeviceBuffer staging = Device.ResourceFactory.CreateBuffer(new BufferDescription(size, BufferUsage.Staging));
        return Readback(staging, cmd => cmd.CopyBuffer(buffer, offset, staging, 0, size));
    }

    private static byte[] Readback(DeviceBuffer staging, Action<CommandBuffer> copy)
    {
        Device!.Record(copy, "Readback").Wait();
        byte[] data = Device.Map<byte>(staging).ToArray();
        Device.Unmap(staging);
        return data;
    }

    /// <summary>
    /// Draws a mesh once per transform, in world space, for this frame only, so call it every frame the instances should
    /// show, from Update or anywhere before the scene renders. All of them are one instanced draw, culled as a whole by
    /// <paramref name="bounds"/>, or by the box around every instance when none is given. Each instance's colour, white
    /// where missing, multiplies the base colour and coverage of Lit, Unlit and Surface shaders. Draws into the current
    /// scene unless given one, and draws nothing while the mesh or material is still loading.
    /// </summary>
    public static void DrawMeshInstanced(Mesh mesh, Material material, ReadOnlySpan<Float4x4> transforms, ReadOnlySpan<Color> colors = default,
        ShadowCasting shadowCasting = ShadowCasting.On, int layer = 0, Scene? scene = null, AABB? bounds = null)
    {
        if (Renderer == null || transforms.IsEmpty || mesh.IsNotValid() || material.IsNotValid()) return;
        if (!mesh.IsLoaded || !material.IsLoaded)
        {
            mesh.RequestLoad();
            material.RequestLoad();
            return;
        }
        mesh.Upload();
        if (mesh.GpuIfLoaded is not { } gpuMesh || material.GpuMaterial is not { } gpuMaterial) return;
        if (scene.IsNotValid()) scene = Scene.Active;
        if (scene.Rendering.World is not { } world) return;

        var draw = new TransientDraw
        {
            Mesh = gpuMesh,
            Material = gpuMaterial,
            LayerMask = Rendering.RenderableState.LayerBit(layer),
            Flags = shadowCasting.ToFlags() | RenderableFlags.ReceiveShadows,
            InstanceBounds = bounds,
        };
        world.DrawTransient(draw, transforms, InstanceColors(colors, transforms.Length));
    }

    private static Float4[] s_instanceColors = [];

    // The colours as Graphite reads them, padded with white when there are fewer than instances
    private static ReadOnlySpan<Float4> InstanceColors(ReadOnlySpan<Color> colors, int instances)
    {
        ReadOnlySpan<Float4> given = System.Runtime.InteropServices.MemoryMarshal.Cast<Color, Float4>(colors);
        if (colors.IsEmpty || colors.Length >= instances) return given[..Math.Min(given.Length, instances)];
        if (s_instanceColors.Length < instances) s_instanceColors = new Float4[instances];
        given.CopyTo(s_instanceColors);
        s_instanceColors.AsSpan(given.Length, instances - given.Length).Fill(Float4.One);
        return s_instanceColors.AsSpan(0, instances);
    }

    /// <summary>Disposes a GPU object once the frames that may use it have finished.</summary>
    public static void DeferDispose(IDisposable? resource)
    {
        if (resource == null) return;
        if (Device == null) { resource.Dispose(); return; }
        lock (s_deferred) s_deferred.Add(resource);
    }

    private static readonly List<(ulong Frame, IDisposable Resource)> s_retiring = [];

    private static void FlushDeferred()
    {
        lock (s_deferred)
        {
            foreach (IDisposable resource in s_deferred)
                s_retiring.Add((FrameIndex, resource));
            s_deferred.Clear();
        }
        // A frame Graphite has finished extracting can still be executing, so wait two more submits
        for (int i = s_retiring.Count - 1; i >= 0; i--)
        {
            if (FrameIndex - s_retiring[i].Frame < 3) continue;
            try { s_retiring[i].Resource.Dispose(); }
            catch (Exception e) { Debug.LogError($"Disposing a GPU resource threw: {e.Message}"); }
            s_retiring.RemoveAt(i);
        }
    }

    internal static void Dispose()
    {
        if (Renderer == null) return;
        try
        {
            FinishWindowSetup();
        }
        catch (Exception e)
        {
            // There is no window to draw to, but everything else the device made still has to go.
            Debug.LogWarning($"The window's swapchain could not be created: {e.Message}");
        }
        Renderer.WaitForRenderThread();
        Device!.WaitForIdle();
        foreach ((_, IDisposable resource) in s_retiring) resource.Dispose();
        s_retiring.Clear();
        lock (s_deferred)
        {
            // Disposing a resource can defer others, so drain until nothing new arrives
            while (s_deferred.Count > 0)
            {
                IDisposable[] batch = [.. s_deferred];
                s_deferred.Clear();
                foreach (IDisposable resource in batch) resource.Dispose();
            }
        }
        foreach (Sampler sampler in s_samplers.Values) sampler.Dispose();
        s_samplers.Clear();
        s_present = null;
        s_hostGraph?.Dispose();
        s_hostGraph = null;
        if (s_windowTarget.IsValid()) s_windowTarget.Dispose();
        s_windowTarget = null;
        BuiltInShaders.Release();
        lock (s_libraryShaders) s_libraryShaders.Clear();
        s_views.Clear();
        foreach (HostFrame frame in s_hostFrames) frame.Reset();
        Debug.DisposeGizmoFeature();
        Renderer.Dispose();
        Renderer = null;
        SavePipelineCache();
        Device.Dispose();
        Device = null;
    }
}
