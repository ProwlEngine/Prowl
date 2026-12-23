using Prowl.Networking.Packing;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    public abstract partial class NetworkRigidbodyBase
    {
        internal AppliedForce EncodeForceAtPosition(Float3 force, Float3 worldPosition, NetworkForceMode mode)
        {
            var data = new AppliedForce { force = force, mode = mode };
            if (_positionTransform != null)
                data.absolutePosition = _positionTransform.ToAbsolute(this, worldPosition);
            else
                data.position = (CompressedVector3)worldPosition;
            return data;
        }

        internal bool TryResolveForcePosition(in AppliedForce force, out Float3 worldPosition)
        {
            worldPosition = default;
            if (force.absolutePosition.HasValue)
            {
                // Resolve on receipt: the origin can change while the request is in flight.
                if (_positionTransform == null || !IsFinite(force.absolutePosition.Value))
                    return false;
                worldPosition = _positionTransform.ToLocal(this, force.absolutePosition.Value);
            }
            else if (force.position.HasValue)
            {
                // A world-space point must never be decoded as absolute.
                worldPosition = force.position.Value;
            }
            else
            {
                return false;
            }

            return IsFinite(worldPosition);
        }
    }
}
