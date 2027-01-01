// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

using Prowl.Echo;
using Prowl.Graphite;
using Prowl.Graphite.Rendering;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Runtime.GUI.Designs;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GMaterial = Prowl.Graphite.Rendering.Material;
using GTexture = Prowl.Graphite.Texture;
using Material = Prowl.Runtime.Resources.Material;
using Shader = Prowl.Runtime.Resources.Shader;
using Texture2D = Prowl.Runtime.Resources.Texture2D;

namespace Prowl.Runtime.GUI;

/// <summary>Draws into the <see cref="PaperSurface"/> on the same GameObject, each frame it builds.</summary>
public interface IPaperSurfaceGui
{
    void OnSurfaceGui(Paper paper);
}

/// <summary>Where a <see cref="PaperSurface"/> canvas lives.</summary>
public enum PaperSurfaceSpace
{
    /// <summary>Placed in the scene as real geometry at the GameObject.</summary>
    World,

    /// <summary>
    /// Laid over everything a camera shows, filling its viewport. Not drawn in stereo views such as a headset's, where
    /// a <see cref="World"/> panel in front of the player is the way to show UI.
    /// </summary>
    Screen,
}

/// <summary>
/// A Paper canvas, placed in the scene as real geometry so text and shapes stay sharp at any distance, or laid over a
/// camera's picture. It builds in its own LateUpdate, in and out of play, from its <see cref="Screen"/>, then
/// <see cref="Gui"/> and every <see cref="IPaperSurfaceGui"/> on its GameObject, and draws as part of each view that
/// shows it: a world canvas in the scene, a screen canvas over every picture its camera draws, previews included. In the
/// world the canvas is <see cref="Size"/> canvas pixels, <see cref="PixelsPerUnit"/> of them to a world unit, seen from
/// both sides. Every surface shares one glyph atlas. Input reaches it through a <see cref="PaperInput"/>, in play only.
/// </summary>
[AddComponentMenu("UI/Paper Surface")]
[ExecuteAlways]
[ExecutionOrder(1000)]
[MovedFrom("Prowl.Runtime")]
public class PaperSurface : Component
{
    /// <summary>Whether the canvas is placed in the scene or over a camera's picture.</summary>
    public PaperSurfaceSpace Space = PaperSurfaceSpace.World;

    /// <summary>The camera a screen canvas covers, null for the scene's main camera.</summary>
    public Camera? TargetCamera;

    /// <summary>Screen pixels per canvas pixel on a screen canvas, above 1 to make the UI larger.</summary>
    [Range(0.25f, 4f)]
    public float ScreenScale = 1f;

    /// <summary>Where a screen canvas stacks among the others over the same picture, higher drawn on top and reached first.</summary>
    public int SortOrder;

    /// <summary>The designed screen played on the canvas, under whatever code draws on it. Go to screen moves it on to others.</summary>
    public Screen? Screen;

    /// <summary>Canvas pixels the design keeps clear on each edge, for notches or overscan: left, top, right, bottom.</summary>
    public Float4 SafeArea;

    /// <summary>The canvas size in canvas pixels, in the world.</summary>
    public Float2 Size = new(800, 600);

    /// <summary>Canvas pixels per world unit, so 1000 makes an 800 pixel wide canvas 0.8 units wide.</summary>
    public float PixelsPerUnit = 1000;

    /// <summary>The point of the canvas at the GameObject's position, 0 to 1 from its bottom left.</summary>
    public Float2 Pivot = new(0.5f, 0.5f);

    /// <summary>Draws over whatever is in front of it, for held tablets and tooltips.</summary>
    public bool AlwaysOnTop;

    /// <summary>Whether pointers can reach it.</summary>
    public bool ReceivesInput = true;

    /// <summary>
    /// How bright white on the canvas is, in nits. The canvas follows the camera's exposure like any lit surface, white at
    /// 20000 showing white at an exposure of EV100 14, daylight.
    /// </summary>
    public float Luminance = 20000;

    [SerializeField, HideInInspector] private float _curveDetail = 2f;

    /// <summary>
    /// How finely a world canvas cuts curves and rounded corners into segments, 0.25 to 8. 1 matches a canvas seen at its
    /// own pixel size, raise it for one seen larger, up close or in a headset, where facets would show.
    /// </summary>
    public float CurveDetail
    {
        get => _curveDetail;
        set => _curveDetail = Maths.Clamp(value, 0.25f, 8f);
    }

    /// <summary>Keeps the last built canvas, instead of building it, while no camera of the scene can see it in play.</summary>
    public bool PauseWhenUnseen = true;

    /// <summary>Called each frame the canvas builds, after the design draws.</summary>
    public event Action<Paper>? Gui;

    /// <summary>Raised when the design's Send event interaction fires, with the event's name.</summary>
    public event Action<string>? DesignEvent;

    /// <summary>A design event and the calls it makes when it fires, set up in the inspector.</summary>
    [Serializable]
    [MovedFrom("Prowl.Runtime")]
    public class EventAction
    {
        public string Event = string.Empty;
        public ProwlAction Action = new();
    }

    /// <summary>Calls made when the design sends an event, matched by the event's name.</summary>
    [HideInInspector]
    public List<EventAction> EventActions = [];

    [SerializeIgnore] private Paper? _paper;
    [SerializeIgnore] private SurfaceRenderer? _renderer;
    [SerializeIgnore] private Float2 _canvasSize;
    [SerializeIgnore] private PaperRenderer.UiView? _screenFrame;

    [SerializeIgnore] private Screen? _started, _showing;
    [SerializeIgnore] private readonly Dictionary<string, Screen> _known = [];
    [SerializeIgnore] private readonly Dictionary<string, BuiltScreen> _built = [];
    [SerializeIgnore] private BuiltScreen? _current;
    [SerializeIgnore] private DesignDocument? _document;
    [SerializeIgnore] private DesignRenderer? _designRenderer;
    [SerializeIgnore] private DesignAssets? _designAssets;

    // A screen as this surface built it, kept while the surface plays so what code changed in it survives going elsewhere and back
    private sealed class BuiltScreen(Screen screen, DesignDocument document, DesignAssets assets, int fingerprint)
    {
        public readonly Screen Screen = screen;
        public readonly DesignDocument Document = document;
        public readonly DesignAssets Assets = assets;
        public readonly DesignRenderer Renderer = new(assets);
        public readonly int Fingerprint = fingerprint;
    }
    [SerializeIgnore] private readonly RenderPass _pass = new();
    [SerializeIgnore] private UiRuntime? _runtime;

