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
/// A motor constraint that drives relative angular movement between two axes fixed in the reference frames of the bodies.
/// Useful for creating powered hinges, rotating platforms, and wheels.
/// </summary>
[AddComponentMenu("Physics/Constraints/Angular Motor")]
public class AngularMotorConstraint : PhysicsConstraint<AngularMotor>
{
    [SerializeField] [FormerlySerializedAs("axis1")] private Float3 _axis1 = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("axis2")] private Float3 _axis2 = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("targetVelocity")] private float _targetVelocity = 0.0f;
    [SerializeField] [FormerlySerializedAs("maximumForce")] private float _maximumForce = 0.0f;

    /// <summary>
    /// The motor axis in local space of the first rigidbody.
    /// </summary>
    public Float3 Axis1
    {
        get => _axis1;
        set
        {
            _axis1 = RequireAxis(value);
            // The axis is already in the body's own space, which is where the live motor keeps it, so it can change every step.
            if (IsLive(constraint)) SetLiveAxis(ref constraint.Data.LocalAxis1, value);
            else RecreateConstraint();
        }
    }

    /// <summary>
    /// The motor axis in local space of the second rigidbody.
    /// If no connected body is specified, this is in world space.
    /// </summary>
    public Float3 Axis2
    {
        get => _axis2;
        set
        {
            _axis2 = RequireAxis(value);
            // Against a connected body not in the world yet, the axis was fixed in the world when the motor was made.
            if (IsLive(constraint) && (connectedBody.IsNotValid() || connectedBody.IsSimulated)) SetLiveAxis(ref constraint.Data.LocalAxis2, value);
            else RecreateConstraint();
        }
    }

    /// <summary>
    /// Target angular velocity for the motor in radians per second.
    /// Positive values rotate in the direction of the axis.
    /// </summary>
    public float TargetVelocity
    {
        get => _targetVelocity;
        set
        {
            if (_targetVelocity == value) return;
            _targetVelocity = value;
            if (IsLive(constraint)) constraint.TargetVelocity = -value;
            WakeBodies();
        }
    }

    /// <summary>
    /// Maximum torque the motor can apply. Set to 0 to disable the motor.
    /// </summary>
    public float MaximumForce
    {
        get => _maximumForce;
        set
        {
            if (_maximumForce == value) return;
            _maximumForce = value;
            if (IsLive(constraint)) constraint.MaximumTorque = value;
            WakeBodies();
        }
    }

    /// <summary>
    /// Gets the local axis on the first body.
    /// </summary>
    public Float3 LocalAxis1 => IsLive(constraint) ? constraint.LocalAxis1.ToProwl() : _axis1;

    /// <summary>
    /// Gets the local axis on the second body.
    /// </summary>
    public Float3 LocalAxis2 => IsLive(constraint) ? constraint.LocalAxis2.ToProwl() : _axis2;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        JVector worldAxis1 = LocalDirToWorld(_axis1, Body1.Transform);
        JVector worldAxis2 = ConnectedDirToWorld(_axis2);

        constraint = world.CreateConstraint<AngularMotor>(body1, body2);
        constraint.Initialize(worldAxis1, worldAxis2);

        // Jitter's motor drives the connected side relative to this body, so positive is negated to move this body along +axis.
        constraint.TargetVelocity = -_targetVelocity;
        constraint.MaximumTorque = _maximumForce;
    }


    public override void DrawGizmos() => DrawJointMarker(WorldPivot);

    // A motor that spins one body against another. The arc points the way it drives and grows with the
    // target speed; it greys out when the maximum force is zero, because then it cannot actually do it.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 pivot = WorldPivot;
        Float3 a = WorldAxis(_axis1);
        Float3 b = WorldConnectedAxis(_axis2);

        DrawJointMarker(pivot);
        Debug.DrawAxisLine(pivot, a, scale * 1.2f, AnchorColor);
        Debug.DrawAxisLine(pivot, b, scale * 1.0f, ConnectedColor);

        Debug.PerpendicularAxes(a, out Float3 zero, out _);
        Debug.DrawSpinArrow(pivot, a, zero, scale * 0.8f, DriveSweep(_targetVelocity), DriveColor(_maximumForce));
    }
}
