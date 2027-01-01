// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Jitter2.Collision.Shapes;
using Jitter2.LinearMath;

using Prowl.Echo;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Runtime;

[ComponentIcon("\uf1b2")] // Cube subclasses override with their specific shape
public abstract class Collider : Component
{
    [SerializeField] [FormerlySerializedAs("center")] private Float3 _center;
    [SerializeField] [FormerlySerializedAs("rotation")] private Float3 _rotation;

    /// <summary>Offset of the shape from the GameObject's origin, in local space.</summary>
    public Float3 Center
    {
        get => _center;
        set { _center = value; Rebuild(); }
    }

    /// <summary>
    /// Euler rotation of the shape relative to the GameObject, in degrees. It is applied before the GameObject's
    /// scale, so a non-uniform scale skews a rotated shape just as it would skew a mesh.
    /// </summary>
    public Float3 Rotation
    {
        get => _rotation;
        set { _rotation = value; Rebuild(); }
    }

    /// <summary>Places the shape in world space, where physics has it.</summary>
    protected Float4x4 GizmoMatrix
    {
        get
        {
            Rigidbody3D rb = FindOwningRigidbody();
            return rb.IsValid()
                ? Float4x4.CreateTRS(rb.Transform.Position, rb.Transform.Rotation, Float3.One) * ShapeToBody(rb)
                : ShapeToBody(null);
        }
    }

    /// <summary>
    /// The Jitter2 rigidbody this collider is currently attached to.
    /// This could be either a Rigidbody3D's body or the PhysicsWorld's static rigidbody.
    /// </summary>
    private Jitter2.Dynamics.RigidBody _attachedBody;

    /// <summary>
    /// The Rigidbody3D component this collider is attached to, if any.
    /// Null if attached to the static rigidbody.
    /// </summary>
    private Rigidbody3D _attachedRigidbody3D;

    /// <summary>
    /// The shapes created by this collider and added to the rigidbody.
    /// </summary>
    private RigidBodyShape[] _attachedShapes;

    /// <summary>
    /// The physics world holding shape-owner entries for <see cref="_attachedShapes"/>. Captured at
    /// registration so Detach can clean up even once the GameObject can no longer reach its scene.
    /// </summary>
    private PhysicsWorld _registeredWorld;

    // The world that checks this collider when a transform or layer edit reaches it, and the world a check is queued in.
    // They differ after a scene change, as the old world may never step again to clear its check.
    private PhysicsWorld _watchingWorld;
    internal PhysicsWorld? _checkQueuedIn;

    /// <summary>
    /// Transform version tracking for static colliders.
    /// Used to detect when the transform has moved and shapes need updating.
    /// </summary>
    private uint _lastTransformVersion;

    /// <summary>
    /// Layer tracking for static colliders.
    /// Used to detect when the layer has changed and we need to move to a different static rigidbody.
    /// </summary>
    private int _lastLayer;

    /// <summary>The attached body's local scale when the shapes were built. Compared by value because
    /// the body's own Transform version changes every step and so cannot report a rescale.</summary>
    private Float3 _lastBodyScale = Float3.One;

    protected Rigidbody3D RigidBody => GetComponentInParent<Rigidbody3D>();

    /// <summary>The Jitter body this collider's shapes are currently on, or null when it is detached.</summary>
    internal Jitter2.Dynamics.RigidBody AttachedBody => _attachedBody;

    /// <summary>The Rigidbody3D whose body this collider's shapes are on, or null for static geometry.</summary>
    public Rigidbody3D AttachedRigidbody => _attachedRigidbody3D.IsValid() ? _attachedRigidbody3D : null;

    /// <summary>
    /// Returns true if this collider is already attached to a rigidbody.
    /// Used to prevent multiple rigidbodies from claiming the same collider.
    /// </summary>
    public bool IsClaimed => _attachedBody != null;

    internal bool IsAttachedTo(Rigidbody3D rigidbody) =>
        _attachedBody != null && ReferenceEquals(_attachedRigidbody3D, rigidbody) && ReferenceEquals(_attachedBody, rigidbody.Native);

