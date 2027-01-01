// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.PaperUI;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

namespace Prowl.Runtime.GUI;

/// <summary>
/// Drives every <see cref="PaperPointer"/> in its scene into the <see cref="PaperSurface"/>s they reach. The first enabled
/// one in a scene does the work, any extras stay inert. It runs early in Update, before gameplay and before the surfaces
/// build in LateUpdate, so a surface's widgets see this frame's input when they build.
/// </summary>
/// <remarks>
/// Each pointer reaches the nearest surface its ray lands on something drawn or interactive. A surface pressed is held by
/// that pointer until its buttons are all up, the pointer projected onto its plane wherever it goes so drags keep
/// tracking, and no other pointer reaches it meanwhile. Fingers on a touch screen go through the <see cref="MousePaperPointer"/>,
/// any number at once, each to the surface it landed on. A surface no pointer reaches sees its pointer go absent. A press
/// on a surface moves the keyboard to it. A press on none only lets go of a text field, so menu focus survives clicks in
/// the game. Keys and the gamepad go to the surface last pressed, or to the screen surface on top when none was.
/// </remarks>
[AddComponentMenu("UI/Paper Input")]
[ExecutionOrder(-1000)]
[MovedFrom("Prowl.Runtime")]
public sealed class PaperInput : Component
{
    private static readonly List<PaperInput> s_active = [];

    [SerializeIgnore] private PaperSurface? _focused;
    [SerializeIgnore] private readonly Dictionary<PaperSurface, PaperPointer> _holders = [];
    [SerializeIgnore] private readonly Dictionary<long, PaperSurface> _fingers = []; // The surface each finger landed on
    [SerializeIgnore] private HashSet<PaperSurface> _reached = [], _reachedLast = [];

    /// <summary>Whether the first gamepad's d-pad, left stick, A and B move focus, confirm and back out on the surface keys go to.</summary>
    public bool GamepadNavigation = true;

    /// <summary>Which gamepad navigates, 0 for the first.</summary>
    public int GamepadIndex;

    [SerializeIgnore] private NavigationDirection? _stickDirection;
    [SerializeIgnore] private float _stickRepeatAt;

    /// <summary>The surface that receives the keyboard, the last one pressed. Null when none.</summary>
    public PaperSurface? Focused => _focused;

    /// <summary>Where keys and the gamepad go: the surface last pressed, else the screen surface on top.</summary>
    public PaperSurface? KeyTarget => _focused.IsValid() ? _focused : PaperSurface.TopScreen(GameObject.Scene);

    /// <summary>The input driving a scene, the first enabled one in it, or null.</summary>
    public static PaperInput? Of(Scene? scene)
    {
        foreach (PaperInput input in s_active)
            if (input.IsValid() && input.EnabledInHierarchy && ReferenceEquals(input.GameObject.Scene, scene)) return input;
        return null;
    }

    public override void OnEnable()
    {
        if (!s_active.Contains(this)) s_active.Add(this);
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        foreach (PaperSurface surface in _reachedLast)
            if (surface.IsValid()) surface.Paper.SetPointerAbsent();
        foreach (PaperSurface surface in _fingers.Values)
            if (surface.IsValid()) surface.Paper.CancelTouches();
        _reachedLast.Clear();
        _holders.Clear();
        _fingers.Clear();
        Focus(null);
    }

    public override void Update()
    {
        Scene scene = GameObject.Scene;
        if (!ReferenceEquals(Of(scene), this)) return;

        _reached.Clear();
        IReadOnlyList<PaperPointer> pointers = PaperPointer.Active;
        for (int i = 0; i < pointers.Count; i++)
            if (pointers[i] is { } pointer && pointer.IsValid() && pointer.EnabledInHierarchy && ReferenceEquals(pointer.GameObject.Scene, scene))
                Step(scene, pointer);

        StepTouches(scene);

        foreach (PaperSurface surface in _reachedLast)
            if (surface.IsValid() && !_reached.Contains(surface)) surface.Paper.SetPointerAbsent();
        (_reached, _reachedLast) = (_reachedLast, _reached);

        if (_focused.IsValid() && !_focused.EnabledInHierarchy) Focus(null);
        PaperSurface? keys = KeyTarget;
        if (keys.IsValid())
        {
            PaperInputBridge.PumpKeys(keys.Paper);
            if (GamepadNavigation) PumpGamepad(keys);
        }
    }

