// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Jitter2;
using Jitter2.Dynamics;
using Jitter2.Dynamics.Constraints;
using Jitter2.LinearMath;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Base class for all physics constraints that connect two rigidbodies.
/// </summary>
[ComponentIcon("\uf0c1")] // Link inherited by all joints/constraints
public abstract class PhysicsConstraint : Component
{
    [SerializeField] protected Rigidbody3D connectedBody;
    [SerializeField] protected bool enabledOnStart = true;
    [SerializeField] protected bool collideConnected;

    /// <summary>Whether the two connected bodies still collide with each other.</summary>
    public bool CollideConnected
    {
        get => collideConnected;
        set
        {
            collideConnected = value;
            ApplyCollideConnected();
        }
    }

    /// <summary>
    /// The rigidbody connected by this constraint. If null, the constraint connects to the world.
    /// </summary>
    public Rigidbody3D ConnectedBody
    {
        get => connectedBody;
        set
        {
            if (connectedBody != value)
            {
                connectedBody = value;
                RecreateConstraint();
            }
        }
    }

    /// <summary>
    /// The first rigidbody (owner of this component).
    /// </summary>
    protected Rigidbody3D Body1 => GetComponentInParent<Rigidbody3D>();

    /// <summary>
    /// Whether this constraint is currently solving. False while it holds no live constraints, and for
    /// a joint, false unless every constraint it is composed of is enabled.
    /// </summary>
    public bool Active
    {
        get
        {
            // GetConstraints only yields live ones, so anything reached here is safe to read.
            bool any = false;
            foreach (Constraint constraint in GetConstraints())
            {
                if (!constraint.IsEnabled) return false;
                any = true;
            }

            return any;
        }
        set
        {
            foreach (Constraint constraint in GetConstraints())
                constraint.IsEnabled = value;
        }
    }

    private PhysicsWorld _registeredWorld;

    public override void OnEnable()
    {
        Resources.Scene scene = GameObject.Scene;
        _registeredWorld = scene.IsValid() ? scene.Physics : null;
        _registeredWorld?.RegisterConstraint(this);
        RecreateConstraint();
    }

    public override void OnDisable()
    {
        _registeredWorld?.UnregisterConstraint(this);
        _registeredWorld = null;
        DestroyConstraint();
    }

    /// <summary>Whether this constraint attaches to the given rigidbody, on either end.</summary>
    internal bool Connects(Rigidbody3D body) => body == connectedBody || body == Body1;

    /// <summary>Rebuilds the constraint against the bodies as they are now, after one of them was recreated.</summary>
    internal void Rebind() => RecreateConstraint();

    /// <summary>Re-applies the settings that depend on the bodies rather than only on this component, after a body's centre of mass changed.</summary>
    internal virtual void Refresh() { }

    public override void OnValidate()
    {
        if (GameObject.IsNotValid() || GameObject.Scene.IsNotValid()) return;
        RecreateConstraint();
    }

    /// <summary>
    /// Gets the underlying Jitter2 constraint. Composite joints own several and return null here;
    /// anything that has to act on all of them goes through <see cref="GetConstraints"/>.
    /// </summary>
    protected abstract Constraint GetConstraint();

    /// <summary>
    /// Every Jitter constraint this component owns. A simple constraint owns one, a joint owns several,
    /// and enabling or disabling has to reach all of them.
    /// </summary>
    protected virtual IEnumerable<Constraint> GetConstraints()
    {
        Constraint constraint = GetConstraint();
        if (IsLive(constraint)) yield return constraint;
    }

    /// <summary>
    /// Creates the constraint in the physics world.
    /// </summary>
    protected abstract void CreateConstraint(World world, RigidBody body1, RigidBody body2);

    /// <summary>Rejects a zero axis, which has no direction to act along.</summary>
    protected static Float3 RequireAxis(Float3 axis)
    {
        if (Float3.LengthSquared(axis) < 1e-12f) throw new System.ArgumentException("An axis can not be zero.", nameof(axis));
        return axis;
    }

    /// <summary>Points an axis the live constraint keeps in a body's own space somewhere else, waking the bodies to follow it.</summary>
    protected void SetLiveAxis(ref Jitter2.LinearMath.JVector local, Float3 axis)
    {
        local = Float3.Normalize(axis).ToJitter();
        WakeBodies();
    }

    /// <summary>
    /// Destroys the constraint.
    /// </summary>
    protected abstract void DestroyConstraint();

    /// <summary>
    /// Whether a constraint is live enough to read or write its properties.
    /// <para/>
    /// A non-null check is not sufficient. Jitter's constraint properties are views onto unmanaged
    /// memory, and removing a body automatically removes its constraints while this component still
    /// holds the managed object. Disabling a rigidbody that has a joint on it is enough to get there,
    /// and writing through an invalid constraint would access unavailable state.
    /// </summary>
    protected static bool IsLive(Constraint constraint) => constraint?.IsValid == true;

