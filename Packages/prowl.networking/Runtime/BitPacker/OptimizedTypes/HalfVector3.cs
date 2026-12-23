using System;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Packing
{
    public struct HalfVector3 : IEquatable<HalfVector3>, IPackedAuto
    {
        public Half x;
        public Half y;
        public Half z;

        public static implicit operator Float3(HalfVector3 value)
        {
            return new Float3((float)value.x, (float)value.y, (float)value.z);
        }

        public static implicit operator HalfVector3(Float3 value)
        {
            return new HalfVector3
            {
                x = (Half)value.X,
                y = (Half)value.Y,
                z = (Half)value.Z
            };
        }

        public bool Equals(HalfVector3 other)
        {
            return x.Equals(other.x) && y.Equals(other.y) && z.Equals(other.z);
        }

        public override bool Equals(object obj)
        {
            return obj is HalfVector3 other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(x, y, z);
        }

        public static HalfVector3 operator +(HalfVector3 a, HalfVector3 b)
        {
            return new HalfVector3
            {
                x = a.x + b.x,
                y = a.y + b.y,
                z = a.z + b.z
            };
        }

        public static HalfVector3 operator -(HalfVector3 a, HalfVector3 b)
        {
            return new HalfVector3
            {
                x = a.x - b.x,
                y = a.y - b.y,
                z = a.z - b.z
            };
        }
    }
}