    // The d-pad steps once per press, the stick steps when pushed past half way and repeats while held
    private void PumpGamepad(PaperSurface surface)
    {
        if (!Input.IsGamepadConnected(GamepadIndex)) return;
        Paper paper = surface.Paper;
        if (Input.GetGamepadButtonDown(GamepadButton.DPadUp, GamepadIndex)) paper.Navigate(NavigationDirection.Up);
        if (Input.GetGamepadButtonDown(GamepadButton.DPadDown, GamepadIndex)) paper.Navigate(NavigationDirection.Down);
        if (Input.GetGamepadButtonDown(GamepadButton.DPadLeft, GamepadIndex)) paper.Navigate(NavigationDirection.Left);
        if (Input.GetGamepadButtonDown(GamepadButton.DPadRight, GamepadIndex)) paper.Navigate(NavigationDirection.Right);
        if (Input.GetGamepadButtonDown(GamepadButton.A, GamepadIndex)) paper.Submit();
        if (Input.GetGamepadButtonDown(GamepadButton.B, GamepadIndex)) paper.Cancel();

        Float2 stick = Input.GetGamepadLeftStick(GamepadIndex);
        NavigationDirection? direction = Maths.Max(Maths.Abs(stick.X), Maths.Abs(stick.Y)) < 0.5f ? null
            : Maths.Abs(stick.X) > Maths.Abs(stick.Y) ? (stick.X > 0 ? NavigationDirection.Right : NavigationDirection.Left)
            : stick.Y > 0 ? NavigationDirection.Up : NavigationDirection.Down;
        float now = Time.UnscaledTotalTime;
        if (direction != _stickDirection)
        {
            _stickDirection = direction;
            _stickRepeatAt = now + 0.4f;
            if (direction is { } first) paper.Navigate(first);
        }
        else if (direction is { } held && now >= _stickRepeatAt)
        {
            _stickRepeatAt = now + 0.12f;
            paper.Navigate(held);
        }
    }

    // Each finger holds the surface it lands on until it lifts. They look through the same camera as the mouse.
    private void StepTouches(Scene scene)
    {
        if (Input.TouchCount > 0 && MouseOf(scene) is { } mouse)
        {
            for (int i = 0; i < Input.TouchCount; i++)
                StepTouch(scene, mouse, Input.GetTouch(i));
        }
        else if (_fingers.Count > 0)
        {
            foreach (PaperSurface surface in _fingers.Values)
                if (surface.IsValid()) PaperInputBridge.CancelLostTouches(surface.Paper);
            _fingers.Clear();
        }
    }

    private void StepTouch(Scene scene, MousePaperPointer mouse, in Touch touch)
    {
        if (!mouse.TryLookThrough(touch.Position, out Camera camera, out Float2 screenPoint, out Ray ray)) return;

        if (touch.Phase == TouchPhase.Began)
        {
            if (!PaperSurface.RaycastScreen(scene, camera, screenPoint, out PaperSurface? hit, out _)
                && (!PaperSurface.Raycast(scene, ray, out hit, out _, out float distance) || distance > mouse.MaxDistance)) return;
            if (!hit.IsValid() || HeldByAnother(hit, mouse)) return;
            _fingers[touch.Id] = hit;
            Focus(hit);
        }

        if (!_fingers.TryGetValue(touch.Id, out PaperSurface? surface)) return;
        if (surface.IsValid() && (surface.TryProjectScreen(camera, screenPoint, out Float2 point) || surface.TryProjectRay(ray, out point, out _)))
            PaperInputBridge.FeedTouch(surface.Paper, touch, point);
        else if (surface.IsValid() && touch.Phase == TouchPhase.Ended)
            surface.Paper.TouchCancel(touch.Id);

        if (touch.Phase == TouchPhase.Ended) _fingers.Remove(touch.Id);
    }

