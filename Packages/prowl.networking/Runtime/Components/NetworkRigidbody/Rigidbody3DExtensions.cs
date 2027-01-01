using Jitter2.Dynamics;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    internal static class Rigidbody3DExtensions
    {
        extension(Rigidbody3D rb)
        {
            public bool IsKinematic
            {
                get => rb.MotionType == MotionType.Kinematic;
                set => rb.MotionType = value ? MotionType.Kinematic : MotionType.Dynamic;
            }

            public bool UseGravity
            {
                get => rb.AffectedByGravity;
                set => rb.AffectedByGravity = value;
            }

            public bool FreezeRotation => (rb.Constraints & RigidbodyConstraints.FreezeRotation) == RigidbodyConstraints.FreezeRotation;

            public Float3 WorldCenterOfMass => rb.CenterOfMass;

            public Quaternion InertiaTensorRotation => Quaternion.Identity;

            public bool IsSleeping() => !rb.IsActive;

            public void Sleep() => rb.SetActive(false);

            public void WakeUp() => rb.SetActive(true);

            public Float3 GetAccumulatedForce()
            {
                var native = rb.Native;
                return native == null ? Float3.Zero : new Float3(native.Force.X, native.Force.Y, native.Force.Z);
            }

            public Float3 GetAccumulatedTorque() => rb.Torque;
        }
    }
}