    /// <summary>
    /// Attempts to attach this collider to a Rigidbody3D.
    /// Returns false if the collider is already claimed by another rigidbody.
    /// </summary>
    internal bool TryAttachTo(Rigidbody3D rigidbody)
    {
        if (IsClaimed && _attachedRigidbody3D != rigidbody)
            return false; // Already claimed by a different rigidbody

        // Detach from current rigidbody if any
        Detach();

        // Attach to the new rigidbody
        _attachedRigidbody3D = rigidbody;
        _attachedBody = rigidbody.Native;
        RegisterShapes();
        return true;
    }

    /// <summary>
    /// Attaches this collider to the static rigidbody in the physics world.
    /// Uses the GameObject's layer to determine which static rigidbody to attach to.
    /// </summary>
    private void AttachToStatic()
    {
        PhysicsWorld physics = ScenePhysics;
        if (physics == null) return;

        // Get or create the static rigidbody for this GameObject's layer
        _attachedBody = physics.GetOrCreateStaticRigidBody(GameObject.LayerIndex);
        RegisterShapes();
    }

    /// <summary>
    /// A version that changes whenever this transform OR any ancestor up to <paramref name="stopAt"/>
    /// changes. Transform.Version only tracks local edits, so a parent has to be walked for a child's
    /// world-space shapes to follow it.
    /// <para/>
    /// Stopping at the attached body is what makes this usable for a moving rigidbody: the solver
    /// rewrites the body's own Transform every step, so including it would rebuild the shapes of every
    /// moving body every frame, while the offset between collider and body has not changed at all.
    /// </summary>
    public static uint ComputeTransformVersion(Transform from, Transform stopAt)
    {
        uint v = 17;
        for (Transform t = from; t != null && t != stopAt; t = t.Parent)
            v = v * 31 + t.Version;

        return v;
    }

    /// <summary>The version this collider's placement is currently built against.</summary>
    private uint CurrentTransformVersion() =>
        ComputeTransformVersion(Transform, _attachedRigidbody3D.IsValid() ? _attachedRigidbody3D.Transform : null);

    /// <summary>
    /// Rebuilds this collider's shapes in place, after its size, offset, orientation or the mesh behind
    /// it changed. Cheaper than going through the rigidbody, which rebuilds every collider on the body.
    /// </summary>
    public virtual void Rebuild()
    {
        AssertOwner();
        if (_attachedBody == null) return; // not in the world yet, OnEnable will build it
        Reattach();
    }

    /// <summary>
    /// Detaches this collider from its current rigidbody.
    /// </summary>
    internal void Detach()
    {
        if (_attachedBody?.IsValid == true && _attachedShapes != null)
        {
            foreach (RigidBodyShape shape in _attachedShapes)
            {
                // Already gone when the rigidbody cleared its shapes first or left the world.
                if (!ReferenceEquals(shape.RigidBody, _attachedBody)) continue;

                // Use Preserve: Update mode calls SetMassInertia() after each removal, which
                // iterates remaining shapes this throws NotSupportedException for TriangleShape.
                // Mass/inertia is recalculated in full by RegisterShapes after re-attachment.
                _attachedBody.RemoveShape(shape, Jitter2.Dynamics.MassInertiaUpdateMode.Preserve);
            }
        }

        if (_registeredWorld != null && _attachedShapes != null)
        {
            foreach (RigidBodyShape shape in _attachedShapes)
                _registeredWorld.UnregisterShapeOwner(shape);
        }

        _watchingWorld = null;
        _registeredWorld = null;
        _attachedBody = null;
        _attachedRigidbody3D = null;
        _attachedShapes = null;
    }