    private bool HeldByAnother(PaperSurface surface, PaperPointer pointer)
        => _holders.TryGetValue(surface, out PaperPointer? holder) && !ReferenceEquals(holder, pointer) && holder.IsValid() && ReferenceEquals(holder._holding, surface);

    private static MousePaperPointer? MouseOf(Scene scene)
    {
        foreach (PaperPointer pointer in PaperPointer.Active)
            if (pointer is MousePaperPointer mouse && mouse.IsValid() && mouse.EnabledInHierarchy && ReferenceEquals(mouse.GameObject.Scene, scene)) return mouse;
        return null;
    }

    private void Step(Scene scene, PaperPointer pointer)
    {
        pointer.Prepare(scene);
        bool hasRay = pointer.TryGetRay(out Ray ray);
        bool hasScreen = pointer.TryGetScreenPoint(out Camera? camera, out Float2 screenPoint) && camera.IsValid();
        PaperSurface? hit = null;
        Float2 hitPoint = Float2.Zero;
        float hitDistance = 0f;
        if (hasScreen && PaperSurface.RaycastScreen(scene, camera!, screenPoint, out hit, out hitPoint))
            hitDistance = 0f;
        else if (hasRay && PaperSurface.Raycast(scene, ray, out hit, out hitPoint, out hitDistance) && hitDistance > pointer.MaxDistance)
            hit = null;

        // A surface another pointer holds is out of reach until that pointer lets go
        if (hit.IsValid() && HeldByAnother(hit, pointer))
            hit = null;

        PaperSurface? held = pointer._holding.IsValid() && pointer._holding.EnabledInHierarchy ? pointer._holding : null;
        PaperSurface? target = held.IsValid() ? held : hit;
        Float2 point = hitPoint;
        float? distance = hit.IsValid() ? hitDistance : null;
        if (target.IsValid() && !ReferenceEquals(target, hit))
        {
            if (hasScreen && target.TryProjectScreen(camera!, screenPoint, out Float2 onScreen))
            {
                point = onScreen;
                distance = 0f;
            }
            else if (hasRay && target.TryProjectRay(ray, out Float2 projected, out float projectedDistance))
            {
                point = projected;
                distance = projectedDistance;
            }
            else
            {
                point = target.Paper.PointerPos;
            }
        }

        bool anyDown = false, anyHeld = false;
        Span<bool> down = stackalloc bool[PaperPointer.s_buttons.Length];
        Span<bool> up = stackalloc bool[PaperPointer.s_buttons.Length];
        for (int i = 0; i < PaperPointer.s_buttons.Length; i++)
        {
            bool now = pointer.IsHeld(PaperPointer.s_buttons[i]);
            down[i] = now && !pointer._wasHeld[i];
            up[i] = !now && pointer._wasHeld[i];
            pointer._wasHeld[i] = now;
            anyDown |= down[i];
            anyHeld |= now;
        }

        if (target.IsValid())
        {
            Paper paper = target.Paper;
            // A mouse that follows a finger reports what it reached, but the surface is fed the finger itself
            if (pointer is not MousePaperPointer || !Input.IsMouseFromTouch)
            {
                paper.PointerKind = pointer.Kind;
                paper.DragThreshold = new Float2(pointer.DragThreshold, pointer.DragThreshold);
                paper.SetPointerState(PaperMouseBtn.Unknown, point.X, point.Y, false, true);
                for (int i = 0; i < PaperPointer.s_buttons.Length; i++)
                {
                    if (down[i]) paper.SetPointerState(PaperPointer.s_buttons[i], point.X, point.Y, true, false);
                    if (up[i]) paper.SetPointerState(PaperPointer.s_buttons[i], point.X, point.Y, false, false);
                }
            }
            float scroll = pointer.Scroll;
            if (Maths.Abs(scroll) > 0.0001f) paper.SetPointerWheel(scroll);
            _reached.Add(target);
        }

        if (anyDown && target.IsValid()) Focus(target);
        else if (anyDown && _focused.IsValid() && _focused.Paper.WantsCaptureKeyboard) _focused.Paper.ClearFocus();
        if (anyDown)
        {
            pointer._holding = target;
            if (target.IsValid()) _holders[target] = pointer;
        }
        else if (!anyHeld && pointer._holding.IsValid())
        {
            _holders.Remove(pointer._holding);
            pointer._holding = null;
        }

        pointer.Report(target, point, distance, anyDown, anyHeld);
    }