    private static readonly List<PaperSurface> s_active = [];
    private static readonly List<PaperSurface> s_sorted = [];
    private static Canvas? s_textHost;
    private static bool s_hooked;
    private static PaperRenderer? s_capture;
    private static readonly Dictionary<RenderWorld, ScreenFeature> s_screenFeatures = [];

    /// <summary>Every enabled surface, in every scene.</summary>
    public static IReadOnlyList<PaperSurface> Active => s_active;

    /// <summary>The surface's Paper, made on first use.</summary>
    public Paper Paper
    {
        get
        {
            if (_paper != null) return _paper;
            _renderer = new SurfaceRenderer(this);
            _paper = new Paper(_renderer, Size.X, Size.Y, SharedText);
            _paper.SetPointerAbsent();
            _paper.KeyboardNavigation = true;
            _paper.AutoFocus = true;
            _paper.OnCancel += Back;
            return _paper;
        }
    }

    // One atlas for every surface, created through a renderer that lives as long as the process
    private static TextRenderer SharedText => (s_textHost ??= new Canvas(new SurfaceRenderer(null), new FontAtlasSettings())).Text;

    public override void OnEnable()
    {
        if (!s_active.Contains(this)) s_active.Add(this);
        if (!s_hooked)
        {
            Graphics.BeforeSubmit += DrawAll;
            s_hooked = true;
        }
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        _renderer?.ReleaseMaterials();
        _screenFrame?.Release();
        _screenFrame = null;
    }

    public override void LateUpdate()
    {
        Scene scene = GameObject.Scene;
        // Outside play the surface follows edits to its screens as they are made; in play it keeps what it built until told to rebuild
        if (!scene.IsPlaying && _current != null && _current.Screen.Fingerprint() != _current.Fingerprint) Rebuild();
        if (scene.IsPlaying && Space == PaperSurfaceSpace.World && PauseWhenUnseen && _paper != null && !SeenByAnyCamera(scene)) return;
        try { Build(); }
        catch (Exception e) { Report("building", e); }
    }

    // Whether an enabled camera of the scene can see the canvas: split screen players, render texture cameras and headsets count too
    private bool SeenByAnyCamera(Scene scene)
    {
        bool any = false;
        foreach (Camera camera in scene.Cameras)
        {
            if (camera.IsNotValid() || !camera.EnabledInHierarchy) continue;
            any = true;
            if (SeenBy(camera)) return true;
        }
        return !any;
    }

    // Whether the canvas's bounding sphere, grown a little for a headset's wider eyes, is in the camera's last frustum
    private bool SeenBy(Camera? camera)
    {
        if (camera.IsNotValid()) return true;
        Float4x4 projection = camera.ProjectionMatrix;
        if (projection.Equals(default(Float4x4))) return true;

        Double3 center = WorldCenter();
        Float3 scale = Transform.LossyScale;
        float radius = Float2.Length(Size) * 0.5f / Maths.Max(PixelsPerUnit, 1e-4f) * Maths.Max(scale.X, Maths.Max(scale.Y, scale.Z));
        Frustum frustum = Frustum.FromMatrix(projection * camera.ViewMatrix);
        return frustum.Intersects(new Sphere(new Float3((float)center.X, (float)center.Y, (float)center.Z), radius * 1.5f));
    }

    private void Build()
    {
        Paper paper = Paper;
        bool screen = Space == PaperSurfaceSpace.Screen;
        float scale = screen ? Maths.Max(ScreenScale, 0.01f) : 1f;
        _canvasSize = screen ? (Float2)ScreenPixels() / scale : new Float2(Maths.Max(Size.X, 1f), Maths.Max(Size.Y, 1f));
        paper.SetResolution(_canvasSize.X, _canvasSize.Y);
        paper.BeginFrame(Time.UnscaledDeltaTime, scale);
        paper.Canvas.SetAntiAlias(screen);
        paper.Canvas.CurveDetail = screen ? 1f : _curveDetail;
        // A throw part way still ends the frame, so the surface keeps drawing and taking input
        try { BuildContent(paper, _canvasSize); }
        finally { paper.EndFrame(); }
    }

    private void BuildContent(Paper paper, Float2 size)
    {
        try { DrawDesign(paper, size); }
        catch (Exception e) { Report("drawing its screen", e); }
        if (Gui != null)
            foreach (Action<Paper> handler in Delegate.EnumerateInvocationList(Gui))
            {
                try { handler(paper); }
                catch (Exception e) { Report("running a Gui handler", e); }
            }
        if (GameObject.GetComponents() is not IReadOnlyList<Component> components) return;
        for (int i = 0; i < components.Count; i++)
        {
            Component component = components[i];
            if (component is not IPaperSurfaceGui gui || !component.EnabledInHierarchy) continue;
            try { gui.OnSurfaceGui(paper); }
            catch (Exception e) { Report($"running {component.GetType().Name}.OnSurfaceGui", e); }
        }
    }

    // Logs each different failure once, so a new one still shows after an earlier one
    private void Report(string doing, Exception e)
        => Debug.LogErrorOnce($"PaperSurface.{InstanceID}.{doing}.{e.GetType().Name}.{e.Message}", $"Paper surface '{GameObject.Name}' threw while {doing}: {e}");

    private void DrawDesign(Paper paper, Float2 size)
    {
        if (!EnsureScreen(out DesignDocument? document, out UiRuntime? runtime)) return;
        DesignScreen screen = document.Screens[0];

        _pass.Design = false;
        _pass.Animate = true;
        _pass.PaperNavigation = true;
        _pass.Screen = screen;
        _pass.Runtime = runtime;
        _pass.Variables = runtime.Variables;
        _pass.DeviceWidth = size.X;
        _pass.DeviceHeight = size.Y;
        _pass.Safe = SafeArea / Maths.Max(0.01f, screen.ScaleFor(size.X, size.Y));

        using (paper.Box("paperSurfaceDesign").PositionType(PositionType.SelfDirected).AnchorLeft(0).AnchorTop(0).Width(size.X).Height(size.Y).Enter())
            _designRenderer!.RenderScreen(paper, document, _pass);
    }