    /// <summary>
    /// Wakes the bodies this constraint joins. A sleeping body ignores a motor whose speed or strength
    /// changed until something else disturbs it, so motor setters call this.
    /// </summary>
    protected void WakeBodies()
    {
        foreach (Constraint constraint in GetConstraints())
        {
            if (constraint.Body1.MotionType == MotionType.Dynamic) constraint.Body1.SetActivationState(true);
            if (constraint.Body2.MotionType == MotionType.Dynamic) constraint.Body2.SetActivationState(true);
        }
    }

    /// <summary>
    /// Removes a constraint from the world that owns it. The constraint names its own bodies, so this
    /// still works during teardown, when the owning Rigidbody3D component may already be gone and
    /// reaching back through it would throw.
    /// </summary>
    protected static void RemoveConstraint(Constraint constraint)
    {
        if (constraint?.IsValid != true) return;

        World world = constraint.Body1?.World;
        world?.Remove(constraint);
    }

    /// <summary>
    /// Recreates the constraint with current settings.
    /// </summary>
    protected void RecreateConstraint()
    {
        DestroyConstraint();

        Rigidbody3D body1 = Body1;
        if (body1.IsNotValid() || !body1.IsSimulated)
            return;

        // Reached from property setters as well as the lifecycle, so the scene can be mid-teardown
        // here; Scene.Physics throws once the scene is disposed.
        Resources.Scene scene = GameObject.IsValid() ? GameObject.Scene : null;
        World world = scene.IsValid() ? scene.Physics?.World : null;
        if (world == null) return;

        // No connected body means "anchor to the world". Jitter keeps a pinned static NullBody for
        // exactly that; creating a fresh static body here would leak one into the world on every
        // recreate, and this runs from OnEnable, OnValidate and every property setter.
        RigidBody body2 = connectedBody.IsNotValid() || !connectedBody.IsSimulated
            ? world.NullBody
            : connectedBody.Native;

        // Jitter fixes a joint's anchors against where the bodies are in the solver right now, so a Transform moved
        // since the last step is pushed into its body first, or the joint would hold it to its old place.
        body1.SyncTransformToBody();
        if (connectedBody.IsValid()) connectedBody.SyncTransformToBody();

        CreateConstraint(world, body1.Native, body2);

        // Set initial enabled state. Through Active so a joint's constraints all get it, not just the
        // single one GetConstraint can name.
        Active = enabledOnStart;
        ApplyCollideConnected();
    }

    private void ApplyCollideConnected()
    {
        Resources.Scene scene = GameObject.IsValid() ? GameObject.Scene : null;
        if (scene.IsNotValid() || scene.Physics == null) return;

        foreach (Constraint constraint in GetConstraints())
            scene.Physics.SetCollidesConnected(constraint, collideConnected);
    }

    #region Gizmos

    // One vocabulary across every joint, so the meaning transfers once learned:
    //   cyan   an anchor on this body          orange  the matching anchor on the connected body
    //   grey   the tie between the two         yellow  the direction the joint leaves free
    //   green  the range motion is allowed     red     a hard stop at the end of that range
    //   pink   a motor, pointing the way it drives
    // An unlimited range simply has no red on it, which is the tell that it is unlimited.
    protected static readonly Color AnchorColor = new(0.25f, 0.9f, 1.0f, 1.0f);
    protected static readonly Color ConnectedColor = new(1.0f, 0.6f, 0.15f, 1.0f);
    protected static readonly Color LinkColor = new(0.55f, 0.55f, 0.62f, 1.0f);
    protected static readonly Color AxisColor = new(1.0f, 0.92f, 0.3f, 1.0f);
    protected static readonly Color RangeColor = new(0.35f, 1.0f, 0.45f, 1.0f);
    protected static readonly Color LimitColor = new(1.0f, 0.35f, 0.3f, 1.0f);
    protected static readonly Color MotorColor = new(1.0f, 0.35f, 0.9f, 1.0f);
    protected static readonly Color InactiveColor = new(0.5f, 0.5f, 0.5f, 1.0f);

    /// <summary>
    /// How big the gizmo draws. Scaled off the object so a joint on a door and a joint on a bolt are
    /// both readable, with a floor so it never disappears entirely.
    /// </summary>
    protected float GizmoScale
    {
        get
        {
            Float3 scale = Transform.LossyScale;
            float largest = Maths.Max(Maths.Abs(scale.X), Maths.Max(Maths.Abs(scale.Y), Maths.Abs(scale.Z)));
            return Maths.Max(0.35f * largest, 0.05f);
        }
    }

    /// <summary>
    /// The frame every local anchor and axis on this component is measured in. That is the rigidbody's
    /// transform, not this component's, which matters when the constraint sits on a child object:
    /// CreateConstraint resolves against the body, so the gizmo has to as well or it would draw a joint
    /// that is not where the solver put it.
    /// </summary>
    protected Transform BodyFrame
    {
        get
        {
            Rigidbody3D body = Body1;
            return body.IsValid() ? body.Transform : Transform;
        }
    }

