using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public abstract class NetworkEventsComponent : Component, INetworkEvents
    {
        NetworkManager _networkManager;

        protected NetworkManager manager => _networkManager;

        private bool _isSubscribedClient;
        private bool _isSubscribedServer;

        public override void OnEnable()
        {
            NetworkManager.main.RegisterEvents(InternalSubscribe, InternalUnsubscribe);
        }

        public override void OnDisable()
        {
            if (_isSubscribedClient) InternalUnsubscribe(_networkManager, false);
            if (_isSubscribedServer) InternalUnsubscribe(_networkManager, true);
            NetworkManager.main.UnregisterEvents(InternalSubscribe, InternalUnsubscribe);
        }

        private void InternalSubscribe(NetworkManager manager, bool asServer)
        {
            _networkManager = manager;

            if (asServer)
                _isSubscribedServer = true;
            else _isSubscribedClient = true;
            Subscribe(manager, asServer);
        }

        private void InternalUnsubscribe(NetworkManager manager, bool asServer)
        {
            if (asServer)
                _isSubscribedServer = false;
            else _isSubscribedClient = false;
            Unsubscribe(manager, asServer);
        }

        public abstract void Subscribe(NetworkManager manager, bool asServer);

        public abstract void Unsubscribe(NetworkManager manager, bool asServer);
    }
}
