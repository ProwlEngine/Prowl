using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    /// <summary>
    /// Frame conversions shared by NetworkRigidbody and its regression tests. A velocity paired
    /// with a parent-local position is always the derivative of that local position.
    /// </summary>
    internal static class NetworkRigidbodyFrameMath
    {
        internal static Float3 ToParentLinearVelocity(
            Float3 worldVelocity,
            Float3 parentPointVelocity,
            Quaternion parentRotation,
            Float3 parentScale)
        {
            var relativeWorldVelocity = worldVelocity - parentPointVelocity;
            return InverseScale(Quaternion.Inverse(parentRotation) * relativeWorldVelocity, parentScale);
        }

        internal static Float3 ToWorldLinearVelocity(
            Float3 parentLocalVelocity,
            Float3 parentPointVelocity,
            Quaternion parentRotation,
            Float3 parentScale)
        {
            return parentPointVelocity + parentRotation * (parentScale * parentLocalVelocity);
        }

        internal static Float3 ToParentAngularVelocity(
            Float3 worldAngularVelocity,
            Float3 parentAngularVelocity,
            Quaternion parentRotation)
        {
            return Quaternion.Inverse(parentRotation) * (worldAngularVelocity - parentAngularVelocity);
        }

        internal static Float3 ToWorldAngularVelocity(
            Float3 parentLocalAngularVelocity,
            Float3 parentWorldAngularVelocity,
            Quaternion parentRotation)
        {
            return parentWorldAngularVelocity + parentRotation * parentLocalAngularVelocity;
        }

        internal static Float3 GetPointVelocity(
            Float3 linearVelocity,
            Float3 angularVelocity,
            Float3 worldCenterOfMass,
            Float3 worldPoint)
        {
            return linearVelocity + Float3.Cross(angularVelocity, worldPoint - worldCenterOfMass);
        }

        internal static Float3 InverseScale(Float3 value, Float3 scale)
        {
            return new Float3(
                scale.X != 0f ? value.X / scale.X : value.X,
                scale.Y != 0f ? value.Y / scale.Y : value.Y,
                scale.Z != 0f ? value.Z / scale.Z : value.Z);
        }
    }

    internal static class NetworkRigidbodyMath
    {
        internal const float STATIC_BREAKAWAY_BODY_SPEED_SQR = 0.0004f;
        internal const float STATIC_BREAKAWAY_TARGET_SPEED_SQR = 0.01f;
        internal const float MAX_SPRING_DISPLACEMENT = 10f;

        internal static float MaxSpringDisplacement(float correctionRange) => Maths.Max(correctionRange, MAX_SPRING_DISPLACEMENT);

        internal static Quaternion NormalizeQuaternion(Quaternion q)
        {
            float dot = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (dot < 0.0001f)
                return Quaternion.Identity;
            float inv = 1f / Maths.Sqrt(dot);
            return new Quaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
        }

        internal static float StableSpringFrequency(float frequency)
        {
            if (frequency <= 0f)
                return 0f;

            var delta = Time.FixedDeltaTime;
            if (delta <= 0f)
                return frequency;

            return Maths.Min(frequency, 0.5f / delta);
        }

    }
}
