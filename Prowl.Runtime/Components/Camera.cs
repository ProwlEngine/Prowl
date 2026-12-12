// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Threading;

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>What a camera shows behind the scene.</summary>
public enum CameraBackground
{
    Skybox,
    Color,

    /// <summary>
    /// The cameras drawn before it into the same target, a lower <see cref="Camera.Depth"/>, for cameras stacked over
    /// others such as a first person weapon or world space UI.
    /// </summary>
    None,
}

/// <summary>Which headset eyes a camera renders to while XR is running.</summary>
[Flags]
public enum StereoTargetEyeMask
{
    None = 0,
    Left = 1,
    Right = 2,
    Both = Left | Right,
}

/// <summary>How one render of a camera goes, beyond the camera's own settings.</summary>
public struct CameraRenderOptions
{
    /// <summary>Where the camera draws when it has no <see cref="Camera.Target"/>, null for the window.</summary>
    public RenderTexture? FallbackTarget;

    /// <summary>Draws the gizmos and Debug.Draw shapes queued this frame.</summary>
    public bool DisplayGizmos;

    /// <summary>What the view is for, which decides the features that run on it.</summary>
    public ViewKind Kind;

    /// <summary>Features drawn on this render only, after the camera's effects.</summary>
    public IReadOnlyList<RenderFeature>? Features;

    /// <summary>Views that must draw before this one, such as ones whose targets it samples.</summary>
    public RenderView[]? DependsOn;

    /// <summary>Global axis values for this render alone, such as a PBR_TIER of its own.</summary>
    public GlobalKeyword[]? Keywords;

    /// <summary>
    /// A view of the caller's own, for a preview of the camera such as the editor's. The render draws the whole of
    /// <see cref="FallbackTarget"/> at its aspect, even when the camera has a <see cref="Camera.Target"/>, and keeps its
    /// history in this view. The camera's screen size, aspect and own views stay as its last real render left them.
    /// It always draws through <see cref="StandardCameraPipeline"/>, whatever <see cref="Graphics.CameraPipeline"/> is.
    /// </summary>
    public RenderView? View;
}

/// <summary>
/// How cameras become views of a frame. Prowl's own, <see cref="StandardCameraPipeline"/>, draws each camera as a Graphite
/// view running the world's features and the camera's effects. A pipeline of another design builds each camera's view
/// with <see cref="Camera.BuildView"/> and adds it with features of its own. Set it on <see cref="Graphics.CameraPipeline"/>.
/// </summary>
public abstract class CameraPipeline
{
    /// <summary>Adds a camera's render to this frame. Main thread.</summary>
    public abstract void Render(Camera camera, in CameraRenderOptions options);
}

/// <summary>Prowl's standard pipeline: each camera a Graphite view on its own rendering path, with the world's features and the camera's effects.</summary>
public sealed class StandardCameraPipeline : CameraPipeline
{
    public override void Render(Camera camera, in CameraRenderOptions options) => camera.RenderStandard(options);
}

[AddComponentMenu("Rendering/Camera")]
[ComponentIcon("")] // Camera
public class Camera : Component
{
    /// <summary>Draws the effects of the volumes the camera listens to and of its base profile.</summary>
    public bool PostProcessing = true;

    /// <summary>The camera's own effects, under every volume: an asset, or a profile embedded in the scene.</summary>
    public VolumeProfile? Profile;

    /// <summary>The layers of the volumes the camera listens to.</summary>
    public LayerMask VolumeMask = LayerMask.Everything;

    /// <summary>Where local volumes are measured from, the camera itself when empty.</summary>
    public GameObject? VolumeTrigger;

    public AntiAliasingMode AntiAliasing = AntiAliasingMode.None;
    [ShowIf(nameof(UsesFxaa))] public FxaaSettings Fxaa = new();
    [ShowIf(nameof(UsesSmaa))] public SmaaSettings Smaa = new();
    [ShowIf(nameof(UsesTaa))] public TaaSettings Taa = new();

    /// <summary>Uses this camera's own HDR, rendering path and early depth instead of the project's Graphics settings.</summary>
    public bool OverrideRendering;

    /// <summary>
    /// Renders into 16 bit float colour, which a <see cref="Rendering.Tonemapping"/> volume component maps to the display.
    /// Off renders into 8 bit sRGB, where light above 1 clips.
    /// </summary>
    [ShowIf(nameof(OverrideRendering))] public bool HDR = true;

    /// <summary>
    /// How the camera lights opaque surfaces. Deferred keeps them in a GBuffer and lights each pixel once, which
    /// screen space reflections, ambient occlusion and global illumination need. Forward lights them as they draw.
    /// </summary>
    [ShowIf(nameof(OverrideRendering))] public RenderPath RenderingPath = RenderPath.Deferred;

