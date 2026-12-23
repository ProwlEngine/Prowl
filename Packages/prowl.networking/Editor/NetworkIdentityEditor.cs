using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Networking.Editor
{
    /// <summary>The default fields, then while playing what the network knows about the identity.</summary>
    [CustomEditor(typeof(NetworkIdentity))]
    public class NetworkIdentityEditor : CustomEditor
    {
        public override void OnGUI(Paper paper, string id, object target)
        {
            var identity = (NetworkIdentity)target;

            DrawDefaultInspector(paper, $"{id}_def", target);

            if (!Application.IsPlaying)
                return;

            paper.Box($"{id}_sp").Height(6);
            Origami.Header(paper, $"{id}_net_hdr", $"{EditorIcons.Globe}  Network").Underline().Show();

            if (!identity.isSpawned)
            {
                Origami.Label(paper, $"{id}_unspawned", "Not spawned").Show();
                return;
            }

            Origami.Label(paper, $"{id}_id", $"Id: {identity.id}").Show();
            Origami.Label(paper, $"{id}_scene", $"Scene: {identity.sceneId}").Show();
            Origami.Label(paper, $"{id}_owner", identity.owner.HasValue ? $"Owner: {identity.owner.Value}" : "Owner: none").Show();
            Origami.Label(paper, $"{id}_side", $"Server: {identity.isServer}   Client: {identity.isClient}").Show();

            if (identity.isServer)
            {
                paper.Box($"{id}_sp2").Height(4);
                Origami.Button(paper, $"{id}_despawn", "Despawn", identity.Despawn).Show();
            }
        }
    }
}
