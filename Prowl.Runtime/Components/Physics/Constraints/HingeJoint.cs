// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// A hinge joint that constrains two bodies to rotate around a shared axis.
/// Similar to a door hinge. Composed of HingeAngle and BallSocket constraints.
/// </summary>
[AddComponentMenu("Physics/Joints/Hinge Joint")]
public class HingeJoint : PhysicsJoint<Jitter2.Dynamics.Constraints.HingeJoint>
{
    [SerializeField] [FormerlySerializedAs("anchor")] private Float3 _anchor = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("axis")] private Float3 _axis = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("minAngleDegrees")] private float _minAngleDegrees = -180.0f;
    [SerializeField] [FormerlySerializedAs("maxAngleDegrees")] private float _maxAngleDegrees = 180.0f;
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
    /// The axis of rotation in local space.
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
    /// Minimum angle limit in degrees.
    /// </summary>
    public float MinAngle
    {
        get => _minAngleDegrees;
        set
        {
            _minAngleDegrees = value;
            UpdateAngleLimits();
        }
    }

    /// <summary>
    /// Maximum angle limit in degrees.
    /// </summary>
    public float MaxAngle
    {
        get => _maxAngleDegrees;
        set
        {
            _maxAngleDegrees = value;
            UpdateAngleLimits();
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
                joint.Motor.MaximumTorque = value;
            WakeBodies();
        }
    }

    /// <summary>
    /// Gets the current angle of the hinge in degrees.
    /// </summary>
    public float CurrentAngleDegrees => IsLive(joint?.HingeAngle) ? (float)joint.HingeAngle.Angle * (180.0f / Maths.PI) : 0.0f;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        Jitter2.LinearMath.JVector worldAnchor = LocalToWorld(_anchor, Body1.Transform);
        // Jitter drives and measures the connected side relative to this body, so the axis is reversed to
        // make a positive motor, angle or distance mean this body moving along +axis.
        Jitter2.LinearMath.JVector worldAxis = -LocalDirToWorld(_axis, Body1.Transform);

        var angleLimit = AngularLimit.FromDegree(_minAngleDegrees, _maxAngleDegrees);

        joint = new Jitter2.Dynamics.Constraints.HingeJoint(
            world, body1, body2, worldAnchor, worldAxis, angleLimit, _hasMotor ? JointDrive.Motor : JointDrive.None);

        if (_hasMotor && IsLive(joint.Motor))
        {
            joint.Motor.TargetVelocity = _motorTargetVelocity;
            joint.Motor.MaximumTorque = _motorMaxForce;
        }
    }

    private void UpdateAngleLimits()
    {
        if (IsLive(joint?.HingeAngle)) joint.HingeAngle.Limit = AngularLimit.FromDegree(_minAngleDegrees, _maxAngleDegrees);
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor));

    // Hinge plus socket: the pin, the swing range about it, and the motor when one is fitted.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 pivot = WorldAnchor(_anchor);
        Float3 hinge = WorldAxis(_axis);

        DrawJointMarker(pivot);
        Debug.DrawAxisLine(pivot, hinge, scale * 1.2f, AxisColor);
        Debug.DrawWireCircle(pivot, hinge, scale, AxisColor, 28);

        Debug.PerpendicularAxes(hinge, out Float3 zero, out _);
        Debug.DrawArcRange(pivot, hinge, zero, scale, _minAngleDegrees, _maxAngleDegrees, RangeColor, LimitColor);

        if (!_hasMotor) return;

        Debug.DrawSpinArrow(pivot, hinge, zero, scale * 0.6f, DriveSweep(_motorTargetVelocity), DriveColor(_motorMaxForce));
    }
}
