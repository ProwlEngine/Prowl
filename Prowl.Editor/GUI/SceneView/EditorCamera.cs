using System;

using Prowl.Editor.Core;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>
/// Editor camera controller with orbit, pan, zoom, and FPS navigation modes.
/// Manages a hidden runtime Camera that renders the scene to a RenderTexture.
/// </summary>
public class EditorCamera
{
    private GameObject _cameraObject;
    private Camera _camera;
    private RenderTexture? _renderTarget;
    private PanelLockContext _lockContext = new();
    private bool _rightClickStartedHere;
    private Float2 _lastMousePos;

    // Camera state
    private Float3 _position = new Float3(0, 5, -15);
    private float _yaw = 0f;
    private float _pitch = 15f;
    private float _moveSpeed = 5f;
    private double _speedChangedTime;

    /// <summary>Current fly speed.</summary>
    public float MoveSpeed => _moveSpeed;

    /// <summary>Time (UnscaledTotalTime) when move speed last changed via scroll. Used for HUD indicators.</summary>
    public double SpeedChangedTime => _speedChangedTime;

    // Orbit distance and the pivot captured at the start of an orbit gesture.
    private float _orbitDistance = 10f;
    private Float3 _orbitPivot;
    private bool _wasOrbiting;

    // Our lock context is on Input's stack while RMB flying, even if the hovered panel changes mid-gesture.
    private bool _flying;

    // Where WASD flight is heading; the camera damps toward it over MoveSmoothing seconds.
    private Float3? _moveTarget;
    private Float3 _moveVelocity;

    // Toggles
    public bool ShowGrid { get; set; } = true;
    public bool ShowGizmos { get; set; } = true;

    public Camera Camera => _camera;
    public RenderTexture? RenderTarget => _renderTarget;
    public Float3 Position => _position;

    /// <summary>Where the camera comes to rest: the WASD flight target while gliding, otherwise its position.</summary>
    public Float3 RestPosition => _moveTarget ?? _position;
    public float Yaw => _yaw;

    // A right press is a click when it is short and neither looks nor moves
    private double _rightDownAt;
    private float _rightTravel;
    private bool _rightMoved;
    private float _rightDownYaw, _rightDownPitch;
    private bool _rightClicked;

    /// <summary>Where the pointer was when the right button went down, before the look lock pinned it.</summary>
    public Float2 RightClickPointer { get; private set; }

    /// <summary>True once after a right click that was not a camera look, which opens the scene view's menu.</summary>
    public bool TakeRightClick()
    {
        bool clicked = _rightClicked;
        _rightClicked = false;
        return clicked;
    }
    public float Pitch => _pitch;
    public Float3 Forward => _cameraObject.Transform.Forward;

    /// <summary>World rotation matching the camera's current yaw/pitch.</summary>
    public Quaternion Rotation => _cameraObject.Transform.Rotation;

    /// <summary>
    /// The point the view is centred on: straight ahead of the camera at the current orbit/zoom
    /// distance. "Move to View" drops objects here so they land in front of the camera instead of
    /// inside it (where they'd be clipped away by the near plane).
    /// </summary>
    public Float3 ViewFocusPoint => _position + _cameraObject.Transform.Forward * _orbitDistance;

    public bool IsOrthographic => _camera.IsOrthographic;

    /// <summary>Looking straight down +Z with an orthographic lens at the XY plane, where navigation pans and zooms but never turns.</summary>
    public bool Is2D { get; private set; }

    /// <summary>The 3D view to go back to when 2D mode ends.</summary>
    public readonly record struct View3D(Float3 Position, float Yaw, float Pitch, bool Orthographic, float OrthographicSize, float Distance);

    /// <summary>The view 2D mode returns to, null outside 2D mode.</summary>
    public View3D? Before2D { get; private set; }

    /// <summary>Enters or leaves 2D mode. Entering keeps the point in view, leaving puts back the 3D view exactly as it was.</summary>
    public void Set2D(bool on, View3D? returnTo = null)
    {
        if (on == Is2D) return;
        ClearMovementSmoothing();
        if (on)
        {
            Float3 focus = ViewFocusPoint;
            Before2D = returnTo ?? new View3D(_position, _yaw, _pitch, _camera.IsOrthographic, _camera.OrthographicSize, _orbitDistance);
            Is2D = true;
            _yaw = 0f;
            _pitch = 0f;
            UpdateTransform();
            _position = new Float3(focus.X, focus.Y, 0f) - _cameraObject.Transform.Forward * _orbitDistance;
            UpdateTransform();
            if (_camera.IsOrthographic) SyncOrthographicDepth();
            else SwapProjection();
            return;
        }

        Is2D = false;
        View3D view = Before2D ?? new View3D(_position, _yaw, _pitch, false, _camera.OrthographicSize, _orbitDistance);
        Before2D = null;
        if (_camera.IsOrthographic != view.Orthographic) SwapProjection();
        if (view.Orthographic) _camera.OrthographicSize = view.OrthographicSize;
        SetPose(view.Position, view.Yaw, view.Pitch);
        _orbitDistance = view.Distance;
    }

