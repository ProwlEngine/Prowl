// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime.GUI;

/// <summary>
/// Presses the <see cref="RayPaperPointer"/> on this GameObject with a controller's trigger, and optionally scrolls with
/// its thumbstick. Pair it with a <see cref="TrackedPoseDriver"/> on the hand's aim pose to point the ray.
/// </summary>
[AddComponentMenu("XR/XR Paper Pointer Input")]
[ExecutionOrder(-1100)]
[MovedFrom("Prowl.Runtime")]
public sealed class XRPaperPointerInput : Component
{
    public XRHand Hand = XRHand.Right;

    /// <summary>Trigger value that presses.</summary>
    public float PressAt = 0.7f;

    /// <summary>Trigger value below which a press lets go, lower than <see cref="PressAt"/> so a half pull does not chatter.</summary>
    public float ReleaseAt = 0.5f;

    /// <summary>Scrolls what the ray is on with the thumbstick's forward and back.</summary>
    public bool ThumbstickScrolls;

    /// <summary>Wheel steps per second at full thumbstick.</summary>
    public float ScrollSpeed = 8f;

    public override void Update()
    {
        RayPaperPointer? pointer = GetComponent<RayPaperPointer>();
        if (pointer.IsNotValid()) return;
        if (!XR.IsRunning)
        {
            pointer.Down = false;
            pointer.ScrollAmount = 0f;
            return;
        }

        pointer.Down = XRInput.GetTrigger(Hand) > (pointer.Down ? ReleaseAt : PressAt);
        pointer.ScrollAmount = ThumbstickScrolls ? XRInput.GetThumbstick(Hand).Y * ScrollSpeed * Time.DeltaTime : 0f;
    }
}

/// <summary>Pulses a controller as a <see cref="PaperPointer"/> moves onto a widget, presses and lets go.</summary>
[AddComponentMenu("XR/Paper Pointer Haptics")]
[MovedFrom("Prowl.Runtime")]
public sealed class PaperPointerHaptics : Component
{
    public XRHand Hand = XRHand.Right;

    /// <summary>The pointer to follow, null for the one on this GameObject.</summary>
    public PaperPointer? Pointer;

    public float HoverAmplitude = 0.05f;
    public float HoverSeconds = 0.01f;
    public float PressAmplitude = 0.25f;
    public float PressSeconds = 0.02f;
    public float ReleaseAmplitude = 0.1f;
    public float ReleaseSeconds = 0.01f;

    [SerializeIgnore] private PaperPointer? _followed;

    public override void OnEnable()
    {
        _followed = Pointer.IsValid() ? Pointer : GetComponent<PaperPointer>();
        if (_followed.IsNotValid()) return;
        _followed.ElementChanged += OnElementChanged;
        _followed.Pressed += OnPressed;
        _followed.Released += OnReleased;
    }

    public override void OnDisable()
    {
        if (_followed.IsValid())
        {
            _followed.ElementChanged -= OnElementChanged;
            _followed.Pressed -= OnPressed;
            _followed.Released -= OnReleased;
        }
        _followed = null;
    }

    private void OnElementChanged(PaperPointer pointer)
    {
        if (pointer.Element != 0) XRInput.Vibrate(Hand, HoverAmplitude, HoverSeconds);
    }

    private void OnPressed(PaperPointer pointer)
    {
        if (pointer.Target.IsValid()) XRInput.Vibrate(Hand, PressAmplitude, PressSeconds);
    }

    private void OnReleased(PaperPointer pointer)
    {
        if (pointer.Target.IsValid()) XRInput.Vibrate(Hand, ReleaseAmplitude, ReleaseSeconds);
    }
}

/// <summary>
/// Draws a beam along the <see cref="RayPaperPointer"/> on this GameObject to the surface it reaches. It shows only while
/// the pointer is on a surface, or pressing when <see cref="MissLength"/> is above zero.
/// </summary>
[AddComponentMenu("UI/Paper Laser")]
[MovedFrom("Prowl.Runtime")]
public sealed class PaperLaser : Component
{
    public Color StartColor = new(0.4f, 0.8f, 1f, 0.2f);
    public Color EndColor = new(0.4f, 0.8f, 1f, 1f);
    public float StartWidth = 0.006f;
    public float EndWidth = 0.003f;

    /// <summary>How long the beam is while pressing on nothing, 0 to hide it.</summary>
    public float MissLength = 2f;

    [SerializeIgnore] private LineRenderer? _line;

    public override void OnEnable()
    {
        if (_line.IsValid()) return;
        var beam = new GameObject("Paper Laser Beam");
        beam.SetParent(GameObject, false);
        _line = beam.AddComponent<LineRenderer>();
        _line.Material = new Material(Shader.LoadDefault(DefaultShader.Line));
    }

    public override void LateUpdate()
    {
        if (_line.IsNotValid()) return;
        _line.Points.Clear();
        RayPaperPointer? pointer = GetComponent<RayPaperPointer>();
        if (pointer.IsNotValid() || !pointer.EnabledInHierarchy) return;

        float length = pointer.Distance ?? (pointer.Down ? MissLength : 0f);
        if (length <= 0f) return;

        _line.StartWidth = StartWidth;
        _line.EndWidth = EndWidth;
        _line.StartColor = StartColor;
        _line.EndColor = EndColor;
        _line.Points.Add(Float3.Zero);
        _line.Points.Add(new Float3(0f, 0f, length));
    }

    public override void OnDisable()
    {
        if (_line.IsValid()) _line.Points.Clear();
    }
}
