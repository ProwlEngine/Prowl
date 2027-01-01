using System;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Packing
{
    public struct HalfVector4 : IPackedAuto
    {
        public Half x;
        public Half y;
        public Half z;
        public Half w;

        public static implicit operator Float4(HalfVector4 value)
        {
            return new Float4((float)value.x, (float)value.y, (float)value.z, (float)value.w);
        }

        public static implicit operator HalfVector4(Float4 value)
        {
            return new HalfVector4
            {
                x = (Half)value.X,
                y = (Half)value.Y,
                z = (Half)value.Z,
                w = (Half)value.W
            };
        }
    }
}