    // World units one pixel of the view covers, orthographic only
    private float WorldPerPixel(Float2 panelSize) => 2f * _camera.OrthographicSize / MathF.Max(1f, panelSize.Y);

    // Moves the view by a pointer delta in pixels, so the world under the pointer follows it exactly
    private void Pan2D(Float2 delta, Float2 panelSize)
    {
        float scale = WorldPerPixel(panelSize);
        _position -= _cameraObject.Transform.Right * delta.X * scale;
        _position += _cameraObject.Transform.Up * delta.Y * scale;
        UpdateTransform();
    }

    // Resizes the view about the point under the pointer, which stays where it is on screen
    private void Zoom2D(float factor, Float2 pointer, Float2 panelSize)
    {
        Float2 offset = pointer - panelSize * 0.5f;
        float before = WorldPerPixel(panelSize);
        SetOrthographicSize(_camera.OrthographicSize * factor);
        float shift = before - WorldPerPixel(panelSize);
        _position += (_cameraObject.Transform.Right * offset.X - _cameraObject.Transform.Up * offset.Y) * shift;
        UpdateTransform();
    }

    /// <summary>
    /// Swaps between perspective and orthographic without changing what is on screen.
    /// </summary>
    /// <remarks>
    /// The two are tied together through the focus point: an orthographic half-height of
    /// <c>distance * tan(fov/2)</c> frames exactly what the perspective view framed at that distance,
    /// so the switch reads as a change of projection rather than a jump to somewhere else.
    /// </remarks>
    public void ToggleProjection()
    {
        if (!Is2D) SwapProjection();
    }

    private void SwapProjection()
    {
        ClearMovementSmoothing();
        Float3 focus = ViewFocusPoint;
        float halfFov = MathF.Tan(Maths.ToRadians(_camera.FieldOfView) * 0.5f);

        if (_camera.IsOrthographic)
        {
            _camera.ProjectionMode = Camera.ProjectionType.Perspective;
            _camera.FarClipPlane = _perspectiveFarClip;
            _orbitDistance = MathF.Max(0.1f, _camera.OrthographicSize / MathF.Max(1e-4f, halfFov));
            UpdateTransform();
            _position = focus - _cameraObject.Transform.Forward * _orbitDistance;
            UpdateTransform();
        }
        else
        {
            _camera.ProjectionMode = Camera.ProjectionType.Orthographic;
            _camera.OrthographicSize = MathF.Max(MinOrthographicSize, _orbitDistance * halfFov);
            SyncOrthographicDepth();
        }
    }

    private void SetOrthographicSize(float size)
    {
        _camera.OrthographicSize = Math.Clamp(size, MinOrthographicSize, MaxOrthographicSize);
        SyncOrthographicDepth();
    }

    /// <summary>
    /// Keeps the visible slab centred on the focus point and sized with the zoom.
    /// </summary>
    /// <remarks>
    /// Where the camera sits along the view axis decides nothing about what an orthographic view
    /// covers, so the depth range has to come from the zoom instead. Left alone it does not: zooming
    /// out widens the box while the clip planes stay put, and once the camera has been pushed further
    /// back than the far plane reaches, the focus point and everything around it fall outside the
    /// frustum and are culled. Backing off with the box and reaching as far past the focus as behind
    /// it makes the clip planes the only thing that stops the view, which is what an orthographic
    /// camera should feel like.
    /// </remarks>
    private void SyncOrthographicDepth()
    {
        if (!_camera.IsOrthographic) return;
        ClearMovementSmoothing();

        // Captured first: both terms of it are about to move.
        Float3 focus = ViewFocusPoint;

        float backOff = MathF.Max(_camera.OrthographicSize * 4f, MinOrthographicDepth);
        _orbitDistance = backOff;
        _camera.FarClipPlane = backOff * 2f;
        _position = focus - _cameraObject.Transform.Forward * backOff;
        UpdateTransform();
    }

    private const float MinOrthographicSize = 0.01f;
    private const float MaxOrthographicSize = 10000f;
    private const float MinOrthographicDepth = 10f;

    /// <summary>Far plane to put back when leaving orthographic, which moves it to suit the zoom.</summary>
    private float _perspectiveFarClip;

    public const float MinFieldOfView = 5f;
    public const float MaxFieldOfView = 170f;

    /// <summary>Vertical field of view in degrees, used by perspective views and by focus framing.</summary>
    public float FieldOfView
    {
        get => _camera.FieldOfView;
        set => _camera.FieldOfView = Math.Clamp(value, MinFieldOfView, MaxFieldOfView);
    }

