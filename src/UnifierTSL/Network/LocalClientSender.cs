using Terraria;
using Terraria.Localization;
using Terraria.Net.Sockets;
using UnifiedServerProcess;

namespace UnifierTSL.Network
{
    public sealed class LocalClientSender(int clientId) : SocketSender(clientId)
    {
        public readonly int ID = clientId;
        internal readonly object RoutePublicationGate = new();
        public RemoteClient Client => UnifiedServerCoordinator.globalClients[ID];
        public sealed override ISocket Socket => Client.Socket;
        public sealed override void Kick(NetworkText reason, bool bg = false) {
            var client = Client;
            RootContext? root = GetRootContext();
            client.RequestTermination(root is null ? string.Empty : reason.ToString(root));
            client.ApproveTermination();
            base.Kick(reason, bg);
        }
    }
}
