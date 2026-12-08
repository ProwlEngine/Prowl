// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Restricts the tilt of one body relative to another body within a cone shape.
/// Useful for creating ball-and-socket joints with angular limits (ragdoll joints).
/// </summary>
[AddComponentMenu("Physics/Constraints/Cone Limit")]
public class ConeLimitConstraint : PhysicsConstraint<ConeLimit>
{
    [SerializeField] [FormerlySerializedAs("axis")] private Float3 _axis = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("hasConnectedAxis")] private bool _hasConnectedAxis;
    [SerializeField] [FormerlySerializedAs("connectedAxis")] private Float3 _connectedAxis = Float3.UnitY;
    [SerializeField] [FormerlySerializedAs("minAngle")] private float _minAngle = 0.0f;
    [SerializeField] [FormerlySerializedAs("maxAngle")] private float _maxAngle = 45.0f;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.001f;
    [SerializeField] [FormerlySerializedAs("biasFactor")] private float _biasFactor = 0.2f;

    /// <summary>
    /// The cone axis in local space of this rigidbody.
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
    /// The cone's centre in local space of the connected body, or world space when there is none. Null
    /// centres the cone on wherever <see cref="Axis"/> points when the joint is made.
    /// </summary>
    public Float3? ConnectedAxis
    {
        get => _hasConnectedAxis ? _connectedAxis : null;
        set
        {
            if (value is { } axis) _connectedAxis = RequireAxis(axis);
            _hasConnectedAxis = value.HasValue;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Minimum cone angle in degrees. Default is 0.
    /// </summary>
    public float MinAngle
    {
        get => _minAngle;
        set
        {
            _minAngle = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Maximum cone angle in degrees. Default is 45.
    /// This defines the cone's opening angle from the axis.
    /// </summary>
    public float MaxAngle
    {
        get => _maxAngle;
        set
        {
            _maxAngle = value;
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
    /// Gets the current angle between the axes in degrees.
    /// </summary>
    public float Angle => IsLive(constraint) ? constraint.Angle.Degree : 0.0f;

    /// <summary>
    /// Gets the accumulated impulse applied by this constraint.
    /// </summary>
    public float Impulse => IsLive(constraint) ? constraint.Impulse : 0.0f;

    // Jitter only takes a range within 0 to 180 degrees, so a stray inspector value is clamped into it.
    private float ClampedMinAngle => Maths.Clamp(_minAngle, 0.0f, 180.0f);
    private float ClampedMaxAngle => Maths.Clamp(_maxAngle, ClampedMinAngle, 180.0f);

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        Jitter2.LinearMath.JVector worldAxis = LocalDirToWorld(_axis, Body1.Transform);
        Jitter2.LinearMath.JVector worldConnectedAxis = WorldCentre().ToJitter();

        constraint = world.CreateConstraint<ConeLimit>(body1, body2);

        var limit = AngularLimit.FromDegree(ClampedMinAngle, ClampedMaxAngle);
        constraint.Initialize(worldAxis, worldConnectedAxis, limit);

        constraint.Softness = _softness;
        constraint.Bias = _biasFactor;
    }

    private Float3 WorldCentre() => _hasConnectedAxis ? WorldConnectedAxis(_connectedAxis) : WorldAxis(_axis);

    public override void DrawGizmos() => DrawJointMarker(WorldPivot);

    // A swing limit: the axis the tilt is measured from, and the cone it may lean out to. Both ends of
    // the range are stops, so both are red; the green band between them is the part that is allowed.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        float length = scale * 1.3f;
        Float3 apex = WorldPivot;
        Float3 dir = WorldCentre();

        float min = ClampedMinAngle;
        float max = ClampedMaxAngle;

        Debug.DrawWireConeAngle(apex, dir, max, length, LimitColor);
        if (min > 0.0f) Debug.DrawWireConeAngle(apex, dir, min, length, LimitColor);

        // With a zero minimum the outer cone already is the allowed region, so the band would only
        // retrace it. It earns its place once an inner cone carves the middle out.
        if (min > 0.0f)
        {
            Debug.PerpendicularAxes(dir, out Float3 u, out Float3 v);
            Float3 from = Quaternion.AxisAngle(v, min * Maths.Deg2Rad) * dir;
            Debug.DrawWireArc(apex, v, from, length, (max - min) * Maths.Deg2Rad, RangeColor, 16);
        }
    }

}