    /// <summary>Which surfaces a deferred camera draws depth for before its GBuffer, so hidden pixels are never kept.</summary>
    [ShowIf(nameof(OverridesDeferred))] public EarlyDepth EarlyDepth = EarlyDepth.All;

    /// <summary>The rendering path the camera draws with, its own or the project's.</summary>
    public RenderPath ActiveRenderingPath => OverrideRendering ? RenderingPath : Graphics.RenderingPath;

    private bool IsDeferred => ActiveRenderingPath == RenderPath.Deferred;
    private bool OverridesDeferred => OverrideRendering && RenderingPath == RenderPath.Deferred;

    [ShowIf(nameof(IsDeferred))] public DisplacementSettings Displacement = new();

    private bool UsesFxaa => AntiAliasing == AntiAliasingMode.FXAA;
    private bool UsesSmaa => AntiAliasing == AntiAliasingMode.SMAA;
    private bool UsesTaa => AntiAliasing == AntiAliasingMode.TAA;
    private bool UsesBackgroundColor => Background == CameraBackground.Color;

    [SerializeField] [FormerlySerializedAs("background")] private CameraBackground _background = CameraBackground.Skybox;

    /// <summary>What the camera clears to before drawing. None draws over what is there and is never the main camera.</summary>
    public CameraBackground Background
    {
        get => _background;
        set { _background = value; MainCameraChanged(); }
    }

    [ShowIf(nameof(UsesBackgroundColor))] public Color BackgroundColor = new(0f, 0f, 0f, 1f);
    public LayerMask CullingMask = LayerMask.Everything;

    public enum ProjectionType { Perspective, Orthographic }
    public ProjectionType ProjectionMode = ProjectionType.Perspective;

    public float FieldOfView = 60f;

    /// <summary>
    /// Half the height of the orthographic view, in world units, so the view spans twice this from
    /// top to bottom and as much across as the target's aspect calls for.
    /// </summary>
    public float OrthographicSize = 5f;
    public float NearClipPlane = 0.1f;

    /// <summary>The farthest distance the camera draws and effects such as fog and shadows reach.</summary>
    public float FarClipPlane = 100f;

    /// <summary>The part of the target the camera draws into, as x, y, width and height from 0 to 1, y down from the top.</summary>
    public Float4 ViewportRect = new(0, 0, 1, 1);

    /// <summary>Sorts this camera's transparent renderers by its own mode instead of the project's Graphics setting.</summary>
    public bool OverrideTransparencySort;

    [ShowIf(nameof(OverrideTransparencySort))] public TransparencySortMode TransparencySortMode;

    /// <summary>The axis the custom axis mode sorts along, renderers further along it drawn first.</summary>
    [ShowIf(nameof(OverrideTransparencySort))] public Float3 TransparencySortAxis = new(0, 1, 0);

    [SerializeField] [FormerlySerializedAs("depth")] private int _depth = -1;

    /// <summary>Cameras draw lowest depth first, each over the ones before.</summary>
    public int Depth
    {
        get => _depth;
        set { _depth = value; MainCameraChanged(); }
    }

    /// <summary>
    /// The main camera of <see cref="Scene.Active"/>, the scene whose code is running: the enabled camera with the
    /// highest <see cref="Depth"/> that draws to the screen. Null when there is none.
    /// </summary>
    public static Camera? Main => Resources.Scene.Active.MainCamera;

    /// <summary>
    /// The render texture asset this camera draws into. None means it draws wherever the render it takes part in is
    /// going: the window in a player, the Game View or scene view texture in the editor.
    /// <para>
    /// A texture shown in the world by an Unlit material is light that the viewing camera exposes and tonemaps again. For a
    /// feed that should match the view around it, draw into a float target with no tonemapping or auto exposure at a fixed
    /// <see cref="EV100"/>, and set the material's emission_luminance to 1.2 times 2 to that EV100, which gives back the
    /// nits the camera saw. For a screen that shows a finished picture, draw into an sRGB target with tonemapping and set
    /// emission_luminance to the screen's brightness, about 200 to 1000 nits, which reads dim in daylight as a real one does.
    /// </para>
    /// </summary>
    public RenderTexture? Target
    {
        get => _target;
        set { _target = value; MainCameraChanged(); }
    }

    [SerializeField] [FormerlySerializedAs("target")] private RenderTexture? _target;

    /// <summary>Where its last render drew, its own target or the host's fallback, null for the window. Previews leave it be.</summary>
    public RenderTexture? LastTarget => _lastTarget;

    [SerializeIgnore, NonSerialized, NotHeld] private RenderTexture? _lastTarget;

    // Moves whenever which camera is main could have changed, so each world finds it again only then.
    internal static int MainVersion => s_mainVersion;