    /// <summary>Distance to the near clip plane.</summary>
    public float NearClip
    {
        get => _camera.NearClipPlane;
        set => _camera.NearClipPlane = Math.Clamp(value, 0.001f, MathF.Max(0.002f, _camera.FarClipPlane - 0.001f));
    }

    /// <summary>Distance to the far clip plane. Orthographic views drive this from the zoom instead.</summary>
    public float FarClip
    {
        get => _camera.IsOrthographic ? _perspectiveFarClip : _camera.FarClipPlane;
        set
        {
            _perspectiveFarClip = MathF.Max(_camera.NearClipPlane + 0.001f, value);
            if (!_camera.IsOrthographic) _camera.FarClipPlane = _perspectiveFarClip;
        }
    }

    /// <summary>Half the height the orthographic view covers, in world units.</summary>
    public float OrthographicSize
    {
        get => _camera.OrthographicSize;
        set => SetOrthographicSize(value);
    }

    public const float DefaultMoveSmoothing = 0.08f;
    public const float MaxMoveSmoothing = 0.25f;

    /// <summary>Approximate seconds the camera takes to catch up with WASD flight (the smooth time of
    /// <see cref="Maths.SmoothDamp(Float3, Float3, ref Float3, float, float, float)"/>). 0 moves instantly.</summary>
    public float MoveSmoothing
    {
        get => _moveSmoothing;
        set => _moveSmoothing = Math.Clamp(value, 0f, MaxMoveSmoothing);
    }
    private float _moveSmoothing = DefaultMoveSmoothing;

    /// <summary>Fly speed in units per second.</summary>
    public void SetMoveSpeed(float speed) => _moveSpeed = Math.Clamp(speed, 0.1f, 1000f);

    /// <summary>Restores the lens to the defaults a fresh editor camera starts with.</summary>
    public void ResetLens()
    {
        Set2D(false);
        if (_camera.IsOrthographic) ToggleProjection();
        _camera.FieldOfView = 60f;
        _camera.NearClipPlane = 0.01f;
        _perspectiveFarClip = 1000f;
        _camera.FarClipPlane = _perspectiveFarClip;
        _moveSpeed = 5f;
        _moveSmoothing = DefaultMoveSmoothing;
    }

    /// <summary>Set the camera position directly.</summary>
    public void SetPosition(Float3 position)
    {
        ClearMovementSmoothing();
        _position = position;
        UpdateTransform();
    }

    /// <summary>Restore full navigation state (position + yaw/pitch). Pitch is clamped.</summary>
    public void SetPose(Float3 position, float yaw, float pitch)
    {
        ClearMovementSmoothing();
        _position = position;
        _yaw = yaw;
        _pitch = MathF.Max(-89f, MathF.Min(89f, pitch));
        UpdateTransform();
    }

    /// <summary> Creates a hidden GameObject with a Camera component configured for editor scene rendering. </summary>
    public EditorCamera()
    {
        // Disabled, so joining the scene for each render does not count as enabling the camera, which would forget
        // its motion history every frame and break every temporal effect in the scene view
        _cameraObject = new GameObject("EditorCamera")
        {
            Enabled = false,
            HideFlags = HideFlags.HideAndDontSave | HideFlags.NoGizmos
        };

        _camera = _cameraObject.AddComponent<Camera>();
        _camera.FieldOfView = 60f;
        _camera.NearClipPlane = 0.01f;
        _camera.FarClipPlane = 1000f;
        _perspectiveFarClip = _camera.FarClipPlane;
        _camera.Background = CameraBackground.Skybox;
        _defaultEv100 = _camera.EV100;

        UpdateTransform();
    }

    /// <summary>
    /// Ensure the render target matches the given size.
    /// </summary>
    public void EnsureRenderTarget(uint width, uint height)
    {
        if (width == 0 || height == 0) return;

        if (_renderTarget.IsNotValid() || _renderTarget.Width != width || _renderTarget.Height != height)
        {
            if (_renderTarget.IsValid()) _renderTarget.Dispose();
            _renderTarget = new RenderTexture(
                (int)width, (int)height, true,
                [TextureFormat.RGBA8]);
        }
    }

    /// <summary>Draws the volumes at the scene camera, under the base profile and anti aliasing of the scene's main camera.</summary>
    public bool PostProcessing { get; set; } = true;

    /// <summary>What the scene view shows in place of the lit scene. Post processing is off while it shows anything else.</summary>
    public DebugViewMode DebugView { get; set; } = DebugViewMode.Lit;

