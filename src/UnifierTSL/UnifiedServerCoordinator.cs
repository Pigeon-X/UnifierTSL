using NuGet.Protocol.Plugins;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Terraria;
using Terraria.Localization;
using Terraria.Net.Sockets;
using TrProtocol;
using TrProtocol.NetPackets;
using UnifiedServerProcess;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Extensions;
using UnifierTSL.Logging;
using UnifierTSL.Network;
using UnifierTSL.Performance;
using UnifierTSL.Servers;
using static UnifierTSL.Utilities;

namespace UnifierTSL
{
    public class UnifiedServerCoordinator
    {
        public static readonly RootContext PendingRoot = new("PendingConnection");

        private unsafe class PendingConnection(int index)
        {
            public readonly int Index = index;
            public Player player = new() { whoAmI = index };
            public byte[] readBuffer = new byte[1024 * 8];
            public int totalData = 0;
            public string? ReceivedUUID = "";
            public void Reset(ISocket socket) {
                player.active = false;
                players[Index] = player;

                RemoteClient client = globalClients[Index];
                RootContext owner = GetClientCurrentlyServer(Index) ?? PendingRoot;
                client.Reset(owner);
                client.ClientUUID = ReceivedUUID = null;
                client.Name = player.name = string.Empty;

                totalData = 0;
                client.Data.Clear();
                client.Activate(PendingRoot, socket);
                SetClientCurrentlyServer(Index, null);
            }
            public void Update(RemoteClient client) {
                if (client._isReading) {
                    return;
                }

                try {
                    if (client.Socket.IsDataAvailable(PendingRoot)) {
                        client._isReading = true;
                        client.Socket.AsyncReceive(PendingRoot, client.ReadBuffer, 0, client.ReadBuffer.Length, delegate (object state, int length) {
                            if (length == 0) {
                                client.RequestTermination("Remote socket closed during connection setup.");
                            }
                            else {
                                try {
                                    Buffer.BlockCopy(client.ReadBuffer, 0, readBuffer, totalData, length);
                                    totalData += length;
                                    ProcessBytes(client);
                                }
                                catch {
                                    client.RequestTermination("Failed to process connection setup data.");
                                }
                            }

                            client._isReading = false;
                        }, null);
                    }
                }
                catch {
                    client.RequestTermination("Failed to receive connection setup data.");
                }
            }
            private void ProcessBytes(RemoteClient client) {

                if (client.Status == RemoteClient.ConnStatus.PendingTermination) {
                    client.ApproveTermination();
                    return;
                }
                int readPosition = 0;
                int unreadLength = totalData;
                try {
                    while (unreadLength >= 2) {
                        int packetLength = BitConverter.ToUInt16(readBuffer, readPosition);

                        if (packetLength < 3 || packetLength > 1000) {
                            client.RequestTermination("Invalid packet length during connection setup.");
                            return;
                        }

                        if (unreadLength >= packetLength && packetLength != 0) {

                            CountReceivedData(client.Id, (uint)packetLength, null);

                            ProcessPacket(readPosition + 2, packetLength - 2);

                            if (client.Status == RemoteClient.ConnStatus.PendingTermination) {
                                client.ApproveTermination();
                                break;
                            }

                            unreadLength -= packetLength;
                            readPosition += packetLength;

                            ServerContext? currentServer = GetClientCurrentlyServer(Index);
                            if (currentServer != null) {
                                MessageBuffer buffer = globalMsgBuffers[Index];
                                // If there is unprocessed data remaining, copy it to the beginning of the buffer for the next processing round.
                                // Then update buffer.totalData with the remaining byte count to prevent reprocessing of this data.
                                for (int i = 0; i < unreadLength; i++) {
                                    buffer.readBuffer[i] = readBuffer[readPosition + i];
                                }
                                buffer.totalData = unreadLength;
                                // Make sure remaining data will be processed in the next round on the next server
                                buffer.checkBytes = true;
                                return;
                            }

                            continue;
                        }
                        break;
                    }
                }
                catch (Exception exception) {
                    if (readPosition < readBuffer.Length - 100) {
                        Console.WriteLine(Language.GetTextValue("Error.NetMessageError", readBuffer[readPosition + 2]));
                    }
                    unreadLength = 0;
                    readPosition = 0;

                    Logger.LogHandledException(
                        category: "PendingConnection",
                        message: Language.GetTextValue("Error.NetMessageError", readBuffer[readPosition + 2]),
                        ex: exception);
                }
                if (unreadLength != totalData) {
                    for (int i = 0; i < unreadLength; i++) {
                        readBuffer[i] = readBuffer[i + readPosition];
                    }
                    totalData = unreadLength;
                }
            }

