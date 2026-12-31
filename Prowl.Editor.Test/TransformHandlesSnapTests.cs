// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.SceneView;
using Prowl.OrigamiUI.Gizmo;
using Prowl.Runtime;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Drags <see cref="TransformHandles"/> with a scripted mouse and checks that each kind of drag snaps by its own
/// header toggle and increment, with Ctrl inverting the toggle.
/// </summary>
public sealed class TransformHandlesSnapTests : IDisposable
{
    private const string Id = "snap_test";
    private const float MoveStep = 4f, RotateStep = 30f, ScaleStep = 0.5f;

    // How far each drag goes, all of them well off a snap step.
    private const float MoveDistance = 3f, SweepDegrees = 40f, ScalePixels = 60f;

    private static readonly Rect s_viewport = new(0, 0, 800, 600);

    private readonly bool _gridSnap = SceneTools.GridSnap, _rotationSnap = SceneTools.RotationSnap;
    private readonly float _moveSnap = SceneTools.MoveSnap, _rotateSnap = SceneTools.RotateSnap, _scaleSnap = SceneTools.ScaleSnap;

    private readonly MouseAndKeys _input = new();
    private readonly HandleContext _ctx = new();
    private readonly Camera _camera;

    private Float3 _position = Float3.Zero;
    private Quaternion _rotation = Quaternion.Identity;
    private Float3 _scale = Float3.One;

    internal sealed class MouseAndKeys : NullInputHandler, IInputHandler
    {
        public bool Down, Held, Up, Ctrl;
        public KeyCode? KeyDown;

        bool IInputHandler.GetKey(KeyCode key) => Ctrl && key == KeyCode.ControlLeft;
        bool IInputHandler.GetKeyDown(KeyCode key) => KeyDown == key;
        bool IInputHandler.GetMouseButton(int button) => button == 0 && Held;
        bool IInputHandler.GetMouseButtonDown(int button) => button == 0 && Down;
        bool IInputHandler.GetMouseButtonUp(int button) => button == 0 && Up;
    }

    private delegate bool Handle(ref Float3 position, ref Quaternion rotation, ref Float3 scale);

    public TransformHandlesSnapTests()
    {
        Input.PushHandler(_input);
        SceneTools.GridSnap = SceneTools.RotationSnap = false;
        SceneTools.MoveSnap = MoveStep;
        SceneTools.RotateSnap = RotateStep;
        SceneTools.ScaleSnap = ScaleStep;

        // 10 units back on -Z, looking down +Z at the handle.
        var go = new GameObject("TransformHandlesSnapTestCamera");
        go.Transform.Position = new Float3(0, 0, -10);
        _camera = go.AddComponent<Camera>();
        _camera.Aspect = 800f / 600f;
        _camera.ResetProjectionMatrix();
        _ctx.BeginFrame(_camera, s_viewport, Float2.Zero, true);
    }

    public void Dispose()
    {
        TransformHandles.Forget(Id);
        Input.PopHandler();
        SceneTools.GridSnap = _gridSnap;
        SceneTools.RotationSnap = _rotationSnap;
        SceneTools.MoveSnap = _moveSnap;
        SceneTools.RotateSnap = _rotateSnap;
        SceneTools.ScaleSnap = _scaleSnap;
        _camera.GameObject.Dispose();
    }

    // ================================================================
    //  Dragging
    // ================================================================

    private bool Frame(Handle handle, Float2 mouse)
    {
        _ctx.BeginFrame(_camera, s_viewport, mouse, true);
        return handle(ref _position, ref _rotation, ref _scale);
    }

    /// <summary>Hovers and presses a handle, leaving it held.</summary>
    private void Press(Handle handle, Float2 mouse)
    {
        Frame(handle, mouse);
        _input.Down = _input.Held = true;
        Frame(handle, mouse);
        Assert.True(_ctx.IsHot(_ctx.GetControlID(Id)), "The press did not grab the handle.");
        _input.Down = false;
    }

