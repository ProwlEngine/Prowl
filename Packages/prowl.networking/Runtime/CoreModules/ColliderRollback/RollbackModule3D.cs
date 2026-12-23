using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Modules
{
    public partial class RollbackModule
    {
        private static class QueryBuffers3D
        {
            internal static readonly List<RaycastHit> rayHits = new();
            internal static readonly List<ShapeCastHit> shapeHits = new();
            internal static readonly List<Collider> colliders = new();
        }

        static List<RaycastHit> _raycastHits => QueryBuffers3D.rayHits;
        static List<ShapeCastHit> _shapeHits => QueryBuffers3D.shapeHits;
        static List<Collider> _colliderHits => QueryBuffers3D.colliders;

        /// <summary>
        /// Performs a sphere cast against the scene as it was at the given tick.
        /// </summary>
        public int SphereCast(double preciseTick, Ray ray, float radius,
            List<ShapeCastHit> hits, float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.SphereCastAll(ray.Origin, radius, ray.Direction, maxDistance, hits, new QueryFilter(layerMask));

            // remove any colliders that we are handling manually
            FilterColliders(hits);

            // handle sphere cast hits manually
            DoManualSphereCasts(ray, radius, hits, maxDistance, layerMask, preciseTick);

            return hits.Count;
        }

        /// <summary>
        /// Performs a sphere cast against the scene as it was at the given tick, giving the closest hit.
        /// </summary>
        public bool SphereCast(double preciseTick, Ray ray, float radius,
            out ShapeCastHit hit, float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            return Closest(SphereCast(preciseTick, ray, radius, _shapeHits, maxDistance, layerMask), _shapeHits, out hit);
        }

        public int BoxCast(double preciseTick, Ray ray, Float3 halfExtents, Quaternion orientation,
            List<ShapeCastHit> hits, float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.BoxCastAll(ray.Origin, halfExtents * 2f, orientation, ray.Direction, maxDistance, hits, new QueryFilter(layerMask));

            FilterColliders(hits);
            DoManualBoxCasts(ray, halfExtents, orientation, hits, maxDistance, layerMask, preciseTick);

            return hits.Count;
        }

        public bool BoxCast(double preciseTick, Ray ray, Float3 halfExtents, Quaternion orientation,
            out ShapeCastHit hit, float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            return Closest(BoxCast(preciseTick, ray, halfExtents, orientation, _shapeHits, maxDistance, layerMask), _shapeHits, out hit);
        }

        public int CapsuleCast(double preciseTick, Float3 point1, Float3 point2, Float3 direction, float radius,
            List<ShapeCastHit> hits, float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.CapsuleCastAll(point1, point2, radius, direction, maxDistance, hits, new QueryFilter(layerMask));

            FilterColliders(hits);
            DoManualCapsuleCasts(point1, point2, radius, direction, hits, maxDistance, layerMask, preciseTick);

            return hits.Count;
        }

        public bool CapsuleCast(double preciseTick, Float3 point1, Float3 point2, Float3 direction, float radius,
            out ShapeCastHit hit, float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            return Closest(CapsuleCast(preciseTick, point1, point2, direction, radius, _shapeHits, maxDistance, layerMask), _shapeHits, out hit);
        }

        /// <summary>
        /// Collects the colliders a sphere overlaps, as the scene was at the given tick.
        /// </summary>
        public int SphereOverlap(double preciseTick, Float3 origin, float radius,
            List<Collider> hits, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.OverlapSphere(origin, radius, _shapeHits, new QueryFilter(layerMask));
            CollectColliders(_shapeHits, hits);

            DoManualSphereOverlaps(origin, radius, hits, layerMask, preciseTick);

            return hits.Count;
        }

        /// <summary>
        /// Whether a sphere overlaps anything, as the scene was at the given tick.
        /// </summary>
        public bool CheckSphere(double preciseTick, Float3 origin, float radius, LayerMask layerMask = default)
        {
            return SphereOverlap(preciseTick, origin, radius, _colliderHits, layerMask) > 0;
        }

        public int BoxOverlap(double preciseTick, Float3 origin, Float3 halfExtents, Quaternion orientation,
            List<Collider> hits, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.OverlapBox(origin, halfExtents * 2f, orientation, _shapeHits, new QueryFilter(layerMask));
            CollectColliders(_shapeHits, hits);

            DoManualBoxOverlaps(origin, halfExtents, orientation, hits, layerMask, preciseTick);

            return hits.Count;
        }

        public bool CheckBox(double preciseTick, Float3 origin, Float3 halfExtents, Quaternion orientation,
            LayerMask layerMask = default)
        {
            return BoxOverlap(preciseTick, origin, halfExtents, orientation, _colliderHits, layerMask) > 0;
        }

        public int CapsuleOverlap(double preciseTick, Float3 point1, Float3 point2, float radius,
            List<Collider> hits, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.OverlapCapsule(point1, point2, radius, _shapeHits, new QueryFilter(layerMask));
            CollectColliders(_shapeHits, hits);

            DoManualCapsuleOverlaps(point1, point2, radius, hits, layerMask, preciseTick);

            return hits.Count;
        }

        public bool CheckCapsule(double preciseTick, Float3 point1, Float3 point2, float radius,
            LayerMask layerMask = default)
        {
            return CapsuleOverlap(preciseTick, point1, point2, radius, _colliderHits, layerMask) > 0;
        }

        /// <summary>
        /// Casts a ray, from point origin, in direction direction, of length maxDistance, against all colliders in the scene.
        /// </summary>
        public int Raycast(double preciseTick, Ray ray, List<RaycastHit> hits,
            float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            hits.Clear();
            if (_physics == null)
                return 0;

            _physics.RaycastAll(ray.Origin, ray.Direction, maxDistance, hits, new QueryFilter(layerMask));

            for (var i = hits.Count - 1; i >= 0; i--)
            {
                var col = hits[i].Collider;
                if (col.IsValid() && _trackedColliders.Contains(col))
                    hits.RemoveAt(i);
            }

            DoManualRaycasts(ray, hits, maxDistance, layerMask, preciseTick);

            return hits.Count;
        }

        /// <summary>
        /// Casts a ray, from point origin, in direction direction, of length maxDistance, against all colliders in the scene.
        /// </summary>
        public bool Raycast(double preciseTick, Ray ray, out RaycastHit hit,
            float maxDistance = float.MaxValue, LayerMask layerMask = default)
        {
            hit = default;

            if (Raycast(preciseTick, ray, _raycastHits, maxDistance, layerMask) == 0)
                return false;

            hit = _raycastHits[0];
            for (var i = 1; i < _raycastHits.Count; i++)
            {
                if (_raycastHits[i].Distance < hit.Distance)
                    hit = _raycastHits[i];
            }

            return true;
        }

        static bool Closest(int hitCount, List<ShapeCastHit> hits, out ShapeCastHit hit)
        {
            hit = default;

            if (hitCount == 0)
                return false;

            hit = hits[0];
            for (var i = 1; i < hits.Count; i++)
            {
                if (hits[i].Distance < hit.Distance)
                    hit = hits[i];
            }

            return true;
        }

        bool TryGetState(double preciseTick, Collider col, SimpleHistory<Collider3DState> history,
            LayerMask layerMask, out Collider3DState state)
        {
            state = default;

            if (!layerMask.HasLayer(col.GameObject.LayerIndex))
                return false;

            if (!Sample(history, preciseTick, out state))
                return false;

            return state.enabled;
        }

        private void DoManualSphereOverlaps(Float3 origin, float radius, List<Collider> hits, LayerMask layerMask, double preciseTick)
        {
            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayOverlap(preciseTick, origin, radius))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                TransformPos(origin, state, col.Transform, out var transformedOrigin);

                if (col.OverlapSphere(transformedOrigin, radius))
                    hits.Add(col);
            }
        }

        private void DoManualBoxOverlaps(Float3 origin, Float3 halfExtents, Quaternion orientation, List<Collider> hits,
            LayerMask layerMask, double preciseTick)
        {
            float inflation = Float3.Length(halfExtents);

            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayOverlap(preciseTick, origin, inflation))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                var trs = col.Transform;
                TransformPos(origin, state, trs, out var transformedOrigin);
                var transformedOrientation = trs.Rotation * Quaternion.Inverse(state.rotation) * orientation;

                if (col.OverlapBox(transformedOrigin, halfExtents, transformedOrientation))
                    hits.Add(col);
            }
        }

        private void DoManualCapsuleOverlaps(Float3 point1, Float3 point2, float radius, List<Collider> hits,
            LayerMask layerMask, double preciseTick)
        {
            var mid = (point1 + point2) * 0.5f;
            float inflation = radius + Float3.Length(point2 - point1) * 0.5f;

            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayOverlap(preciseTick, mid, inflation))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                var trs = col.Transform;
                TransformPos(point1, state, trs, out var p1);
                TransformPos(point2, state, trs, out var p2);

                if (col.OverlapCapsule(p1, p2, radius))
                    hits.Add(col);
            }
        }

        private void DoManualSphereCasts(Ray ray, float radius, List<ShapeCastHit> hits, float maxDistance, LayerMask layerMask, double preciseTick)
        {
            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayHitRay(preciseTick, ray, maxDistance, radius))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                var trs = col.Transform;
                TransformRay(ray, state, trs, out var transformedRay);

                if (col.SphereCast(transformedRay, radius, out var hit, maxDistance))
                {
                    TransformHitBack(ref hit.Point, ref hit.Normal, state, trs);
                    hit.HitPoint = hit.Point;
                    hits.Add(hit);
                }
            }
        }

        private void DoManualBoxCasts(Ray ray, Float3 halfExtents, Quaternion orientation, List<ShapeCastHit> hits, float maxDistance, LayerMask layerMask, double preciseTick)
        {
            float inflation = Float3.Length(halfExtents);

            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayHitRay(preciseTick, ray, maxDistance, inflation))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                var trs = col.Transform;
                TransformRay(ray, state, trs, out var transformedRay);
                var transformedOrientation = trs.Rotation * Quaternion.Inverse(state.rotation) * orientation;

                if (col.BoxCast(transformedRay, halfExtents, transformedOrientation, out var hit, maxDistance))
                {
                    TransformHitBack(ref hit.Point, ref hit.Normal, state, trs);
                    hit.HitPoint = hit.Point;
                    hits.Add(hit);
                }
            }
        }

        private void DoManualCapsuleCasts(Float3 point1, Float3 point2, float radius, Float3 direction, List<ShapeCastHit> hits, float maxDistance, LayerMask layerMask, double preciseTick)
        {
            var checkRay = new Ray((point1 + point2) * 0.5f, direction);
            float inflation = radius + Float3.Length(point2 - point1) * 0.5f;

            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayHitRay(preciseTick, checkRay, maxDistance, inflation))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                var trs = col.Transform;
                TransformCapsule(point1, point2, direction, state, trs, out var p1, out var p2, out var dir);

                if (col.CapsuleCast(p1, p2, radius, dir, out var hit, maxDistance))
                {
                    TransformHitBack(ref hit.Point, ref hit.Normal, state, trs);
                    hit.HitPoint = hit.Point;
                    hits.Add(hit);
                }
            }
        }

        private void DoManualRaycasts(Ray ray, List<RaycastHit> hits, float maxDistance, LayerMask layerMask, double preciseTick)
        {
            for (var i = 0; i < _colliders3D.Count; i++)
            {
                var col = _colliders3D[i];

                if (col.IsNotValid())
                    continue;

                if (!_bounds3D[i].MayHitRay(preciseTick, ray, maxDistance, 0f))
                    continue;

                if (!TryGetState(preciseTick, col, _histories3D[i], layerMask, out var state))
                    continue;

                var trs = col.Transform;
                TransformRay(ray, state, trs, out var transformedRay);

                if (col.Raycast(transformedRay, out var hit, maxDistance))
                {
                    TransformHitBack(ref hit.Point, ref hit.Normal, state, trs);
                    hits.Add(hit);
                }
            }
        }

        private void FilterColliders(List<ShapeCastHit> hits)
        {
            for (var i = hits.Count - 1; i >= 0; i--)
            {
                var col = hits[i].Collider;
                if (col.IsValid() && _trackedColliders.Contains(col))
                    hits.RemoveAt(i);
            }
        }

        private void CollectColliders(List<ShapeCastHit> shapeHits, List<Collider> hits)
        {
            for (var i = 0; i < shapeHits.Count; i++)
            {
                var col = shapeHits[i].Collider;
                if (col.IsValid() && !_trackedColliders.Contains(col) && !hits.Contains(col))
                    hits.Add(col);
            }
        }

        static Float3 ToHistoricalLocalPoint(Collider3DState state, Quaternion invRotation, Float3 point)
        {
            var p = invRotation * (point - state.position);
            return new Float3(p.X / state.scale.X, p.Y / state.scale.Y, p.Z / state.scale.Z);
        }

        static Float3 ToHistoricalLocalVector(Collider3DState state, Quaternion invRotation, Float3 vector)
        {
            var v = invRotation * vector;
            return new Float3(v.X / state.scale.X, v.Y / state.scale.Y, v.Z / state.scale.Z);
        }

        private static void TransformPos(Float3 origin, Collider3DState state, Transform trs, out Float3 transformedOrigin)
        {
            var local = ToHistoricalLocalPoint(state, Quaternion.Inverse(state.rotation), origin);
            transformedOrigin = trs.TransformPoint(local);
        }

        private static void TransformCapsule(Float3 point1, Float3 point2, Float3 direction, Collider3DState state, Transform trs, out Float3 p1, out Float3 p2, out Float3 dir)
        {
            var invRotation = Quaternion.Inverse(state.rotation);
            p1 = trs.TransformPoint(ToHistoricalLocalPoint(state, invRotation, point1));
            p2 = trs.TransformPoint(ToHistoricalLocalPoint(state, invRotation, point2));
            dir = trs.TransformVector(ToHistoricalLocalVector(state, invRotation, direction));
        }

        private static void TransformRay(Ray ray, Collider3DState state, Transform trs, out Ray rayCurrentWorld)
        {
            var invRotation = Quaternion.Inverse(state.rotation);
            var localOrigin = ToHistoricalLocalPoint(state, invRotation, ray.Origin);
            var localDir = ToHistoricalLocalVector(state, invRotation, ray.Direction);

            rayCurrentWorld = new Ray(trs.TransformPoint(localOrigin), trs.TransformVector(localDir));
        }

        private static void TransformHitBack(ref Float3 point, ref Float3 normal, Collider3DState state, Transform trs)
        {
            var localPoint = trs.InverseTransformPoint(point);
            var localNormal = trs.InverseTransformVector(normal);
            point = state.position + state.rotation * (localPoint * state.scale);
            normal = Float3.Normalize(state.rotation * (localNormal * state.scale));
        }
    }
}
