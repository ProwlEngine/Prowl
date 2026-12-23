using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public readonly struct Vector3WithParent
    {
        readonly Transform parent;
        readonly bool isLocalPos;
        readonly bool isAbsolute;
        readonly INetworkTransformPositionTransform posTransform;
        readonly NetworkTransform self;

        readonly Double3 value;
        public readonly Float3 position;

        /// <summary>World or parent-local-frame sample.</summary>
        public Vector3WithParent(Transform parent, bool isLocalPos, Float3 position)
        {
            this.parent = parent;
            this.isLocalPos = isLocalPos;
            this.isAbsolute = false;
            this.posTransform = null;
            this.self = null;
            this.value = new Double3(position.X, position.Y, position.Z);
            this.position = position;
        }

        /// <summary>Absolute peer-agnostic sample (origin-invariant).</summary>
        public Vector3WithParent(NetworkTransform self, INetworkTransformPositionTransform posTransform, Double3 absolutePosition)
        {
            this.parent = null;
            this.isLocalPos = false;
            this.isAbsolute = true;
            this.posTransform = posTransform;
            this.self = self;
            this.value = absolutePosition;
            this.position = posTransform.ToLocal(self, absolutePosition);
        }

        internal bool TryGetAbsolute(out Double3 absolutePosition)
        {
            absolutePosition = value;
            return isAbsolute;
        }

        Float3 ResolveWorld()
        {
            if (isAbsolute)
                return posTransform.ToLocal(self, value);

            var p = new Float3((float)value.X, (float)value.Y, (float)value.Z);
            if (isLocalPos)
                return parent.IsValid() ? parent.TransformPoint(p) : p;
            return p;
        }

        public static Vector3WithParent Lerp(Vector3WithParent a, Vector3WithParent b, float t)
        {
            if (b.isAbsolute)
            {
                // a.value is only comparable when a is also absolute; a mixed pair snaps to b.
                var lerpedAbs = a.isAbsolute ? Maths.Lerp(a.value, b.value, t) : b.value;
                return new Vector3WithParent(b.self, b.posTransform, lerpedAbs);
            }

            var aWorldPos = a.ResolveWorld();
            var bWorldPos = b.ResolveWorld();
            return new Vector3WithParent(default, false, Maths.Lerp(aWorldPos, bWorldPos, t));
        }

        public static Vector3WithParent NoLerp(Vector3WithParent a, Vector3WithParent b, float t)
        {
            if (b.isAbsolute)
                return b;

            return new Vector3WithParent(default, false, b.ResolveWorld());
        }
    }
}