            private void ProcessPacket(int packetStart, int contentLength) {
                LocalClientSender sender = clientSenders[Index];
                RemoteClient client = globalClients[Index];
                MessageID type = (MessageID)readBuffer[packetStart];
                fixed (byte* buffer = readBuffer) {
                    void* readPtr = buffer + packetStart + 1;
                    void* endPtr = buffer + packetStart + contentLength;
                    switch (type) {
                        case MessageID.ClientHello: {
                                ClientHello msg = new(ref readPtr);
                                UnifierApi.EventHub.Netplay.ConnectEvent.Invoke(new Connect(client, msg.Version), out bool handled);
                                if (handled) {
                                    return;
                                }
                                string expectedVersion = "Terraria" + Main.curRelease;
                                var checkCanJoin = new CheckVersion(client, msg.Version, msg.Version == expectedVersion);
                                UnifierApi.EventHub.Coordinator.CheckVersion.Invoke(ref checkCanJoin);
                                if (msg.Version != expectedVersion) {
                                    string remoteAddress = client.Socket?.GetRemoteAddress().ToString() ?? "<unknown>";
                                    if (checkCanJoin.CanJoin) {
                                        Logger.Info(
                                            category: "PendingConnection",
                                            message: GetParticularString("{0} is player IP address, {1} is client version string, {2} is server version string",
                                                $"Version mismatch from {remoteAddress}: client='{msg.Version}', server='{expectedVersion}'. Cross-version join allowed by policy."));
                                    }
                                    else {
                                        Logger.Warning(
                                            category: "PendingConnection",
                                            message: GetParticularString("{0} is player IP address, {1} is client version string, {2} is server version string",
                                                $"Version mismatch from {remoteAddress}: client='{msg.Version}', server='{expectedVersion}'. Connection rejected."));
                                    }
                                }
                                UnifierApi.EventHub.Coordinator.CheckVersion.Invoke(ref checkCanJoin);
                                if (!checkCanJoin.CanJoin) {
                                    sender.Kick(msg.Version == expectedVersion ? Lang.mp[4].ToNetworkText(PendingRoot)
                                        : NetworkText.FromLiteral($"客户端版本不匹配，请使用 Terraria {Main.versionNumber}（协议 {Main.curRelease}）再连接。"));
                                    break;
                                }
                                if (!string.IsNullOrEmpty(ServerPassword)) {
                                    client.State = -1;
                                    sender.SendFixedPacket(new RequestPassword());
                                    break;
                                }
                                client.State = 1;
                                sender.SendFixedPacket(new LoadPlayer((byte)Index, false));
                                break;
                            }
                        case MessageID.SendPassword: {
                                SendPassword msg = new(ref readPtr);
                                if (msg.Password == ServerPassword) {
                                    client.State = 1;
                                    sender.SendFixedPacket(new LoadPlayer((byte)Index, false));
                                }
                                else {
                                    sender.Kick(Lang.mp[1].ToNetworkText(PendingRoot));
                                }
                                break;
                            }
                        case MessageID.SyncPlayer: {
                                SyncPlayer msg = new(ref readPtr);
                                player.ApplySyncPlayerPacket(msg);
                                client.Name = msg.Name;
                                break;
                            }
                        case MessageID.ClientUUID: {
                                ClientUUID msg = new(ref readPtr);
                                var uuid = msg.UUID.Trim();

                                if (!Guid.TryParse(uuid, out _)) {
                                    sender.Kick(NetworkText.FromLiteral(GetString("Invalid client UUID.")));
                                    Logger.Warning(
                                        category: "PendingConnection",
                                        message: GetParticularString("{0} is player name, {1} is player IP address, {2} is invalid raw UUID string", $"'{client.Name}' ({client.Socket.GetRemoteAddress()}) sent invalid UUID '{uuid}' before authentication. Kicked."));
                                    return;
                                }

                                client.ClientUUID = ReceivedUUID = Crypto.Sha512Hex(uuid, Encoding.ASCII);

                                UnifierApi.EventHub.Netplay.ReceiveFullClientInfoEvent.Invoke(new(client, player, sender), out bool h);
                                if (h) {
                                    if (client.Status == RemoteClient.ConnStatus.Active) {
                                        sender.Kick(NetworkText.FromLiteral(GetString("You are not allowed to join this server.")));
                                    }
                                    return;
                                }

                                SwitchJoinServerEvent e = new(player, client, [.. Servers.Where(s => s.IsRunning && s.CheckPlayerCanJoinIn(player, client, out _))]);
                                UnifierApi.EventHub.Coordinator.SwitchJoinServer.Invoke(ref e);
                                ServerContext? joinServer = e.JoinServer;

                                if (joinServer is null) {
                                    sender.Kick(NetworkText.FromLiteral(GetString($"No available server found for you.")));

                                    Logger.Warning(
                                        category: "PendingConnection",
                                        message: GetParticularString("{0} is player name, {1} is player UUID", $"No available server found for player '{player.name}' ({client.ClientUUID}); connection aborted."));
                                }
                                else {
                                    SyncPlayer playerData = player.CreateSyncPacket(Index);
                                    Player serverPlayer = players[Index] = joinServer.Main.player[Index];
                                    serverPlayer.ApplySyncPlayerPacket(in playerData, false);
                                    ResetClientSections(globalClients[Index], joinServer);

                                    SetClientCurrentlyServer(Index, joinServer);
                                    // Player.Spawn activates the slot after WorldData and tile-data synchronization.

                                    UnifierApi.EventHub.Coordinator.JoinServer.Invoke(new(joinServer, player.whoAmI));

                                    UnifierApi.UpdateTitle();

                                    Logger.Info(
                                        category: "PendingConnection",
                                        message: GetParticularString("{0} is player name, {1} is player UUID, {2} is server name", $"Player '{player.name}' ({client.ClientUUID}) routed to server '{joinServer.Name}'."));
                                }

                                break;
                            }
                        case (MessageID)67 when contentLength >= 3 && Environment.GetEnvironmentVariable("UTSL_PREAUTH_OBSERVE_PASS") != "0":
                            UnifierApi.EventHub.Netplay.PreAuthPacket.Invoke(
                                new PreAuthPacketEvent(Index, buffer + packetStart, endPtr), out _);
                            break;
                        default: {
                                sender.Kick(Lang.mp[2].ToNetworkText(PendingRoot));

                                Logger.Warning(
                                    category: "PendingConnection",
                                    message: GetParticularString("{0} is player name, {1} is player IP address, {2} is packet type number", $"'{client.Name}' ({client.Socket.GetRemoteAddress()}) sent invalid packet {type} before name/UUID authentication. Kicked."));
                                break;
                            }
                    }
                }
            }
        }
        private class LoggerHost : ILoggerHost
        {
            public string Name => "UnifierTSL";
            public string? CurrentLogCategory { get; set; }
        }
        private static readonly ILoggerHost LogHost = new LoggerHost();
        private static readonly RoleLogger logger;
        public static RoleLogger Logger => logger;
        private static readonly ListenerController listenerController = new(7777);
        public static int ListenPort => listenerController.ListenPort;
        public static string ServerPassword { get; set; } = "";