    private static int s_mainVersion;

    internal static void MainCameraChanged() => Interlocked.Increment(ref s_mainVersion);

    public override void OnValidate() => MainCameraChanged();

    public override void OnAfterDeserialize() => MainCameraChanged();

    /// <summary>Resolution the camera renders at against its target, presented scaled to fit, times the quality level's.</summary>
    public float RenderScale = 1.0f;

    /// <summary>
    /// The exposure value at ISO 100 the camera sees light at, which lux, candela and nits are scaled by before they are
    /// drawn: about 15 for a sunny day, 12 for an overcast one, 7 indoors and 0 or lower at night. An Auto Exposure volume
    /// component takes over from it after the first frame.
    /// </summary>
    public float EV100 = 14f;

    /// <summary>Draws cameras somewhere other than the screen, or null.</summary>
    public static ICameraOutputProvider? OutputProvider { get; set; }

    /// <summary>
    /// The headset eyes this camera renders while XR is running. A perspective camera with no <see cref="Target"/>
    /// renders both eyes from its transform, which stands for the head, into the headset.
    /// </summary>
    public StereoTargetEyeMask StereoTargetEye = StereoTargetEyeMask.Both;

    public bool IsOrthographic => ProjectionMode == ProjectionType.Orthographic;

    private float _aspect;
    private bool _customAspect;

    /// <summary>Whether <see cref="Aspect"/> was set by hand rather than taken from the target.</summary>
    internal bool HasCustomAspect => _customAspect;
    private Float4x4 _projectionMatrix;
    private bool _customProjectionMatrix;

    /// <summary>Draws what occlusion culling would skip, for an editor view comparing with and without it.</summary>
    [SerializeIgnore, NonSerialized, NotHeld] internal bool _skipsOcclusionCulling;

    [SerializeIgnore, NonSerialized, NotHeld] private readonly List<RenderView> _views = [];
    [SerializeIgnore, NonSerialized, NotHeld] private readonly List<RenderView> _drawnViews = [];
    [SerializeIgnore, NonSerialized, NotHeld] private ulong _drawnFrame = ulong.MaxValue;
    [SerializeIgnore, NonSerialized, NotHeld] private RenderView? _stereoView;
    [SerializeIgnore, NonSerialized, NotHeld] private ulong _viewsFrame = ulong.MaxValue;
    [SerializeIgnore, NonSerialized, NotHeld] private int _viewsUsed;
    [SerializeIgnore, NonSerialized, NotHeld] private readonly ExtensionSet<RenderFeature> _features = [];
    [SerializeIgnore, NonSerialized, NotHeld] private readonly ExtensionSet<RenderFeature> _previewFeatures = [];
    [SerializeIgnore, NonSerialized, NotHeld] private readonly List<RenderFeature> _activeFeatures = [];
    [SerializeIgnore, NonSerialized, NotHeld] private readonly HashSet<RenderFeature> _activeLookup = [];
    [SerializeIgnore, NonSerialized, NotHeld] private readonly List<RenderFeature> _staleFeatures = [];
    [SerializeIgnore, NonSerialized, NotHeld] private VolumeStack? _volumes;
    [SerializeIgnore, NonSerialized, NotHeld] private AntiAliasingFeatures? _antiAliasing;
    [NonSerialized, NotHeld] private readonly Dictionary<Type, object> _renderData = [];

    /// <summary>
    /// Data kept for this camera from one render to the next. One value per type, made by <paramref name="create"/>
    /// on first use and disposed with the camera.
    /// </summary>
    public T GetRenderData<T>(Func<T> create) where T : class
    {
        if (_renderData.TryGetValue(typeof(T), out object? data)) return (T)data;
        T made = create();
        _renderData[typeof(T)] = made;
        return made;
    }

    /// <summary>Disposes and forgets the render data of type <typeparamref name="T"/>, made again on its next use.</summary>
    public void ReleaseRenderData<T>() where T : class
    {
        if (_renderData.Remove(typeof(T), out object? data) && data is IDisposable disposable)
            disposable.Dispose();
    }

    protected internal override void JoinWorld(Scene world)
    {
        if (!world._cameras.Contains(this)) world._cameras.Add(this);
        MainCameraChanged();
    }

    protected internal override void LeaveWorld(Scene world)
    {
        world._cameras.Remove(this);
        MainCameraChanged();
    }

    protected override void OnDispose()
    {
        foreach (object data in _renderData.Values)
        {
            try { (data as IDisposable)?.Dispose(); }
            catch (Exception e) { Debug.LogError($"Disposing render data of camera '{Name}' threw: {e.Message}"); }
        }
        _renderData.Clear();
        ReleaseVolumes();
        ReleaseViews();
        base.OnDispose();
    }

