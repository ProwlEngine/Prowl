using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public struct QuaternionWithParent
    {
        readonly Transform parent;
        public readonly Quaternion rotation;
        readonly bool isLocalPos;

        public QuaternionWithParent(Transform parent, bool isLocalPos, Quaternion rotation)
        {
            this.parent = parent;
            this.rotation = rotation;
            this.isLocalPos = isLocalPos;
        }

        public static QuaternionWithParent Lerp(QuaternionWithParent a, QuaternionWithParent b, float t)
        {
            if (!b.isLocalPos)
                return new QuaternionWithParent(default, default, Quaternion.Nlerp(a.rotation, b.rotation, t));

            var aWorldRot = a.parent.IsValid() ? a.parent.Rotation * a.rotation : a.rotation;
            var bWorldRot = b.parent.IsValid() ? b.parent.Rotation * b.rotation : b.rotation;

            var lerpedWorldRot = Quaternion.Nlerp(aWorldRot, bWorldRot, t);
            return new QuaternionWithParent(default, default, lerpedWorldRot);
        }

        public static QuaternionWithParent NoLerp(QuaternionWithParent a, QuaternionWithParent b, float t)
        {
            if (!b.isLocalPos)
                return new QuaternionWithParent(default, default, b.rotation);

            var bWorldRot = b.parent.IsValid() ? b.parent.Rotation * b.rotation : b.rotation;
            return new QuaternionWithParent(default, default, bWorldRot);
        }
    }
}
