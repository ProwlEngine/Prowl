// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.PaperUI;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Silk.NET.Maths;

namespace Prowl.Runtime.GUI;

/// <summary>
/// Drives every <see cref="PaperPointer"/> in its scene into the <see cref="PaperSurface"/>s they reach. The first enabled
/// one in a scene does the work, any extras stay inert. It runs early in Update, before gameplay and before the surfaces
/// build in LateUpdate, so a surface's widgets see this frame's input when they build.
/// </summary>
/// <remarks>
/// Each pointer reaches the nearest surface its ray lands on something drawn or interactive. A surface pressed is held by
/// that pointer until its buttons are all up, the pointer projected onto its plane wherever it goes so drags keep
/// tracking, and no other pointer reaches it meanwhile. A surface no pointer reaches sees its pointer go absent. Any press
/// moves the keyboard to the surface pressed, or away from them all when it lands on none.
/// </remarks>
[AddComponentMenu("UI/Paper Input")]
[ExecutionOrder(-1000)]
public sealed class PaperInput : Component
{
    private static readonly List<PaperInput> s_active = [];

    [SerializeIgnore] private PaperSurface? _focused;
    [SerializeIgnore] private readonly Dictionary<PaperSurface, PaperPointer> _holders = [];
    [SerializeIgnore] private HashSet<PaperSurface> _reached = [], _reachedLast = [];

