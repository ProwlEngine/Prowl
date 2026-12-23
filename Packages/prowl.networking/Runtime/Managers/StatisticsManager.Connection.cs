using Prowl.Networking.Transports;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    public partial class StatisticsManager
    {
        /// <summary>The local client's current route and protocol, or its connection state.</summary>
        public string clientConnectionDescription => GetConnectionDescription(
            _networkManager.IsValid() ? _networkManager.rawTransport : null, false);

        /// <summary>
        /// Active server transports.
        /// </summary>
        public string serverConnectionDescription => GetConnectionDescription(
            _networkManager.IsValid() ? _networkManager.rawTransport : null, true);

        private string _cachedClientConnectionText = "Client: Disconnected";
        private string _cachedServerConnectionText = "Server: Disconnected";
        private string _lastClientConnectionDescription;
        private string _lastServerConnectionDescription;
        private float _nextConnectionRefresh;
        private bool _cachedConnectedClient;
        private bool _cachedConnectedServer;

        private static string GetConnectionDescription(ITransport transport, bool asServer)
        {
            if (transport == null)
                return "Disconnected";

            var state = asServer ? transport.listenerState : transport.clientState;
            switch (state)
            {
                case ConnectionState.Connecting: return "Connecting";
                case ConnectionState.Disconnecting: return "Disconnecting";
                case ConnectionState.Disconnected: return "Disconnected";
            }

            if (!asServer)
            {
                var description = transport.clientLinkDescription;
                return string.IsNullOrEmpty(description) ? transport.GetType().Name : description;
            }

            switch (transport)
            {
                case CompositeTransport composite:
                {
                    string description = null;
                    foreach (var child in composite.transports)
                    {
                        var childTransport = child.IsValid() ? child.transport : null;
                        if (childTransport is not { listenerState: ConnectionState.Connected })
                            continue;
                        var childDescription = GetConnectionDescription(childTransport, true);
                        description = description == null ? childDescription : description + "; " + childDescription;
                    }

                    return description ?? "Disconnected";
                }
                default:
                    return transport.GetType().Name;
            }
        }

        private void UpdateConnectionStrings()
        {
            if (Time.UnscaledTotalTime < _nextConnectionRefresh &&
                connectedClient == _cachedConnectedClient && connectedServer == _cachedConnectedServer)
                return;

            _nextConnectionRefresh = Time.UnscaledTotalTime + Maths.Max(0.05f, checkInterval);
            _cachedConnectedClient = connectedClient;
            _cachedConnectedServer = connectedServer;

            var clientDescription = clientConnectionDescription;
            if (clientDescription != _lastClientConnectionDescription)
            {
                _lastClientConnectionDescription = clientDescription;
                _cachedClientConnectionText = "Client: " + clientDescription;
            }

            var serverDescription = serverConnectionDescription;
            if (serverDescription != _lastServerConnectionDescription)
            {
                _lastServerConnectionDescription = serverDescription;
                _cachedServerConnectionText = "Server: " + serverDescription;
            }
        }

    }
}
