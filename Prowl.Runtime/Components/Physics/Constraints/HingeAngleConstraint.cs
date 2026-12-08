// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Constrains two bodies to only allow rotation around a specified axis, removing two angular degrees of freedom.
/// A hinge joint that can optionally enforce angle limits.
/// </summary>
[AddComponentMenu("Physics/Constraints/Hinge Angle")]
public class HingeAngleConstraint : PhysicsConstraint<HingeAngle>
{
    [SerializeField] [FormerlySerializedAs("hingeAxis")] private Float3 _hingeAxis = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("minAngle")] private float _minAngle = -180.0f;
    [SerializeField] [FormerlySerializedAs("maxAngle")] private float _maxAngle = 180.0f;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.001f;
    [SerializeField] [FormerlySerializedAs("limitSoftness")] private float _limitSoftness = 0.001f;
    [SerializeField] [FormerlySerializedAs("biasFactor")] private float _biasFactor = 0.2f;
    [SerializeField] [FormerlySerializedAs("limitBias")] private float _limitBias = 0.1f;

    /// <summary>
    /// The hinge axis in local space of this rigidbody.
    /// </summary>
    public Float3 HingeAxis
    {
        get => _hingeAxis;
        set
        {
            _hingeAxis = RequireAxis(value);
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Minimum angle in degrees. Default is -180.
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
    /// Maximum angle in degrees. Default is 180.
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
    /// Softness of the angle limit. Higher values make the limit softer.
    /// </summary>
    public float LimitSoftness
    {
        get => _limitSoftness;
        set
        {
            _limitSoftness = value;
            if (IsLive(constraint)) constraint.LimitSoftness = value;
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
    /// Bias factor for limit error correction.
    /// </summary>
    public float LimitBias
    {
        get => _limitBias;
        set
        {
            _limitBias = value;
            if (IsLive(constraint)) constraint.LimitBias = value;
        }
    }

    /// <summary>
    /// Gets the current hinge angle in degrees.
    /// </summary>
    public float Angle => IsLive(constraint) ? constraint.Angle.Degree : 0.0f;

    /// <summary>
    /// Gets the accumulated impulse applied by this constraint.
    /// </summary>
    public Float3 Impulse => IsLive(constraint) ? constraint.Impulse.ToProwl() : Float3.Zero;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        // Jitter drives and measures the connected side relative to this body, so the axis is reversed to
        // make a positive motor, angle or distance mean this body moving along +axis.
        Jitter2.LinearMath.JVector worldAxis = -LocalDirToWorld(_hingeAxis, Body1.Transform);

        constraint = world.CreateConstraint<HingeAngle>(body1, body2);

        var limit = AngularLimit.FromDegree(_minAngle, _maxAngle);
        constraint.Initialize(worldAxis, limit);

        constraint.Softness = _softness;
        constraint.LimitSoftness = _limitSoftness;
        constraint.Bias = _biasFactor;
        constraint.LimitBias = _limitBias;
    }

    private void UpdateLimits()
    {
        if (IsLive(constraint)) constraint.Limit = AngularLimit.FromDegree(_minAngle, _maxAngle);
    }

    public override void DrawGizmos() => DrawJointMarker(WorldPivot);

    // A door hinge: the pin it turns on, and the wedge of angle it is allowed to swing through.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 pivot = WorldPivot;
        Float3 axis = WorldAxis(_hingeAxis);

        DrawJointMarker(pivot);
        Debug.DrawAxisLine(pivot, axis, scale * 1.2f, AxisColor);
        Debug.DrawWireCircle(pivot, axis, scale, AxisColor, 28);

        // Measured from a fixed reference in the hinge plane, so dragging the limits sweeps the wedge.
        Debug.PerpendicularAxes(axis, out Float3 zero, out _);
        Debug.DrawArcRange(pivot, axis, zero, scale, _minAngle, _maxAngle, RangeColor, LimitColor);
    }
}
