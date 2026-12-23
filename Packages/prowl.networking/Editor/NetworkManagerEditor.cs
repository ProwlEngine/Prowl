using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;

using Prowl.Networking.Transports;

namespace Prowl.Networking.Editor
{
    /// <summary>The default fields, then while playing the connection states, the players and buttons to start and stop.</summary>
    [CustomEditor(typeof(NetworkManager))]
    public class NetworkManagerEditor : CustomEditor
    {
        public override void OnGUI(Paper paper, string id, object target)
        {
            var manager = (NetworkManager)target;

            DrawDefaultInspector(paper, $"{id}_def", target);

            if (!Application.IsPlaying)
                return;

            paper.Box($"{id}_sp").Height(6);
            Origami.Header(paper, $"{id}_status_hdr", $"{EditorIcons.NetworkWired}  Status").Underline().Show();

            Origami.Label(paper, $"{id}_server", $"Server: {manager.serverState}").Show();
            Origami.Label(paper, $"{id}_client", $"Client: {manager.clientState}").Show();

            if (manager.isServer || manager.isClient)
                Origami.Label(paper, $"{id}_players", $"Players: {manager.players.Count}").Show();

            if (manager.isClient)
                Origami.Label(paper, $"{id}_local", $"Local player: {manager.localPlayer}").Show();

            paper.Box($"{id}_sp2").Height(4);

            bool serverOff = manager.serverState == ConnectionState.Disconnected;
            bool clientOff = manager.clientState == ConnectionState.Disconnected;

            if (serverOff && clientOff)
            {
                Origami.Button(paper, $"{id}_host", "Start Host", manager.StartHost).Show();
                Origami.Button(paper, $"{id}_start_server", "Start Server", manager.StartServer).Show();
                Origami.Button(paper, $"{id}_start_client", "Start Client", manager.StartClient).Show();
                return;
            }

            if (!serverOff)
                Origami.Button(paper, $"{id}_stop_server", "Stop Server", manager.StopServer).Show();
            else
                Origami.Button(paper, $"{id}_start_server2", "Start Server", manager.StartServer).Show();

            if (!clientOff)
                Origami.Button(paper, $"{id}_stop_client", "Stop Client", manager.StopClient).Show();
            else
                Origami.Button(paper, $"{id}_start_client2", "Start Client", manager.StartClient).Show();
        }
    }
}
