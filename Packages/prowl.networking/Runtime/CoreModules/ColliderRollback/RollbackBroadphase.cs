using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Modules
{
    // Per-collider historical broadphase: a cached bounding sphere (radius around the transform
    // pivot, rotation-invariant, refreshed only when the stretch changes) plus a ring of time-chunked
    // AABBs of the pivot position. Queries slab-test the chunk AABB inflated by radius + cast
    // inflation using pure math — no interop, no history lookup — before any narrow-phase work.
    // A chunk with no recorded data answers conservatively (true) and lets the history sample decide.
    internal static class RollbackBroadphase
    {
        public const uint ChunkTicks = 8;

        public static bool Slab(float origin, float dir, float min, float max, ref float tMin, ref float tMax)
        {
            if (dir > -1e-8f && dir < 1e-8f)
                return origin >= min && origin <= max;

            float inv = 1f / dir;
            float t0 = (min - origin) * inv;
            float t1 = (max - origin) * inv;

            if (t0 > t1)
                (t0, t1) = (t1, t0);

            if (t0 > tMin) tMin = t0;
            if (t1 < tMax) tMax = t1;
            return tMin <= tMax;
        }
    }

    internal sealed class TrackedBounds3D
    {
        float _radius;
        bool _hasRadius;
        Float3x3 _lastStretch;

        readonly uint[] _chunkKeys;
        readonly Float3[] _chunkMin;
        readonly Float3[] _chunkMax;

        public TrackedBounds3D(int maxEntries)
        {
            int ringLength = Maths.Max(2, maxEntries / (int)RollbackBroadphase.ChunkTicks + 2);
            _chunkKeys = new uint[ringLength];
            _chunkMin = new Float3[ringLength];
            _chunkMax = new Float3[ringLength];

            for (var i = 0; i < ringLength; i++)
                _chunkKeys[i] = uint.MaxValue;
        }

        public void Record(uint tick, Collider col, in Collider3DState state)
        {
            if (state.enabled && (!_hasRadius || _lastStretch != state.stretch))
            {
                _radius = col.BoundingRadius(state.stretch);
                _lastStretch = state.stretch;
                _hasRadius = true;
            }

            uint chunk = tick / RollbackBroadphase.ChunkTicks;
            int slot = (int)(chunk % (uint)_chunkKeys.Length);

            if (_chunkKeys[slot] != chunk)
            {
                _chunkKeys[slot] = chunk;
                _chunkMin[slot] = state.position;
                _chunkMax[slot] = state.position;
            }
            else
            {
                _chunkMin[slot] = Maths.Min(_chunkMin[slot], state.position);
                _chunkMax[slot] = Maths.Max(_chunkMax[slot], state.position);
            }
        }

        bool TryGetChunk(uint chunk, out Float3 min, out Float3 max)
        {
            int slot = (int)(chunk % (uint)_chunkKeys.Length);
            if (_chunkKeys[slot] != chunk)
            {
                min = default;
                max = default;
                return false;
            }

            min = _chunkMin[slot];
            max = _chunkMax[slot];
            return true;
        }

        public bool MayHitRay(double preciseTick, Ray ray, float maxDistance, float inflation)
        {
            if (!_hasRadius)
                return true;

            float r = _radius + inflation;
            uint tick = (uint)preciseTick;
            uint chunkA = tick / RollbackBroadphase.ChunkTicks;
            uint chunkB = (tick + 1) / RollbackBroadphase.ChunkTicks;
            bool anyValid = false;

            if (TryGetChunk(chunkA, out var min, out var max))
            {
                anyValid = true;
                if (RayAabb(ray, maxDistance, min, max, r))
                    return true;
            }

            if (chunkB != chunkA && TryGetChunk(chunkB, out min, out max))
            {
                anyValid = true;
                if (RayAabb(ray, maxDistance, min, max, r))
                    return true;
            }

            return !anyValid;
        }

        public bool MayOverlap(double preciseTick, Float3 origin, float inflation)
        {
            if (!_hasRadius)
                return true;

            float r = _radius + inflation;
            uint tick = (uint)preciseTick;
            uint chunkA = tick / RollbackBroadphase.ChunkTicks;
            uint chunkB = (tick + 1) / RollbackBroadphase.ChunkTicks;
            bool anyValid = false;

            if (TryGetChunk(chunkA, out var min, out var max))
            {
                anyValid = true;
                if (PointAabb(origin, min, max, r))
                    return true;
            }

            if (chunkB != chunkA && TryGetChunk(chunkB, out min, out max))
            {
                anyValid = true;
                if (PointAabb(origin, min, max, r))
                    return true;
            }

            return !anyValid;
        }

        static bool RayAabb(Ray ray, float maxDistance, Float3 min, Float3 max, float r)
        {
            var o = ray.Origin;
            var d = ray.Direction;

            float tMin = 0f, tMax = maxDistance;

            return RollbackBroadphase.Slab(o.X, d.X, min.X - r, max.X + r, ref tMin, ref tMax) &&
                   RollbackBroadphase.Slab(o.Y, d.Y, min.Y - r, max.Y + r, ref tMin, ref tMax) &&
                   RollbackBroadphase.Slab(o.Z, d.Z, min.Z - r, max.Z + r, ref tMin, ref tMax);
        }

        static bool PointAabb(Float3 point, Float3 min, Float3 max, float r)
        {
            float dx = Maths.Max(Maths.Max(min.X - point.X, point.X - max.X), 0f);
            float dy = Maths.Max(Maths.Max(min.Y - point.Y, point.Y - max.Y), 0f);
            float dz = Maths.Max(Maths.Max(min.Z - point.Z, point.Z - max.Z), 0f);
            return dx * dx + dy * dy + dz * dz <= r * r;
        }
    }

}