    /// <summary>
    /// Registers this collider's shapes with its attached rigidbody.
    /// </summary>
    private void RegisterShapes()
    {
        if (_attachedBody?.IsValid != true)
            return;

        _lastTransformVersion = CurrentTransformVersion();
        _lastBodyScale = _attachedRigidbody3D.IsValid() ? _attachedRigidbody3D.Transform.LocalScale : Float3.One;
        _lastLayer = GameObject.LayerIndex;

        _attachedShapes = PlaceShapes(_attachedRigidbody3D);

        if (_attachedShapes != null)
        {
            _registeredWorld = ScenePhysics;

            foreach (RigidBodyShape shape in _attachedShapes)
            {
                // Always use Preserve: per-shape Update mode calls SetMassInertia() after every
                // addition, which iterates ALL attached shapes. Any TriangleShape in that set
                // throws NotSupportedException. We set mass once below, after all shapes are added.
                _attachedBody.AddShape(shape, Jitter2.Dynamics.MassInertiaUpdateMode.Preserve);
                _registeredWorld?.RegisterShapeOwner(shape, this);
            }
        }

        // A collider on its rigidbody's own GameObject cannot move relative to it, so that rigidbody
        // refreshes it on a rescale. Every other collider is checked by the physics world when a transform
        // moves it, and once now, as a transform already woken this sync won't wake it again.
        bool onOwnBody = _attachedRigidbody3D.IsValid() && _attachedRigidbody3D.GameObject == GameObject;
        PhysicsWorld world = ScenePhysics;
        if (!onOwnBody && world != null)
        {
            _watchingWorld = world;
            QueueCheck();
        }

        // Mass and inertia are derived from every shape on the body, so the rigidbody owns that step.
        // Static bodies need neither.
        if (_attachedRigidbody3D.IsValid()) _attachedRigidbody3D.ApplyMassInertia();
    }

    /// <summary>
    /// Create the Jitter Physics RigidBodyShape
    /// </summary>
    public abstract RigidBodyShape[] CreateShapes();

    /// <summary>
    /// Produce the collider's shapes with the given transform already applied to their geometry, or
    /// null to let the base class wrap <see cref="CreateShapes"/> in a <see cref="TransformedShape"/>.
    /// Triangle-mesh colliders must override this: Jitter's internal-edge filter only recognises a bare
    /// <c>TriangleShape</c>, so a wrapped one silently loses edge filtering and one-sided triangles.
    /// </summary>
    protected virtual RigidBodyShape[] CreateBakedShapes(Float4x4 transform) => null;

    /// <summary>
    /// Maps the collider's shape into the unscaled space of <paramref name="rb"/>, or into world space when there is none.
    /// </summary>
    private Float4x4 ShapeToBody(Rigidbody3D rb)
    {
        Float4x4 objectToBody;
        if (rb.IsValid())
        {
            // A Jitter body carries no scale, so the body's own goes into the shape. A skew from above the body is left
            // out, as it would change with every turn of the body and a rigid shape can't. What stays is how far each
            // of the body's axes is stretched, as the body is turned when the shape is built.
            objectToBody = Float4x4.Identity;
            for (Transform t = Transform; t != null && t != rb.Transform; t = t.Parent)
                objectToBody = Float4x4.CreateTRS(t.LocalPosition, t.LocalRotation, t.LocalScale) * objectToBody;
            objectToBody = Float4x4.CreateScale(AxisScale(rb.Transform.WorldStretch)) * objectToBody;
        }
        else
        {
            objectToBody = Transform.LocalToWorldMatrix;
        }

        return objectToBody * Float4x4.CreateTRS(_center, Quaternion.FromEuler(_rotation), Float3.One);
    }

    // The length of each stretched axis, negative where the axis is mirrored.
    private static Float3 AxisScale(Float3x3 stretch) => new(
        stretch.C0.X < 0f ? -Float3.Length(stretch.C0) : Float3.Length(stretch.C0),
        stretch.C1.Y < 0f ? -Float3.Length(stretch.C1) : Float3.Length(stretch.C1),
        stretch.C2.Z < 0f ? -Float3.Length(stretch.C2) : Float3.Length(stretch.C2));

