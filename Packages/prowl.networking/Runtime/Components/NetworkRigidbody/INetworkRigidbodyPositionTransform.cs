using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    /// <summary>
    /// Pluggable origin converter for <see cref="NetworkRigidbodyBase"/> (NetworkRigidbody and NetworkRigidbody2D).
    ///
    /// In an origin-shifted world each peer runs with a different local
    /// origin, so a raw <see cref="Float3"/> position is meaningless on another
    /// peer and loses precision long before a large world reaches the floor of
    /// double precision. This converter is invoked only at the wire boundary:
    /// outgoing positions are mapped into a shared, peer-agnostic absolute frame
    /// (a <see cref="Double3"/>) and incoming absolute positions are mapped back
    /// into this peer's world space.
    ///
    /// The absolute <see cref="Double3"/> is what travels on the wire and what
    /// the interpolation buffer stores, so a local origin shift needs no extra
    /// bookkeeping — the next <see cref="ToLocal"/> simply reflects the new
    /// offset and every buffered snapshot stays correct.
    ///
    /// Resolution order on spawn (first non-null wins):
    /// 1. Runtime override set via <see cref="NetworkRigidbodyBase.SetPositionTransform"/>.
    /// 2. Sibling component implementing this interface on the same GameObject.
    /// 3. Static fallback at <see cref="NetworkRigidbodyBase.defaultPositionTransform"/>.
    ///
    /// When none is installed, positions travel on the wire as the
    /// quantized <c>CompressedVector3</c> in this peer's own world space
    /// Only translation is converted;
    /// rotation and velocity are origin-invariant.
    /// </summary>
    public interface INetworkRigidbodyPositionTransform
    {
        /// <summary>
        /// Sender side. Convert <paramref name="localWorldPos"/> (a position in this
        /// peer's world space) into the shared peer-agnostic absolute frame
        /// that travels on the wire — e.g. add this peer's origin offset.
        /// </summary>
        Double3 ToAbsolute(NetworkRigidbodyBase self, Float3 localWorldPos);

        /// <summary>
        /// Receiver side. Convert <paramref name="absolutePosition"/> (a position in
        /// the shared peer-agnostic absolute frame) back into this peer's world
        /// space — e.g. subtract this peer's origin offset. Must be the inverse of
        /// <see cref="ToAbsolute"/> for the current origin.
        /// </summary>
        Float3 ToLocal(NetworkRigidbodyBase self, Double3 absolutePosition);
    }
}