    /// <summary>
    /// Render the scene from this camera's perspective.
    /// </summary>
    public void Render(Scene scene, bool drawUI = true)
    {
        if (_renderTarget.IsNotValid()) return;

        MirrorSceneCamera(scene);
        if (DebugView != DebugViewMode.Lit) _camera.PostProcessing = false;

        // Update camera pixel dimensions
        _camera.UpdateRenderData(_renderTarget);

        // Add camera object to scene temporarily if needed
        bool wasInScene = _cameraObject.Scene.IsValid();
        if (!wasInScene)
            scene.Add(_cameraObject);

        _camera.Render(new CameraRenderOptions
        {
            FallbackTarget = _renderTarget,
            DisplayGizmos = ShowGizmos,
            Kind = Prowl.Graphite.Rendering.ViewKind.SceneView,
            Features = DebugViews.Features(DebugView, ShowGrid ? (Is2D ? GridFeature.Scene2DList : GridFeature.SceneList) : null),
        });

        // Remove from scene if we added it
        if (!wasInScene)
            scene.Remove(_cameraObject);
    }

    /// <summary>Drops the scene camera's profile and the blended components, which can be user script types, before a script reload.</summary>
    public void ReleaseSceneReferences()
    {
        _camera.Profile = null;
        _camera.ReleaseVolumes();
    }

    private VolumeProfile? _defaultProfile;
    private float _defaultEv100;

    // The scene view resolves volumes itself; only the main camera's base profile, volume layers, exposure, clear,
    // rendering settings and anti aliasing are borrowed, a new camera's defaults standing in without one
    private void MirrorSceneCamera(Scene scene)
    {
        _camera.PostProcessing = PostProcessing;
        Camera? sceneCamera = FindSceneCamera(scene);
        if (sceneCamera.IsNotValid() || sceneCamera == _camera)
        {
            if (_defaultProfile.IsNotValid()) _defaultProfile = VolumeProfile.CreateCameraDefault("Scene View Profile");
            _camera.Profile = _defaultProfile;
            _camera.VolumeMask = LayerMask.Everything;
            _camera.EV100 = _defaultEv100;
            _camera.Background = CameraBackground.Skybox;
            _camera.OverrideRendering = false;
            _camera.AntiAliasing = AntiAliasingMode.None;
            return;
        }

        _camera.Profile = sceneCamera.Profile;
        _camera.VolumeMask = sceneCamera.VolumeMask;
        _camera.EV100 = sceneCamera.EV100;
        _camera.Background = sceneCamera.Background == CameraBackground.None ? CameraBackground.Skybox : sceneCamera.Background;
        _camera.BackgroundColor = sceneCamera.BackgroundColor;
        _camera.OverrideRendering = sceneCamera.OverrideRendering;
        _camera.HDR = sceneCamera.HDR;
        _camera.RenderingPath = sceneCamera.RenderingPath;
        _camera.EarlyDepth = sceneCamera.EarlyDepth;
        _camera.AntiAliasing = sceneCamera.AntiAliasing;
        _camera.Fxaa = sceneCamera.Fxaa;
        _camera.Smaa = sceneCamera.Smaa;
        _camera.Taa = sceneCamera.Taa;
    }

    private static Camera? FindSceneCamera(Scene scene)
    {
        // First try to find a camera tagged "Main Camera"
        foreach (GameObject go in scene.Objects)
        {
            if (go.HideFlags.HasFlag(HideFlags.HideAndDontSave)) continue;
            if (!go.CompareTag("Main Camera")) continue;

            Camera? cam = go.GetComponent<Camera>();
            if (cam.IsValid()) return cam;
        }

        // Fallback: first visible Camera in the scene
        foreach (GameObject go in scene.Objects)
        {
            if (go.HideFlags.HasFlag(HideFlags.HideAndDontSave)) continue;

            Camera? cam = go.GetComponent<Camera>();
            if (cam.IsValid()) return cam;
        }

        return null;
    }

    // ================================================================
    //  Camera Controls
    // ================================================================

