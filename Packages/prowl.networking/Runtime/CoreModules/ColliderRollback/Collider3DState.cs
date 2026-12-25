using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Modules
{
    public struct Collider3DState
    {
        public Float3 position;
        public Quaternion rotation;
        /// <summary>The scale and skew, applied before the rotation. See <see cref="Transform.WorldStretch"/>.</summary>
        public Float3x3 stretch;
        public bool enabled;

        public Collider3DState(Collider collider)
        {
            var trs = collider.Transform;
            position = trs.Position;
            rotation = trs.Rotation;
            stretch = trs.WorldStretch;
            enabled = collider.EnabledInHierarchy;
        }

        public Collider3DState Interpolate(Collider3DState stateB, float tickFraction)
        {
            return new Collider3DState
            {
                position = Maths.Lerp(position, stateB.position, tickFraction),
                rotation = Quaternion.Slerp(rotation, stateB.rotation, tickFraction),
                stretch = new Float3x3(
                    Maths.Lerp(stretch.C0, stateB.stretch.C0, tickFraction),
                    Maths.Lerp(stretch.C1, stateB.stretch.C1, tickFraction),
                    Maths.Lerp(stretch.C2, stateB.stretch.C2, tickFraction)),
                enabled = tickFraction < 0.5f ? enabled : stateB.enabled
            };
        }
    }
}