    /// <summary>
    /// Keeps a zero scale from flattening a shape to no volume, which Jitter can't handle. Each axis is made to reach
    /// a minimum distance out of the plane or line of the axes before it, and is left alone if it already does.
    /// </summary>
    private static Float4x4 EnsureVolume(Float4x4 matrix)
    {
        Float3 x = matrix.C0.XYZ, y = matrix.C1.XYZ, z = matrix.C2.XYZ;

        // The axis a flattened one stood on is lost, so it is recovered from the other two where they allow it.
        Float3 dirX = Extend(ref x, x, Perpendicular(y, z));
        Float3 dirY = Extend(ref y, y - dirX * Float3.Dot(y, dirX), Perpendicular(z, dirX));
        Float3 dirZ = Float3.Cross(dirX, dirY);
        Extend(ref z, dirZ * Float3.Dot(z, dirZ), dirZ);

        return new Float4x4(new Float4(x, 0f), new Float4(y, 0f), new Float4(z, 0f), matrix.C3);
    }

    // Lengthens an axis until the part of it that is clear of the earlier axes reaches the minimum, and returns that
    // part's direction. The sign is kept, so a mirrored axis stays mirrored.
    private static Float3 Extend(ref Float3 axis, Float3 clear, Float3 fallback)
    {
        const float MinExtent = 1e-4f;
        float length = Float3.Length(clear);
        if (length >= MinExtent) return clear / length;

        Float3 direction = Float3.Dot(clear, fallback) < 0f ? -fallback : fallback;
        axis += direction * MinExtent - clear;
        return direction;
    }

    // A unit vector perpendicular to b, and to a as well unless the two are parallel or either is zero.
    private static Float3 Perpendicular(Float3 a, Float3 b)
    {
        Float3 unitA = Float3.Normalize(a), unitB = Float3.Normalize(b);
        Float3 cross = Float3.Cross(unitA, unitB);
        if (Float3.LengthSquared(cross) > 1e-6f) return Float3.Normalize(cross);

        Float3 along = Float3.LengthSquared(unitB) > 0f ? unitB : unitA;
        if (Float3.LengthSquared(along) == 0f) return Float3.UnitX;
        return Float3.Normalize(Float3.Cross(along, Maths.Abs(along.X) < 0.9f ? Float3.UnitX : Float3.UnitY));
    }

    /// <summary>
    /// The local size on each axis that corresponds to the minimum length, in world space.
    /// </summary>
    protected Float3 MinLocalSize()
    {
        const float MinWorldSize = 0.01f;
        // Measured along the shape's own axes, which the scale isn't lined up with when the shape is rotated.
        Float4x4 matrix = EnsureVolume(ShapeToBody(IsClaimed ? _attachedRigidbody3D : FindOwningRigidbody()));
        return new Float3(
            MinWorldSize / Float3.Length(matrix.C0.XYZ),
            MinWorldSize / Float3.Length(matrix.C1.XYZ),
            MinWorldSize / Float3.Length(matrix.C2.XYZ));
    }

    /// <summary>
    /// Create the Jitter Physics RigidBodyShapes in the space of the attached Rigidbody3D.
    /// </summary>
    public RigidBodyShape[] CreateTransformedShapes()
    {
        // Prefer the body we are actually attached to over another walk up the component tree.
        Rigidbody3D rb = _attachedRigidbody3D.IsValid() ? _attachedRigidbody3D : RigidBody;
        return rb.IsValid() ? PlaceShapes(rb) : CreateShapes();
    }

    /// <summary>
    /// The collider's shapes in the space of <paramref name="rb"/>, or in world space for the static
    /// rigidbody when there is none. Colliders that bake the transform into their geometry take
    /// precedence over the TransformedShape wrapper.
    /// </summary>
    private RigidBodyShape[] PlaceShapes(Rigidbody3D rb)
    {
        Float4x4 matrix = EnsureVolume(ShapeToBody(rb));
        if (rb.IsValid()) matrix.C3 -= new Float4(rb.AppliedCenterOfMass, 0f);

        RigidBodyShape[] baked = CreateBakedShapes(matrix);
        if (baked != null)
            return baked;

        RigidBodyShape[] shapes = CreateShapes();
        if (shapes == null)
            return null;

        if (matrix == Float4x4.Identity)
            return shapes;

        JVector jTranslation = matrix.C3.XYZ.ToJitter();
        var jLinear = new JMatrix(
            matrix[0, 0], matrix[0, 1], matrix[0, 2],
            matrix[1, 0], matrix[1, 1], matrix[1, 2],
            matrix[2, 0], matrix[2, 1], matrix[2, 2]);

        var transformedShapes = new RigidBodyShape[shapes.Length];
        for (int i = 0; i < shapes.Length; i++)
            transformedShapes[i] = new PlacedShape(shapes[i], jTranslation, jLinear);

        return transformedShapes;
    }