    /// <summary>
    /// Process input for the editor camera. Call each frame with delta time.
    /// Right-click + mouse look, WASD to move, middle mouse to pan, scroll to zoom/speed.
    /// </summary>
    public bool ProcessInput(float dt, bool isHovered, Float2 mousePos, Float2 panelOrigin, Float2 panelSize)
    {
        // While flying the pointer is pinned at the lock center rather than under the panel, so hover
        // cannot be trusted until the gesture ends and the lock context is back off the stack.
        // Flight still settles toward its target once the pointer has left the view.
        if (!isHovered && !_flying)
        {
            ApplyMovementSmoothing(dt);
            return false;
        }

        bool consumed = false;
        float scroll = Input.MouseWheelDelta;

        if (Is2D)
            return Process2DInput(scroll, mousePos, panelOrigin, panelSize, dt);

        // Scroll to dolly forward/back (also adjusts orbit distance)
        if (scroll != 0 && !Input.GetMouseButton(1))
        {
            ClearMovementSmoothing();
            if (_camera.IsOrthographic)
            {
                // Moving along the view direction changes nothing an orthographic projection can
                // show, so the wheel has to resize the box instead of dollying.
                SetOrthographicSize(_camera.OrthographicSize * MathF.Pow(0.9f, scroll));
            }
            else
            {
                Float3 forward = GetForwardFromAngles();
                float dolly = scroll * _orbitDistance * 0.1f;
                _position += forward * dolly;
                _orbitDistance = MathF.Max(0.1f, _orbitDistance - dolly);
                UpdateTransform();
            }
            consumed = true;
        }

        // Alt + Left mouse = orbit around a pivot captured when the gesture starts. Orbiting the
        // selection (when present) keeps the thing you care about centered, otherwise a point ahead.
        bool orbiting = Input.IsAltPressed && Input.GetMouseButton(0);
        if (orbiting && !_wasOrbiting)
        {
            _orbitPivot = ComputeOrbitPivot();
            _orbitDistance = MathF.Max(0.1f, Float3.Length(_orbitPivot - _position));
        }
        if (orbiting)
        {
            ClearMovementSmoothing();
            Float2 delta = Input.MouseDelta;

            _yaw += delta.X * 0.3f;
            _pitch += delta.Y * 0.3f;
            _pitch = MathF.Max(-89f, MathF.Min(89f, _pitch));

            // Reposition so the pivot stays fixed and centered, using the transform's actual forward.
            UpdateTransform();
            _position = _orbitPivot - _cameraObject.Transform.Forward * _orbitDistance;
            UpdateTransform();
            consumed = true;
        }
        _wasOrbiting = orbiting;

        // Alt + Right mouse = dolly zoom
        if (Input.IsAltPressed && Input.GetMouseButton(1))
        {
            ClearMovementSmoothing();
            Float2 delta = Input.MouseDelta;
            if (_camera.IsOrthographic)
            {
                // Same reason as the wheel: there is nothing to dolly toward in an orthographic view.
                SetOrthographicSize(_camera.OrthographicSize * (1f - (delta.X + delta.Y) * 0.02f));
            }
            else
            {
                float zoomDelta = (delta.X + delta.Y) * 0.02f * _orbitDistance;
                Float3 forward = GetForwardFromAngles();
                _position += forward * zoomDelta;
                _orbitDistance = MathF.Max(0.1f, _orbitDistance - zoomDelta);
                UpdateTransform();
            }
            consumed = true;
        }

        // Middle mouse = pan
        if (Input.GetMouseButton(2))
        {
            ClearMovementSmoothing();
            Float2 delta = Input.MouseDelta;
            float panScale = 0.01f * _moveSpeed;
            Float3 right = _cameraObject.Transform.Right;
            Float3 up = _cameraObject.Transform.Up;
            _position -= right * delta.X * panScale;
            _position += up * delta.Y * panScale;
            UpdateTransform();
            consumed = true;
        }

        // Right mouse = look + WASD (with cursor lock). The press is recorded here rather than when the
        // look starts, so a press released without moving is still recognised as a click.
        if (!_rightClickStartedHere && Input.GetMouseButtonDown(1))
        {
            _rightClickStartedHere = true;
            _rightDownAt = Runtime.Time.UnscaledTotalTime;
            RightClickPointer = mousePos;
            _rightTravel = 0f;
            _rightMoved = false;
            _rightDownYaw = _yaw;
            _rightDownPitch = _pitch;
        }

        if (_rightClickStartedHere && !_flying && Input.GetMouseButton(1) && _lastMousePos != mousePos)
        {
            _lockContext.PanelOrigin = panelOrigin;
            _lockContext.PanelSize = panelSize;
            _flying = true;
            Input.PushLockContext(_lockContext);
            Input.LockCursor();
        }
        _lastMousePos = mousePos;
        if (Input.GetMouseButton(1) && _flying)
        {
            Float2 delta = Input.MouseDelta;
            _rightTravel += Float2.Length(delta);

            // Mouse look
            _yaw += delta.X * 0.2f;
            _pitch += delta.Y * 0.2f;
            _pitch = MathF.Max(-89f, MathF.Min(89f, _pitch));

            // WASD movement
            Float3 forward = _cameraObject.Transform.Forward;
            Float3 right = _cameraObject.Transform.Right;
            Float3 move = Float3.Zero;

            if (Input.GetKey(KeyCode.W)) move += forward;
            if (Input.GetKey(KeyCode.S)) move -= forward;
            if (Input.GetKey(KeyCode.D)) move += right;
            if (Input.GetKey(KeyCode.A)) move -= right;
            if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.Space)) move += Float3.UnitY;
            if (Input.GetKey(KeyCode.Q)) move -= Float3.UnitY;

            float speed = _moveSpeed * dt;
            if (Input.IsShiftPressed) speed *= 3f;

            if (Float3.LengthSquared(move) > 0)
            {
                _rightMoved = true;
                move = Float3.Normalize(move) * speed;
                _moveTarget = (_moveTarget ?? _position) + move;
            }