    /// <summary>Hovers, presses, drags and releases a handle starting at rest, through the points of <paramref name="path"/>.</summary>
    private void Drag(Handle handle, bool ctrl, Func<float, Float2> path)
    {
        _position = Float3.Zero;
        _rotation = Quaternion.Identity;
        _scale = Float3.One;
        _input.Ctrl = ctrl;

        Press(handle, path(0f));
        for (int i = 1; i <= 5; i++) Frame(handle, path(i / 5f));
        _input.Held = false;
        _input.Up = true;
        Frame(handle, path(1f));
        _input.Up = false;
        Assert.False(_ctx.IsHot(_ctx.GetControlID(Id)), "The release did not let go of the handle.");
    }

    private Float2 Screen(Float3 world)
        => _ctx.WorldToScreen(world) ?? throw new InvalidOperationException($"{world} is behind the camera.");

    /// <summary>Where to grab the X arrow of the handle as it stands, and how far on screen one unit along it is.</summary>
    private (Float2 Grab, Float2 Unit) XArrow()
    {
        // 40 pixels out is on the arrow, clear of the centre and the plane squares.
        Float2 centre = Screen(_position), unit = Screen(_position + _rotation * Float3.UnitX) - centre;
        return (centre + unit / Float2.Length(unit) * 40f, unit);
    }

    private void AssertAt(Float3 expected)
        => Assert.True(Float3.Distance(expected, _position) < 1e-3f, $"Expected {expected}, got {_position}");

    /// <summary>Drags the X arrow and returns how far along X the handle went.</summary>
    private float DragMove(Handle handle, bool ctrl)
    {
        _position = Float3.Zero;
        _rotation = Quaternion.Identity;
        (Float2 grab, Float2 unit) = XArrow();
        Drag(handle, ctrl, t => grab + unit * (MoveDistance * t));

        Assert.Equal(0f, _position.Y, 3);
        Assert.Equal(0f, _position.Z, 3);
        Assert.Equal(Float3.One, _scale);
        Assert.Equal(0f, Turned(), 3);
        return _position.X;
    }

    /// <summary>Drags the ring facing the camera and returns how many degrees the handle turned.</summary>
    private float DragRotate(Handle handle, bool ctrl)
    {
        // Between the screen axes, where the two rings seen edge on do not reach.
        Float2 centre = Screen(Float3.Zero);
        Drag(handle, ctrl, t =>
        {
            float angle = (25f + SweepDegrees * t) * MathF.PI / 180f;
            return centre + new Float2(MathF.Cos(angle), MathF.Sin(angle)) * 75f;
        });

        Assert.Equal(Float3.Zero, _position);
        Assert.Equal(Float3.One, _scale);
        return Turned();
    }

    /// <summary>Drags the centre square to the right and returns the scale it reached.</summary>
    private float DragScale(Handle handle, bool ctrl)
    {
        // Inside the square but off its middle, where the Z arrow points straight at the camera.
        Float2 grab = Screen(Float3.Zero) + new Float2(-9f, 9f);
        Drag(handle, ctrl, t => grab + new Float2(ScalePixels * t, 0f));

        Assert.Equal(Float3.Zero, _position);
        Assert.Equal(_scale.X, _scale.Y, 3);
        Assert.Equal(_scale.X, _scale.Z, 3);
        return _scale.X;
    }

    private float Turned() => 2f * MathF.Atan2(MathF.Abs(_rotation.Z), MathF.Abs(_rotation.W)) * 180f / MathF.PI;

    private static float FreeScale => MathF.Pow(2f, ScalePixels / 75f);

    // ================================================================
    //  Handles
    // ================================================================

    private bool Position(ref Float3 position, ref Quaternion rotation, ref Float3 scale)
        => TransformHandles.PositionHandle(_ctx, Id, ref position, out _);

    private bool TurnedPosition(ref Float3 position, ref Quaternion rotation, ref Float3 scale)
        => TransformHandles.PositionHandle(_ctx, Id, ref position, rotation, true, out _);

    private bool RawPosition(ref Float3 position, ref Quaternion rotation, ref Float3 scale)
        => TransformHandles.PositionHandle(_ctx, Id, ref position, Quaternion.Identity, false, out _);

    private bool Rotation(ref Float3 position, ref Quaternion rotation, ref Float3 scale)
        => TransformHandles.RotationHandle(_ctx, Id, position, ref rotation, out _);

