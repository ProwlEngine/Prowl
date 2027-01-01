using System.Globalization;
using System;
using System.Runtime.InteropServices;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;

using Prowl.Runtime;
namespace Prowl.Networking
{
    [Serializable]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct PlayerID : IPackedAuto, IEquatable<PlayerID>
    {
        [UsedByIL]
        public static PlayerID? GetDefaultNullable() => null;

        [UsedByIL]
        public static PlayerID? GetNullable(PlayerID player) => player;

        private PackedULong _id { get; }

        public bool isBot { get; }

        public PackedULong id => _id;

        public static readonly PlayerID Server = new PlayerID(0, false);

        internal static readonly PlayerID hostView = new PlayerID(ulong.MaxValue, false);

        public bool isServer => _id == 0;

        public PlayerID(PackedULong id, bool isBot)
        {
            _id = id;
            this.isBot = isBot;
        }

        public override string ToString()
        {
            return _id.value == 0 ? "Server" : _id.value.ToString("000", CultureInfo.InvariantCulture);
        }

        public override int GetHashCode()
        {
            return (int)_id.value;
        }

        public bool Equals(PlayerID other)
        {
            return _id.value == other._id.value;
        }

        public override bool Equals(object obj)
        {
            return obj is PlayerID other && Equals(other);
        }

        public static bool operator ==(PlayerID a, PlayerID b)
        {
            return a._id.value == b._id.value;
        }

        public static bool operator !=(PlayerID a, PlayerID b)
        {
            return a._id.value != b._id.value;
        }
    }
}
