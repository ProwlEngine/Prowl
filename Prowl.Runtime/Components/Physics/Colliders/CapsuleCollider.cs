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

    private (float Radius, float SegmentLength) ClampedSize()
    {
        // The caps make the radius count along the height too.
        Float3 min = MinLocalSize();
        float radius = Maths.Max(_radius, Maths.Min(min.X, Maths.Min(min.Y, min.Z)));
        return (radius, Maths.Max(_height - radius * 2.0f, min.Y));
    }

    public override RigidBodyShape[] CreateShapes()
    {
        (float radius, float segmentLength) = ClampedSize();
        return [new CapsuleShape(radius, segmentLength)];
    }

    public override void DrawGizmosSelected()
    {
        float halfSegment = ClampedSize().SegmentLength * 0.5f;
        Debug.PushMatrix(GizmoMatrix);
        Debug.DrawWireCapsule(new Float3(0, -halfSegment, 0), new Float3(0, halfSegment, 0), _radius, Color.Green);
        Debug.PopMatrix();
    }
}