        public static readonly Player[] players = new Player[Netplay.MaxConnections];
        public static readonly RemoteClient[] globalClients = new RemoteClient[Netplay.MaxConnections];
        public static readonly LocalClientSender[] clientSenders = new LocalClientSender[Netplay.MaxConnections];
        public static readonly MessageBuffer[] globalMsgBuffers = new MessageBuffer[Netplay.MaxConnections + 1];
        private static readonly ServerContext?[] clientCurrentlyServers = new ServerContext?[Netplay.MaxConnections];
        private static readonly PendingConnection[] pendingConnects = new PendingConnection[Netplay.MaxConnections];

        private static ImmutableArray<ServerContext> servers = [];
        public static ImmutableArray<ServerContext> Servers => servers;
        public static void AddServer(ServerContext server) {
            if (ImmutableInterlocked.Update(ref servers, arr => arr.Contains(server) ? arr : arr.Add(server))) {
                UnifierApi.EventHub.Server.AddServer.Invoke(new(server));
                UnifierApi.EventHub.Server.ServerListChanged.Invoke(new());
            }
        }
        public static void RemoveServer(ServerContext server) {
            // 先把仍绑定在这个世界上的连接解绑。否则它们的 socket 还连着、GetClientCurrentlyServer 仍返回
            // 这个已被移除的世界，但该世界的线程已死、Dispatcher 已释放 —— 连接会永久"假死"
            //（命令与聊天全部失效），并且由于 from.Dispatcher.CheckAccess() 恒为 false 而无法再被转移出去。
            for (int i = 0; i < globalClients.Length; i++) {
                if (!ReferenceEquals(GetClientCurrentlyServer(i), server)) {
                    continue;
                }
                if (globalClients[i] is RemoteClient client) {
                    // 与 UpdateConnectedClients 里的 client.Update(server) 使用同一把锁，避免并发改状态
                    lock (client) {
                        SetClientCurrentlyServer(i, null);
                        client.RequestTermination($"Server '{server.Name}' was removed.");
                        client.ApproveTermination();
                    }
                } else {
                    SetClientCurrentlyServer(i, null);
                }
                players[i] = new();
            }
            if (ImmutableInterlocked.Update(ref servers, arr => arr.Remove(server))) {
                UnifierApi.EventHub.Server.RemoveServer.Invoke(new(server));
                UnifierApi.EventHub.Server.ServerListChanged.Invoke(new());
            }
        }
        public static ServerContext? GetClientCurrentlyServer(int clientIndex)
            => Volatile.Read(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(clientCurrentlyServers), clientIndex));
        private static void SetClientCurrentlyServer(int clientIndex, ServerContext? server)
            => Volatile.Write(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(clientCurrentlyServers), clientIndex), server);
        public static Player GetPlayer(int clientIndex) => players[clientIndex];
        //{
        //    var server = GetClientCurrentlyServer(clientIndex);
        //    return server is null ? pendingConnects[clientIndex].player : players[clientIndex];
        //}

        private static readonly UdpClient broadcastClient;

        public static event Action? Started;

        public static IPEndPoint ListeningEndpoint => listenerController.ListeningEndpoint;

        public static void Load() { }
        static UnifiedServerCoordinator() {
            logger = UnifierApi.CreateLogger(LogHost);
            On.Terraria.NetMessageSystemContext.CheckBytes += ProcessBytes;
            On.Terraria.NetplaySystemContext.UpdateServerInMainThread += UpdateServerInMainThread;
            On.Terraria.NetMessageSystemContext.CheckCanSend += NetMessageSystemContext_CheckCanSend;

            for (int i = 0; i < Netplay.MaxConnections; i++) {
                globalClients[i] = new RemoteClient() {
                    Id = i,
                    ReadBuffer = new byte[1024]
                };
                pendingConnects[i] = new(i);
                clientSenders[i] = new(i);
            }
            for (int i = 0; i < globalMsgBuffers.Length; i++) {
                globalMsgBuffers[i] = new MessageBuffer() {
                    whoAmI = i
                };
            }
            // Reset runs before world selection. Keep its player replacements local to pending connections.
            PendingRoot.Main.player = new Player[Netplay.MaxConnections + 1];
            PendingRoot.NetMessage.buffer = globalMsgBuffers;
            broadcastClient = new UdpClient();
        }
        private static Thread? ServerLoopThread;
        private static int serverLoopStartToken;

        public static void Launch(int listenPort, string password = "") {
            ServerPassword = password;
            broadcastClient.EnableBroadcast = true;
            if (!listenerController.TryRebindPort(listenPort, hasListeningWork: false, out ListenerChange change)) {
                Logger.Warning(
                    category: "Listener",
                    message: GetParticularString("{0} is requested listen port", $"Cannot initialize listener to invalid port '{listenPort}'."));
            }
            else {
                ApplySessionChange(change);
            }

            EnsureServerLoopStarted();
            UnifierApi.MarkRunning();
        }

        public static bool RebindListener(int listenPort) {
            if (!LauncherPortRules.IsValidListenPort(listenPort)) {
                Logger.Warning(
                    category: "Listener",
                    message: GetParticularString("{0} is requested listen port", $"Cannot rebind listener to invalid port '{listenPort}'."));
                return false;
            }

            if (listenPort == ListenPort) {
                return true;
            }

            if (!listenerController.TryRebindPort(listenPort, HasListeningWork(), out ListenerChange change)) {
                Logger.Warning(
                    category: "Listener",
                    message: GetParticularString("{0} is requested listen port", $"Failed to bind listener to port '{listenPort}'. Keeping the current listener."));
                return false;
            }

            ApplySessionChange(change);

            Logger.Info(
                category: "Listener",
                message: GetParticularString("{0} is requested listen port", $"Listener rebound to port '{listenPort}'."));
            return true;
        }

        private static void EnsureServerLoopStarted() {
            if (Interlocked.CompareExchange(ref serverLoopStartToken, 1, 0) != 0) {
                return;
            }

            try {
                Thread thread = new(ServerLoop) {
                    IsBackground = true,
                    Name = "Server Thread"
                };
                ServerLoopThread = thread;
                thread.Start();
            }
            catch (Exception ex) {
                Volatile.Write(ref serverLoopStartToken, 0);
                Logger.Error(
                    category: "Coordinator",
                    message: GetString("Failed to start server loop thread."),
                    ex: ex);
                throw;
            }
        }

        private static void ApplySessionChange(ListenerChange change) {
            if (!change.Success) {
                return;
            }

            if (change.Started is not null) {
                ListenerSession session = change.Started;
                Task.Run(() => ListenLoop(session));
                Task.Run(() => LaunchBroadcast(session));
            }

            if (change.Stopped is not null) {
                ReleaseSession(change.Stopped);
            }

            if (change.PortChanged) {
                UnifierApi.UpdateTitle(empty: ActiveConnections == 0);
            }
        }

        private static void ReleaseSession(ListenerSession session) {
            try {
                session.Cts.Cancel();
            }
            catch (Exception ex) {
                Logger.LogHandledException(
                    category: "Listener",
                    message: GetString("Failed to cancel listener session token."),
                    ex: ex);
            }
            try {
                session.Listener.Stop();
            }
            catch (Exception ex) {
                Logger.LogHandledException(
                    category: "Listener",
                    message: GetString("Failed to stop listener session."),
                    ex: ex);
            }
            try {
                session.Listener.Dispose();
            }
            catch (Exception ex) {
                Logger.LogHandledException(
                    category: "Listener",
                    message: GetString("Failed to dispose listener session."),
                    ex: ex);
            }
            try {
                session.Cts.Dispose();
            }
            catch (Exception ex) {
                Logger.LogHandledException(
                    category: "Listener",
                    message: GetString("Failed to dispose listener session token source."),
                    ex: ex);
            }
        }

        private static bool NetMessageSystemContext_CheckCanSend(On.Terraria.NetMessageSystemContext.orig_CheckCanSend orig, NetMessageSystemContext self, int clientIndex) {
            LocalClientSender? sender = clientSenders[clientIndex];
            if (sender is null || !Monitor.TryEnter(sender.RoutePublicationGate)) {
                return false;
            }
            try {
                return GetClientCurrentlyServer(clientIndex) == self.root && globalClients[clientIndex].IsConnected(self.root);
            }
            finally {
                Monitor.Exit(sender.RoutePublicationGate);
            }
        }

        private static void UpdateServerInMainThread(On.Terraria.NetplaySystemContext.orig_UpdateServerInMainThread orig, NetplaySystemContext self) {
            UnifiedServerProcess.RootContext server = self.root;
            for (int i = 0; i < Netplay.MaxConnections; i++) {
                if (server != GetClientCurrentlyServer(i)) {
                    continue;
                }
                server.NetMessage.CheckBytes(i);
            }
        }

        static void CountReceivedData(int who, uint size, ServerContext? server) {
            ServerPerformance.Network.ReceivedPacket();
            ServerPerformance.Network.ReceivedBytes(size);
            if (server?.Performance is { } perf) {
                perf.CurrentFrameData.ReceivedPacketCount += 1;
                perf.CurrentFrameData.ReceivedBytesCount += size;
            }
            var client = clientSenders[who];
            client.ReceivedBytesCount += size;
            client.ReceivedPacketCount += 1;
        }

        private static void ProcessBytes(On.Terraria.NetMessageSystemContext.orig_CheckBytes orig, NetMessageSystemContext netMsg, int clientIndex) {
            ServerContext server = netMsg.root.ToServer();
            MessageBuffer buffer = globalMsgBuffers[clientIndex];
            lock (buffer) {
                if (GetClientCurrentlyServer(clientIndex) != server) {
                    return;
                }
                RemoteClient client = server.Netplay.Clients[clientIndex];
                if (server.Main.dedServ && client.Status == RemoteClient.ConnStatus.PendingTermination) {
                    client.ApproveTermination();
                    buffer.checkBytes = false;
                    return;
                }
                if (client.Status != RemoteClient.ConnStatus.Active || client.Socket is null) {
                    buffer.checkBytes = false;
                    return;
                }
                int readPosition = 0;
                int unreadLength = buffer.totalData;
                try {
                    while (unreadLength >= 2) {
                        int packetLength = BitConverter.ToUInt16(buffer.readBuffer, readPosition);

                        if (packetLength < 3 || packetLength > 1000) {
                            client.RequestTermination("Invalid packet length.");
                            return;
                        }

                        if (unreadLength >= packetLength && packetLength != 0) {
                            byte packetType = buffer.readBuffer[readPosition + 2];
                            CountReceivedData(clientIndex, (uint)packetLength, server);

                            try {
                                NetPacketHandler.ProcessBytes(server, buffer, readPosition + 2, packetLength - 2);
                            }
                            catch (Exception exception) {
                                server.Log.Warning($"ReceivePacket {packetType} client {clientIndex}", ex: exception);
                            }

                            if (server.Main.dedServ && client.Status != RemoteClient.ConnStatus.Active) {
                                if (client.Status == RemoteClient.ConnStatus.PendingTermination) client.ApproveTermination();
                                buffer.checkBytes = false;
                                break;
                            }

                            unreadLength -= packetLength;
                            readPosition += packetLength;

                            if (GetClientCurrentlyServer(clientIndex) != server) {
                                // If there is unprocessed data remaining, copy it to the beginning of the buffer for the next processing round.
                                // Then update buffer.totalData with the remaining byte count to prevent reprocessing of this data.
                                for (int i = 0; i < unreadLength; i++) {
                                    buffer.readBuffer[i] = buffer.readBuffer[readPosition + i];
                                }
                                buffer.totalData = unreadLength;
                                // Make sure remaining data will be processed in the next round on the next server
                                buffer.checkBytes = true;
                                return;
                            }

                            continue;
                        }
                        break;
                    }
                }
                catch (Exception exception) {
                    netMsg.LogMessageError(clientIndex, "?", exception);
                    unreadLength = 0;
                    readPosition = 0;
                }
                if (unreadLength != buffer.totalData) {
                    for (int i = 0; i < unreadLength; i++) {
                        buffer.readBuffer[i] = buffer.readBuffer[i + readPosition];
                    }
                    buffer.totalData = unreadLength;
                }
                buffer.checkBytes = false;
            }
        }


        private static void ServerLoop() {
            int sleepStep = 0;
            Started?.Invoke();
            while (true) {
                try {
                    StartListeningIfNeeded();
                    UpdateConnectedClients();
                    sleepStep = (sleepStep + 1) % 10;
                    Thread.Sleep(sleepStep == 0 ? 1 : 0);
                }
                finally {

                }
            }
        }
        public static bool AnyClientsConnected => ActiveConnections > 0;
        public static int ActiveConnections { get; private set; }
        private static void UpdateConnectedClients() {
            try {
                int activeConnections = 0;

                foreach (ServerContext server in servers) {
                    if (server.IsRunning) {
                        server.routedConnectionCountAccumulator = 0;
                        server.playerCountAccumulator = 0;
                    }
                }

                for (int i = 0; i < Netplay.MaxConnections; i++) {
                    RemoteClient client = globalClients[i];
                    ServerContext? server = GetClientCurrentlyServer(i);
                    if (server is not null) {
                        if (client.Status == RemoteClient.ConnStatus.PendingTermination) {
                            client.ApproveTermination();
                            continue;
                        }
                        if (client.Status == RemoteClient.ConnStatus.Terminated) {
                            // Password/SSC handlers still own the message buffer until they
                            // return. Do not clear their socket or recycle the slot mid-packet.
                            // Skip busy clients instead of blocking all other worlds.
                            var buffer = globalMsgBuffers[i];
                            if (!Monitor.TryEnter(buffer)) continue;
                            try {
                                if (client.Status != RemoteClient.ConnStatus.Terminated ||
                                    GetClientCurrentlyServer(i) != server) continue;
                                // Preserve the player instance until disconnect synchronization and hooks have run.
                                Player boundPlayer = server.Main.player[i];
                                bool wasActive = boundPlayer is not null && boundPlayer.active;

                                client.Reset(server);
                                server.NetMessage.SyncDisconnectedPlayer(i);

                                if (wasActive) {
                                    server.Player.Hooks.PlayerDisconnect(i);
                                }
                                if (boundPlayer is not null) {
                                    boundPlayer.active = false;
                                }
                                server.Main.player[i].active = false;
                                SetClientCurrentlyServer(i, null);
                            }
                            finally { Monitor.Exit(buffer); }
                            continue;
                        }
                        if (client.IsConnected(server)) {
                            activeConnections += 1;
                            lock (client) {
                                client.Update(server);
                                server.routedConnectionCountAccumulator += 1;
                                if (client.State == 10 && server.Main.player[i].active) {
                                    server.playerCountAccumulator += 1;
                                }
                            }
                            continue;
                        }
                    }
                    else {
                        if (client.Status == RemoteClient.ConnStatus.PendingTermination) {
                            client.ApproveTermination();
                            continue;
                        }
                        if (client.Status == RemoteClient.ConnStatus.Terminated) {
                            var buffer = globalMsgBuffers[i];
                            if (!Monitor.TryEnter(buffer)) continue;
                            try {
                                if (client.Status == RemoteClient.ConnStatus.Terminated && GetClientCurrentlyServer(i) == null)
                                    ResetUnboundClientState(client);
                            }
                            finally { Monitor.Exit(buffer); }
                            continue;
                        }
                        if (client.IsConnected(PendingRoot)) {
                            activeConnections += 1;
                            lock (client) {
                                pendingConnects[i].Update(client);
                            }
                            continue;
                        }
                    }
                    if (client.Status == RemoteClient.ConnStatus.Active) {
                        client.RequestTermination("Socket is no longer connected.");
                        client.ApproveTermination();
                        continue;
                    }
                }

                foreach (ServerContext server in servers) {
                    if (server.IsRunning) {
                        server.hasRoutedConnections = server.routedConnectionCountAccumulator > 0;
                        server.Netplay.HasFullyConnectedClients = server.playerCountAccumulator > 0;
                        server.ActivePlayerCount = server.playerCountAccumulator;
                    }
                }

                if (AnyClientsConnected && activeConnections == 0) {
                    UnifierApi.EventHub.Coordinator.LastPlayerLeftEvent.Invoke(default);
                }
                if (ActiveConnections != activeConnections) {
                    ActiveConnections = activeConnections;
                    UnifierApi.UpdateTitle(empty: activeConnections == 0);
                }
            }
            catch (Exception ex) {
                Console.WriteLine(ex);
            }
        }

        // Used only for pre-routing cleanup when the client is not bound to any server context.
        // Routed clients must use the standard server-bound reset path instead.
        static void ResetUnboundClientState(RemoteClient client) {
            client.Reset(PendingRoot);

            var plr = players[client.Id] = new();
            plr.active = false;

            globalMsgBuffers[client.Id].Reset();
        }

        private static void ResetClientSections(RemoteClient client, ServerContext destination) {
            int width = destination.Main.maxSectionsX;
            int height = destination.Main.maxSectionsY;
            if (client.TileSections.GetLength(0) < width || client.TileSections.GetLength(1) < height ||
                client.TileSectionsCheckTime.GetLength(0) < width || client.TileSectionsCheckTime.GetLength(1) < height) {
                client.TileSections = new bool[width, height];
                client.TileSectionsCheckTime = new uint[width, height];
                return;
            }
            Array.Clear(client.TileSections);
            Array.Clear(client.TileSectionsCheckTime);
        }

        public static int GetClientSpace() {
            int space = Main.maxPlayers;
            for (int i = 0; i < Main.maxPlayers; i++) {
                if (globalClients[i].IsActive) {
                    space -= 1;
                }
            }
            return space;
        }
        public static int GetActiveClientCount() {
            int count = 0;
            for (int i = 0; i < Main.maxPlayers; i++) {
                if (globalClients[i].IsActive) {
                    count += 1;
                }
            }
            return count;
        }

        private static void StartListeningIfNeeded() {
            if (!listenerController.TryEnsureState(HasListeningWork(), out ListenerChange change)) {
                return;
            }

            ApplySessionChange(change);
        }
        private static void ListenLoop(ListenerSession session) {
            CancellationToken token = session.Cts.Token;
            while (!token.IsCancellationRequested && listenerController.IsCurrentSession(session.Generation)) {
                TcpClient? client = null;
                try {
                    client = session.Listener.AcceptTcpClient();
                }
                catch {
                    if (token.IsCancellationRequested || !listenerController.IsCurrentSession(session.Generation)) {
                        break;
                    }
                }
                if (client is null) {
                    continue;
                }
                try {
                    CreateSocketEvent e = new(client);
                    UnifierApi.EventHub.Coordinator.CreateSocket.Invoke(ref e);
                    OnConnectionAccepted(e.Socket ?? new TcpSocket(client), session);
                }
                catch (Exception error) {
                    client.Dispose();
                    Logger.Warning("ConnectionAccept", ex: error);
                }
            }
        }
        private static void LaunchBroadcast(ListenerSession session) {
            try {
                CancellationToken token = session.Cts.Token;
                int playerCountPosInStream = 0;
                byte[] data;
                using (MemoryStream memoryStream = new()) {
                    using (BinaryWriter bw = new(memoryStream)) {
                        int value = 1010;
                        bw.Write(value);
                        bw.Write(session.Port);
                        bw.Write("UnifierTSL-Servers");
                        string text = Dns.GetHostName();
                        if (text == "localhost") {
                            text = Environment.MachineName;
                        }
                        bw.Write(text);
                        // maxTilesX
                        bw.Write(ushort.MaxValue);
                        // HasCrimson
                        bw.Write(true);
                        // GameMode
                        bw.Write(2);
                        bw.Write((byte)255);
                        playerCountPosInStream = (int)memoryStream.Position;
                        bw.Write((byte)0);
                        // hardMode
                        bw.Write(true);
                        bw.Flush();
                        data = memoryStream.ToArray();
                    }
                }
                do {
                    data[playerCountPosInStream] = (byte)GetActiveClientCount();
                    try {
                        broadcastClient.Send(data, data.Length, new IPEndPoint(IPAddress.Broadcast, 8888));
                    }
                    catch {
                    }
                    Thread.Sleep(1000);
                }
                while (!token.IsCancellationRequested && listenerController.IsCurrentSession(session.Generation));
            }
            catch {
            }
        }

        // Only connection-sensitive plugins need this lease. An accept arriving during
        // the handoff waits here before reserving a slot or invoking pre-auth hooks.
        private static readonly SemaphoreSlim admission = new(1, 1);
        private sealed class AdmissionLease : IDisposable {
            private int released;
            public void Dispose() {
                if (Interlocked.Exchange(ref released,1)==0) admission.Release();
            }
        }
        internal static bool StableForPluginChange() {
            for(int i=0;i<globalClients.Length;i++){
                var client=globalClients[i];
                if(client==null)return false;
                if(IsFreeSlot(i))continue;
                var server=GetClientCurrentlyServer(i);
                if(server==null || !server.IsRunning || client.Status!=RemoteClient.ConnStatus.Active ||
                   !client.IsActive || !client.IsConnected(server))return false;
            }
            return true;
        }
        internal static IDisposable? TryPauseAdmissions() {
            if (!admission.Wait(0)) return null;
            var lease = new AdmissionLease();
            try {
                if (StableForPluginChange()) return lease;
            } catch { lease.Dispose(); throw; }
            lease.Dispose();
            return null;
        }

        private static void OnConnectionAccepted(ISocket client, ListenerSession session) {
            admission.Wait();
            try { AssignConnection(client,session); }
            finally { admission.Release(); }
        }
        private static void AssignConnection(ISocket client, ListenerSession session) {
            int id = -1;
            for (int i = 0; i < Main.maxPlayers; i++) {
                if (!IsFreeSlot(i) || !Monitor.TryEnter(globalMsgBuffers[i])) continue;
                try {
                    if (!IsFreeSlot(i)) continue;
                    clientSenders[i].ResetDataForNewClient();
                    pendingConnects[i].Reset(client);
                    id = i;
                    break;
                }
                finally { Monitor.Exit(globalMsgBuffers[i]); }
            }
            if (id != -1) {
                Logger.Info(
                    category: "ConnectionAccept",
                    message: GetParticularString("{0} is client IP address", $"Accepted connection: {client.GetRemoteAddress()}"));
            }
            else {
                TmpSocketSender sender = new(client);
                sender.Kick(NetworkText.FromKey("CLI.ServerIsFull"), true);

                Logger.Info(
                    category: "ConnectionAccept",
                    message: GetString("Server is full"));
            }
            if (FindNextEmptyClientSlot() == -1 && listenerController.IsCurrentSession(session.Generation)) {
                if (listenerController.TryEnsureState(HasListeningWork(), out ListenerChange change)) {
                    ApplySessionChange(change);
                }

                Logger.Info(
                    category: "ConnectionAccept",
                    message: GetString("No more slots available, stopping listener"));
            }
        }
        // Disconnected sockets are not available until normal cleanup has
        // released their previous owner and completed all disconnect hooks.
        private static bool IsFreeSlot(int i) =>
            globalClients[i].Status == RemoteClient.ConnStatus.Free &&
            globalClients[i].Socket is null && GetClientCurrentlyServer(i) is null;

        private static int FindNextEmptyClientSlot() {
            for (int i = 0; i < Main.maxPlayers; i++)
                if (IsFreeSlot(i)) return i;
            return -1;
        }
        private static bool HasListeningWork() {
            return servers.Any(s => s.IsRunning) && GetClientSpace() > 0;
        }

        public static void TransferPlayerToServer(byte plr, ServerContext to, bool ignoreChecks = false) {
            ServerContext? from = GetClientCurrentlyServer(plr);
            if (from is null || from == to || (!to.IsRunning && !ignoreChecks)) {
                return;
            }
            if (!from.Dispatcher.CheckAccess()) {
                throw new InvalidOperationException("Player transfer must be initiated on the source server update thread.");
            }
            // 必须同尺寸。跨尺寸转移【不会越界】（客户端 tile 数组按最大世界分配），但会造成
            // 客户端边界处读到新世界之外的旧图格 —— 表现为空气墙与显示错乱；
            // 1.4.5.8 加入这道检查正是为了它。想要跨尺寸，只能先做客户端侧的图格重建。
            if (from.Main.maxTilesX != to.Main.maxTilesX || from.Main.maxTilesY != to.Main.maxTilesY) {
                Logger.Warning(
                    category: "PlayerTransfer",
                    message: GetParticularString("{0} is player name, {1} is source server name, {2} is destination server name", $"Cannot transfer player '{from.Main.player[plr].name}' from {from.Name} to {to.Name}: seamless transfer requires equal world dimensions."));
                return;
            }

            UnifierApi.EventHub.Coordinator.PreServerTransfer.Invoke(new(from, to, plr), out bool handled);
            if (handled) {
                return;
            }

            MessageBuffer msgBuffer = globalMsgBuffers[plr];
            lock (msgBuffer) {
                RemoteClient client = globalClients[plr];
                if (GetClientCurrentlyServer(plr) != from || !client.IsConnected(from) || client.Status != RemoteClient.ConnStatus.Active ||
                    client.State != 10 || !from.Main.player[plr].active ||
                    (!to.IsRunning && !ignoreChecks)) {
                    return;
                }

                Player player;
                LocalClientSender sender = clientSenders[plr];
                lock (sender.RoutePublicationGate) {
                    try {
                        from.SyncPlayerLeaveToOthers(plr);
                        from.SyncServerOfflineToPlayer(plr);

                        Player inactivePlayer = to.Main.player[plr];
                        player = players[plr] = from.Main.player[plr];
                        from.Main.player[plr] = inactivePlayer;
                        inactivePlayer.active = false;
                        to.Main.player[plr] = player;
                        player.active = false;

                        ResetClientSections(client, to);
                        SetClientCurrentlyServer(plr, to);
                        to.SyncServerOnlineToPlayer(plr);
                        player.Spawn(to, PlayerSpawnContext.SpawningIntoWorld);
                        to.NetMessage.SendData(Terraria.ID.MessageID.PlayerSpawn, plr, -1, null, plr, (byte)PlayerSpawnContext.SpawningIntoWorld);
                        to.SyncPlayerJoinToOthers(plr);
                    }
                    catch (Exception ex) {
                        Logger.Error(
                            category: "PlayerTransfer",
                            message: GetParticularString("{0} is player name, {1} is source server name, {2} is destination server name", $"Failed to transfer player '{client.Name}' from {from.Name} to {to.Name}."),
                            ex: ex);
                        // 回滚路由绑定：让后续断线清理作用在源世界（与目标世界对象已交换的事实相比，
                        // 指向一个仍然活着的世界总是更安全；kick 后客户端重连会走完整的干净路径）。
                        try { SetClientCurrentlyServer(plr, from); } catch { }
                        sender.Kick(NetworkText.FromLiteral("Server transfer failed."));
                        return;
                    }
                }

                from.Log.Success(
                    category: "PlayerTransfer",
                    message: GetParticularString("{0} is player name, {1} is destination server name, {2} is number of players in destination server", $"Player '{player.name}' transferred to {to.Name}, current players: {to.NPC.GetActivePlayerCount()}"));
                UnifierApi.EventHub.Coordinator.PostServerTransfer.Invoke(new(from, to, plr));
                to.Log.Success(
                    category: "PlayerTransfer",
                    message: GetParticularString("{0} is player name, {1} is source server name, {2} is number of players in current server", $"Player '{player.name}' joined from {from.Name}, current players: {to.NPC.GetActivePlayerCount()}"));
                Logger.Info(
                    category: "PlayerTransfer",
                    message: GetParticularString("{0} is player name, {1} is source server name, {2} is destination server name", $"Player '{player.name}' transferred from {from.Name} to {to.Name}."));
            }
        }
    }
}