    /// <summary>The width the camera last rendered at, in pixels.</summary>
    public uint PixelWidth { get; private set; }

    /// <summary>The height the camera last rendered at, in pixels.</summary>
    public uint PixelHeight { get; private set; }

    public float Aspect
    {
        get => _aspect;
        set
        {
            _aspect = value;
            _customAspect = true;
        }
    }

    /// <summary>
    /// The projection matrix, depth 0 at the near plane to 1 at the far plane. Setting it overrides the projection
    /// computed from the field of view, aspect and clip planes.
    /// </summary>
    public Float4x4 ProjectionMatrix
    {
        get => _projectionMatrix;
        set
        {
            _projectionMatrix = value;
            _customProjectionMatrix = true;
        }
    }

    /// <summary>The world to view matrix of the camera's transform.</summary>
    public Float4x4 ViewMatrix => Float4x4.CreateLookTo(Transform.Position, Transform.Forward, Transform.Up);

    /// <summary>The volume settings blended for this camera on its last render.</summary>
    public VolumeStack Volumes => _volumes ??= new VolumeStack();

    /// <summary>Blends the volumes at the camera's trigger into <see cref="Volumes"/>.</summary>
    public void ResolveVolumes()
    {
        Float3 at = VolumeTrigger.IsValid() ? VolumeTrigger.Transform.Position : Transform.Position;
        Volumes.Resolve(GameObject.IsValid() ? GameObject.Scene : null, at, VolumeMask, Profile);
    }

    /// <summary>Frees the camera's effect features and forgets its blended components, made again on the next render.</summary>
    public void ReleaseVolumes()
    {
        _volumes?.Dispose();
        _volumes = null;
        _antiAliasing?.Dispose();
        _antiAliasing = null;
    }

    public override void DrawGizmos()
    {
        if (GameObject.HideFlags.HasFlag(HideFlags.NoGizmos)) return;

        Texture2D icon = Texture2D.LoadDefault(DefaultTexture.IconCamera);
        if (icon.IsValid()) Debug.DrawIcon(icon, Transform.Position, 0.5f, Color.White);

        // The aspect of the camera's last render, 16:9 before it has rendered.
        float aspect = _aspect > 0 ? _aspect : 16f / 9f;
        Float4x4 viewProjectionMatrix = GetProjectionMatrix(aspect) * ViewMatrix;

        Frustum frustum = Frustum.FromMatrix(viewProjectionMatrix);
        Float3[] corners = frustum.GetCorners();

        // GetCorners indexes by bit: 1 right, 2 top, 4 far. Each edge joins corners one bit apart.
        for (int i = 0; i < 8; i++)
            for (int bit = 1; bit < 8; bit <<= 1)
                if ((i & bit) == 0)
                    Debug.DrawLine(corners[i], corners[i | bit], Color.White);
    }

    /// <summary>
    /// Adds this camera's view to the frame through <see cref="Graphics.CameraPipeline"/>: the scene seen from the camera,
    /// drawn into its target with its effects. Nothing headless.
    /// </summary>
    public void Render(in CameraRenderOptions options = default)
    {
        using Scene.SceneScope active = EnterOwnWorld();
        using Diagnostics.FrameStatScope stats = Diagnostics.FrameStats.Render.Scope();
        // A preview always draws through the standard pipeline: a custom pipeline knows nothing of the caller's view, and
        // would overwrite the camera's screen size and history with the preview's.
        if (options.View != null) RenderStandard(options);
        else Graphics.CameraPipeline.Render(this, options);
    }

    /// <summary>Whether a view of this frame, a preview's included, shows what this camera sees.</summary>
    public bool DrewView(RenderView view) => _drawnFrame == Graphics.FrameIndex && _drawnViews.Contains(view);

    private void NoteDrawn(RenderView view)
    {
        if (_drawnFrame != Graphics.FrameIndex)
        {
            _drawnFrame = Graphics.FrameIndex;
            _drawnViews.Clear();
        }
        _drawnViews.Add(view);
    }

    /// <summary>
    /// Tells the next frame the camera jumped, like a teleport or a scene switch, so motion and every effect's history
    /// start over instead of smearing the old view into the new one.
    /// </summary>
    public void Cut()
    {
        foreach (RenderView view in _views) view.Cut();
        _stereoView?.Cut();
        CutCount++;
    }

    /// <summary>How many times <see cref="Cut"/> has been called, so a caller's own view (a preview's) can cut too.</summary>
    internal int CutCount { get; private set; }

    /// <summary>Frees the camera's Graphite views, which keep its history, made again on its next render.</summary>
    public void ReleaseViews()
    {
        foreach (RenderView view in _views) view.Dispose();
        _views.Clear();
        _stereoView?.Dispose();
        _stereoView = null;
    }