    // Starts over when another screen is assigned, and follows Go to screen and Back to other screen assets, each built
    // once and kept
    private bool EnsureScreen([NotNullWhen(true)] out DesignDocument? document, [NotNullWhen(true)] out UiRuntime? runtime)
    {
        document = null;
        runtime = null;
        if (Screen.IsNotValid())
        {
            _started = null;
            _showing = null;
            _document = null;
            return false;
        }

        if (!ReferenceEquals(_started, Screen) || _runtime == null)
        {
            _started = Screen;
            _showing = null;
            _known.Clear();
            _built.Clear();
            Screen.Reachable();
            _runtime = new UiRuntime();
            _runtime.OnEvent += RaiseDesignEvent;
            _runtime.CanNavigate = id => Resolve(id).IsValid();
            _runtime.Reset(Screen.ScreenId);
        }

        if (_showing.IsNotValid() || _showing.ScreenId != _runtime.ScreenId)
        {
            Screen? next = Resolve(_runtime.ScreenId);
            if (next.IsNotValid())
            {
                Debug.LogWarningOnce($"PaperSurface.Navigate.{InstanceID}.{_runtime.ScreenId}", $"Paper surface '{GameObject.Name}' was sent to a screen it cannot find.");
                next = _showing.IsValid() ? _showing : Screen;
                if (_runtime.History.Count > 0 && _runtime.History.Peek() == next.ScreenId) _runtime.History.Pop();
                _runtime.ScreenId = next.ScreenId;
            }
            Load(next);
        }

        document = _document!;
        runtime = _runtime;
        return true;
    }

    private void Load(Screen screen)
    {
        _showing = screen;
        _known[screen.ScreenId] = screen;
        if (!_built.TryGetValue(screen.ScreenId, out BuiltScreen? built))
        {
            DesignDocument document = screen.BuildDocument(live: false);
            ComponentSync.Sync(document);
            document.Reindex();
            built = new BuiltScreen(screen, document, screen.BuildAssets(), screen.Fingerprint());
            _built[screen.ScreenId] = built;
        }
        _current = built;
        _document = built.Document;
        _designAssets = built.Assets;
        _designRenderer = built.Renderer;
    }

    // A screen by id among those reachable from the assigned one, or shown from code
    private Screen? Resolve(string id)
    {
        if (_known.TryGetValue(id, out Screen? known) && known.IsValid()) return known;
        foreach (Screen screen in Screen!.Reachable())
            if (screen.ScreenId == id) return screen;
        if (_showing.IsValid())
            foreach (Screen screen in _showing.Reachable())
                if (screen.ScreenId == id) return screen;
        return null;
    }

    private void RaiseDesignEvent(string name)
    {
        foreach (EventAction entry in EventActions)
        {
            if (entry.Event != name) continue;
            try { entry.Action.Invoke(); }
            catch (Exception e) { Report($"running the calls for the event {name}", e); }
        }
        if (DesignEvent == null) return;
        foreach (Action<string> handler in DesignEvent.GetInvocationList())
        {
            try { handler(name); }
            catch (Exception e) { Report($"handling the event {name}", e); }
        }
    }

    /// <summary>Plays the assigned screen from the start again, its variables back to their defaults.</summary>
    public void Restart() => _started = null;

    /// <summary>
    /// Builds the screens again from their assets, dropping what code changed in them, for after editing the assets in
    /// play. Variable values, the screen showing and the Back history stay. Outside play this happens by itself.
    /// </summary>
    public void Rebuild()
    {
        _built.Clear();
        _current = null;
        _showing = null;
    }

    /// <summary>The screen showing, null without one.</summary>
    public Screen? CurrentScreen => EnsureScreen(out _, out _) ? _showing : null;

    /// <summary>Switches straight to another screen, remembering the current one for <see cref="Back"/>. Variables keep their values.</summary>
    public void ShowScreen(Screen screen)
    {
        if (screen.IsNotValid() || !EnsureScreen(out DesignDocument? document, out UiRuntime? runtime)) return;
        _known[screen.ScreenId] = screen;
        runtime.Run(document, new Interaction { Action = InteractionAction.NavigateTo, Target = screen.ScreenId }, null);
    }

    /// <summary>Returns to the screen shown before the current one.</summary>
    public void Back()
    {
        if (EnsureScreen(out DesignDocument? document, out UiRuntime? runtime))
            runtime.Run(document, new Interaction { Action = InteractionAction.Back }, null);
    }

    /// <summary>Feeds a value to a variable by name, converted to its type when the screen showing declares it. Warns once for a name it does not declare.</summary>
    public void SetVariable(string name, object value)
    {
        if (!EnsureScreen(out DesignDocument? document, out UiRuntime? runtime)) return;
        var (_, definition) = VariableStore.Find(document, null, name);
        if (definition == null)
            Debug.LogWarningOnce($"PaperSurface.Variable.{InstanceID}.{name}",
                $"Paper surface '{GameObject.Name}' set the variable '{name}', which its screen does not declare, so nothing shows it. Declare it under Game variables in the designer, or set a layer's own variables through UILayer.SetVariable.");
        runtime.Variables.SetGlobal(name, definition == null ? value : VariableStore.Coerce(value, definition));
    }

    /// <summary>The current value of a variable by name, null when the screen showing does not declare it.</summary>
    public object? GetVariable(string name)
        => EnsureScreen(out DesignDocument? document, out UiRuntime? runtime) ? runtime.Variables.GetGlobal(document, name) : null;

    /// <summary>Moves focus like a d-pad or Tab. Takes effect when the surface next builds.</summary>
    public void Navigate(NavigationDirection direction) => Paper.Navigate(direction);

    /// <summary>Activates the focused element like a click, as a confirm button does. Takes effect when the surface next builds.</summary>
    public void Submit() => Paper.Submit();

    /// <summary>Backs out, as a cancel button does: leaves a text field, or goes back a screen. Takes effect when the surface next builds.</summary>
    public void Cancel() => Paper.Cancel();

