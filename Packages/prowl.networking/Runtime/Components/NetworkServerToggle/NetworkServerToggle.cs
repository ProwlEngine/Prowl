using Prowl.Runtime;
using Prowl.Vector;

using Prowl.Echo;
namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Network Server Toggle")]
    public sealed class NetworkServerToggle : NetworkIdentity
    {
        [Header("GameObjects to toggle when OnSpawned is called - from perspective of server")]
        [Tooltip("GameObjects to activate when the OnSpawned is called")]
        [SerializeField]
        private GameObject[] _toActivate;

        [Tooltip("GameObjects to deactivate when the OnSpawned is called")] [SerializeField]
        private GameObject[] _toDeactivate;

        [Header("Components to toggle when OnSpawned is called - from perspective of server")]
        [Tooltip("Components to enable when the OnSpawned is called")]
        [SerializeField]
        private Component[] _toEnable;

        [Tooltip("Components to disable when the OnSpawned is called")] [SerializeField]
        private Component[] _toDisable;

        protected override void OnSpawned()
        {
            base.OnSpawned();

            Setup(isServer);
        }

        public void Setup(bool asServer)
        {
            for (var i = 0; i < _toActivate.Length; i++)
            {
                var go = _toActivate[i];
                if (go.IsNotValid()) continue;
                go.Enabled = asServer;
            }

            for (var i = 0; i < _toDeactivate.Length; i++)
            {
                var go = _toDeactivate[i];
                if (go.IsNotValid()) continue;
                go.Enabled = !asServer;
            }

            for (var i = 0; i < _toEnable.Length; i++)
            {
                var comp = _toEnable[i];
                if (comp.IsNotValid()) continue;
                comp.Enabled = asServer;
            }

            for (var i = 0; i < _toDisable.Length; i++)
            {
                var comp = _toDisable[i];
                if (comp.IsNotValid()) continue;
                comp.Enabled = !asServer;
            }
        }
    }
}