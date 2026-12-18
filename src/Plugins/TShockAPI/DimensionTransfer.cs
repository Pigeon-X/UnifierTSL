using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using TShockAPI.DB;
using TShockAPI.Sockets;
using UnifierTSL;

namespace TShockAPI;

internal static class DimensionTransfer
{
    private sealed class Connection(Socket socket, Admission? grant)
    {
        internal readonly Socket Socket = socket;
        internal readonly Admission? Grant = grant;
        internal int Consumed;
        internal UserAccount? Authorized;
        internal UserAccount? LastAccount;
        internal Guid Session;
    }

    private static readonly ConditionalWeakTable<TSPlayer, Connection> Connections = new();
    private static TransferConfig? config;
    private static DimensionPipe? pipe;
    private static volatile bool invalid;
    private static bool required;
    internal static bool Live => invalid || config?.Live == true;
    internal static bool Enabled => invalid || config != null;
    internal static TransferConfig? Active => invalid ? null : config;
    private static readonly object Gate = new();

    internal static void Start(bool requiresProvider) {
        lock (Gate) {
            Stop();
            required = requiresProvider;
            invalid = required;
        }
    }

    internal static IDisposable Install(TransferConfig policy) {
        lock (Gate) {
            if (!required || config != null) throw new InvalidOperationException("账号服务未启用或重复注册");
            invalid = true;
            var next = new DimensionPipe(policy, Lookup, FindSocket);
            config = policy;
            pipe = next;
            next.Start();
            invalid = false;
            return new Registration(next);
        }
    }

    private sealed class Registration(DimensionPipe owner) : IDisposable {
        public void Dispose() {
            lock (Gate) {
                if (ReferenceEquals(pipe, owner)) Stop();
            }
        }
    }

    internal static void Stop() {
        lock (Gate) {
            invalid = required;
            pipe?.Dispose();
            pipe = null;
            config = null;
            Connections.Clear();
        }
    }
    private static Socket? SocketOf(object? transport) =>
        (transport as LinuxTcpSocket)?._connection?.Client;

    private static Socket? FindSocket(int port) {
        Socket? found = null;
        foreach (var client in UnifiedServerCoordinator.globalClients) {
            var candidate = SocketOf(client?.Socket);
            if (!DimensionPipe.Matches(candidate, config!.Port, port)) continue;
            if (found != null) return null;
            found = candidate;
        }
        return found;
    }

    internal static bool Join(TSPlayer player, string name) {
        if (!Enabled) return true;
        try {
            var socket = SocketOf(player.Client.Socket);
            if (invalid || !pipe!.Take(socket, name, out var grant)) return false;
            if (socket != null) Connections.Add(player, new(socket, grant));
            return true;
        }
        catch { return false; }
    }

    private static TransferIdentity? Lookup(string name, int port) {
        var socket = FindSocket(port);
        if (socket == null) return null;
        foreach (var player in TShock.Players) {
            if (player == null || !Connections.TryGetValue(player, out var connection) ||
                !ReferenceEquals(socket, connection.Socket) || !ReferenceEquals(socket, SocketOf(player.Client.Socket)))
                continue;
            lock (connection) {
                var account = player.Account;
                if (!player.IsLoggedIn || account == null || account.ID <= 0 || account.Name != name ||
                    player.Name != name || TShock.Players[player.Index] != player ||
                    TShock.UserAccounts.GetUserAccountByID(account.ID)?.Name != name) return null;
                if (Live && (!ReferenceEquals(account, connection.Authorized) || connection.Grant == null)) return null;
                if (!ReferenceEquals(account, connection.LastAccount)) {
                    connection.LastAccount = account;
                    connection.Session = Guid.NewGuid();
                }
                return Live ? connection.Grant!.Identity with { Session = connection.Session }
                    : new(account.ID, config!.Realm, Guid.Empty, connection.Session);
            }
        }
        return null;
    }

    // A client may request the world again after the proxy has already sent the
    // handshake. A committed login on this exact socket can resend world data,
    // but must never consume another grant, restore SSC twice or run login hooks.
    internal static bool IsWorldRefresh(TSPlayer player) {
        if (invalid || !player.IsLoggedIn || player.Account is not { } account ||
            !Connections.TryGetValue(player, out var connection) ||
            !ReferenceEquals(TShock.Players[player.Index], player) ||
            !ReferenceEquals(connection.Socket, SocketOf(player.Client.Socket))) return false;
        lock (connection) {
            if (connection.Grant == null) return !Live && account.Name == player.Name;
            return ReferenceEquals(connection.Authorized, account) &&
                connection.Grant.Name == player.Name && account.Name == player.Name &&
                DimensionPipe.Matches(connection.Socket, config!.Port, connection.Grant.Port);
        }
    }

    internal static bool Resolve(TSPlayer player, bool ssc, out UserAccount? account) {
        account = null;
        if (invalid) return false;
        if (!Connections.TryGetValue(player, out var connection) || connection.Grant is not Admission grant)
            return !Live;
        try {
            if (Interlocked.Exchange(ref connection.Consumed, 1) != 0 || player.IsLoggedIn ||
                !pipe!.Valid(grant, player.Name, SocketOf(player.Client.Socket))) return false;
            if (Live) {
                var group = TShock.Groups.GetGroupByName("default");
                if (!ssc || group == null || !SafeGroup(group)) return false;
                account = TShock.UserAccounts.ResolveSurvival(grant.Identity.Realm, grant.Identity.CityId,
                    grant.Name, TShock.ServerSideCharacterConfig.Settings);
            }
            else account = TShock.UserAccounts.GetUserAccountByID(grant.Identity.CityId);
            return account?.Name == grant.Name && pipe.Valid(grant, player.Name, SocketOf(player.Client.Socket));
        }
        catch { return false; }
    }

    internal static void Complete(TSPlayer player) {
        if (Connections.TryGetValue(player, out var connection))
            lock (connection) connection.Authorized = player.Account;
    }

    private static bool SafeGroup(Group group) => group.TotalPermissions.All(permission => permission.StartsWith("!") ||
        permission == Permissions.canbuild || permission == Permissions.home || permission == Permissions.spawn ||
        permission is "custom.use" or "bag.use" or "tprequest.tpat" or "tprequest.gettpr" ||
        permission == Permissions.canpartychat || permission == Permissions.cantalkinthird || permission == Permissions.canchat ||
        permission == Permissions.synclocalarea || permission == Permissions.sendemoji || permission == Permissions.warp ||
        permission == Permissions.summonboss ||
        permission == Permissions.spawnpets || permission == Permissions.worldupgrades || permission == Permissions.whisper ||
        permission == Permissions.wormhole || permission == Permissions.canpaint || permission == Permissions.pylon ||
        permission == Permissions.tppotion || permission == Permissions.magicconch || permission == Permissions.demonconch);
}
