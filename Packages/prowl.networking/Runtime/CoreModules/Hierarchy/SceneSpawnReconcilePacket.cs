using Prowl.Networking.Packing;

using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    public struct SceneSpawnReconcilePacket : IPackedAuto
    {
        public SceneID sceneId;

        public override string ToString()
        {
            return $"SceneSpawnReconcilePacket: {{ sceneId: {sceneId} }}";
        }
    }
}
