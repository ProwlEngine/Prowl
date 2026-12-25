using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Modules
{
    /// <summary>Queries that only report one collider, by running the world query on its layer and picking it out.</summary>
    public static class Collider3DExtensions
    {
        static readonly List<RaycastHit> _raycastHits = new();
        static readonly List<ShapeCastHit> _shapeHits = new();

        static bool TryGetWorld(Collider collider, out PhysicsWorld world, out QueryFilter filter)
        {
            world = collider.IsValid() ? collider.ScenePhysics : null;
            filter = default;

            if (world == null)
                return false;

            var mask = LayerMask.Nothing;
            mask.SetLayer(collider.GameObject.LayerIndex);
            filter = new QueryFilter(mask);
            return true;
        }

        static bool Pick(Collider collider, List<ShapeCastHit> hits, out ShapeCastHit hitInfo)
        {
            for (int i = 0; i < hits.Count; i++)
            {
                if (ReferenceEquals(hits[i].Collider, collider))
                {
                    hitInfo = hits[i];
                    return true;
                }
            }

            hitInfo = default;
            return false;
        }

        public static bool Raycast(this Collider collider, Ray ray, out RaycastHit hitInfo, float maxDistance)
        {
            hitInfo = default;

            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.RaycastAll(ray.Origin, ray.Direction, maxDistance, _raycastHits, filter);
            for (int i = 0; i < _raycastHits.Count; i++)
            {
                if (ReferenceEquals(_raycastHits[i].Collider, collider))
                {
                    hitInfo = _raycastHits[i];
                    return true;
                }
            }

            return false;
        }

        public static bool SphereCast(this Collider collider, Ray ray, float radius, out ShapeCastHit hitInfo, float maxDistance)
        {
            hitInfo = default;

            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.SphereCastAll(ray.Origin, radius, ray.Direction, maxDistance, _shapeHits, filter);
            return Pick(collider, _shapeHits, out hitInfo);
        }

        public static bool BoxCast(this Collider collider, Ray ray, Float3 halfExtents, Quaternion orientation, out ShapeCastHit hitInfo, float maxDistance)
        {
            hitInfo = default;

            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.BoxCastAll(ray.Origin, halfExtents * 2f, orientation, ray.Direction, maxDistance, _shapeHits, filter);
            return Pick(collider, _shapeHits, out hitInfo);
        }

        public static bool CapsuleCast(this Collider collider, Float3 point1, Float3 point2, float radius, Float3 direction, out ShapeCastHit hitInfo, float maxDistance)
        {
            hitInfo = default;

            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.CapsuleCastAll(point1, point2, radius, direction, maxDistance, _shapeHits, filter);
            return Pick(collider, _shapeHits, out hitInfo);
        }

        public static bool OverlapSphere(this Collider collider, Float3 position, float radius)
        {
            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.OverlapSphere(position, radius, _shapeHits, filter);
            return Pick(collider, _shapeHits, out _);
        }

        public static bool OverlapBox(this Collider collider, Float3 position, Float3 halfExtents, Quaternion orientation)
        {
            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.OverlapBox(position, halfExtents * 2f, orientation, _shapeHits, filter);
            return Pick(collider, _shapeHits, out _);
        }

        public static bool OverlapCapsule(this Collider collider, Float3 point1, Float3 point2, float radius)
        {
            if (!TryGetWorld(collider, out var world, out var filter))
                return false;

            world.OverlapCapsule(point1, point2, radius, _shapeHits, filter);
            return Pick(collider, _shapeHits, out _);
        }

        /// <summary>A sphere around the collider's origin that holds its shape, in world units.</summary>
        public static float BoundingRadius(this Collider collider, Float3x3 stretch)
        {
            float local = collider switch
            {
                BoxCollider box => Float3.Length(box.Size) * 0.5f,
                SphereCollider sphere => sphere.Radius,
                CapsuleCollider capsule => capsule.Height * 0.5f + capsule.Radius,
                CylinderCollider cylinder => Maths.Sqrt(cylinder.Radius * cylinder.Radius + cylinder.Height * cylinder.Height * 0.25f),
                ConeCollider cone => Maths.Sqrt(cone.Radius * cone.Radius + cone.Height * cone.Height * 0.25f),
                MeshCollider mesh when mesh.ResolveMesh() is { } m => Float3.Length(m.Bounds.Max - m.Bounds.Min) * 0.5f + Float3.Length(m.Bounds.Center),
                _ => 1e4f
            };

            // No direction is stretched further than this, and it is exactly the largest scale when there is no skew.
            float maxStretch = Maths.Sqrt(LargestColumnSum(stretch) * LargestColumnSum(Float3x3.Transpose(stretch)));
            return (local + Float3.Length(collider.Center)) * maxStretch;
        }

        static float LargestColumnSum(Float3x3 m) => Maths.Max(AbsSum(m.C0), Maths.Max(AbsSum(m.C1), AbsSum(m.C2)));

        static float AbsSum(Float3 v) => Maths.Abs(v.X) + Maths.Abs(v.Y) + Maths.Abs(v.Z);
    }
}