    /// <summary>The screen surface of a scene keys and gamepads go to when none was clicked: the one drawn on top that takes input.</summary>
    internal static PaperSurface? TopScreen(Scene scene)
    {
        List<PaperSurface> sorted = Sorted();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            PaperSurface surface = sorted[i];
            if (surface.IsValid() && surface.EnabledInHierarchy && surface.ReceivesInput && surface.Space == PaperSurfaceSpace.Screen
                && ReferenceEquals(surface.GameObject.Scene, scene) && surface.Screen.IsValid())
                return surface;
        }
        return null;
    }

    /// <summary>
    /// The top layer of the screen showing, for reading and changing what is shown from code. Changes apply to what
    /// this surface plays, never to the Screen asset, and last until the screen changes or is edited.
    /// </summary>
    public UILayer? Root => EnsureScreen(out DesignDocument? document, out _) ? new UILayer(this, document.Screens[0].Root) : null;

    /// <summary>A layer of the screen showing by its path of layer names, such as "Inventory/Slot", null when there is none.</summary>
    public UILayer? Find(string path) => Root?.Find(path);

    // Forgets what the surface remembered about a subtree code removed
    internal void Forget(DesignNode removed)
    {
        _runtime?.Forget(removed);
        _pass.Forget(removed);
    }

    // What the screen showing is played from, for layer handles
    internal bool TryPlaying([NotNullWhen(true)] out DesignDocument? document, [NotNullWhen(true)] out UiRuntime? runtime, [NotNullWhen(true)] out DesignAssets? assets)
    {
        bool playing = EnsureScreen(out document, out runtime);
        assets = _designAssets;
        return playing && assets != null;
    }

    private Camera? ScreenCamera => TargetCamera.IsValid() ? TargetCamera : GameObject.Scene.MainCamera;

    // The pixel size of the camera's picture a screen canvas covers: its viewport of where it last drew, else of the window
    private Int2 ScreenPixels()
    {
        Camera? camera = ScreenCamera;
        Int2 target;
        if (camera.IsValid() && camera.LastTarget is { } last && last.IsValid()) target = new Int2(last.Width, last.Height);
        else if (Window.IsCreated) target = new Int2(Window.FramebufferSize.X, Window.FramebufferSize.Y);
        else return new Int2((int)Maths.Max(Size.X, 1f), (int)Maths.Max(Size.Y, 1f));
        Float4 viewport = ViewportOf(camera);
        return new Int2(Maths.Max((int)Maths.Round(target.X * viewport.Z), 1), Maths.Max((int)Maths.Round(target.Y * viewport.W), 1));
    }

    private static Float4 ViewportOf(Camera? camera) => camera.IsValid() ? camera.ViewportRect : new Float4(0, 0, 1, 1);

    // Every enabled surface by SortOrder, ties kept in the order they were enabled
    private static List<PaperSurface> Sorted()
    {
        s_sorted.Clear();
        foreach (PaperSurface surface in s_active)
        {
            int at = s_sorted.Count;
            while (at > 0 && s_sorted[at - 1].SortOrder > surface.SortOrder) at--;
            s_sorted.Insert(at, surface);
        }
        return s_sorted;
    }

    // Lets the assembly unload: drops the frame hook, the screen features added to worlds and the capture renderer
    internal static void Unhook()
    {
        Graphics.BeforeSubmit -= DrawAll;
        s_hooked = false;
        foreach ((RenderWorld world, ScreenFeature feature) in s_screenFeatures)
        {
            world.Features.Remove(feature);
            feature.Release();
        }
        s_screenFeatures.Clear();
        s_capture?.Dispose();
        s_capture = null;
    }

    private static void DrawAll()
    {
        foreach (ScreenFeature feature in s_screenFeatures.Values) feature.ClearPending();

        foreach (PaperSurface surface in Sorted())
        {
            if (surface.IsNotValid() || !surface.EnabledInHierarchy || surface._renderer == null) continue;
            if (surface.GameObject.Scene is not { } scene || scene.IsNotValid() || scene.Rendering.World is not { } world) continue;
            try
            {
                if (surface.Space == PaperSurfaceSpace.Screen) surface.QueueScreen(world);
                else surface._renderer.Draw(world);
            }
            catch (Exception e) { Debug.LogErrorOnce($"PaperSurface.Draw.{surface.InstanceID}", $"Paper surface '{surface.GameObject.Name}' failed to draw: {e}"); }
        }

        List<RenderWorld>? unused = null;
        foreach ((RenderWorld world, ScreenFeature feature) in s_screenFeatures)
            if (feature.Pending.Count == 0 && !feature.Used) (unused ??= []).Add(world);
        if (unused == null) return;
        foreach (RenderWorld world in unused)
        {
            ScreenFeature feature = s_screenFeatures[world];
            world.Features.Remove(feature);
            feature.Release();
            s_screenFeatures.Remove(world);
        }
    }

    // Hands the last built screen frame to every view of this frame showing what the surface's camera sees
    private void QueueScreen(RenderWorld world)
    {
        if (!s_screenFeatures.TryGetValue(world, out ScreenFeature? feature))
        {
            feature = new ScreenFeature(Graphics.Renderer!);
            world.Features.Add(feature);
            s_screenFeatures[world] = feature;
        }
        feature.Used = true;
        if (_screenFrame == null || ScreenCamera is not { } camera || camera.IsNotValid()) return;

        foreach (RenderView view in Graphics.FrameViews)
        {
            if (view.World != world || !camera.DrewView(view)) continue;
            feature.PendingFor(view).Add(_screenFrame);
        }
    }

    private PaperRenderer.UiView? CaptureScreen(Canvas canvas, IReadOnlyList<DrawCall> drawCalls)
    {
        if (s_capture == null)
        {
            s_capture = new PaperRenderer();
            s_capture.Initialize(1, 1);
        }
        return s_capture.Capture(canvas, drawCalls);
    }

    /// <summary>
    /// Draws the screen canvases over each picture their camera draws, after post processing, so every host showing that
    /// picture sees them, the editor's game view and camera previews included.
    /// </summary>
    private sealed class ScreenFeature : RenderFeature
    {
        public readonly Dictionary<RenderView, List<PaperRenderer.UiView>> Pending = [];
        private readonly Stack<List<PaperRenderer.UiView>> _freeLists = [];
        public bool Used;

        public void ClearPending()
        {
            foreach (List<PaperRenderer.UiView> frames in Pending.Values)
            {
                frames.Clear();
                _freeLists.Push(frames);
            }
            Pending.Clear();
        }

        public List<PaperRenderer.UiView> PendingFor(RenderView view)
        {
            if (!Pending.TryGetValue(view, out List<PaperRenderer.UiView>? frames))
                Pending[view] = frames = _freeLists.Count > 0 ? _freeLists.Pop() : [];
            return frames;
        }
        private Dictionary<RenderView, PaperRenderer.UiView[]> _current = [];
        private readonly FullscreenProgram _copy;
        // A pass per view, each keeping a blur chain built for its view's size, dropped once its view stops drawing. Render thread only.
        private readonly Dictionary<RenderView, (PaperRenderer.UiPass Pass, ulong Frame)> _passes = [];
        private readonly List<RenderView> _stalePasses = [];

        public ScreenFeature(Renderer renderer) : base(RenderSlot.Ui, order: 10, runsOn: ViewKinds.Game | ViewKinds.RenderTexture | ViewKinds.Preview)
            => _copy = renderer.SharedPrograms.Copy(this);

        public override void Extract()
        {
            var current = new Dictionary<RenderView, PaperRenderer.UiView[]>(Pending.Count);
            foreach ((RenderView view, List<PaperRenderer.UiView> frames) in Pending)
            {
                foreach (PaperRenderer.UiView frame in frames) frame.Retain();
                current[view] = [.. frames];
            }
            _current = current;
            Used = false;
        }

        public override bool IsActive(in FeatureView view) => view.LayerCount == 1 && view.RenderView != null && _current.ContainsKey(view.RenderView);

        public override void Setup(FeatureBuilder builder, in FeatureView view) => builder.WriteColor();

        public override void Render(FeatureContext context)
        {
            context.Fullscreen(_copy);
            if (context.View.RenderView is not { } view || !_current.TryGetValue(view, out PaperRenderer.UiView[]? frames)) return;
            if (context.OutputFramebuffer is not { } output) return;
            bool linear = !context.DisplayEncoded && context.Color?.Format is PixelFormat.R8_G8_B8_A8_UNorm_SRgb or PixelFormat.B8_G8_R8_A8_UNorm_SRgb
                or PixelFormat.R16_Float or PixelFormat.R16_G16_Float or PixelFormat.R16_G16_B16_A16_Float or PixelFormat.R11_G11_B10_Float
                or PixelFormat.R32_Float or PixelFormat.R32_G32_Float or PixelFormat.R32_G32_B32_A32_Float;
            foreach (PaperRenderer.UiView frame in frames)
            {
                try { PassFor(view).Draw(context.Graph, frame, output, context.Color, linear); }
                finally { frame.Release(); }
            }
        }

        private PaperRenderer.UiPass PassFor(RenderView view)
        {
            ulong frame = Graphics.FrameIndex;
            PaperRenderer.UiPass pass = _passes.TryGetValue(view, out var entry) ? entry.Pass : new PaperRenderer.UiPass(null);
            _passes[view] = (pass, frame);

            _stalePasses.Clear();
            foreach ((RenderView other, (PaperRenderer.UiPass _, ulong used)) in _passes)
                if (frame - used > 240) _stalePasses.Add(other);
            foreach (RenderView other in _stalePasses)
            {
                Graphics.DeferDispose(_passes[other].Pass);
                _passes.Remove(other);
            }
            return pass;
        }

        public void Release()
        {
            foreach ((PaperRenderer.UiPass pass, ulong _) in _passes.Values) Graphics.DeferDispose(pass);
            _passes.Clear();
        }
    }

    /// <summary>
    /// Where a point on what a camera shows, 0 to 1 across its target from the top left, lands on this canvas when it is a
    /// screen canvas over that camera, in canvas pixels.
    /// </summary>
    public bool TryProjectScreen(Camera camera, Float2 screenPoint, out Float2 canvasPoint)
    {
        Float4 viewport = ViewportOf(camera);
        canvasPoint = (screenPoint - new Float2(viewport.X, viewport.Y)) / new Float2(Maths.Max(viewport.Z, 1e-4f), Maths.Max(viewport.W, 1e-4f)) * _canvasSize;
        return Space == PaperSurfaceSpace.Screen && _paper != null && ReferenceEquals(ScreenCamera, camera);
    }

    /// <summary>The screen canvas over a camera that a point on its picture lands on something drawn or interactive on, the topmost first.</summary>
    public static bool RaycastScreen(Scene scene, Camera camera, Float2 screenPoint, out PaperSurface? surface, out Float2 canvasPoint)
    {
        List<PaperSurface> sorted = Sorted();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            PaperSurface candidate = sorted[i];
            if (candidate.IsNotValid() || !candidate.EnabledInHierarchy || !candidate.ReceivesInput || !ReferenceEquals(candidate.GameObject.Scene, scene)) continue;
            if (!candidate.TryProjectScreen(camera, screenPoint, out canvasPoint) || !candidate.Contains(canvasPoint) || !candidate._paper!.HitsElement(canvasPoint)) continue;
            surface = candidate;
            return true;
        }
        surface = null;
        canvasPoint = Float2.Zero;
        return false;
    }

    /// <summary>
    /// Where a world space ray crosses the canvas plane, from either side, in canvas pixels, and how far along the ray.
    /// The point may lie outside the canvas, for a drag that left it.
    /// </summary>
    public bool TryProjectRay(Ray ray, out Float2 canvasPoint, out float distance)
    {
        canvasPoint = Float2.Zero;
        distance = 0f;
        if (Space == PaperSurfaceSpace.Screen) return false;
        Float4x4 toLocal = Transform.LocalToWorldMatrix.Invert();
        Float3 origin = Float4x4.TransformPoint(ray.Origin, toLocal);
        Float3 direction = Float4x4.TransformPoint(ray.Origin + ray.Direction, toLocal) - origin;
        if (Maths.Abs(direction.Z) < 1e-9f) return false;

        distance = -origin.Z / direction.Z;
        if (distance < 0f) return false;

        Float3 local = origin + direction * distance;
        float unit = Maths.Max(PixelsPerUnit, 1e-4f);
        canvasPoint = new Float2(local.X * unit + Pivot.X * Size.X, (1f - Pivot.Y) * Size.Y - local.Y * unit);
        return true;
    }

    /// <summary>
    /// A world space point dropped onto the canvas plane, in canvas pixels, and how far it is in front of the canvas in
    /// world units, negative behind. The front is the side a camera looking down the GameObject's forward axis sees.
    /// </summary>
    public void ProjectPoint(Float3 point, out Float2 canvasPoint, out float depth)
    {
        Float3 local = Float4x4.TransformPoint(point, Transform.LocalToWorldMatrix.Invert());
        float unit = Maths.Max(PixelsPerUnit, 1e-4f);
        canvasPoint = new Float2(local.X * unit + Pivot.X * Size.X, (1f - Pivot.Y) * Size.Y - local.Y * unit);
        depth = Float3.Dot(point - Transform.Position, -Transform.Forward);
    }

    /// <summary>The world space point of a place on the canvas, in canvas pixels.</summary>
    public Float3 CanvasToWorld(Float2 canvasPoint)
    {
        float unit = Maths.Max(PixelsPerUnit, 1e-4f);
        Float3 local = new((canvasPoint.X - Pivot.X * Size.X) / unit, ((1f - Pivot.Y) * Size.Y - canvasPoint.Y) / unit, 0f);
        return Float4x4.TransformPoint(local, Transform.LocalToWorldMatrix);
    }

    /// <summary>Whether a place on the canvas, in canvas pixels, lies within its bounds.</summary>
    public bool Contains(Float2 canvasPoint)
    {
        Float2 size = Space == PaperSurfaceSpace.Screen ? _canvasSize : Size;
        return canvasPoint.X >= 0f && canvasPoint.Y >= 0f && canvasPoint.X <= size.X && canvasPoint.Y <= size.Y;
    }

    /// <summary>Whether a world space ray lands on something drawn or interactive on the canvas, as last built.</summary>
    public bool TryRaycast(Ray ray, out Float2 canvasPoint, out float distance)
    {
        if (!ReceivesInput || _paper == null || !TryProjectRay(ray, out canvasPoint, out distance))
        {
            canvasPoint = Float2.Zero;
            distance = 0f;
            return false;
        }
        return Contains(canvasPoint) && _paper.HitsElement(canvasPoint);
    }

    /// <summary>The nearest enabled surface of a scene a world space ray lands on, and where.</summary>
    public static bool Raycast(Scene scene, Ray ray, out PaperSurface? surface, out Float2 canvasPoint, out float distance)
    {
        surface = null;
        canvasPoint = Float2.Zero;
        distance = float.MaxValue;
        foreach (PaperSurface candidate in s_active)
        {
            if (candidate.IsNotValid() || !candidate.EnabledInHierarchy || !ReferenceEquals(candidate.GameObject.Scene, scene)) continue;
            if (!candidate.TryRaycast(ray, out Float2 point, out float t) || t >= distance) continue;
            surface = candidate;
            canvasPoint = point;
            distance = t;
        }
        return surface.IsValid();
    }

    // The canvas centre in world space, what the surface sorts by among other transparents
    private Double3 WorldCenter()
    {
        Float2 offset = (new Float2(0.5f, 0.5f) - Pivot) * Size / Maths.Max(PixelsPerUnit, 1e-4f);
        Float3 p = Float4x4.TransformPoint(new Float3(offset.X, offset.Y, 0), Transform.LocalToWorldMatrix);
        return new Double3(p.X, p.Y, p.Z);
    }

    /// <summary>
    /// Turns a frame of Quill draw calls into scene geometry, kept and drawn again every frame until the next build.
    /// Canvas pixels become local units here, so the shader only applies the object transform.
    /// </summary>
    private sealed class SurfaceRenderer(PaperSurface? owner) : ICanvasRenderer
    {
        private const ViewKinds DrawnIn = ViewKinds.Game | ViewKinds.SceneView | ViewKinds.RenderTexture | ViewKinds.Preview;

        private struct Call
        {
            public int FirstVertex, VertexCount, FirstIndex, IndexCount;
            public ChildKey Key;
            public Float4 Custom0, Custom1;
            public object? FontAtlas;
        }

        private Float3[] _positions = new Float3[256];
        private uint[] _colors = new uint[256];
        private Float2[] _uv0 = new Float2[256], _uv1 = new Float2[256];
        private uint[] _indices = new uint[512];
        private readonly List<Call> _calls = [];
        private int _vertexCount, _indexCount;

        private Material? _material, _blurMaterial;
        private bool? _depthTest;
        private readonly Dictionary<ChildKey, Child> _children = [];
        private readonly List<ChildKey> _stale = [];
        private SortGroupLevel _level;
        private SortGroupLevel[]? _groups;

        public bool SupportsBackdropBlur => true;

        public object CreateTexture(uint width, uint height)
        {
            var texture = new Texture2D(width, height) { Name = "Paper Surface Texture" };
            texture.SetWrap(WrapMode.Clamp);
            return texture;
        }

        public Int2 GetTextureSize(object texture)
        {
            if (texture is GTexture raw) return new Int2((int)raw.Width, (int)raw.Height);
            if (texture is not Texture2D tex) throw new ArgumentException("Invalid texture type");
            return new Int2((int)tex.Width, (int)tex.Height);
        }

        public void SetTextureData(object texture, IntRect bounds, byte[] data)
        {
            if (texture is not Texture2D tex) throw new ArgumentException("Invalid texture type");
            tex.SetData(new Memory<byte>(data), bounds.Min.X, bounds.Min.Y, (uint)bounds.Size.X, (uint)bounds.Size.Y);
        }

        public void DestroyTexture(object texture)
        {
            if (texture is Texture2D tex && tex.IsValid()) tex.Dispose();
        }

        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls)
        {
            if (owner.IsNotValid()) return;
            _calls.Clear();
            _vertexCount = 0;
            _indexCount = 0;
            // The surface lets go of its last frame, which stays alive while a view still has it to draw
            owner._screenFrame?.Release();
            owner._screenFrame = null;

            if (owner.Space == PaperSurfaceSpace.Screen)
            {
                owner._screenFrame = owner.CaptureScreen(canvas, drawCalls);
                return;
            }

            float scale = canvas.FramebufferScale;
            float unit = 1f / (Maths.Max(owner.PixelsPerUnit, 1e-4f) * scale);
            float left = owner.Pivot.X * owner.Size.X * scale;
            float top = (1f - owner.Pivot.Y) * owner.Size.Y * scale;

            ReadOnlySpan<Vertex> vertices = canvas.Vertices;
            ReadOnlySpan<uint> indices = canvas.Indices;
            int indexOffset = 0;
            for (int c = 0; c < drawCalls.Count; c++)
            {
                DrawCall drawCall = drawCalls[c];
                int count = drawCall.ElementCount;
                if (count <= 0 || indexOffset + count > indices.Length)
                {
                    indexOffset += Math.Max(count, 0);
                    continue;
                }

                ReadOnlySpan<uint> callIndices = indices.Slice(indexOffset, count);
                indexOffset += count;
                uint first = uint.MaxValue, last = 0;
                foreach (uint index in callIndices)
                {
                    first = Math.Min(first, index);
                    last = Math.Max(last, index);
                }
                if (last >= vertices.Length) continue;

                int vertexCount = (int)(last - first + 1);
                EnsureCapacity(_vertexCount + vertexCount, _indexCount + count);
                for (int v = 0; v < vertexCount; v++)
                {
                    ref readonly Vertex source = ref vertices[(int)first + v];
                    int at = _vertexCount + v;
                    _positions[at] = new Float3((source.X - left) * unit, (top - source.Y) * unit, 0f);
                    _colors[at] = source.R | ((uint)source.G << 8) | ((uint)source.B << 16) | ((uint)source.A << 24);
                    _uv0[at] = new Float2(source.U, source.V);
                    _uv1[at] = new Float2(source.X, source.Y);
                }
                for (int i = 0; i < count; i++)
                    _indices[_indexCount + i] = callIndices[i] - first;

                drawCall.GetScissor(scale, out Float4 scissorTransform, out Float2 scissorTranslation, out Float2 scissorExtent);
                drawCall.GetBrushTransform(scale, out Float4 brushTransform, out Float2 brushTranslation);
                drawCall.GetTextureTransform(scale, out Float4 textureTransform, out Float2 textureTranslation);
                drawCall.GetTextEffect(out Float4 outlineColor, out Float4 shadowColor, out Float4 textEffect);
                Brush brush = drawCall.Brush;
                _calls.Add(new Call
                {
                    FirstVertex = _vertexCount,
                    VertexCount = vertexCount,
                    FirstIndex = _indexCount,
                    IndexCount = count,
                    Custom0 = scissorTransform,
                    Custom1 = new Float4(scissorTranslation.X, scissorTranslation.Y, scissorExtent.X, scissorExtent.Y),
                    FontAtlas = drawCall.FontAtlas,
                    Key = new ChildKey(
                        drawCall.Texture, drawCall.FontAtlas, (int)brush.Type,
                        brushTransform, new Float4(brushTranslation.X, brushTranslation.Y, 0, 0),
                        ToLinear(brush.Color1), ToLinear(brush.Color2),
                        new Float4(brush.Point1.X, brush.Point1.Y, brush.Point2.X, brush.Point2.Y),
                        new Float4(brush.CornerRadii, brush.Feather, 0, 0),
                        textureTransform, new Float4(textureTranslation.X, textureTranslation.Y, 0, 0),
                        brush.BackdropBlur, PremultipliedToLinear(outlineColor), PremultipliedToLinear(shadowColor), textEffect),
                });
                _vertexCount += vertexCount;
                _indexCount += count;
            }
        }

        private void EnsureCapacity(int vertices, int indices)
        {
            if (vertices > _positions.Length)
            {
                int size = Math.Max(vertices, _positions.Length * 2);
                Array.Resize(ref _positions, size);
                Array.Resize(ref _colors, size);
                Array.Resize(ref _uv0, size);
                Array.Resize(ref _uv1, size);
            }
            if (indices > _indices.Length)
                Array.Resize(ref _indices, Math.Max(indices, _indices.Length * 2));
        }

        // Straight display colour as premultiplied linear
        private static Float4 ToLinear(Color32 color)
        {
            float a = color.A / 255f;
            return new(DecodeSrgb(color.R / 255f) * a, DecodeSrgb(color.G / 255f) * a, DecodeSrgb(color.B / 255f) * a, a);
        }

        private static Float4 PremultipliedToLinear(Float4 c)
        {
            if (c.W <= 0f) return default;
            return new(DecodeSrgb(c.X / c.W) * c.W, DecodeSrgb(c.Y / c.W) * c.W, DecodeSrgb(c.Z / c.W) * c.W, c.W);
        }

        private static float DecodeSrgb(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

        /// <summary>Draws the last built frame into a world. Main thread, before the frame is submitted.</summary>
        public void Draw(RenderWorld world)
        {
            if (owner.IsNotValid() || _calls.Count == 0) return;
            if (!ParentMaterials(out GMaterial? plain, out GMaterial? frosted)) return;

            object currentAtlas = SharedText.FontEngine.Texture;
            Double4x4 transform = (Double4x4)owner.Transform.LocalToWorldMatrix;
            uint layer = RenderableState.LayerBit(owner.GameObject.LayerIndex);
            RenderableFlags flags = RenderableState.ViewFlagsFor(owner.GameObject);
            SortGroupLevel[] groups = Groups(owner.WorldCenter());

            for (int i = 0; i < _calls.Count; i++)
            {
                Call call = _calls[i];

                // The atlas was replaced since this frame was built, its glyph UVs no longer match it
                if (call.FontAtlas != null && !ReferenceEquals(call.FontAtlas, currentAtlas)) continue;
                if (ChildFor(call.Key.BackdropBlur > 0f ? frosted! : plain!, call.Key) is not { } material) continue;

                world.DrawTransient(new TransientDraw
                {
                    Positions = _positions.AsMemory(call.FirstVertex, call.VertexCount),
                    Colors = _colors.AsMemory(call.FirstVertex, call.VertexCount),
                    UV0 = _uv0.AsMemory(call.FirstVertex, call.VertexCount),
                    UV1 = _uv1.AsMemory(call.FirstVertex, call.VertexCount),
                    Indices = _indices.AsMemory(call.FirstIndex, call.IndexCount),
                    Material = material,
                    Transform = transform,
                    LayerMask = layer,
                    Flags = flags,
                    Custom0 = call.Custom0,
                    Custom1 = call.Custom1,
                    ObjectId = (uint)owner.InstanceID,
                    Sort = new TransparentOrder(i, groups),
                    Views = DrawnIn,
                });
            }
            SweepChildren();
        }

        // The surface as one sort group at its centre, so its calls draw together in order
        private SortGroupLevel[] Groups(Double3 center)
        {
            SortGroupLevel level = new(0, (uint)owner!.InstanceID, center);
            if (_groups == null || level != _level)
            {
                _level = level;
                _groups = [level];
            }
            return _groups;
        }

        // The plain material, and the frosted glass one whose pass reads the scene colour, so only canvases with frosted
        // fills make a view copy it
        private bool ParentMaterials(out GMaterial? plain, out GMaterial? frosted)
        {
            if (_material.IsNotValid() || _blurMaterial.IsNotValid())
            {
                ReleaseMaterials();
                _material = Make("PaperSurface");
                _blurMaterial = Make("PaperSurfaceBlur");
                _depthTest = null;
            }
            Configure(_material);
            Configure(_blurMaterial);
            if (_depthTest != !owner!.AlwaysOnTop)
            {
                _depthTest = !owner.AlwaysOnTop;
                float zTest = owner.AlwaysOnTop ? 0f : 1 + (int)Prowl.Graphite.ComparisonKind.GreaterEqual;
                _material.SetFloat("_ZTest", zTest);
                _blurMaterial.SetFloat("_ZTest", zTest);
            }
            plain = _material.IsLoaded ? _material.GpuMaterial : null;
            frosted = _blurMaterial.IsLoaded ? _blurMaterial.GpuMaterial : null;
            return plain != null && frosted != null;
        }

        private static Material Make(string shader) => new(BuiltInAssets.Load<Shader>(BuiltInAssets.DeterministicGuid($"$Default:Shader/{shader}"))) { Name = "Paper Surface" };

        private void Configure(Material material)
        {
            material.SetFloat("_Luminance", owner!.Luminance);
            material.SetFloat("_DoubleSided", 1f);
            material.SetFloat("_SdfRange", SharedText.FontEngine.DistanceRange);
            material.SetFloat("_TextEffectReach", Math.Max(0, SharedText.FontEngine.Padding - 1));
        }

        private GMaterial? ChildFor(GMaterial parent, in ChildKey key)
        {
            if (_children.TryGetValue(key, out Child? child) && ReferenceEquals(child.Parent, parent))
            {
                child.LastUsed = Graphics.FrameIndex;
                return child.Material;
            }
            if (child != null)
            {
                Graphics.DeferDispose(child.Material);
                _children.Remove(key);
            }

            GTexture? white = Texture2D.LoadDefault(DefaultTexture.White).GpuTexture;
            if (white == null) return null;
            SamplerDescription clamp = SamplerDescription.Linear with { AddressModeU = SamplerAddressMode.Clamp, AddressModeV = SamplerAddressMode.Clamp, AddressModeW = SamplerAddressMode.Clamp };

            GMaterial made = parent.CreateChild();
            object? sampled = null;
            switch (key.Texture)
            {
                case Texture2D texture when texture.IsValid() && texture.GpuTexture is { } gpu:
                    made.SetTexture("_MainTex", gpu, texture.Sampler);
                    sampled = texture;
                    break;
                case GTexture raw:
                    made.SetTexture("_MainTex", raw, clamp);
                    sampled = raw;
                    break;
                default:
                    made.SetTexture("_MainTex", white, clamp);
                    break;
            }
            GTexture? font = key.FontAtlas is Texture2D atlas && atlas.IsValid() ? atlas.GpuTexture : null;
            made.SetTexture("_FontTex", font ?? white, clamp);
            made.SetFloat("_BrushType", key.BrushType);
            made.SetFloat4("_BrushTransform", key.BrushTransform);
            made.SetFloat4("_BrushTranslation", key.BrushTranslation);
            made.SetFloat4("_BrushColor1", key.BrushColor1);
            made.SetFloat4("_BrushColor2", key.BrushColor2);
            made.SetFloat4("_BrushParams", key.BrushParams);
            made.SetFloat4("_BrushParams2", key.BrushParams2);
            made.SetFloat4("_TextureTransform", key.TextureTransform);
            made.SetFloat4("_TextureTranslation", key.TextureTranslation);
            made.SetFloat("_BackdropBlur", key.BackdropBlur);
            made.SetFloat4("_TextOutlineColor", key.TextOutlineColor);
            made.SetFloat4("_TextShadowColor", key.TextShadowColor);
            made.SetFloat4("_TextEffect", key.TextEffect);
            made.SetFloat("_TexturePremultiplied", PaperRenderer.IsPremultiplied(sampled) ? 1f : 0f);

            _children[key] = new Child(parent, made) { LastUsed = Graphics.FrameIndex };
            return made;
        }

        private void SweepChildren()
        {
            _stale.Clear();
            foreach (KeyValuePair<ChildKey, Child> pair in _children)
                if (Graphics.FrameIndex - pair.Value.LastUsed > 120) _stale.Add(pair.Key);
            foreach (ChildKey slot in _stale)
            {
                Graphics.DeferDispose(_children[slot].Material);
                _children.Remove(slot);
            }
        }

        public void ReleaseMaterials()
        {
            foreach (Child child in _children.Values) Graphics.DeferDispose(child.Material);
            _children.Clear();
            // Frames still in flight may draw with them, so they go once those are done
            if (_material.IsValid()) Graphics.DeferDispose(_material);
            if (_blurMaterial.IsValid()) Graphics.DeferDispose(_blurMaterial);
            _material = null;
            _blurMaterial = null;
        }

        public void Dispose() => ReleaseMaterials();
    }

    private readonly record struct ChildKey(
        object? Texture, object? FontAtlas, int BrushType,
        Float4 BrushTransform, Float4 BrushTranslation, Float4 BrushColor1, Float4 BrushColor2,
        Float4 BrushParams, Float4 BrushParams2, Float4 TextureTransform, Float4 TextureTranslation, float BackdropBlur,
        Float4 TextOutlineColor, Float4 TextShadowColor, Float4 TextEffect);

    private sealed class Child(GMaterial parent, GMaterial material)
    {
        public readonly GMaterial Parent = parent;
        public readonly GMaterial Material = material;
        public ulong LastUsed;
    }
}
