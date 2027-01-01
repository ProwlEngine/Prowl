using Prowl.Networking.Packing;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    /// <summary>
    /// Default adaptive sync strategy. Straight motion is detected first and handled by
    /// the linear fallback paths; anything else is reconstructed along locally fitted
    /// circular arcs, covering motion with roughly constant curvature over one send
    /// interval: orbits, turns, arches, projectile arcs and spline-like paths. Rotation
    /// is continued at constant angular rate whenever the segment meaningfully rotates.
    /// </summary>
    public class NetworkTransformDefaultStrategy : NetworkTransformSyncStrategy
    {
        private const float LINEAR_NOISE_FLOOR = 4f * CompressedFloat.PRECISION;
        private const float LINEAR_REL_FRACTION = 1f / 64f;
        private const float ROTATION_SHAPE_MAX_DOT = 0.99999f;
        private const float ARC_EXTRAP_MAX_DEGREES = 120f;

        private Float3 _fitPrev;
        private Float3 _fitFrom;
        private Float3 _fitTo;
        private Float3 _fitCenter;
        private bool _fitValid;
        private bool _hasFit;

        protected override bool TryReconstruct(in NetworkTransformSample prev, in NetworkTransformSample from,
            in NetworkTransformSample to, float t, ref NetworkTransformSample result)
        {
            bool shaped = false;

            if (Maths.Abs(Quaternion.Dot(from.rotation, to.rotation)) < ROTATION_SHAPE_MAX_DOT)
            {
                result.rotation = Quaternion.Slerp(from.rotation, to.rotation, t);
                shaped = true;
            }

            var pPrev = prev.position;
            var pFrom = from.position;
            var pTo = to.position;

            if (!_hasFit || _fitPrev != pPrev || _fitFrom != pFrom || _fitTo != pTo)
            {
                _fitValid = !IsNearlyLinear(pPrev, pFrom, pTo) && TryFitCircle(pPrev, pFrom, pTo, out _fitCenter);
                _fitPrev = pPrev;
                _fitFrom = pFrom;
                _fitTo = pTo;
                _hasFit = true;
            }

            if (_fitValid)
            {
                result.position = ArcPoint(_fitCenter, pFrom, pTo, t);
                shaped = true;
            }

            return shaped;
        }

        private static bool IsNearlyLinear(Float3 a, Float3 b, Float3 c)
        {
            var ab = b - a;
            var ac = c - a;
            float acSq = Float3.LengthSquared(ac);

            if (acSq < LINEAR_NOISE_FLOOR * LINEAR_NOISE_FLOOR)
                return true;

            float hSq = Float3.LengthSquared(Float3.Cross(ab, ac)) / acSq;
            float relThresh = acSq * (LINEAR_REL_FRACTION * LINEAR_REL_FRACTION);
            float thresh = Maths.Max(LINEAR_NOISE_FLOOR * LINEAR_NOISE_FLOOR, relThresh);

            return hSq < thresh;
        }

        private static bool TryFitCircle(Float3 a, Float3 b, Float3 c, out Float3 center)
        {
            var ab = b - a;
            var ac = c - a;
            var cross = Float3.Cross(ab, ac);
            float d = 2f * Float3.LengthSquared(cross);

            if (d < 1e-8f)
            {
                center = default;
                return false;
            }

            var toCenter = (Float3.Cross(cross, ab) * Float3.LengthSquared(ac) +
                            Float3.Cross(ac, cross) * Float3.LengthSquared(ab)) / d;
            center = a + toCenter;
            return true;
        }

        private static Float3 ArcPoint(Float3 center, Float3 from, Float3 to, float t)
        {
            var va = from - center;
            var vb = to - center;
            var axis = Float3.Cross(va, vb);

            if (Float3.LengthSquared(axis) < 1e-10f)
                return Maths.LerpUnclamped(from, to, t);

            axis = Float3.Normalize(axis);
            float angle = Maths.Rad2Deg * Float3.SignedAngleBetween(va, vb, axis);
            float absAngle = Maths.Abs(angle);

            if (t > 1f && absAngle > 1e-5f)
            {
                float tCap = 1f + ARC_EXTRAP_MAX_DEGREES / absAngle;
                if (t > tCap)
                {
                    float radiusCap = Maths.Lerp(Float3.Length(va), Float3.Length(vb), tCap);
                    var dirCap = Quaternion.AngleAxis((angle * tCap) * Maths.Deg2Rad, axis) * Float3.Normalize(va);
                    var capPoint = center + dirCap * radiusCap;
                    var tangent = Float3.Cross(axis, dirCap) * (angle * Maths.Deg2Rad * radiusCap);
                    return capPoint + tangent * (t - tCap);
                }
            }

            var dir = Quaternion.AngleAxis((angle * t) * Maths.Deg2Rad, axis) * Float3.Normalize(va);
            float radius = Maths.Lerp(Float3.Length(va), Float3.Length(vb), t);
            return center + dir * radius;
        }
    }
}