    /// <summary>Where a purely angular constraint acts: it has no anchor, so it acts at the body.</summary>
    protected Float3 WorldPivot => BodyFrame.Position;

    /// <summary>Where this component's anchor sits in the world.</summary>
    protected Float3 WorldAnchor(Float3 localAnchor) => BodyFrame.TransformPoint(localAnchor);

    /// <summary>Where the connected body's anchor sits. World space when there is no connected body.</summary>
    protected Float3 WorldConnectedAnchor(Float3 localAnchor)
        => connectedBody.IsValid() ? connectedBody.Transform.TransformPoint(localAnchor) : localAnchor;

    /// <summary>A direction defined on this body, in world space.</summary>
    protected Float3 WorldAxis(Float3 localAxis) => BodyFrame.TransformDirection(localAxis);

    /// <summary>A direction defined on the connected body, in world space.</summary>
    protected Float3 WorldConnectedAxis(Float3 localAxis)
        => connectedBody.IsValid() ? connectedBody.Transform.TransformDirection(localAxis) : localAxis;

    /// <summary>
    /// The always-on part: a dot where the joint acts, nothing more.
    /// </summary>
    protected void DrawJointMarker(Float3 worldAnchor)
    {
        Debug.DrawWireSphere(worldAnchor, GizmoScale * 0.14f, AnchorColor, 8);
        Debug.GizmoHitboxSphere(worldAnchor, GizmoScale * 0.14f);
    }

    /// <summary>
    /// Both ends of a joint that genuinely has two anchors. The dashes between them are the pair's
    /// current separation, so they vanish when the joint is satisfied and show the error when it is not.
    /// </summary>
    protected void DrawAnchorPair(Float3 worldAnchor, Float3 worldConnectedAnchor)
    {
        float scale = GizmoScale;
        Debug.DrawWireSphere(worldAnchor, scale * 0.14f, AnchorColor, 8);
        Debug.DrawWireSphere(worldConnectedAnchor, scale * 0.14f, ConnectedColor, 8);
        Debug.DrawDashedLine(worldAnchor, worldConnectedAnchor, LinkColor);
    }

    // Enough sweep to read as a direction even at rest, growing with speed but capped so a fast motor
    // does not wrap into an unreadable spiral.
    protected static float DriveSweep(float velocity)
        => (velocity < 0.0f ? -1.0f : 1.0f) * Maths.Min(0.7f + Maths.Abs(velocity) * 0.3f, Maths.PI * 1.4f);

    protected static Color DriveColor(float force) => force > 0.0f ? MotorColor : InactiveColor;

    #endregion

    /// <summary>
    /// Converts a local position to world space.
    /// </summary>
    protected static Jitter2.LinearMath.JVector LocalToWorld(Float3 localPos, Transform transform)
    {
        // A moving body's Transform is interpolated and can trail where the solver has it, so a joint made while
        // it moves would be built off to one side and snap. The pose the solver uses is what the joint must match.
        if (TryGetJointPose(transform, out Float3 position, out Quaternion rotation))
            return (position + rotation * (localPos * transform.LossyScale)).ToJitter();
        return transform.TransformPoint(localPos).ToJitter();
    }

    /// <summary>
    /// Converts a local direction to world space.
    /// </summary>
    protected static Jitter2.LinearMath.JVector LocalDirToWorld(Float3 localDir, Transform transform)
    {
        if (TryGetJointPose(transform, out _, out Quaternion rotation))
            return (rotation * localDir).ToJitter();
        return transform.TransformDirection(localDir).ToJitter();
    }

    /// <summary>A point on the connected body in world space, or the point itself when anchored to the world.</summary>
    protected JVector ConnectedPointToWorld(Float3 localPos)
        => connectedBody.IsValid() ? LocalToWorld(localPos, connectedBody.Transform) : localPos.ToJitter();

    /// <summary>A direction on the connected body in world space, or the direction itself when anchored to the world.</summary>
    protected JVector ConnectedDirToWorld(Float3 localDir)
        => connectedBody.IsValid() ? LocalDirToWorld(localDir, connectedBody.Transform) : localDir.ToJitter();

    private static bool TryGetJointPose(Transform transform, out Float3 position, out Quaternion rotation)
    {
        Rigidbody3D? body = transform.GameObject.GetComponent<Rigidbody3D>();
        if (body.IsValid()) return body.TryGetJointPose(out position, out rotation);
        position = default;
        rotation = default;
        return false;
    }
}

/// <summary>
/// Base class for constraints built from a single Jitter2 constraint.
/// </summary>
public abstract class PhysicsConstraint<T> : PhysicsConstraint where T : Constraint
{
    protected T constraint;

    protected override Constraint GetConstraint() => constraint;

    protected override void DestroyConstraint()
    {
        RemoveConstraint(constraint);
        constraint = null;
    }
}