    private bool UniformScale(ref Float3 position, ref Quaternion rotation, ref Float3 scale)
        => TransformHandles.TransformHandle(_ctx, Id, TransformGizmoMode.ScaleUniform, TransformGizmo.GizmoOrientation.Local, ref position, ref rotation, ref scale, true, out _);

    private Handle Universal(bool snapMove)
        => (ref Float3 position, ref Quaternion rotation, ref Float3 scale)
            => TransformHandles.TransformHandle(_ctx, Id, TransformGizmoMode.Universal, TransformGizmo.GizmoOrientation.Local, ref position, ref rotation, ref scale, snapMove, out _);

    // ================================================================
    //  Tests
    // ================================================================

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void PositionHandle_FollowsGridSnap(bool gridSnap, bool ctrl, bool snaps)
    {
        SceneTools.GridSnap = gridSnap;
        Assert.Equal(snaps ? MoveStep : MoveDistance, DragMove(Position, ctrl), 2);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void PositionHandle_WithoutSnap_GivesTheRawDrag(bool gridSnap, bool ctrl)
    {
        SceneTools.GridSnap = gridSnap;
        Assert.Equal(MoveDistance, DragMove(RawPosition, ctrl), 2);
        Assert.Equal(MoveDistance, DragMove(Universal(false), ctrl), 2);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void RotationHandle_FollowsRotationSnap(bool rotationSnap, bool ctrl, bool snaps)
    {
        SceneTools.RotationSnap = rotationSnap;
        // The other toggle, set so that it would give the opposite answer.
        SceneTools.GridSnap = !rotationSnap;
        Assert.Equal(snaps ? RotateStep : SweepDegrees, DragRotate(Rotation, ctrl), 2);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public void ScaleHandle_FollowsGridSnap(bool gridSnap, bool ctrl, bool snaps)
    {
        SceneTools.GridSnap = gridSnap;
        SceneTools.RotationSnap = !gridSnap;
        Assert.Equal(snaps ? 1.5f : FreeScale, DragScale(UniformScale, ctrl), 2);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    public void UniversalHandle_MovesFollowGridSnapUnlessTheCallerSnapsThem(bool snapMove, bool gridSnap, bool rotationSnap, bool snaps)
    {
        SceneTools.GridSnap = gridSnap;
        SceneTools.RotationSnap = rotationSnap;
        Assert.Equal(snaps ? MoveStep : MoveDistance, DragMove(Universal(snapMove), ctrl: false), 2);
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, false, false)]
    public void UniversalHandle_RotationFollowsRotationSnapWhoeverSnapsMoves(bool snapMove, bool gridSnap, bool rotationSnap, bool snaps)
    {
        SceneTools.GridSnap = gridSnap;
        SceneTools.RotationSnap = rotationSnap;
        Assert.Equal(snaps ? RotateStep : SweepDegrees, DragRotate(Universal(snapMove), ctrl: false), 2);
    }

    [Fact]
    public void UniversalHandle_ScaleFollowsGridSnapWhoeverSnapsMoves()
    {
        SceneTools.GridSnap = true;
        Assert.Equal(1.5f, DragScale(Universal(false), ctrl: false), 2);
        SceneTools.GridSnap = false;
        SceneTools.RotationSnap = true;
        Assert.Equal(FreeScale, DragScale(Universal(false), ctrl: false), 2);
    }

    [Fact]
    public void UniversalHandle_EachDragSnapsByItsOwnKind()
    {
        SceneTools.RotationSnap = true;
        Assert.Equal(MoveDistance, DragMove(Universal(true), ctrl: false), 2);
        Assert.Equal(RotateStep, DragRotate(Universal(true), ctrl: false), 2);
        Assert.Equal(MoveDistance, DragMove(Universal(true), ctrl: false), 2);
    }

    // With grid snapping on and rotation snapping off, a universal handle must not also snap the move by whole steps.
    [Theory]
    [InlineData(false, 0f)]
    [InlineData(false, 30f)]
    [InlineData(true, 0f)]
    [InlineData(true, 30f)]
    public void MoveFromOffTheGrid_LandsOnTheGridAndComesBack(bool universal, float degrees)
    {
        SceneTools.GridSnap = true;
        SceneTools.MoveSnap = 1f;
        Handle handle = universal ? Universal(true) : TurnedPosition;
        Float3 start = _position = new Float3(0.3f, 0f, 0f);
        Quaternion axes = _rotation = Quaternion.AxisAngle(Float3.UnitZ, degrees * MathF.PI / 180f);
        (Float2 grab, Float2 unit) = XArrow();

        Press(handle, grab);
        AssertAt(start);
        Frame(handle, grab + unit * 1.4f);
        if (degrees == 0f) AssertAt(new Float3(2f, 0f, 0f));
        AssertAt(SceneViewPanel.SnapToGrid(start, axes * Float3.UnitX * 1.4f, 1f, axes));
        Frame(handle, grab);
        AssertAt(start);
    }

    [Theory]
    [InlineData(false, 0f)]
    [InlineData(false, 30f)]
    [InlineData(true, 0f)]
    [InlineData(true, 30f)]
    public void PressWithoutDragging_LeavesAnOffGridHandleAlone(bool universal, float degrees)
    {
        SceneTools.GridSnap = true;
        SceneTools.MoveSnap = 1f;
        Handle handle = universal ? Universal(true) : TurnedPosition;
        Float3 start = _position = new Float3(0.3f, 0.2f, 0f);
        _rotation = Quaternion.AxisAngle(Float3.UnitZ, degrees * MathF.PI / 180f);
        (Float2 grab, Float2 unit) = XArrow();
        Float2 along = unit / Float2.Length(unit), across = new(-along.Y, along.X);

        // Along the arrow from its middle to just past its tip, and off to its side.
        for (int pixels = -10; pixels <= 30; pixels++)
            for (int side = -3; side <= 3; side += 3)
            {
                Float2 mouse = grab + along * pixels + across * side;
                Press(handle, mouse);
                Frame(handle, mouse);
                Assert.True(Float3.Distance(start, _position) < 1e-3f, $"{pixels}, {side}: {_position}");
                _input.Held = false;
                TransformHandles.Forget(Id);
            }
    }

    [Fact]
    public void PlaneSquareDraggedAlongOneAxis_StaysOnTheGrid()
    {
        SceneTools.GridSnap = true;
        SceneTools.MoveSnap = 1f;
        Float3 start = _position = new Float3(0.3f, 0.2f, 0f);
        Float2 centre = Screen(start), x = Screen(start + Float3.UnitX) - centre, y = Screen(start + Float3.UnitY) - centre;
        // The square's middle is half the gizmo's 75 pixels out along both axes.
        Float2 grab = centre + (x / Float2.Length(x) + y / Float2.Length(y)) * 37.5f;

        Press(Position, grab);
        for (int i = 1; i <= 10; i++)
        {
            float moved = 0.178f * i;
            Frame(Position, grab + x * moved);
            AssertAt(new Float3(MathF.Round(start.X + moved), start.Y, 0f));
        }
    }

    [Fact]
    public void CtrlDuringADrag_TurnsSnappingOffAndBackOn()
    {
        SceneTools.GridSnap = true;
        SceneTools.MoveSnap = 1f;
        _position = new Float3(0.3f, 0f, 0f);
        (Float2 grab, Float2 unit) = XArrow();
        Float2 mouse = grab + unit * 1.4f;

        Press(Position, grab);
        Frame(Position, mouse);
        AssertAt(new Float3(2f, 0f, 0f));
        _input.Ctrl = true;
        Frame(Position, mouse);
        AssertAt(new Float3(1.7f, 0f, 0f));
        _input.Ctrl = false;
        Frame(Position, mouse);
        AssertAt(new Float3(2f, 0f, 0f));
    }

    // Callers that snap a raw drag themselves have to work it out again while the mouse rests, as Ctrl can change it.
    [Fact]
    public void HeldStill_OnlyARawDragReportsAMove()
    {
        SceneTools.GridSnap = true;
        (Float2 grab, Float2 unit) = XArrow();
        Float2 mouse = grab + unit * MoveDistance;

        Press(Position, grab);
        Assert.True(Frame(Position, mouse));
        Assert.False(Frame(Position, mouse));

        TransformHandles.Forget(Id);
        _input.Held = false;
        _position = Float3.Zero;
        Press(RawPosition, grab);
        Assert.True(Frame(RawPosition, mouse));
        Assert.True(Frame(RawPosition, mouse));
    }
}