    internal void RenderStandard(in CameraRenderOptions options)
    {
        if (Graphics.Renderer == null || !GameObject.IsValid() || !GameObject.Scene.IsValid()) return;
        Scene scene = GameObject.Scene;
        scene.Rendering.Sync();
        RenderWorld? world = scene.Rendering.World;
        if (world == null) return;
        if ((options.Kind == ViewKind.SceneView || ReferenceEquals(this, Main)) && Volumes.ReadsSceneSdf)
            scene.Rendering.RequestSceneSdf(Transform.Position, options.Kind == ViewKind.SceneView);

        if (options.View != null)
        {
            RenderTexture? into = options.FallbackTarget;
            if (into.IsNotValid()) return;
            float aspect = _customAspect ? _aspect : into.Width / (float)Maths.Max(1, into.Height);
            RenderView preview = BuildViewInto(world, into.Framebuffer, options.Kind, options.View, aspect);
            if (options.DependsOn != null) preview.DependsOn.AddRange(options.DependsOn);
            // Its own set: the camera's is held by the view the game drew it into this frame.
            preview.Features = BuildFeatures(options.Features, _previewFeatures);
            preview.Keywords = options.Keywords;
            Graphics.AddView(preview);
            NoteDrawn(preview);
            return;
        }

        RenderTexture? target = UpdateRenderData(options.FallbackTarget);
        _lastTarget = target;
        RenderTexture? window = Graphics.WindowTarget;
        Graphite.Framebuffer? framebuffer = target.IsValid() ? target.Framebuffer : window.IsValid() ? window.Framebuffer : null;

        if (options.Kind == ViewKind.Game && XR.ShouldRenderStereo(this))
        {
            if (XR.ClaimEyes(this, out Graphite.Framebuffer eyes))
            {
                RenderView stereo = BuildView(world, eyes, options.Kind);
                stereo.Features = BuildFeatures(options.Features);
                stereo.Keywords = options.Keywords;
                Graphics.AddView(stereo);
                NoteDrawn(stereo);
            }
            if (framebuffer != null) XR.MirrorEyes(this, framebuffer);
            return;
        }

        if (options.Kind == ViewKind.Game && OutputProvider is { } output && output.TryGetTarget(this, out Graphite.Framebuffer? outputTarget))
        {
            if (outputTarget != null)
            {
                RenderView outputView = BuildView(world, outputTarget, options.Kind);
                outputView.Features = BuildFeatures(options.Features);
                outputView.Keywords = options.Keywords;
                Graphics.AddView(outputView);
                NoteDrawn(outputView);
            }
            if (framebuffer != null) output.Present(this, framebuffer);
            return;
        }

        if (framebuffer == null) return;

        RenderView view = BuildView(world, framebuffer, options.Kind);
        XR.CoverMirror(framebuffer, view.Viewport);
        OutputProvider?.ScreenViewAdded(framebuffer, view.Viewport);
        if (options.DependsOn != null) view.DependsOn.AddRange(options.DependsOn);
        bool gizmos = options.DisplayGizmos && Debug.GizmosEnabled;
        view.Features = BuildFeatures(gizmos ? WithGizmos(options.Features) : options.Features);
        view.Keywords = options.Keywords;
        if (gizmos)
            Debug.SubmitGizmos(GameObject.Scene, world);
        Graphics.AddView(view);
        NoteDrawn(view);
    }

    /// <summary>
    /// The camera's view drawing into <paramref name="framebuffer"/>, set up without effects, for hosts that draw a camera
    /// their own way, such as XR or a preview. The camera owns it. Each render of the camera in one frame gets a view of
    /// its own, in the order it renders, so each keeps its own history.
    /// </summary>
    public RenderView BuildView(RenderWorld world, Graphite.Framebuffer framebuffer, ViewKind kind = ViewKind.Game)
        => BuildViewInto(world, framebuffer, kind, null, _aspect);

