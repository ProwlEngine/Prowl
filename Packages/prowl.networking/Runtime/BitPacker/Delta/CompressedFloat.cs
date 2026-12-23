using System;
using System.Globalization;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Packing
{
    [Serializable]
    public struct CompressedFloat : IEquatable<CompressedFloat>
    {
        public const float PRECISION = 0.001f;

        public int rounded { get; }

        public float value => rounded * PRECISION;

        public CompressedFloat(float value)
        {
            this.rounded = Maths.RoundToInt(value / PRECISION);
        }

        public CompressedFloat(int value)
        {
            this.rounded = value;
        }

        public override string ToString()
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        public static implicit operator CompressedFloat(float value) => new CompressedFloat(value);
        public static implicit operator float(CompressedFloat angle) => angle.value;

        public static implicit operator CompressedFloat(int value) => new CompressedFloat(value);

        public static implicit operator CompressedFloat(PackedInt value) => new CompressedFloat(value.value * PRECISION);
        public static implicit operator PackedInt(CompressedFloat angle) => new PackedInt(Maths.RoundToInt(angle.value / PRECISION));

        public PackedInt ToPackedInt()
        {
            return Maths.RoundToInt(value / PRECISION);
        }

        public bool Equals(CompressedFloat other)
        {
            return rounded == other.rounded;
        }

        public override bool Equals(object obj)
        {
            return obj is CompressedFloat other && Equals(other);
        }

        public override int GetHashCode()
        {
            return value.GetHashCode();
        }
    }
}