    /// <summary>
    /// The nearest enabled Rigidbody3D at or above this collider, or null when the collider belongs to
    /// static geometry. A disabled rigidbody is skipped because its Jitter body has been removed, so
    /// attaching to it would drop the collider out of the world entirely.
    /// </summary>
    internal Rigidbody3D FindOwningRigidbody()
    {
        for (GameObject? go = GameObject; go.IsValid(); go = go.Parent)
            foreach (Component component in go._components)
                if (component is Rigidbody3D { EnabledInHierarchy: true } rb && rb.IsValid()) return rb;

        return null;
    }

    /// <summary>
    /// Re-resolves which body this collider belongs to and attaches to it, falling back to the static
    /// rigidbody for its layer.
    /// </summary>
    internal void Reattach()
    {
        Detach();

        Rigidbody3D rb = FindOwningRigidbody();
        if (rb.IsValid()) TryAttachTo(rb);
        else AttachToStatic();

    }

    public override void OnEnable() => Reattach();

    public override void OnDisable()
    {
        Rigidbody3D body = _attachedRigidbody3D;
        Detach();
        if (body.IsValid() && body.EnabledInHierarchy) body.ApplyMassInertia();
    }

    /// <summary>Asks the physics world to check this collider's placement before the next step.</summary>
    internal void QueueCheck() => _watchingWorld?.QueueCheck(this);

    /// <summary>
    /// Rebuilds the shapes when the collider's placement relative to its body, the body's scale, or a
    /// static collider's layer changed since they were built.
    /// </summary>
    internal void RefreshPlacement()
    {
        if (_attachedBody == null) return;

        // Static shapes are in world space, so any movement invalidates them. Shapes on a rigidbody are
        // in body space, so only movement relative to that body does - which is why the version walk
        // stops there.
        bool transformChanged = CurrentTransformVersion() != _lastTransformVersion;

        // Writing LocalScale bumps the transform's version, so the walk above already covers every
        // rescale it passes over. It stops at the body, so the body's own rescale is the one case left,
        // and comparing that one value beats recomputing the whole chain's scale on every check.
        bool bodyScaleChanged = _attachedRigidbody3D.IsValid() &&
            !_attachedRigidbody3D.Transform.LocalScale.Equals(_lastBodyScale);

        bool layerChanged = _attachedRigidbody3D.IsNotValid() && GameObject.LayerIndex != _lastLayer;

        if (!transformChanged && !bodyScaleChanged && !layerChanged) return;

        OnAutoRebuild();
        Reattach();
    }

    /// <summary>
    /// Called just before a transform change triggers an automatic rebuild, so a collider that is
    /// expensive to rebuild can say so.
    /// </summary>
    protected virtual void OnAutoRebuild() { }

    public override void OnValidate() => Rebuild();
}

internal sealed class PlacedShape : TransformedShape
{
    private readonly JMatrix _inverse;

    public PlacedShape(RigidBodyShape shape, in JVector translation, in JMatrix transform) : base(shape, translation, transform)
    {
        JMatrix.Inverse(transform, out _inverse);
    }

    public override bool LocalRayCast(in JVector origin, in JVector direction, out JVector normal, out float lambda)
    {
        // Points along the ray keep their lambda through the affine map, and normals go back through the inverse transpose.
        JVector innerOrigin = JVector.Transform(origin - Translation, _inverse);
        JVector innerDirection = JVector.Transform(direction, _inverse);

        bool hit = OriginalShape.LocalRayCast(innerOrigin, innerDirection, out JVector innerNormal, out lambda);
        // A ray starting inside the shape hits at once with no normal, which must stay zero rather than become NaN.
        bool hasNormal = hit && innerNormal.LengthSquared() > 0f;
        normal = hasNormal ? JVector.Normalize(JVector.TransposedTransform(innerNormal, _inverse)) : JVector.Zero;
        return hit;
    }
}