    // Into a caller's view (a preview), the view covers the whole target at the given aspect.
    private RenderView BuildViewInto(RenderWorld world, Graphite.Framebuffer framebuffer, ViewKind kind, RenderView? into, float aspect)
    {
        bool stereo = into == null && framebuffer.ViewCount == 2;
        RenderView view = into ?? (stereo ? _stereoView ??= Graphics.Renderer!.CreateView(world, Name) : NextView(world));
        Float3 position = Transform.Position;
        view.World = world;
        view.Target = framebuffer;
        view.CullingMask = (uint)CullingMask.Mask;
        // A preview has no cameras drawn under it, so an overlay camera's clears to black rather than drawing over undefined pixels.
        bool previewOverlay = into != null && Background == CameraBackground.None;
        view.ClearColor = Background == CameraBackground.Skybox ? GameObject.Scene.Environment.SkyColor.ToFloat4()
            : previewOverlay ? new Float4(0, 0, 0, 1) : BackgroundColor.ToFloat4();
        view.Sky = Background == CameraBackground.Skybox && GameObject.Scene.Rendering.HasSky;
        view.Overlay = Background == CameraBackground.None && !previewOverlay;
        view.Kind = kind;
        view.Viewport = stereo || into != null ? new Float4(0, 0, 1, 1) : ClampViewport(ViewportRect);
        view.RenderScale = Maths.Clamp(RenderScale * QualitySettings.Active.RenderScale, 0.1f, 2.0f);
        view.EV100 = EV100;
        view.Ldr = !(OverrideRendering ? HDR : Graphics.HDR);
        view.Path = ActiveRenderingPath;
        view.EarlyDepth = OverrideRendering ? EarlyDepth : Graphics.EarlyDepth;
        view.OcclusionCulling = !_skipsOcclusionCulling;
        view.TransparencySort = OverrideTransparencySort ? new TransparencySort(TransparencySortMode, TransparencySortAxis) : Graphics.TransparencySort;
        DisplacementSettings displacement = Displacement ?? new();
        view.DisplacementCell = displacement.Cell;
        view.DisplacementCreaseBlend = displacement.CreaseBlend;
        view.Order = Depth;
        view.Features = null;
        view.Keywords = null;
        view.DependsOn.Clear();

        // A two layer target is the headset's eyes, each layer drawn from its eye with the camera as the head
        if (stereo)
        {
            view.Camera = OutputProvider is { } provider
                ? new ViewCamera([provider.GetLayer(this, 0), provider.GetLayer(this, 1)], NearClipPlane, FarClipPlane)
                : new ViewCamera([EyeLayer(XR.GetEyeView(XR.EyeDrawnInLayer(this, 0))), EyeLayer(XR.GetEyeView(XR.EyeDrawnInLayer(this, 1)))], NearClipPlane, FarClipPlane);
            return view;
        }
        view.Camera = new ViewCamera(new ViewLayer
        {
            View = Float4x4.CreateLookTo(Float3.Zero, Transform.Forward, Transform.Up),
            Projection = GraphiteProjection(aspect),
            Position = new Double3(position.X, position.Y, position.Z),
        }, NearClipPlane, FarClipPlane);
        return view;
    }

    private RenderView NextView(RenderWorld world)
    {
        if (_viewsFrame != Graphics.FrameIndex)
        {
            _viewsFrame = Graphics.FrameIndex;
            _viewsUsed = 0;
        }
        if (_viewsUsed == _views.Count) _views.Add(Graphics.Renderer!.CreateView(world, Name));
        return _views[_viewsUsed++];
    }

    private ViewLayer EyeLayer(in XRView eye)
    {
        Float3 position = Transform.TransformPoint(eye.Position);
        Quaternion rotation = Transform.Rotation * eye.Rotation;
        float width = eye.TanRight - eye.TanLeft, height = eye.TanUp - eye.TanDown;
        return new ViewLayer
        {
            View = Float4x4.CreateLookTo(Float3.Zero, Quaternion.Forward(rotation), Quaternion.Up(rotation)),
            Projection = new Float4x4(
                new Float4(2f / width, 0, 0, 0),
                new Float4(0, 2f / height, 0, 0),
                new Float4(-(eye.TanRight + eye.TanLeft) / width, -(eye.TanUp + eye.TanDown) / height, 0, 1),
                new Float4(0, 0, Maths.Max(NearClipPlane, 0.0001f), 0)),
            Position = new Double3(position.X, position.Y, position.Z),
        };
    }

    internal static Float4 ClampViewport(Float4 rect)
    {
        const float Min = 0.001f, Max = 0.999f;
        float x = Maths.Clamp(rect.X, 0, Max), y = Maths.Clamp(rect.Y, 0, Max);
        float mX = Maths.Max(1 - x, Min), mY = Maths.Max(1 - y, Min);
        return new Float4(x, y, Maths.Clamp(rect.Z, Min, mX), Maths.Clamp(rect.W, Min, mY));
    }

    /// <summary>
    /// The projection Graphite draws with: reversed depth, 1 at the near plane falling toward 0 into the distance, with
    /// no far plane for a perspective camera. A hand set projection is turned around to match.
    /// </summary>
    private Float4x4 GraphiteProjection(float aspect)
    {
        if (_customProjectionMatrix)
        {
            Float4x4 p = _projectionMatrix;
            p.C0.Z = p.C0.W - p.C0.Z;
            p.C1.Z = p.C1.W - p.C1.Z;
            p.C2.Z = p.C2.W - p.C2.Z;
            p.C3.Z = p.C3.W - p.C3.Z;
            return p;
        }
        return ReversedProjection(aspect);
    }

