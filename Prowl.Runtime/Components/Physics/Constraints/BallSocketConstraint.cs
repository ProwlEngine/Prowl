// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// A ball-and-socket constraint that connects two rigidbodies at a point,
/// allowing free rotation but constraining translation.
/// Also known as a point-to-point constraint or spherical joint.
/// </summary>
[AddComponentMenu("Physics/Constraints/Ball Socket")]
public class BallSocketConstraint : PhysicsConstraint<BallSocket>
{
    [SerializeField] [FormerlySerializedAs("anchor")] private Float3 _anchor = Float3.Zero;
    [SerializeField] [FormerlySerializedAs("softness")] private float _softness = 0.0f;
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
            UpdateAnchor();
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
    public Float3 Impulse => IsLive(constraint) ? constraint.Impulse.ToProwl() : Float3.Zero;

    protected override void CreateConstraint(World world, RigidBody body1, RigidBody body2)
    {
        Jitter2.LinearMath.JVector worldAnchor = LocalToWorld(_anchor, Body1.Transform);

        constraint = world.CreateConstraint<BallSocket>(body1, body2);
        constraint.Initialize(worldAnchor);
        constraint.Softness = _softness;
        constraint.Bias = _biasFactor;
    }

    private void UpdateAnchor()
    {
        if (IsLive(constraint)) constraint.Anchor1 = LocalToWorld(_anchor, Body1.Transform);
    }

    public override void DrawGizmos() => DrawJointMarker(WorldAnchor(_anchor));

    // A ball socket pins one point and frees every rotation, so the gizmo is a point plus the three
    // rings that mean "turns any way it likes".
    public override void DrawGizmosSelected()
    {
        float scale = GizmoScale;
        Float3 pivot = WorldAnchor(_anchor);

        DrawJointMarker(pivot);
        Debug.DrawGimbal(pivot, scale * 0.5f, AxisColor);
    }
}
