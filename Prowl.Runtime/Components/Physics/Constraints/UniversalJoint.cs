// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;
using Jitter2.LinearMath;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// A universal joint (U-joint or Cardan joint) that allows rotation around two perpendicular axes.
/// Like the joint in a drive shaft. Composed of TwistAngle and BallSocket constraints.
/// </summary>
[AddComponentMenu("Physics/Joints/Universal Joint")]
public class UniversalJoint : PhysicsJoint<Jitter2.Dynamics.Constraints.UniversalJoint>
{
    [SerializeField] [FormerlySerializedAs("anchor")] private Float3 _anchor = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("axis1")] private Float3 _axis1 = Float3.UnitX;
    [SerializeField] [FormerlySerializedAs("axis2")] private Float3 _axis2 = Float3.UnitZ;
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
    /// The first rotation axis in local space.
    /// </summary>
    public Float3 Axis1
    {
        get => _axis1;
        set
        {
            _axis1 = RequireAxis(value);
            RecreateConstraint();
        }
    }

    /// <summary>
    /// The second rotation axis in local space (should be perpendicular to Axis1).
    /// </summary>
    public Float3 Axis2
    {
        get => _axis2;
        set
        {
            _axis2 = RequireAxis(value);
            RecreateConstraint();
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
                joint.Motor.TargetVelocity = -value;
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
    /// Gets the current twist angle in degrees.
    /// </summary>
    public float CurrentAngleDegrees => IsLive(joint?.TwistAngle) ? (float)joint.TwistAngle.Angle * (180.0f / Maths.PI) : 0.0f;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        JVector worldAnchor = LocalToWorld(_anchor, Body1.Transform);
        JVector worldAxis1 = LocalDirToWorld(_axis1, Body1.Transform);
        JVector worldAxis2 = ConnectedDirToWorld(_axis2);

        joint = new Jitter2.Dynamics.Constraints.UniversalJoint(
            world, body1, body2, worldAnchor, worldAxis1, worldAxis2, _hasMotor ? JointDrive.Motor : JointDrive.None);

        if (_hasMotor && IsLive(joint.Motor))
        {
            // Jitter's motor drives the connected side relative to this body, so positive is negated to turn this body along +axis.
            joint.Motor.TargetVelocity = -_motorTargetVelocity;
            joint.Motor.MaximumTorque = _motorMaxForce;
        }
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor));

    // Two crossed axes, one owned by each body, that can pivot about each other but not twist. Drawing
    // both in their owners' colours is what separates it from a hinge at a glance.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 pivot = WorldAnchor(_anchor);
        Float3 a = WorldAxis(_axis1);
        Float3 b = WorldConnectedAxis(_axis2);

        DrawJointMarker(pivot);
        Debug.DrawAxisLine(pivot, a, scale * 1.2f, AnchorColor);
        Debug.DrawAxisLine(pivot, b, scale * 1.2f, ConnectedColor);

        // A ring per axis: each one is a rotation this joint allows.
        Debug.DrawWireCircle(pivot, a, scale * 0.75f, AnchorColor, 24);
        Debug.DrawWireCircle(pivot, b, scale * 0.75f, ConnectedColor, 24);

        if (!_hasMotor) return;

        Debug.PerpendicularAxes(a, out Float3 zero, out _);
        Debug.DrawSpinArrow(pivot, a, zero, scale * 0.55f, DriveSweep(_motorTargetVelocity), DriveColor(_motorMaxForce));
    }
}