    private Float4x4 ReversedProjection(float aspect)
    {
        float near = Maths.Max(NearClipPlane, 0.0001f);
        if (IsOrthographic)
        {
            float far = Maths.Max(FarClipPlane, near + 0.001f);
            float height = Maths.Max(OrthographicSize, 0.0001f);
            float range = 1f / (far - near);
            return new Float4x4(
                new Float4(1f / (height * aspect), 0, 0, 0),
                new Float4(0, 1f / height, 0, 0),
                new Float4(0, 0, -range, 0),
                new Float4(0, 0, far * range, 1));
        }

        float fov = Maths.Clamp(FieldOfView, 1f, 179f);
        float y = 1f / Maths.Tan(Maths.ToRadians(fov) * 0.5f);
        return new Float4x4(
            new Float4(y / aspect, 0, 0, 0),
            new Float4(0, y, 0, 0),
            new Float4(0, 0, 0, 1),
            new Float4(0, 0, near, 0));
    }

    // The features of the blended volumes and the anti aliasing, then the render's own
    private ExtensionSet<RenderFeature> BuildFeatures(IReadOnlyList<RenderFeature>? extra) => BuildFeatures(extra, _features);

    private readonly List<RenderFeature> _withGizmos = [];

    private List<RenderFeature> WithGizmos(IReadOnlyList<RenderFeature>? extra)
    {
        _withGizmos.Clear();
        if (extra != null) _withGizmos.AddRange(extra);
        _withGizmos.Add(Debug.GizmoFeature);
        return _withGizmos;
    }

    private ExtensionSet<RenderFeature> BuildFeatures(IReadOnlyList<RenderFeature>? extra, ExtensionSet<RenderFeature> set)
    {
        Renderer renderer = Graphics.Renderer!;
        _activeFeatures.Clear();
        if (PostProcessing)
        {
            ResolveVolumes();
            Volumes.CollectFeatures(renderer, this, _activeFeatures);
        }
        _antiAliasing ??= new AntiAliasingFeatures();
        RenderFeature? antiAliasing = _antiAliasing.Get(renderer, AntiAliasing, Fxaa, Smaa, Taa);
        if (antiAliasing != null) _activeFeatures.Add(antiAliasing);
        if (extra != null) _activeFeatures.AddRange(extra);

        _activeLookup.Clear();
        foreach (RenderFeature feature in _activeFeatures) _activeLookup.Add(feature);
        _staleFeatures.Clear();
        foreach (RenderFeature feature in set)
            if (!_activeLookup.Contains(feature)) _staleFeatures.Add(feature);
        foreach (RenderFeature feature in _staleFeatures) set.Remove(feature);
        foreach (RenderFeature feature in _activeFeatures)
            if (!set.Contains(feature)) set.Add(feature);
        return set;
    }

    /// <param name="fallbackTarget">Where this render goes when the camera has no <see cref="Target"/> of its own. Null means the window.</param>
    public RenderTexture? UpdateRenderData(RenderTexture? fallbackTarget = null)
    {
        RenderTexture? camTarget = Target;
        if (camTarget.IsNotValid()) camTarget = fallbackTarget;

        int width = camTarget.IsValid() ? camTarget.Width : Window.IsCreated ? Window.FramebufferSize.X : 1;
        int height = camTarget.IsValid() ? camTarget.Height : Window.IsCreated ? Window.FramebufferSize.Y : 1;
        Float4 rect = ClampViewport(ViewportRect);
        width = Maths.Max(1, (int)(width * rect.Z));
        height = Maths.Max(1, (int)(height * rect.W));

        // Screen points use the same space Input.MousePosition reports: target pixels when drawing into a
        // target (the editor's Game view included), window coordinates when drawing to the window.
        _screenSize = camTarget.IsValid()
            ? new Float2(camTarget.Width, camTarget.Height)
            : Window.IsCreated ? new Float2(Window.Size.X, Window.Size.Y) : Float2.One;

        float renderScale = Maths.Clamp(RenderScale, 0.1f, 2.0f);
        PixelWidth = (uint)Maths.Max(1, (int)(width * renderScale));
        PixelHeight = (uint)Maths.Max(1, (int)(height * renderScale));

        if (!_customAspect)
            _aspect = width / (float)height;
        if (!_customProjectionMatrix)
            _projectionMatrix = GetProjectionMatrix(_aspect);

        return camTarget;
    }

    public void ResetAspect()
    {
        _aspect = PixelWidth / (float)Maths.Max(1u, PixelHeight);
        _customAspect = false;
    }

