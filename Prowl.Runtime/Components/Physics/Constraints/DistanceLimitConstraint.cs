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
/// Constrains the distance between two anchor points on two rigidbodies.
/// Can be used to create rope-like connections or maintain a specific distance.
/// <para/>
/// When <see cref="MaxDistance"/> is above <see cref="MinDistance"/> the distance may move freely
/// within that range. Otherwise the anchors are held at exactly <see cref="TargetDistance"/>.
/// </summary>
[AddComponentMenu("Physics/Constraints/Distance Limit")]
public class DistanceLimitConstraint : PhysicsConstraint<DistanceLimit>
{
    [SerializeField] [FormerlySerializedAs("anchor")] private Float3 _anchor = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("connectedAnchor")] private Float3 _connectedAnchor = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("targetDistance")] private float _targetDistance = 1.0f;
    [SerializeField] [FormerlySerializedAs("minDistance")] private float _minDistance = 1.0f;
    [SerializeField] [FormerlySerializedAs("maxDistance")] private float _maxDistance = 1.0f;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.001f;
    [SerializeField] [FormerlySerializedAs("biasFactor")] private float _biasFactor = 0.2f;

    /// <summary>
    /// The anchor point in local space of this rigidbody.
    /// </summary>
    public Float3 Anchor
    {
        get => _anchor;
        set
        {
            _anchor = value;
            UpdateAnchors();
        }
    }

    /// <summary>
    /// The anchor point in local space of the connected rigidbody.
    /// </summary>
    public Float3 ConnectedAnchor
    {
        get => _connectedAnchor;
        set
        {
            _connectedAnchor = value;
            UpdateAnchors();
        }
    }

    /// <summary>
    /// The distance the anchors are held at when no range is set.
    /// </summary>
    public float TargetDistance
    {
        get => _targetDistance;
        set
        {
            _targetDistance = value;
            RecreateConstraint();
        }
    }

    /// <summary>
    /// Minimum allowed distance between the anchors. Use float.NegativeInfinity for no minimum.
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
    /// Maximum allowed distance between the anchors. Use float.PositiveInfinity for no maximum.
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
    /// Gets the current distance between the anchors.
    /// </summary>
    public float CurrentDistance => IsLive(constraint) ? constraint.Distance : 0.0f;

    /// <summary>
    /// Gets the accumulated impulse applied by this constraint.
    /// </summary>
    public float Impulse => IsLive(constraint) ? constraint.Impulse : 0.0f;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        JVector worldAnchor1 = LocalToWorld(_anchor, Body1.Transform);
        JVector worldAnchor2 = ConnectedPointToWorld(_connectedAnchor);

        constraint = world.CreateConstraint<DistanceLimit>(body1, body2);

        // Jitter measures the limit as an offset from the target distance.
        LinearLimit limit = _minDistance < _maxDistance
            ? new LinearLimit(_minDistance - _targetDistance, _maxDistance - _targetDistance)
            : LinearLimit.Fixed;
        constraint.Initialize(worldAnchor1, worldAnchor2, limit);
        constraint.TargetDistance = _targetDistance;
        constraint.Softness = _softness;
        constraint.Bias = _biasFactor;
    }

    private void UpdateAnchors()
    {
        if (!IsLive(constraint)) return;
        constraint.Anchor1 = LocalToWorld(_anchor, Body1.Transform);
        constraint.Anchor2 = ConnectedPointToWorld(_connectedAnchor);
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor));

    // The whole joint is about the gap between two points, so the gizmo is that gap: both ends, the
    // span between them, where the range starts and stops, and where it is trying to sit.
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 a = WorldAnchor(_anchor);
        Float3 b = WorldConnectedAnchor(_connectedAnchor);

        DrawAnchorPair(a, b);

        Float3 span = b - a;
        float length = Float3.Length(span);
        if (length <= 1e-5f) return;

        Float3 dir = span / length;
        Debug.DrawLinearRange(a, dir, _minDistance, _maxDistance, length + scale * 2.0f, scale * 0.35f, RangeColor, LimitColor);

        // The rest distance it pulls toward, marked on the same line the limits live on.
        Debug.DrawCrossBar(a + dir * _targetDistance, dir, scale * 0.22f, AxisColor);
    }
}
