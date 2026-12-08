// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2.Collision.Shapes;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

[AddComponentMenu("Physics/Colliders/Cone Collider")]
[ComponentIcon("\ue4dc")] // Burst
public sealed class ConeCollider : Collider
{
    [SerializeField] [FormerlySerializedAs("radius")] private float _radius = 0.5f;
    [SerializeField] [FormerlySerializedAs("height")] private float _height = 2;

    public float Radius { get => _radius; set { _radius = value; Rebuild(); } }

    public float Height { get => _height; set { _height = value; Rebuild(); } }

    public override RigidBodyShape[] CreateShapes() => [new ConeShape(Maths.Max(_radius, 0.01f), Maths.Max(_height, 0.01f))];

    public override void DrawGizmosSelected()
    {
        Debug.PushMatrix(GizmoMatrix);
        Debug.DrawWireCone(new Float3(0, -_height * 0.25f, 0), new Float3(0, _height, 0), _radius, Color.Green);
        Debug.PopMatrix();
    }
}
