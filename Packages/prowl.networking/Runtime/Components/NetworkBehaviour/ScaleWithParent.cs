using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public struct ScaleWithParent
    {
        readonly Transform parent;
        public readonly Float3 scale;

        public ScaleWithParent(Transform parent, Float3 scale)
        {
            this.parent = parent;
            this.scale = scale;
        }

        public static ScaleWithParent Lerp(ScaleWithParent a, ScaleWithParent b, float t)
        {
            var aWorldScale = a.parent.IsValid() ? a.scale * a.parent.LossyScale : a.scale;
            var bWorldScale = b.parent.IsValid() ? b.scale * b.parent.LossyScale : b.scale;

            return new ScaleWithParent(null, Maths.Lerp(aWorldScale, bWorldScale, t));
        }

        public static ScaleWithParent NoLerp(ScaleWithParent a, ScaleWithParent b, float t)
        {
            var worldScale = b.parent.IsValid() ? b.scale * b.parent.LossyScale : b.scale;
            return new ScaleWithParent(default, worldScale);
        }
    }
}
