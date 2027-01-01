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
/// Constrains a fixed point on one body to a line that is fixed on another body.
/// This constraint removes one or two degrees of translational freedom depending on the limit.
/// Useful for creating slider joints with rails.
/// </summary>
[AddComponentMenu("Physics/Constraints/Point On Line")]
public class PointOnLineConstraint : PhysicsConstraint<PointOnLine>
{
    [SerializeField] [FormerlySerializedAs("lineAxis")] private Float3 _lineAxis = Float3.UnitX;
    [SerializeField] [FormerlySerializedAs("anchor1")] private Float3 _anchor1 = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("anchor2")] private Float3 _anchor2 = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("minDistance")] private float _minDistance = float.NegativeInfinity;
    [SerializeField] [FormerlySerializedAs("maxDistance")] private float _maxDistance = float.PositiveInfinity;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.00001f;
    [SerializeField] [FormerlySerializedAs("limitSoftness")] private float _limitSoftness = 0.0001f;
    [SerializeField] [FormerlySerializedAs("biasFactor")] private float _biasFactor = 0.01f;
    [SerializeField] [FormerlySerializedAs("limitBias")] private float _limitBias = 0.2f;

    /// <summary>
    /// The line axis in local space of the first rigidbody.
    /// </summary>
    public Float3 LineAxis
    {
        get => _lineAxis;
        set
        {
            _lineAxis = RequireAxis(value);
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Anchor point on the first body that defines the line.
    /// </summary>
    public Float3 Anchor1
    {
        get => _anchor1;
        set
        {
            _anchor1 = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Anchor point on the second body that is constrained to the line.
    /// </summary>
    public Float3 Anchor2
    {
        get => _anchor2;
        set
        {
            _anchor2 = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Minimum allowed distance along the line axis. Use float.NegativeInfinity for no minimum.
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
    /// Maximum allowed distance along the line axis. Use float.PositiveInfinity for no maximum.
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
    /// Softness of the distance limit. Higher values make the limit softer.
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
    /// Gets the current distance along the line axis.
    /// </summary>
    public float Distance => IsLive(constraint) ? constraint.Distance : 0.0f;

    /// <summary>
    /// Gets the accumulated impulse applied by this constraint.
    /// </summary>
    public Float3 Impulse => IsLive(constraint) ? constraint.Impulse.ToProwl() : Float3.Zero;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        JVector worldAxis = LocalDirToWorld(_lineAxis, Body1.Transform);
        JVector worldAnchor1 = LocalToWorld(_anchor1, Body1.Transform);
        JVector worldAnchor2 = ConnectedPointToWorld(_anchor2);

        constraint = world.CreateConstraint<PointOnLine>(body1, body2);

        var limit = new LinearLimit(_minDistance, _maxDistance);
        constraint.Initialize(worldAxis, worldAnchor1, worldAnchor2, limit);

        constraint.Softness = _softness;
        constraint.LimitSoftness = _limitSoftness;
        constraint.Bias = _biasFactor;
        constraint.LimitBias = _limitBias;
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor1));

    // A bead on a wire: the wire, the bead, and how far along it may travel.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 a = WorldAnchor(_anchor1);
        Float3 b = WorldConnectedAnchor(_anchor2);
        Float3 dir = WorldAxis(_lineAxis);

        DrawAnchorPair(a, b);
        Debug.DrawAxisLine(a, dir, scale * 2.0f, AxisColor);
        Debug.DrawLinearRange(a, dir, _minDistance, _maxDistance, scale * 2.5f, scale * 0.35f, RangeColor, LimitColor);
    }
}