    /// <summary>Hands the keyboard to a surface, releasing what the previous one held and clearing its focused element.</summary>
    public void Focus(PaperSurface? surface)
    {
        if (ReferenceEquals(surface, _focused)) return;
        if (_focused.IsValid())
        {
            PaperInputBridge.ReleaseKeys(_focused.Paper);
            _focused.Paper.ClearFocus();
        }
        _focused = surface;
    }
}

/// <summary>
/// Something that points at <see cref="PaperSurface"/>s: a mouse through a camera, a laser, a fingertip. A scene's
/// <see cref="PaperInput"/> reads every enabled one each frame and reports back what it reached.
/// </summary>
[MovedFrom("Prowl.Runtime")]
public abstract class PaperPointer : Component
{
    private static readonly List<PaperPointer> s_active = [];

    /// <summary>Every enabled pointer, in every scene.</summary>
    public static IReadOnlyList<PaperPointer> Active => s_active;

    internal static readonly PaperMouseBtn[] s_buttons = [PaperMouseBtn.Left, PaperMouseBtn.Right, PaperMouseBtn.Middle];
    internal readonly bool[] _wasHeld = new bool[s_buttons.Length];
    internal PaperSurface? _holding;

    /// <summary>How far the pointer reaches, in world units.</summary>
    public float MaxDistance = float.MaxValue;

    /// <summary>Canvas pixels the pointer moves after a press before it becomes a drag.</summary>
    public float DragThreshold = 4f;

    /// <summary>What drives the pointer, so widgets can adapt.</summary>
    public abstract PaperPointerKind Kind { get; }

    /// <summary>The surface it reached this frame, or holds with a press. Null when none.</summary>
    public PaperSurface? Target { get; private set; }

    /// <summary>Where on <see cref="Target"/> it points, in canvas pixels.</summary>
    public Float2 CanvasPoint { get; private set; }

    /// <summary>How far along its ray <see cref="Target"/> is, or null when it reaches none.</summary>
    public float? Distance { get; private set; }

    /// <summary>Raised when <see cref="Target"/> changes.</summary>
    public event Action<PaperPointer>? TargetChanged;

    /// <summary>Raised the frame a button goes down, whatever it lands on.</summary>
    public event Action<PaperPointer>? Pressed;

    /// <summary>Raised the frame its last button comes up.</summary>
    public event Action<PaperPointer>? Released;

    /// <summary>The id of the Paper element under it on <see cref="Target"/> as of the last build, 0 for none.</summary>
    public int Element { get; private set; }

    /// <summary>Raised when <see cref="Element"/> changes, the pointer moving onto another widget or off them all.</summary>
    public event Action<PaperPointer>? ElementChanged;

    [SerializeIgnore] private bool _wasAnyHeld;

    /// <summary>Called by the scene's <see cref="PaperInput"/> before it reads the pointer each frame.</summary>
    protected internal virtual void Prepare(Scene scene) { }

    /// <summary>The ray it points along this frame, false when it points nowhere.</summary>
    public abstract bool TryGetRay(out Ray ray);

    /// <summary>
    /// Where it points on a camera's picture this frame, 0 to 1 across the camera's target from the top left, for screen
    /// canvases over that camera. False for a pointer that only points into the world.
    /// </summary>
    public virtual bool TryGetScreenPoint(out Camera? camera, out Float2 screenPoint)
    {
        camera = null;
        screenPoint = Float2.Zero;
        return false;
    }

    /// <summary>Whether a button is held this frame.</summary>
    public abstract bool IsHeld(PaperMouseBtn button);

