// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2.Collision.Shapes;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

[AddComponentMenu("Physics/Colliders/Cylinder Collider")]
[ComponentIcon("\uf46b")] // Capsules (closest shape)
public sealed class CylinderCollider : Collider
{
    [SerializeField] [FormerlySerializedAs("radius")] private float _radius = 0.5f;
    [SerializeField] [FormerlySerializedAs("height")] private float _height = 2;

    public float Radius { get => _radius; set { _radius = value; Rebuild(); } }

    public float Height { get => _height; set { _height = value; Rebuild(); } }

    // CylinderShape takes (height, radius) in that order.
    public override RigidBodyShape[] CreateShapes() => [new CylinderShape(Maths.Max(_height, 0.01f), Maths.Max(_radius, 0.01f))];

    public override void DrawGizmosSelected()
    {
        Debug.PushMatrix(GizmoMatrix);
        Debug.DrawWireCylinder(Float3.Zero, Quaternion.Identity, _radius, _height, Color.Green);
        Debug.PopMatrix();
    }
}
