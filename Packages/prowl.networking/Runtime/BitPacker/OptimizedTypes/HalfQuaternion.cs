using System;
using Prowl.Networking.Packing;
using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public struct HalfQuaternion : IEquatable<HalfQuaternion>, IPackedAuto
    {
        public Half x;
        public Half y;
        public Half z;
        public Half w;

        public HalfQuaternion(Half x, Half y, Half z, Half w)
        {
            this.x = x;
            this.y = y;
            this.z = z;
            this.w = w;
        }

        public HalfQuaternion(Quaternion quaternion)
        {
            x = (Half)quaternion.X;
            y = (Half)quaternion.Y;
            z = (Half)quaternion.Z;
            w = (Half)quaternion.W;
        }

        public Quaternion ToQuaternion()
        {
            return new Quaternion((float)x, (float)y, (float)z, (float)w);
        }

        public bool Equals(HalfQuaternion other)
        {
            return x.Equals(other.x) && y.Equals(other.y) && z.Equals(other.z) && w.Equals(other.w);
        }

        public void Normalize()
        {
            Quaternion quaternion = this;
            quaternion = Quaternion.Normalize(quaternion);

            x = (Half)quaternion.X;
            y = (Half)quaternion.Y;
            z = (Half)quaternion.Z;
            w = (Half)quaternion.W;
        }

        public static implicit operator Quaternion(HalfQuaternion value)
        {
            return value.ToQuaternion();
        }

        public static implicit operator HalfQuaternion(Quaternion value)
        {
            return new HalfQuaternion(value);
        }
    }
}
