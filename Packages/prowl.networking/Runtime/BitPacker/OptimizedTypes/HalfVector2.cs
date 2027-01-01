using System;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking.Packing
{
    public struct HalfVector2 : IPackedAuto
    {
        public Half x;
        public Half y;

        public static implicit operator Float2(HalfVector2 value)
        {
            return new Float2((float)value.x, (float)value.y);
        }

        public static implicit operator HalfVector2(Float2 value)
        {
            return new HalfVector2
            {
                x = (Half)value.X,
                y = (Half)value.Y
            };
        }
    }
}