    /// <summary>Scrolling this frame, positive up, as the mouse wheel does.</summary>
    public virtual float Scroll => 0f;

    public override void OnEnable()
    {
        if (!s_active.Contains(this)) s_active.Add(this);
    }

    public override void OnDisable()
    {
        s_active.Remove(this);
        Array.Clear(_wasHeld);
        _holding = null;
        Target = null;
        Distance = null;
        Element = 0;
        _wasAnyHeld = false;
    }

    internal void Report(PaperSurface? target, Float2 point, float? distance, bool anyDown, bool anyHeld)
    {
        bool changed = !ReferenceEquals(target, Target);
        int element = target.IsValid() ? target.Paper.HoveredElementId : 0;
        bool elementChanged = element != Element;
        Target = target;
        CanvasPoint = point;
        Distance = distance;
        Element = element;
        if (changed) TargetChanged?.Invoke(this);
        if (elementChanged) ElementChanged?.Invoke(this);
        if (anyDown) Pressed?.Invoke(this);
        if (_wasAnyHeld && !anyHeld) Released?.Invoke(this);
        _wasAnyHeld = anyHeld;
    }
}

/// <summary>The mouse, cast into the scene through a camera, by default the one on this GameObject or else the scene's main camera.</summary>
[AddComponentMenu("UI/Mouse Paper Pointer")]
[MovedFrom("Prowl.Runtime")]
public sealed class MousePaperPointer : PaperPointer
{
    /// <summary>The camera the mouse looks through, null for the one on this GameObject or the scene's main camera.</summary>
    public Camera? Camera;

    public override PaperPointerKind Kind => PaperPointerKind.Mouse;

    public override bool TryGetRay(out Ray ray)
    {
        ray = default;
        Camera? camera = LookingThrough();
        if (camera.IsNotValid() || !ReadPointer(out Float2 size, out Float2 position)) return false;
        ray = camera.ScreenPointToRay(position, size);
        return true;
    }

    public override bool TryGetScreenPoint(out Camera? camera, out Float2 screenPoint)
    {
        screenPoint = Float2.Zero;
        camera = LookingThrough();
        if (camera.IsNotValid() || !ReadPointer(out Float2 size, out Float2 position)) return false;
        screenPoint = new Float2(position.X / Maths.Max(size.X, 1f), position.Y / Maths.Max(size.Y, 1f));
        return true;
    }

    private Camera? LookingThrough()
    {
        Camera? camera = Camera.IsValid() ? Camera : GetComponent<Camera>();
        return camera.IsValid() ? camera : GameObject.Scene.MainCamera;
    }

    public override bool IsHeld(PaperMouseBtn button) => Receives() && button switch
    {
        PaperMouseBtn.Left => Input.GetMouseButton(0),
        PaperMouseBtn.Right => Input.GetMouseButton(1),
        PaperMouseBtn.Middle => Input.GetMouseButton(2),
        _ => false,
    };

    public override float Scroll => Receives() ? Input.MouseWheelDelta : 0f;

    private bool Receives() => GameObject.Scene.Input.Viewport is not { } viewport || viewport.ReceivesInput;

    // The pointer in framebuffer pixels: from the host viewport when there is one, else the window and the OS mouse
    private bool ReadPointer(out Float2 size, out Float2 position)
    {
        if (GameObject.Scene.Input.Viewport is { } viewport)
        {
            size = viewport.ReferenceSize;
            position = viewport.PointerPosition;
            return viewport.ReceivesInput;
        }

        Int2 mouse = Input.MousePosition;
        position = ToFramebuffer(new Float2(mouse.X, mouse.Y), out size);
        return true;
    }

    private static Float2 ToFramebuffer(Float2 windowPoint, out Float2 size)
    {
        Int2 framebuffer = Window.FramebufferSize;
        Int2 window = Window.Size;
        size = new Float2(framebuffer.X, framebuffer.Y);
        float sx = window.X > 0 ? (float)framebuffer.X / window.X : 1f;
        float sy = window.Y > 0 ? (float)framebuffer.Y / window.Y : 1f;
        return new Float2(windowPoint.X * sx, windowPoint.Y * sy);
    }

