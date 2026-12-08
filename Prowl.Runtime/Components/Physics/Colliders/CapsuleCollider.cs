// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Jitter2.Collision.Shapes;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime;

[AddComponentMenu("Physics/Colliders/Capsule Collider")]
[ComponentIcon("\uf46b")] // Capsules
public sealed class CapsuleCollider : Collider
{
    [SerializeField] [FormerlySerializedAs("radius")] private float _radius = 0.5f;
    [SerializeField] [FormerlySerializedAs("height")] private float _height = 2;

    public float Radius { get => _radius; set { _radius = value; Rebuild(); } }

    public float Height { get => _height; set { _height = value; Rebuild(); } }

    private float SegmentLength => Maths.Max(Maths.Max(_height, 0.01f) - Maths.Max(_radius, 0.01f) * 2.0f, 0.01f);

    public override RigidBodyShape[] CreateShapes() => [new CapsuleShape(Maths.Max(_radius, 0.01f), SegmentLength)];

    public override void DrawGizmosSelected()
    {
        float halfSegment = SegmentLength * 0.5f;
        Debug.PushMatrix(GizmoMatrix);
        Debug.DrawWireCapsule(new Float3(0, -halfSegment, 0), new Float3(0, halfSegment, 0), _radius, Color.Green);
        Debug.PopMatrix();
    }
}