            // Scroll adjusts move speed while RMB held
            if (scroll != 0)
            {
                _moveSpeed *= 1f + scroll * 0.15f;
                _moveSpeed = MathF.Max(0.5f, MathF.Min(100f, _moveSpeed));
                _speedChangedTime = Runtime.Time.UnscaledTotalTime;
            }

            // A glide updates the transform once it has moved, below.
            if (_moveTarget == null) UpdateTransform();
            consumed = true;
        }

        // The up edge can land in a frame before this runs, so flying also releases once the
        // button is no longer held; a lock left engaged would strand the cursor at the lock center.
        if (Input.GetMouseButtonUp(1) || (_flying && !Input.GetMouseButton(1)))
        {
            // Only release the lock if this press actually took one; a press that never moved never did.
            if (_flying)
            {
                _flying = false;
                Input.UnlockCursor();
                Input.PopLockContext();
            }

            // A quick press that went nowhere was a click, not a look around, so the view goes back as it was
            if (!_rightMoved && _rightTravel < 4f && Runtime.Time.UnscaledTotalTime - _rightDownAt < 0.3)
            {
                _yaw = _rightDownYaw;
                _pitch = _rightDownPitch;
                UpdateTransform();
                _rightClicked = true;
            }
        }

        if(Input.GetMouseButtonUp(1))
            _rightClickStartedHere = false;

        // F = focus on selection
        if (ShortcutManager.IsPressed("Scene/Focus") && !System.Linq.Enumerable.Any(SceneToolManager.Live, t => t.TakesShortcut("Scene/Focus")))
        {
            FocusSelection();
            consumed = true;
        }

        ApplyMovementSmoothing(dt);

        return consumed;
    }

    // 2D navigation: right, middle or Alt and left drag pans, the wheel zooms toward the pointer, Alt and right drag zooms
    private bool Process2DInput(float scroll, Float2 mousePos, Float2 panelOrigin, Float2 panelSize, float dt)
    {
        bool consumed = false;
        Float2 pointer = mousePos - panelOrigin;

        if (scroll != 0)
        {
            ClearMovementSmoothing();
            Zoom2D(MathF.Pow(0.9f, scroll), pointer, panelSize);
            consumed = true;
        }

        if (Input.IsAltPressed && Input.GetMouseButton(1))
        {
            Float2 delta = Input.MouseDelta;
            Zoom2D(1f - (delta.X + delta.Y) * 0.01f, panelSize * 0.5f, panelSize);
            consumed = true;
        }
        else if (Input.GetMouseButton(2) || (Input.IsAltPressed && Input.GetMouseButton(0)) || Input.GetMouseButton(1))
        {
            Float2 delta = Input.MouseDelta;
            if (Input.GetMouseButton(1)) _rightTravel += Float2.Length(delta);
            ClearMovementSmoothing();
            Pan2D(delta, panelSize);
            consumed = true;
        }

        // A quick right press that went nowhere is a click, which opens the scene view's menu
        if (Input.GetMouseButtonDown(1))
        {
            _rightDownAt = Runtime.Time.UnscaledTotalTime;
            RightClickPointer = mousePos;
            _rightTravel = 0f;
        }
        if (Input.GetMouseButtonUp(1) && _rightTravel < 4f && Runtime.Time.UnscaledTotalTime - _rightDownAt < 0.3)
            _rightClicked = true;

        if (ShortcutManager.IsPressed("Scene/Focus") && !System.Linq.Enumerable.Any(SceneToolManager.Live, t => t.TakesShortcut("Scene/Focus")))
        {
            FocusSelection();
            consumed = true;
        }

        ApplyMovementSmoothing(dt);
        return consumed;
    }

    /// <summary>Moves the camera toward the WASD flight target.</summary>
    private void ApplyMovementSmoothing(float dt)
    {
        if (_moveTarget is not { } target) return;

        _position = Maths.SmoothDamp(_position, target, ref _moveVelocity, _moveSmoothing, float.PositiveInfinity, dt);

        if (Float3.LengthSquared(_position - target) < 1e-6f)
        {
            _position = target;
            ClearMovementSmoothing();
        }
        UpdateTransform();
    }

    /// <summary>Drops the flight target, so the camera stops gliding once it is placed directly (orbit, pan, zoom, focus).</summary>
    private void ClearMovementSmoothing()
    {
        _moveTarget = null;
        _moveVelocity = Float3.Zero;
    }

    /// <summary>Releases a mid-gesture flight whose owning panel closed before RMB went up; without this
    /// the lock context and locked cursor would stay stranded on Input's stacks.</summary>
    public void ReleaseFlight()
    {
        if (!_flying) return;
        _flying = false;
        Input.UnlockCursor();
        Input.PopLockContext();
    }

    /// <summary>
    /// Pivot for an orbit gesture: the selection's bounds/position center when something is selected,
    /// otherwise a point ahead of the camera at the current orbit distance.
    /// </summary>
    private Float3 ComputeOrbitPivot()
    {
        Float3 min = new(float.MaxValue);
        Float3 max = new(float.MinValue);
        bool anyBounds = false;
        int count = 0;
        Float3 positionSum = Float3.Zero;

        Float3 pivotNormal = Float3.Zero;

        foreach (GameObject go in Selection.GetSelected<GameObject>())
        {
            count++;
            positionSum += go.Transform.Position;
            AccumulateRendererBounds(go, ref min, ref max, ref anyBounds);
            AccumulateUIBounds(go, ref min, ref max, ref anyBounds, ref pivotNormal);
        }

        if (anyBounds) return (min + max) * 0.5f;
        if (count > 0) return positionSum / count;
        return _position + _cameraObject.Transform.Forward * _orbitDistance;
    }

    /// <summary> Moves the camera to frame the currently selected objects, centering on their combined bounds or average position. </summary>
    public void FocusSelection()
    {
        Float3 min = new(float.MaxValue);
        Float3 max = new(float.MinValue);
        bool anyBounds = false;
        int goCount = 0;
        Float3 positionSum = Float3.Zero;

        bool anyRenderer = false;
        Float3 uiNormal = Float3.Zero;
        bool anyUI = false;

        foreach (GameObject go in Selection.GetSelected<GameObject>())
        {
            goCount++;
            positionSum += go.Transform.Position;
            AccumulateRendererBounds(go, ref min, ref max, ref anyRenderer);
            AccumulateUIBounds(go, ref min, ref max, ref anyUI, ref uiNormal);
        }
        if (goCount == 0) return;
        anyBounds = anyRenderer || anyUI;

        // Frame size is driven by renderer bounds when any are present; otherwise fall
        // back to the Transform position(s) so even empty GOs (lights, cameras) focus.
        Float3 target;
        float radius;
        if (anyBounds)
        {
            target = (min + max) * 0.5f;
            Float3 size = max - min;
            radius = MathF.Max(0.5f, Float3.Length(size) * 0.5f);
        }
        else
        {
            target = positionSum / goCount;
            radius = 0.5f;
        }

        // A UI-only selection is a flat rect, so the view swings around to face it from whichever side
        // the camera is already on. Anything with geometry keeps the angle it was viewed from.
        if (!Is2D && anyUI && !anyRenderer && Float3.LengthSquared(uiNormal) > 1e-8f)
        {
            Float3 facing = Float3.Normalize(uiNormal);
            if (Float3.Dot(facing, _position - target) < 0f) facing = -facing;
            FaceDirection(-facing);
        }

        Frame(target, radius);
    }

    /// <summary>Moves the camera back along its view to fit a sphere, keeping the angle it looks from.</summary>
    public void Frame(Float3 target, float radius)
    {
        if (_camera.IsOrthographic)
        {
            ClearMovementSmoothing();
            if (Is2D) target = new Float3(target.X, target.Y, 0f);
            _camera.OrthographicSize = Math.Clamp(radius * 1.1f, MinOrthographicSize, MaxOrthographicSize);
            _position = target - GetForwardFromAngles() * _orbitDistance;
            UpdateTransform();
            SyncOrthographicDepth();
            return;
        }

        // Distance that fits the object in the vertical FOV, with a little padding.
        float fovRad = _camera.FieldOfView * MathF.PI / 180f;
        float dist = radius / MathF.Tan(fovRad * 0.5f) + radius;
        dist = MathF.Max(dist, 0.5f);

        // Set orbit distance and position camera to look at target
        ClearMovementSmoothing();
        _orbitDistance = dist;
        _position = target - GetForwardFromAngles() * dist;
        UpdateTransform();
    }

    private static void AccumulateRendererBounds(GameObject go, ref Float3 min, ref Float3 max, ref bool any)
    {
        MeshRenderer? mr = go.GetComponent<MeshRenderer>();
        if (mr.IsValid() && mr.Mesh.IsValid())
        {
            AABB wb = mr.Mesh.bounds.TransformBy(go.Transform.LocalToWorldMatrix);
            min = new Float3(MathF.Min(min.X, wb.Min.X), MathF.Min(min.Y, wb.Min.Y), MathF.Min(min.Z, wb.Min.Z));
            max = new Float3(MathF.Max(max.X, wb.Max.X), MathF.Max(max.Y, wb.Max.Y), MathF.Max(max.Z, wb.Max.Z));
            any = true;
        }
        SkinnedMeshRenderer? smr = go.GetComponent<SkinnedMeshRenderer>();
        if (smr.IsValid() && smr.SharedMesh.IsValid())
        {
            AABB wb = smr.SharedMesh.bounds.TransformBy(go.Transform.LocalToWorldMatrix);
            min = new Float3(MathF.Min(min.X, wb.Min.X), MathF.Min(min.Y, wb.Min.Y), MathF.Min(min.Z, wb.Min.Z));
            max = new Float3(MathF.Max(max.X, wb.Max.X), MathF.Max(max.Y, wb.Max.Y), MathF.Max(max.Z, wb.Max.Z));
            any = true;
        }
        foreach (GameObject child in go.Children)
            AccumulateRendererBounds(child, ref min, ref max, ref any);
    }

    /// <summary>
    /// Grows the bounds by the world rect of any canvas or UI element on this object or below it, and
    /// reports the facing of the last rect seen so the view can be squared up to it.
    /// </summary>
    private static void AccumulateUIBounds(GameObject go, ref Float3 min, ref Float3 max, ref bool any, ref Float3 normal)
    {
        GameCanvas? canvas = go.GetComponent<GameCanvas>();
        if (canvas.IsValid())
        {
            Rect root = canvas.RootRect;
            Float4x4 toWorld = canvas.CanvasToWorld;
            Include(Float4x4.TransformPoint(new Float3((float)root.Min.X, (float)root.Min.Y, 0f), toWorld), ref min, ref max, ref any);
            Include(Float4x4.TransformPoint(new Float3((float)root.Min.X, (float)root.Max.Y, 0f), toWorld), ref min, ref max, ref any);
            Include(Float4x4.TransformPoint(new Float3((float)root.Max.X, (float)root.Max.Y, 0f), toWorld), ref min, ref max, ref any);
            Include(Float4x4.TransformPoint(new Float3((float)root.Max.X, (float)root.Min.Y, 0f), toWorld), ref min, ref max, ref any);
            normal = new Float3(toWorld.c2.X, toWorld.c2.Y, toWorld.c2.Z);
        }

        if (go.RectTransform is { } rect)
        {
            rect.ForceUpdateRectTransforms();
            Float3[] corners = new Float3[4];
            rect.GetWorldCorners(corners);
            if (corners[0] != corners[2])
            {
                foreach (Float3 corner in corners)
                    Include(corner, ref min, ref max, ref any);

                Float3 edgeX = corners[3] - corners[0];
                Float3 edgeY = corners[1] - corners[0];
                normal = Float3.Cross(edgeX, edgeY);
            }
        }

        foreach (GameObject child in go.Children)
            AccumulateUIBounds(child, ref min, ref max, ref any, ref normal);
    }

    private static void Include(Float3 point, ref Float3 min, ref Float3 max, ref bool any)
    {
        min = new Float3(MathF.Min(min.X, point.X), MathF.Min(min.Y, point.Y), MathF.Min(min.Z, point.Z));
        max = new Float3(MathF.Max(max.X, point.X), MathF.Max(max.Y, point.Y), MathF.Max(max.Z, point.Z));
        any = true;
    }

    /// <summary>Points the camera along <paramref name="forward"/> without moving it.</summary>
    private void FaceDirection(Float3 forward)
    {
        if (Float3.LengthSquared(forward) < 1e-8f) return;

        forward = Float3.Normalize(forward);
        _yaw = Maths.ToDegrees(MathF.Atan2(forward.X, forward.Z));
        _pitch = Math.Clamp(Maths.ToDegrees(MathF.Asin(-forward.Y)), -89f, 89f);
        UpdateTransform();
    }

    /// <summary> Sets the camera's yaw and pitch without changing its position. Pitch is clamped to +/-89 degrees. </summary>
    public void SetOrientation(float yaw, float pitch)
    {
        if (Is2D) return;
        _yaw = yaw;
        _pitch = MathF.Max(-89f, MathF.Min(89f, pitch));
        UpdateTransform();
    }

    /// <summary> Converts a screen-space coordinate into a world-space ray using the editor camera's projection. </summary>
    public Ray ScreenPointToRay(Float2 screenPos, Float2 panelSize)
    {
        return _camera.ScreenPointToRay(screenPos, panelSize);
    }

    /// <summary>Compute forward direction from yaw/pitch angles without reading the transform.</summary>
    private Float3 GetForwardFromAngles()
    {
        float yawRad = _yaw * MathF.PI / 180f;
        float pitchRad = _pitch * MathF.PI / 180f;
        float cosPitch = MathF.Cos(pitchRad);
        return new Float3(
            MathF.Sin(yawRad) * cosPitch,
            -MathF.Sin(pitchRad),
            MathF.Cos(yawRad) * cosPitch
        );
    }

    private void UpdateTransform()
    {
        _cameraObject.Transform.Position = _position;
        _cameraObject.Transform.LocalEulerAngles = new Float3(_pitch, _yaw, 0);
    }

    /// <summary> Releases the camera's effect features and disposes the render target. </summary>
    public void Dispose()
    {
        ReleaseSceneReferences();
        if (_renderTarget.IsValid()) _renderTarget.Dispose();
        _renderTarget = null;
    }
}