    /// <summary>The surface that receives the keyboard, the last one pressed. Null when none.</summary>
    public PaperSurface? Focused => _focused;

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
        _reachedLast.Clear();
        _holders.Clear();
        Focus(null);
    }

    public override void Update()
    {
        Scene scene = GameObject.Scene;
        if (!ReferenceEquals(Of(scene), this)) return;

        _reached.Clear();
        foreach (PaperPointer pointer in PaperPointer.Active)
            if (pointer.IsValid() && pointer.EnabledInHierarchy && ReferenceEquals(pointer.GameObject.Scene, scene))
                Step(scene, pointer);

        foreach (PaperSurface surface in _reachedLast)
            if (surface.IsValid() && !_reached.Contains(surface)) surface.Paper.SetPointerAbsent();
        (_reached, _reachedLast) = (_reachedLast, _reached);

        if (_focused.IsValid() && !_focused.EnabledInHierarchy) Focus(null);
        if (_focused.IsValid()) PaperInputBridge.PumpKeys(_focused.Paper);
    }

    private void Step(Scene scene, PaperPointer pointer)
    {
        bool hasRay = pointer.TryGetRay(out Ray ray);
        PaperSurface? hit = null;
        Float2 hitPoint = Float2.Zero;
        float hitDistance = 0f;
        if (hasRay && PaperSurface.Raycast(scene, ray, out hit, out hitPoint, out hitDistance) && hitDistance > pointer.MaxDistance)
            hit = null;

        // A surface another pointer holds is out of reach until that pointer lets go
        if (hit.IsValid() && _holders.TryGetValue(hit, out PaperPointer? holder) && !ReferenceEquals(holder, pointer) && holder.IsValid())
            hit = null;

        PaperSurface? held = pointer.Holding.IsValid() && pointer.Holding.EnabledInHierarchy ? pointer.Holding : null;
        PaperSurface? target = held.IsValid() ? held : hit;
        Float2 point = hitPoint;
        float? distance = hit.IsValid() ? hitDistance : null;
        if (target.IsValid() && !ReferenceEquals(target, hit))
        {
            if (hasRay && target.TryProjectRay(ray, out Float2 projected, out float projectedDistance))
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
        Span<bool> down = stackalloc bool[PaperPointer.Buttons.Length];
        Span<bool> up = stackalloc bool[PaperPointer.Buttons.Length];
        for (int i = 0; i < PaperPointer.Buttons.Length; i++)
        {
            bool now = pointer.IsHeld(PaperPointer.Buttons[i]);
            down[i] = now && !pointer.WasHeld[i];
            up[i] = !now && pointer.WasHeld[i];
            pointer.WasHeld[i] = now;
            anyDown |= down[i];
            anyHeld |= now;
        }

        if (target.IsValid())
        {
            Paper paper = target.Paper;
            paper.PointerKind = pointer.Kind;
            paper.DragThreshold = new Float2(pointer.DragThreshold, pointer.DragThreshold);
            paper.SetPointerState(PaperMouseBtn.Unknown, point.X, point.Y, false, true);
            for (int i = 0; i < PaperPointer.Buttons.Length; i++)
            {
                if (down[i]) paper.SetPointerState(PaperPointer.Buttons[i], point.X, point.Y, true, false);
                if (up[i]) paper.SetPointerState(PaperPointer.Buttons[i], point.X, point.Y, false, false);
            }
            float scroll = pointer.Scroll;
            if (Maths.Abs(scroll) > 0.0001f) paper.SetPointerWheel(scroll);
            _reached.Add(target);
        }

        if (anyDown)
        {
            Focus(target);
            pointer.Holding = target;
            if (target.IsValid()) _holders[target] = pointer;
        }
        else if (!anyHeld && pointer.Holding.IsValid())
        {
            _holders.Remove(pointer.Holding);
            pointer.Holding = null;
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
public abstract class PaperPointer : Component
{
    private static readonly List<PaperPointer> s_active = [];

    /// <summary>Every enabled pointer, in every scene.</summary>
    public static IReadOnlyList<PaperPointer> Active => s_active;

    internal static readonly PaperMouseBtn[] Buttons = [PaperMouseBtn.Left, PaperMouseBtn.Right, PaperMouseBtn.Middle];
    internal readonly bool[] WasHeld = new bool[Buttons.Length];
    internal PaperSurface? Holding;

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

    [SerializeIgnore] private bool _wasAnyHeld;

    /// <summary>The ray it points along this frame, false when it points nowhere.</summary>
    public abstract bool TryGetRay(out Ray ray);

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
        Array.Clear(WasHeld);
        Holding = null;
        Target = null;
        Distance = null;
        _wasAnyHeld = false;
    }

    internal void Report(PaperSurface? target, Float2 point, float? distance, bool anyDown, bool anyHeld)
    {
        bool changed = !ReferenceEquals(target, Target);
        Target = target;
        CanvasPoint = point;
        Distance = distance;
        if (changed) TargetChanged?.Invoke(this);
        if (anyDown) Pressed?.Invoke(this);
        if (_wasAnyHeld && !anyHeld) Released?.Invoke(this);
        _wasAnyHeld = anyHeld;
    }
}

/// <summary>The mouse, cast into the scene through a camera, by default the one on this GameObject or else the scene's main camera.</summary>
[AddComponentMenu("UI/Mouse Paper Pointer")]
public sealed class MousePaperPointer : PaperPointer
{
    /// <summary>The camera the mouse looks through, null for the one on this GameObject or the scene's main camera.</summary>
    public Camera? Camera;

    public override PaperPointerKind Kind => PaperPointerKind.Mouse;

    public override bool TryGetRay(out Ray ray)
    {
        ray = default;
        Camera? camera = Camera.IsValid() ? Camera : GetComponent<Camera>();
        if (camera.IsNotValid()) camera = GameObject.Scene.MainCamera;
        if (camera.IsNotValid() || !ReadPointer(out Float2 size, out Float2 position)) return false;
        ray = camera.ScreenPointToRay(position, size);
        return true;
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

        Vector2D<int> framebuffer = Window.InternalWindow.FramebufferSize;
        Vector2D<int> window = Window.InternalWindow.Size;
        size = new Float2(framebuffer.X, framebuffer.Y);
        Int2 mouse = Input.MousePosition;
        float sx = window.X > 0 ? (float)framebuffer.X / window.X : 1f;
        float sy = window.Y > 0 ? (float)framebuffer.Y / window.Y : 1f;
        position = new Float2(mouse.X * sx, mouse.Y * sy);
        return true;
    }
}

/// <summary>
/// A ray along this GameObject's forward axis, such as a laser from a VR controller. Set <see cref="Down"/> and
/// <see cref="ScrollAmount"/> from whatever drives it, a trigger and a thumbstick, before the scene's Update.
/// </summary>
[AddComponentMenu("UI/Ray Paper Pointer")]
public sealed class RayPaperPointer : PaperPointer
{
    /// <summary>Whether the pointer presses, its left button.</summary>
    [SerializeIgnore] public bool Down;

    /// <summary>Scrolling this frame, positive up.</summary>
    [SerializeIgnore] public float ScrollAmount;

    public RayPaperPointer()
    {
        MaxDistance = 10f;
        DragThreshold = 16f;
    }

    public override PaperPointerKind Kind => PaperPointerKind.Ray;

    public override bool TryGetRay(out Ray ray)
    {
        ray = new Ray(Transform.Position, Transform.Forward);
        return true;
    }

    public override bool IsHeld(PaperMouseBtn button) => button == PaperMouseBtn.Left && Down;

    public override float Scroll => ScrollAmount;
}
