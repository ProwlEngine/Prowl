using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Modules
{
    public struct Collider3DState
    {
        public Float3 position;
        public Quaternion rotation;
        public Float3 scale;
        public bool enabled;

        public Collider3DState(Collider collider)
        {
            var trs = collider.Transform;
            position = trs.Position;
            rotation = trs.Rotation;
            scale = trs.LossyScale;
            enabled = collider.EnabledInHierarchy;
        }

        public Collider3DState Interpolate(Collider3DState stateB, float tickFraction)
        {
            return new Collider3DState
            {
                position = Maths.Lerp(position, stateB.position, tickFraction),
                rotation = Quaternion.Slerp(rotation, stateB.rotation, tickFraction),
                scale = Maths.Lerp(scale, stateB.scale, tickFraction),
                enabled = tickFraction < 0.5f ? enabled : stateB.enabled
            };
        }
    }
}
