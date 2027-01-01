using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public abstract class NetworkRigidbodySettingsInstance : IRigidbodyCorrectionInstance
    {
        internal static RigidbodyCorrectionContext ToContext(in RigidbodyCorrectionData data)
        {
            return new RigidbodyCorrectionContext
            {
                rigidbody = data.body as Rigidbody3D,
                previousPosition = data.previousPosition,
                previousRotation = data.previousRotation,
                targetPosition = data.targetPosition,
                targetRotation = data.targetRotation,
                targetLinearVelocity = data.targetLinearVelocity,
                targetAngularVelocity = data.targetAngularVelocity,
                positionError = data.positionError,
                rotationError = data.rotationError,
                drag = data.drag,
                positionStrength = data.positionStrength,
                correctionRange = data.correctionRange,
                rotationStrength = data.rotationStrength,
                hardSnapDistance = data.hardSnapDistance,
                hardSnapAngle = data.hardSnapAngle,
                acceptableRotationError = data.acceptableRotationError,
                useKinematicRotation = data.useKinematicRotation
            };
        }

        bool IRigidbodyCorrectionInstance.ShouldTeleport(in RigidbodyCorrectionData data) => ShouldTeleport(ToContext(in data));
        bool IRigidbodyCorrectionInstance.ShouldSnapRotation(in RigidbodyCorrectionData data) => ShouldSnapRotation(ToContext(in data));
        bool IRigidbodyCorrectionInstance.ShouldCorrectRotation(in RigidbodyCorrectionData data) => ShouldCorrectRotation(ToContext(in data));
        void IRigidbodyCorrectionInstance.ApplyHardCorrection(in RigidbodyCorrectionData data) => ApplyHardCorrection(ToContext(in data));
        void IRigidbodyCorrectionInstance.ApplyPositionCorrection(in RigidbodyCorrectionData data) => ApplyPositionCorrection(ToContext(in data));
        void IRigidbodyCorrectionInstance.ApplyRotationCorrection(in RigidbodyCorrectionData data) => ApplyRotationCorrection(ToContext(in data));
        void IRigidbodyCorrectionInstance.OnReset(in RigidbodyCorrectionData data) => OnReset(ToContext(in data));
        void IRigidbodyCorrectionInstance.OnDespawned() => OnDespawned();

        public virtual bool ShouldTeleport(in RigidbodyCorrectionContext ctx)
        {
            return ctx.positionError >= ctx.hardSnapDistance;
        }

        public virtual bool ShouldSnapRotation(in RigidbodyCorrectionContext ctx)
        {
            return !ctx.useKinematicRotation
                && ctx.hardSnapAngle >= 0
                && ctx.acceptableRotationError >= 0
                && ctx.rotationError > ctx.hardSnapAngle;
        }

        public virtual bool ShouldCorrectRotation(in RigidbodyCorrectionContext ctx)
        {
            return ctx.useKinematicRotation
                || (ctx.acceptableRotationError >= 0
                    && ctx.rotationError > ctx.acceptableRotationError);
        }

        public virtual void ApplyHardCorrection(in RigidbodyCorrectionContext ctx)
        {
            var rb = ctx.rigidbody;
            // A hard correction is a jump, not a move. MovePosition on a kinematic body is a swept move:
            // it crosses the whole gap in one physics step and shoves every dynamic body on the way at the
            // speed that implies. Setting the pose places it without touching anything in between.
            if (rb.IsKinematic)
            {
                rb.MovePosition(ctx.targetPosition);
                rb.MoveRotation(NormalizeQuaternion(ctx.targetRotation));
            }
            else
            {
                rb.MovePosition(ctx.targetPosition);
                rb.MoveRotation(NormalizeQuaternion(ctx.targetRotation));
            }
            SetLinearVelocity(rb, ctx.targetLinearVelocity);
            SetAngularVelocity(rb, ctx.targetAngularVelocity);
        }

        public virtual void ApplyPositionCorrection(in RigidbodyCorrectionContext ctx)
        {
            NetworkRigidbodyPhysics.ApplyPositionSpring(
                ctx.rigidbody,
                ctx.targetPosition,
                ctx.targetLinearVelocity,
                ctx.positionError,
                ctx.positionStrength,
                ctx.correctionRange,
                ctx.drag);
        }

        public virtual void ApplyRotationCorrection(in RigidbodyCorrectionContext ctx)
        {
            NetworkRigidbodyPhysics.ApplyRotationSpring(
                ctx.rigidbody,
                NormalizeQuaternion(ctx.targetRotation),
                ctx.targetAngularVelocity,
                ctx.rotationStrength,
                ctx.useKinematicRotation);
        }

        public virtual void OnReset(in RigidbodyCorrectionContext ctx) { }

        public virtual void OnDespawned() { }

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

        /// <summary>
        /// Converts a desired world-space angular acceleration into the torque that produces it,
        /// using the rigidbody's inertia tensor. Passing an angular acceleration straight to
        /// <see cref="AddTorque"/> scales it by the inverse inertia and will oscillate.
        /// </summary>
        protected static Float3 AngularAccelerationToTorque(Rigidbody3D rb, Float3 angularAcceleration)
        {
            return NetworkRigidbodyPhysics.AngularAccelerationToTorque(rb, angularAcceleration);
        }

        /// <summary>
        /// Clamps a critically-damped spring frequency to what the current fixed timestep can
        /// integrate without oscillating. Values above the limit diverge instead of converging.
        /// </summary>
        protected static float StableSpringFrequency(float frequency)
        {
            return NetworkRigidbodyPhysics.StableSpringFrequency(frequency);
        }

        /// <summary>
        /// Applies the built-in inertia-correct rotation spring. Follows the target rotation with
        /// <see cref="Rigidbody3D.MoveRotation"/> instead when <paramref name="kinematic"/> is set or
        /// the body has all rotation axes frozen, since torque cannot move a constrained axis.
        /// </summary>
        protected static void ApplyRotationSpring(Rigidbody3D rb, Quaternion targetRotation, Float3 targetAngularVelocity, float rotationStrength, bool kinematic = false)
        {
            NetworkRigidbodyPhysics.ApplyRotationSpring(rb, targetRotation, targetAngularVelocity, rotationStrength, kinematic);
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

    internal static class NetworkRigidbodyPhysics
    {
        internal static bool CanApplyDynamicMotion(Rigidbody3D rb)
        {
            return rb.IsValid() && !rb.IsKinematic;
        }

        internal static Float3 GetLinearVelocity(Rigidbody3D rb)
        {
            return rb.LinearVelocity;
        }

        internal static void SetLinearVelocity(Rigidbody3D rb, Float3 value)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            rb.LinearVelocity = value;
        }

        internal static void SetAngularVelocity(Rigidbody3D rb, Float3 value)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            rb.AngularVelocity = value;
        }

        internal static void AddForce(Rigidbody3D rb, Float3 force, ForceMode mode = ForceMode.Force)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            rb.AddForce(force, mode);
        }

        internal static void AddForceAtPosition(Rigidbody3D rb, Float3 force, Float3 position, ForceMode mode = ForceMode.Force)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            rb.AddForceAtPosition(force, position, mode);
        }

        internal static void AddTorque(Rigidbody3D rb, Float3 torque, ForceMode mode = ForceMode.Force)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            rb.AddTorque(torque, mode);
        }

        internal static Float3 AngularAccelerationToTorque(Rigidbody3D rb, Float3 angularAcceleration)
        {
            var basis = rb.Rotation * rb.InertiaTensorRotation;
            var local = Quaternion.Inverse(basis) * angularAcceleration;
            var tensor = rb.InertiaTensor;
            return basis * new Float3(local.X * tensor.X, local.Y * tensor.Y, local.Z * tensor.Z);
        }

        internal static float StableSpringFrequency(float frequency) => NetworkRigidbodyMath.StableSpringFrequency(frequency);

        internal static void ApplyPositionSpring(
            Rigidbody3D rb,
            Float3 targetPosition,
            Float3 targetLinearVelocity,
            float positionError,
            float positionStrength,
            float correctionRange,
            float drag)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            var w = StableSpringFrequency(positionStrength);
            var range = Maths.Max(correctionRange, 0.01f);
            var ratio = Maths.Saturate(positionError / range);
            var velocity = GetLinearVelocity(rb);

            if (Float3.LengthSquared(velocity) < NetworkRigidbodyMath.STATIC_BREAKAWAY_BODY_SPEED_SQR
                && Float3.LengthSquared(targetLinearVelocity) > NetworkRigidbodyMath.STATIC_BREAKAWAY_TARGET_SPEED_SQR)
            {
                SetLinearVelocity(rb, targetLinearVelocity);
                velocity = targetLinearVelocity;
            }

            var displacement = Float3.ClampLength(targetPosition - rb.Position, NetworkRigidbodyMath.MaxSpringDisplacement(range));
            var positionalPull = displacement * (w * w * ratio);
            var velocityDamping = (targetLinearVelocity - velocity) * (2f * w);
            var dragCompensation = velocity * drag;

            rb.AddForce((positionalPull + velocityDamping + dragCompensation) * rb.Mass, ForceMode.Force);
        }

        internal static void ApplyRotationSpring(
            Rigidbody3D rb,
            Quaternion targetRotation,
            Float3 targetAngularVelocity,
            float rotationStrength,
            bool kinematic = false)
        {
            if (!CanApplyDynamicMotion(rb))
                return;

            if (kinematic || rb.FreezeRotation)
            {
                rb.MoveRotation(targetRotation);
                rb.AngularVelocity = Float3.Zero;
                return;
            }

            var rotationError = targetRotation * Quaternion.Inverse(rb.Rotation);
            Quaternion.ToAxisAngle(rotationError, out var axis, out var angle);

            if (float.IsNaN(axis.X) || Float3.LengthSquared(axis) < 0.001f)
                return;

            var w = StableSpringFrequency(rotationStrength);
            var angularError = axis * angle;
            var angularVelocityError = targetAngularVelocity - rb.AngularVelocity;
            var acceleration = angularError * (w * w) + angularVelocityError * (2f * w);

            var maxAcceleration = w * w * Maths.PI;
            var magnitude = Float3.Length(acceleration);
            if (magnitude > maxAcceleration)
                acceleration *= maxAcceleration / magnitude;

            rb.AddTorque(AngularAccelerationToTorque(rb, acceleration), ForceMode.Force);
        }
    }
}