    /// <summary>Resets the projection matrix to the one computed from the field of view, aspect and clip planes.</summary>
    public void ResetProjectionMatrix()
    {
        _projectionMatrix = GetProjectionMatrix(_aspect);
        _customProjectionMatrix = false;
    }

    private Float2 _screenSize;

    /// <summary>
    /// The size of the space screen points are measured in, from the top left: the camera's target in pixels
    /// when it draws into one (including the editor's Game view), otherwise the window in window coordinates.
    /// Matches <see cref="Input.MousePosition"/>. Taken from the camera's last render, or the window before then.
    /// </summary>
    public Float2 ScreenSize
    {
        get
        {
            if (_screenSize.X > 0 && _screenSize.Y > 0) return _screenSize;
            if (Window.IsCreated) return new Float2(Window.Size.X, Window.Size.Y);
            return Float2.One;
        }
    }

    /// <summary>The ray from the camera through <paramref name="screenPoint"/>, in <see cref="ScreenSize"/> space.</summary>
    public Ray ScreenPointToRay(Float2 screenPoint) => ScreenPointToRay(screenPoint, ScreenSize);

    /// <summary>
    /// Converts a world point to a screen point. X and Y are pixels from the top left of <see cref="ScreenSize"/>,
    /// Z is the distance in front of the camera along its forward axis, negative when the point is behind it.
    /// </summary>
    public Float3 WorldToScreenPoint(Float3 worldPoint) => WorldToScreenPoint(worldPoint, ScreenSize);

    /// <inheritdoc cref="WorldToScreenPoint(Float3)"/>
    public Float3 WorldToScreenPoint(Float3 worldPoint, Float2 screenSize)
    {
        Float4 clip = Float4x4.TransformPoint(new Float4(worldPoint, 1f), ScreenViewProjection(screenSize));
        float w = Maths.Abs(clip.W) < 1e-6f ? 1e-6f : clip.W;
        float depth = Float3.Dot(worldPoint - Transform.Position, Transform.Forward);

        return new Float3(
            (clip.X / w + 1f) * 0.5f * screenSize.X,
            (1f - clip.Y / w) * 0.5f * screenSize.Y,
            depth);
    }

    /// <summary>
    /// Converts a screen point to a world point. X and Y are pixels from the top left of <see cref="ScreenSize"/>,
    /// Z is how far in front of the camera along its forward axis the world point lies.
    /// </summary>
    public Float3 ScreenToWorldPoint(Float3 screenPoint) => ScreenToWorldPoint(screenPoint, ScreenSize);

    /// <inheritdoc cref="ScreenToWorldPoint(Float3)"/>
    public Float3 ScreenToWorldPoint(Float3 screenPoint, Float2 screenSize)
    {
        Ray ray = ScreenPointToRay(new Float2(screenPoint.X, screenPoint.Y), screenSize);
        Float3 forward = Transform.Forward;
        float startDepth = Float3.Dot(ray.Origin - Transform.Position, forward);
        float along = Float3.Dot(ray.Direction, forward);
        return ray.Origin + ray.Direction * ((screenPoint.Z - startDepth) / along);
    }

    private Float4x4 ScreenViewProjection(Float2 screenSize) => GetProjectionMatrix(screenSize.X / screenSize.Y) * ViewMatrix;

    public Ray ScreenPointToRay(Float2 screenPoint, Float2 screenSize)
    {
        Float2 ndc = new(
            (screenPoint.X / screenSize.X) * 2.0f - 1.0f,
            1.0f - (screenPoint.Y / screenSize.Y) * 2.0f
        );

        Float4x4 inverse = ScreenViewProjection(screenSize).Invert();
        Float3 origin = Unproject(inverse, ndc, 0f);
        return new Ray(origin, Float3.Normalize(Unproject(inverse, ndc, 1f) - origin));
    }

    private static Float3 Unproject(in Float4x4 inverse, Float2 ndc, float depth)
    {
        Float4 p = Float4x4.TransformPoint(new Float4(ndc.X, ndc.Y, depth, 1f), inverse);
        return p.XYZ / p.W;
    }

    // The projection from the field of view, or orthographic size, and clip planes, depth 0 near to 1 far
    private Float4x4 GetProjectionMatrix(float aspect)
    {
        if (FieldOfView <= 0)
            FieldOfView = 1f;
        if (FieldOfView >= 180)
            FieldOfView = 179f;

        float near = Maths.Max(NearClipPlane, 0.0001f);
        float far = Maths.Max(FarClipPlane, near + 0.001f);
        if (ProjectionMode == ProjectionType.Orthographic)
            return Float4x4.CreateOrtho(OrthographicSize * 2f * aspect, OrthographicSize * 2f, near, far);
        return Float4x4.CreatePerspectiveFov(Maths.ToRadians(FieldOfView), aspect, near, far);
    }
}
