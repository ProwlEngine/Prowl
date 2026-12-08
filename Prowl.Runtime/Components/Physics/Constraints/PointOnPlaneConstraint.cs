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
/// Constrains a fixed point on one body to a plane that is fixed on another body.
/// This constraint removes one degree of translational freedom if the limit is enforced.
/// Useful for creating sliding surfaces or limiting movement to a plane.
/// </summary>
[AddComponentMenu("Physics/Constraints/Point On Plane")]
public class PointOnPlaneConstraint : PhysicsConstraint<PointOnPlane>
{
    [SerializeField] [FormerlySerializedAs("planeNormal")] private Float3 _planeNormal = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("anchor1")] private Float3 _anchor1 = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("anchor2")] private Float3 _anchor2 = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("minDistance")] private float _minDistance = 0.0f;
    [SerializeField] [FormerlySerializedAs("maxDistance")] private float _maxDistance = 0.0f;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.00001f;
    [SerializeField] [FormerlySerializedAs("biasFactor")] private float _biasFactor = 0.01f;

    /// <summary>
    /// The plane normal in local space of the first rigidbody.
    /// </summary>
    public Float3 PlaneNormal
    {
        get => _planeNormal;
        set
        {
            _planeNormal = RequireAxis(value);
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Anchor point on the first body that defines the plane position.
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
    /// Anchor point on the second body that is constrained to the plane.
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
    /// Minimum allowed distance from the plane. When it is not below <see cref="MaxDistance"/> the point
    /// is held halfway between the two. Use float.NegativeInfinity for no minimum.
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
    /// Maximum allowed distance from the plane. Use float.PositiveInfinity for no maximum.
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
    /// Gets the accumulated impulse applied by this constraint.
    /// </summary>
    public float Impulse => IsLive(constraint) ? constraint.Impulse : 0.0f;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        JVector worldNormal = LocalDirToWorld(_planeNormal, Body1.Transform);
        JVector worldAnchor1 = LocalToWorld(_anchor1, Body1.Transform);
        JVector worldAnchor2 = ConnectedPointToWorld(_anchor2);

        constraint = world.CreateConstraint<PointOnPlane>(body1, body2);

        var limit = new LinearLimit(_minDistance, _maxDistance);
        constraint.Initialize(worldNormal, worldAnchor1, worldAnchor2, limit);

        constraint.Softness = _softness;
        constraint.Bias = _biasFactor;
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor1));

    // A point held to a surface: the surface itself, the normal it is measured along, and the slab the
    // point may sit between when the range is bounded.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 a = WorldAnchor(_anchor1);
        Float3 b = WorldConnectedAnchor(_anchor2);
        Float3 normal = WorldAxis(_planeNormal);

        DrawAnchorPair(a, b);
        Debug.DrawWirePlane(a, normal, scale, AxisColor);
        Debug.DrawAxisLine(a, normal, scale * 1.5f, AxisColor);
        Debug.DrawLinearRange(a, normal, _minDistance, _maxDistance, scale * 2.0f, scale * 0.35f, RangeColor, LimitColor);

        // The bounded faces, so an offset slab reads as two surfaces rather than two ticks on a line.
        Float3 unit = Float3.Normalize(normal);
        if (float.IsFinite(_minDistance)) Debug.DrawWirePlane(a + unit * _minDistance, normal, scale * 0.8f, LimitColor);
        if (float.IsFinite(_maxDistance)) Debug.DrawWirePlane(a + unit * _maxDistance, normal, scale * 0.8f, LimitColor);
    }
}
