// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2.Collision.Shapes;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

[AddComponentMenu("Physics/Colliders/Sphere Collider")]
[ComponentIcon("\uf111")] // Circle
public sealed class SphereCollider : Collider
{
    [SerializeField] [FormerlySerializedAs("radius")] private float _radius = 0.5f;

    public float Radius { get => _radius; set { _radius = value; Rebuild(); } }

    public override RigidBodyShape[] CreateShapes()
    {
        Float3 min = MinLocalSize();
        return [new SphereShape(Maths.Max(_radius, Maths.Min(min.X, Maths.Min(min.Y, min.Z))))];
    }

    public override void DrawGizmosSelected()
    {
        Debug.PushMatrix(GizmoMatrix);
        Debug.DrawWireSphere(Float3.Zero, _radius, Color.Green);
        Debug.PopMatrix();
    }
}
