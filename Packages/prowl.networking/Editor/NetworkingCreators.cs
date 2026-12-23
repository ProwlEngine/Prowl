using Prowl.Editor;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.Runtime;

using Prowl.Networking.Transports;

namespace Prowl.Networking.Editor
{
    public static class NetworkingCreators
    {
        [MenuItem("GameObject/Networking/Network Manager", priority: 90, Icon = EditorIcons.NetworkWired)]
        static void CreateNetworkManager()
        {
            GameObject go = HierarchyPanel.CreateGameObject("Network Manager", MenuContext.ActiveGameObject);
            var transport = go.AddComponent<UDPTransport>();
            var manager = go.AddComponent<NetworkManager>();
            manager.transport = transport;
        }

        [MenuItem("GameObject/Networking/Network Identity", priority: 91, Icon = EditorIcons.Globe)]
        static void CreateNetworkIdentity()
        {
            GameObject go = HierarchyPanel.CreateGameObject("Network Identity", MenuContext.ActiveGameObject);
            go.AddComponent<NetworkIdentity>();
        }
    }
}