    /// <summary>What a finger at a position <see cref="Input.GetTouch"/> reports points at, through the same camera as the mouse.</summary>
    internal bool TryLookThrough(Float2 touchPosition, out Camera camera, out Float2 screenPoint, out Ray ray)
    {
        screenPoint = Float2.Zero;
        ray = default;
        camera = LookingThrough()!;
        if (camera.IsNotValid()) return false;

        // A host viewport already reports touches in its own pixels
        Float2 position = touchPosition, size;
        if (GameObject.Scene.Input.Viewport is { } viewport) size = viewport.ReferenceSize;
        else position = ToFramebuffer(touchPosition, out size);

        screenPoint = new Float2(position.X / Maths.Max(size.X, 1f), position.Y / Maths.Max(size.Y, 1f));
        ray = camera.ScreenPointToRay(position, size);
        return true;
    }
}

/// <summary>
/// A fingertip at this GameObject's position that presses <see cref="PaperSurface"/>s by touching them. It hovers within
/// <see cref="HoverDistance"/> in front of a canvas, presses as it crosses the canvas moving in from the front, never from
/// behind, and lets go once it comes back out past <see cref="ReleaseDistance"/>. On a press the point it reports holds
/// still until the tip slides past <see cref="FreezeRadius"/>, so a jab does not become a small drag.
/// </summary>
[AddComponentMenu("UI/Poke Paper Pointer")]
[MovedFrom("Prowl.Runtime")]
public sealed class PokePaperPointer : PaperPointer
{
    /// <summary>How far in front of a canvas the tip starts to hover it, in world units.</summary>
    public float HoverDistance = 0.03f;

    /// <summary>How far back out in front of the canvas the tip has to come to let go, in world units.</summary>
    public float ReleaseDistance = 0.01f;

    /// <summary>How far behind the canvas the tip can push before the press lets go, in world units.</summary>
    public float PushThrough = 0.08f;

    /// <summary>How far the tip slides along the canvas while pressed before the point it reports moves, in world units.</summary>
    public float FreezeRadius = 0.006f;

    // Rays are cast from this far in front of the touched point, well inside MaxDistance
    private const float RayLift = 0.05f;

    [SerializeIgnore] private PaperSurface? _surface;
    [SerializeIgnore] private Float2 _point;
    [SerializeIgnore] private Float3? _lastTip;
    [SerializeIgnore] private bool _down, _frozen;
    [SerializeIgnore] private Float3 _pressTip;
    [SerializeIgnore] private Float2 _pressPoint;

#pragma warning disable PROWLCO001 // Sets field defaults only, serialized values overwrite them
    public PokePaperPointer()
    {
        MaxDistance = 0.1f;
        DragThreshold = 8f;
    }
#pragma warning restore PROWLCO001

    public override PaperPointerKind Kind => PaperPointerKind.Touch;

    /// <summary>How far the tip is in front of the canvas it touches, negative pushed through, or null when it touches none.</summary>
    public float? Depth { get; private set; }

    /// <summary>The canvas the tip hovers or presses, null when none.</summary>
    public PaperSurface? Touching => _surface;

    protected internal override void Prepare(Scene scene)
    {
        Float3 tip = Transform.Position;

        if (_down && _surface.IsValid() && _surface.EnabledInHierarchy)
        {
            _surface.ProjectPoint(tip, out _point, out float depth);
            Depth = depth;
            if (depth > ReleaseDistance || depth < -PushThrough) _down = false;
        }
        else
        {
            _down = false;
            _surface = Nearest(scene, tip, out _point, out float depth);
            Depth = _surface.IsValid() ? depth : null;

            // Pressed when the tip's path since last frame crossed the canvas going in, however fast the jab
            bool crossedIn = false;
            if (_surface.IsValid() && _lastTip is { } last)
            {
                _surface.ProjectPoint(last, out _, out float before);
                crossedIn = before > 0f && depth <= 0f;
            }
            if (crossedIn)
            {
                _down = true;
                _frozen = true;
                _pressTip = tip;
                _pressPoint = _point;
            }
        }

        _lastTip = tip;
        if (_down && _frozen && Float3.Length(tip - _pressTip) > FreezeRadius) _frozen = false;
        if (_down && _frozen) _point = _pressPoint;
    }

