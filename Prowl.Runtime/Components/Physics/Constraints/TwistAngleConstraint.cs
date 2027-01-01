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
/// Constrains the relative twist of two bodies around specified axes.
/// This constraint removes one angular degree of freedom when the limit is enforced.
/// </summary>
[AddComponentMenu("Physics/Constraints/Twist Angle")]
public class TwistAngleConstraint : PhysicsConstraint<TwistAngle>
{
    [SerializeField] [FormerlySerializedAs("axis1")] private Float3 _axis1 = Float3.UnitX;
    [SerializeField] [FormerlySerializedAs("axis2")] private Float3 _axis2 = Float3.UnitX;
    [SerializeField] [FormerlySerializedAs("minAngle")] private float _minAngle = -45.0f;
    [SerializeField] [FormerlySerializedAs("maxAngle")] private float _maxAngle = 45.0f;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.0001f;
    [SerializeField] [FormerlySerializedAs("biasFactor")] private float _biasFactor = 0.2f;

    /// <summary>
    /// The first twist axis in local space of this rigidbody.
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
    /// The second twist axis in local space of the connected rigidbody.
    /// If no connected body is specified, this is in world space.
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
    /// Minimum twist angle in degrees. Default is -45.
    /// </summary>
    public float MinAngle
    {
        get => _minAngle;
        set
        {
            _minAngle = value;
            UpdateLimits();
        }
    }

    /// <summary>
    /// Maximum twist angle in degrees. Default is 45.
    /// </summary>
    public float MaxAngle
    {
        get => _maxAngle;
        set
        {
            _maxAngle = value;
            UpdateLimits();
        }
    }

    /// <summary>
    /// Softness of the constraint. Higher values make the constraint softer.
    /// </summary>
    public float Softness
    {
        get => _softness;
        set
        {
            _softness = value;
            if (IsLive(constraint)) constraint.Softness = value;
        }
    }

    /// <summary>
    /// Bias factor for error correction. Higher values correct errors faster.
    /// </summary>
    public float BiasFactor
    {
        get => _biasFactor;
        set
        {
            _biasFactor = value;
            if (IsLive(constraint)) constraint.Bias = value;
        }
    }

    /// <summary>
    /// Gets the current twist angle in degrees.
    /// </summary>
    public float Angle => IsLive(constraint) ? constraint.Angle.Degree : 0.0f;

    /// <summary>
    /// Gets the accumulated impulse applied by this constraint.
    /// </summary>
    public float Impulse => IsLive(constraint) ? constraint.Impulse : 0.0f;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        JVector worldAxis1 = LocalDirToWorld(_axis1, Body1.Transform);
        JVector worldAxis2 = ConnectedDirToWorld(_axis2);

        constraint = world.CreateConstraint<TwistAngle>(body1, body2);

        var limit = AngularLimit.FromDegree(_minAngle, _maxAngle);
        constraint.Initialize(worldAxis1, worldAxis2, limit);

        constraint.Softness = _softness;
        constraint.Bias = _biasFactor;
    }

    private void UpdateLimits()
    {
        if (IsLive(constraint)) constraint.Limit = AngularLimit.FromDegree(_minAngle, _maxAngle);
    }

    public override void DrawGizmos() => DrawJointMarker(WorldPivot);

    // Twist is the angle between two directions that each belong to one of the bodies, so both are
    // drawn: this body's in cyan, the other's in orange, with the allowed twist swept between them.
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
        Debug.DrawArcRange(pivot, a, zero, scale * 0.7f, _minAngle, _maxAngle, RangeColor, LimitColor);
    }
}
