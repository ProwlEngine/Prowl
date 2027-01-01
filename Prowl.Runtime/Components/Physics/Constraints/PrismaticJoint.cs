// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// A prismatic (slider) joint that constrains two bodies to move along a single axis.
/// Like a piston or drawer slide. Composed of PointOnLine with optional angle constraints and motor.
/// </summary>
[AddComponentMenu("Physics/Joints/Prismatic Joint")]
public class PrismaticJoint : PhysicsJoint<Jitter2.Dynamics.Constraints.PrismaticJoint>
{
    [SerializeField] [FormerlySerializedAs("anchor")] private Float3 _anchor = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("axis")] private Float3 _axis = Float3.UnitX;
    [SerializeField] [FormerlySerializedAs("minDistance")] private float _minDistance = float.NegativeInfinity;
    [SerializeField] [FormerlySerializedAs("maxDistance")] private float _maxDistance = float.PositiveInfinity;
    [SerializeField] [FormerlySerializedAs("pinned")] private bool _pinned = true;
    [SerializeField] [FormerlySerializedAs("hasMotor")] private bool _hasMotor = false;
    [SerializeField] [FormerlySerializedAs("motorTargetVelocity")] private float _motorTargetVelocity = 0.0f;
    [SerializeField] [FormerlySerializedAs("motorMaxForce")] private float _motorMaxForce = 100.0f;

    /// <summary>
    /// The anchor point in local space where the joint connects.
    /// </summary>
    public Float3 Anchor
    {
        get => _anchor;
        set
        {
            _anchor = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// The axis of movement in local space.
    /// </summary>
    public Float3 Axis
    {
        get => _axis;
        set
        {
            _axis = RequireAxis(value);
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Minimum distance along the axis. Use float.NegativeInfinity for no limit.
    /// </summary>
    public float MinDistance
    {
        get => _minDistance;
        set
        {
            _minDistance = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Maximum distance along the axis. Use float.PositiveInfinity for no limit.
    /// </summary>
    public float MaxDistance
    {
        get => _maxDistance;
        set
        {
            _maxDistance = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// If true, prevents all rotation. If false, allows rotation around the slider axis.
    /// </summary>
    public bool Pinned
    {
        get => _pinned;
        set
        {
            if (_pinned != value)
            {
                _pinned = value;
                RecreateConstraint();
            }
        }
    }

    /// <summary>
    /// Whether this joint has a motor attached.
    /// </summary>
    public bool HasMotor
    {
        get => _hasMotor;
        set
        {
            if (_hasMotor != value)
            {
                _hasMotor = value;
                RecreateConstraint();
            }
        }
    }

    /// <summary>
    /// Target velocity for the motor (if enabled).
    /// </summary>
    public float MotorTargetVelocity
    {
        get => _motorTargetVelocity;
        set
        {
            if (_motorTargetVelocity == value) return;
            _motorTargetVelocity = value;
            if (IsLive(joint?.Motor))
                joint.Motor.TargetVelocity = value;
            WakeBodies();
        }
    }

    /// <summary>
    /// Maximum force the motor can apply (if enabled).
    /// </summary>
    public float MotorMaxForce
    {
        get => _motorMaxForce;
        set
        {
            if (_motorMaxForce == value) return;
            _motorMaxForce = value;
            if (IsLive(joint?.Motor))
                joint.Motor.MaximumForce = value;
            WakeBodies();
        }
    }

    /// <summary>
    /// Gets the current distance along the slider axis.
    /// </summary>
    public float CurrentDistance => IsLive(joint?.Slider) ? joint.Slider.Distance : 0.0f;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        Jitter2.LinearMath.JVector worldAnchor = LocalToWorld(_anchor, Body1.Transform);
        // Jitter drives and measures the connected side relative to this body, so the axis is reversed to
        // make a positive motor, angle or distance mean this body moving along +axis.
        Jitter2.LinearMath.JVector worldAxis = -LocalDirToWorld(_axis, Body1.Transform);

        var limit = new LinearLimit(_minDistance, _maxDistance);

        joint = new Jitter2.Dynamics.Constraints.PrismaticJoint(
            world, body1, body2, worldAnchor, worldAxis, limit, _hasMotor ? JointDrive.Motor : JointDrive.None, _pinned);

        if (_hasMotor && IsLive(joint.Motor))
        {
            joint.Motor.TargetVelocity = _motorTargetVelocity;
            joint.Motor.MaximumForce = _motorMaxForce;
        }
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor));

    // A slider: the rail, how far along it may travel, and which way the motor drives. Pinned means the
    // orientation is welded too, which the frame at the anchor stands for.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 pivot = WorldAnchor(_anchor);
        Float3 rail = WorldAxis(_axis);

        DrawJointMarker(pivot);
        Debug.DrawAxisLine(pivot, rail, scale * 1.5f, AxisColor);
        Debug.DrawLinearRange(pivot, rail, _minDistance, _maxDistance, scale * 2.5f, scale * 0.35f, RangeColor, LimitColor);

        if (_pinned) Debug.DrawAxes(pivot, BodyFrame.Rotation, scale * 0.5f, LinkColor);

        float sign = _motorTargetVelocity < 0.0f ? -1.0f : 1.0f;
        if (_hasMotor) Debug.DrawArrow(pivot, Float3.Normalize(rail) * (sign * scale * 1.6f), DriveColor(_motorMaxForce));
    }
}
