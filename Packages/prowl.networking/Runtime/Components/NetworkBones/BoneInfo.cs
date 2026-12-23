using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public struct BoneInfo
    {
        public Float3 localPosition;
        public Quaternion localRotation;
        public Float3 localScale;
        public NetworkBoneID posHash;
        public NetworkBoneID rotHash;
        public NetworkBoneID scaleHash;
        public uint posKeyHash;
        public uint rotKeyHash;
        public uint scaleKeyHash;
    }
}
