using System;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    public struct RigidbodyCorrectionContext
    {
        public Rigidbody3D rigidbody;
        public Float3 previousPosition;
        public Quaternion previousRotation;
        public Float3 targetPosition;
        public Quaternion targetRotation;
        public Float3 targetLinearVelocity;
        public Float3 targetAngularVelocity;
        public float positionError;
        public float rotationError;
        public float drag;
        public float positionStrength;
        public float correctionRange;
        public float rotationStrength;
        public float hardSnapDistance;
        public float hardSnapAngle;
        public float acceptableRotationError;
        /// <summary>
        /// Resolved rotation mode for this receiver. When true the target rotation should be
        /// followed with MoveRotation instead of torque, because the controller authors the
        /// rotation rather than simulating it.
        /// </summary>
        public bool useKinematicRotation;
    }

    public abstract class NetworkRigidbodySettings : Asset
    {
        public abstract NetworkRigidbodySettingsInstance Create(NetworkRigidbody networkRigidbody);

        protected static Quaternion NormalizeQuaternion(Quaternion q) => NetworkRigidbodyMath.NormalizeQuaternion(q);

        protected static Float3 GetLinearVelocity(Rigidbody3D rb)
        {
            return NetworkRigidbodyPhysics.GetLinearVelocity(rb);
        }

        protected static void SetLinearVelocity(Rigidbody3D rb, Float3 value)
        {
            NetworkRigidbodyPhysics.SetLinearVelocity(rb, value);
        }

        protected static void SetAngularVelocity(Rigidbody3D rb, Float3 value)
        {
            NetworkRigidbodyPhysics.SetAngularVelocity(rb, value);
        }

        protected static void AddForce(Rigidbody3D rb, Float3 force, ForceMode mode = ForceMode.Force)
        {
            NetworkRigidbodyPhysics.AddForce(rb, force, mode);
        }

        protected static void AddTorque(Rigidbody3D rb, Float3 torque, ForceMode mode = ForceMode.Force)
        {
            NetworkRigidbodyPhysics.AddTorque(rb, torque, mode);
        }

        protected static bool CanApplyDynamicMotion(Rigidbody3D rb)
        {
            return NetworkRigidbodyPhysics.CanApplyDynamicMotion(rb);
        }

        protected static float GetDrag(Rigidbody3D rb)
        {
            return rb.LinearDamping;
        }

    }

    public abstract class NetworkRigidbodySettings<T> : NetworkRigidbodySettings
        where T : NetworkRigidbodySettingsInstance
    {
        public sealed override NetworkRigidbodySettingsInstance Create(NetworkRigidbody networkRigidbody)
            => CreateTyped(networkRigidbody);

        protected abstract T CreateTyped(NetworkRigidbody networkRigidbody);
    }
}