    // The canvas nearest the tip, within hover distance in front of it or pushed a little through it
    private PaperSurface? Nearest(Scene scene, Float3 tip, out Float2 point, out float depth)
    {
        PaperSurface? best = null;
        point = Float2.Zero;
        depth = 0f;
        foreach (PaperSurface surface in PaperSurface.Active)
        {
            if (surface.IsNotValid() || !surface.EnabledInHierarchy || !surface.ReceivesInput || !ReferenceEquals(surface.GameObject.Scene, scene)) continue;
            surface.ProjectPoint(tip, out Float2 candidate, out float d);
            if (d > HoverDistance || d < -PushThrough || !surface.Contains(candidate)) continue;
            if (best.IsValid() && Maths.Abs(d) >= Maths.Abs(depth)) continue;
            best = surface;
            point = candidate;
            depth = d;
        }
        return best;
    }

    public override bool TryGetRay(out Ray ray)
    {
        ray = default;
        if (_surface.IsNotValid()) return false;
        Float3 forward = _surface.Transform.Forward;
        ray = new Ray(_surface.CanvasToWorld(_point) - forward * RayLift, forward);
        return true;
    }

    public override bool IsHeld(PaperMouseBtn button) => button == PaperMouseBtn.Left && _down;

    public override void OnDisable()
    {
        base.OnDisable();
        _surface = null;
        _down = false;
        Depth = null;
        _lastTip = null;
    }
}

/// <summary>
/// A ray along this GameObject's forward axis, such as a laser from a VR controller. Set <see cref="Down"/> and
/// <see cref="ScrollAmount"/> from whatever drives it, a trigger and a thumbstick, before the scene's Update.
/// </summary>
[AddComponentMenu("UI/Ray Paper Pointer")]
[MovedFrom("Prowl.Runtime")]
public sealed class RayPaperPointer : PaperPointer
{
    /// <summary>Whether the pointer presses, its left button.</summary>
    [SerializeIgnore] public bool Down;

    /// <summary>Scrolling this frame, positive up.</summary>
    [SerializeIgnore] public float ScrollAmount;

#pragma warning disable PROWLCO001 // Sets field defaults only, serialized values overwrite them
    public RayPaperPointer()
    {
        MaxDistance = 10f;
        DragThreshold = 16f;
    }
#pragma warning restore PROWLCO001

    /// <summary>
    /// Degrees the ray turns after a press before the point it presses moves. Until then it points where it pressed, so
    /// the shake of pulling a trigger neither slides off a button nor starts a drag.
    /// </summary>
    public float DragAngle = 3f;

    [SerializeIgnore] private bool _wasDown, _frozen;
    [SerializeIgnore] private Ray _pressRay;

    public override PaperPointerKind Kind => PaperPointerKind.Ray;

    protected internal override void Prepare(Scene scene)
    {
        if (Down && !_wasDown)
        {
            _pressRay = new Ray(Transform.Position, Transform.Forward);
            _frozen = true;
        }
        // Held through the frame it lets go, so the release lands where the press did
        else if (!Down && !_wasDown) _frozen = false;
        else if (_frozen && Float3.Dot(Transform.Forward, _pressRay.Direction) < Maths.Cos(DragAngle * Maths.Deg2Rad)) _frozen = false;
        _wasDown = Down;
    }

    public override bool TryGetRay(out Ray ray)
    {
        ray = _frozen ? new Ray(Transform.Position, _pressRay.Direction) : new Ray(Transform.Position, Transform.Forward);
        return true;
    }

    public override bool IsHeld(PaperMouseBtn button) => button == PaperMouseBtn.Left && Down;

    public override float Scroll => ScrollAmount;
}
