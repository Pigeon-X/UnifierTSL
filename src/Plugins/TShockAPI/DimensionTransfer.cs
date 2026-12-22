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
        internal uint Proxy;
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
    private static volatile object? sessionEpoch;
    internal static object? SessionEpoch => invalid ? null : sessionEpoch;
    internal static bool PersonalCandidate { get; private set; }
    internal static bool Live => invalid || config?.Live == true;
    internal static bool Enabled => invalid || config != null;
    internal static TransferConfig? Active => invalid ? null : config;
    private static readonly object Gate = new();

    internal static void Start(bool requiresProvider) {
        lock (Gate) {
            Stop();
            PersonalCandidate = TShock.ServerSideCharacterConfig.Settings.EnablePersonalSscCandidate;
            required = requiresProvider;
            invalid = required;
            if (!required) sessionEpoch = new();
        }
    }

    internal static IDisposable Install(TransferConfig policy) {
        lock (Gate) {
            if (!required || config != null) throw new InvalidOperationException("账号服务未启用或重复注册");
            invalid = true;
            var next = new DimensionPipe(policy, Lookup, FindSocket, personalCandidate: PersonalCandidate);
            config = policy;
            pipe = next;
            next.Start();
            sessionEpoch = new();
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
            sessionEpoch = null;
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
            if (socket != null) {
                uint origin = pipe.Transit?.TakeOrigin(socket) ?? 0;
                Connections.Add(player, new(socket, grant) { Proxy = grant?.Visit?.Peer ?? (grant == null ? origin : 0) });
            }
            return true;
        }
        catch { return false; }
    }

    // 主城首连可以观察网络选角。没有授权单不等于已证明客户端重新选角。
    internal static bool CanObserveCityJoin(TSPlayer player) {
        if (!PersonalCandidate || Active is not { Live: false } policy ||
            !Connections.TryGetValue(player, out var connection) || connection.Proxy == 0 || connection.Grant != null ||
            !ReferenceEquals(connection.Socket, SocketOf(player.Client.Socket))) return false;
        try {
            return connection.Socket.RemoteEndPoint is System.Net.IPEndPoint remote &&
                DimensionPipe.Matches(connection.Socket, policy.Port, remote.Port);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return false; }
    }

    internal static void CheckAdmissions(UnifierTSL.Servers.ServerContext world) {
        var current = pipe;
        current?.UpdateTransit(world);
        if (world.Main.ServerSideCharacter) current?.CheckAdmissionOnWorld();
    }

    internal static void Leave(TSPlayer player) {
        pipe?.Transit?.Leave(player);
        Connections.Remove(player);
    }

    internal static string? CityGroup(int cityId, string name) {
        var account = TShock.UserAccounts.GetUserAccountByID(cityId);
        return account?.Name == name ? account.Group : null;
    }

    internal static TSPlayer? LocalPlayer(Socket socket) {
        foreach (var item in Connections)
            if (ReferenceEquals(item.Value.Socket, socket)) return item.Key;
        return null;
    }

    internal static SscVisit? Arrival(TSPlayer player) =>
        Connections.TryGetValue(player, out var c) ? c.Grant?.Visit : null;

    internal static bool CurrentPersonalPolicy(TSPlayer player) {
        if (!Enabled) return true;
        if (Active is not { } policy || !Connections.TryGetValue(player, out var c) ||
            c.Proxy == 0 || !ReferenceEquals(c.Socket, SocketOf(player.Client.Socket))) return false;
        if (!policy.Live) return player.Account != null && (c.Grant == null || c.Grant.Identity.CityId == player.Account.ID);
        return c.Grant is { Visit.Personal: true } grant && grant.Identity.Realm == policy.Realm &&
            policy.ResolveGroup(policy.Realm, grant.Identity.CityId, grant.Name) == "superadmin" &&
            TShock.UserAccounts.FindPersonalAccount(policy.Realm, grant.Identity.CityId, grant.Name)?.ID == player.Account?.ID;
    }

    internal static bool SourceMatches(TSPlayer player, SscVisit visit) {
        if (!Connections.TryGetValue(player, out var c) || c.Proxy != visit.Caller ||
            !ReferenceEquals(c.Socket, visit.Socket) ||
            player.Name != visit.Route.Name || !ReferenceEquals(c.Socket, SocketOf(player.Client.Socket))) return false;
        var id = visit.Route.Identity;
        lock (c) {
            if (!ReferenceEquals(player.Account, c.LastAccount) || c.Session != id.Session) return false;
            return Live ? c.Grant?.Identity.CityId == id.CityId && Active?.Outgoing(c.Grant.Identity with { Session = c.Session }).Generation == id.Generation &&
                ReferenceEquals(c.Authorized, player.Account) : player.Account?.ID == id.CityId;
        }
    }

    // 旧授权仍在目标的 used 表。只有未交出角色、仍绑定原连接的源端能换号。
    internal static void RenewAfterCancellation(SscVisit visit) {
        if (visit.Relinquished || visit.Player is not { } player ||
            !Connections.TryGetValue(player, out var c) || c.Proxy != visit.Caller ||
            !ReferenceEquals(c.Socket, visit.Socket)) return;
        lock (c) {
            if (c.Session == visit.Route.Identity.Session && ReferenceEquals(c.LastAccount, visit.Account))
                c.Session = Guid.NewGuid();
        }
    }

    internal static bool TargetMatches(TSPlayer player, SscVisit visit) {
        if (!ReferenceEquals(Arrival(player), visit) || !ReferenceEquals(visit.Socket, SocketOf(player.Client.Socket)) ||
            !visit.Current || player.GetCurrentServer()?.Main.ServerSideCharacter != Live ||
            visit.Revision != player.TravelRevision || visit.Route.Name != player.Name ||
            visit.Account is not UserAccount account || !TShock.UserAccounts.IsCurrentSuperAdmin(account.ID, player.Name))
            return false;
        var id = visit.Route.Identity;
        return Live ? Active?.ResolveGroup(id.Realm, id.CityId, player.Name) == "superadmin" &&
            TShock.UserAccounts.FindPersonalAccount(id.Realm, id.CityId, player.Name)?.ID == account.ID
            : account.ID == id.CityId;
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
                if (grant.Visit is { Personal: true }) {
                    if (Active?.ResolveGroup(grant.Identity.Realm, grant.Identity.CityId, grant.Name) != "superadmin") return false;
                    account = TShock.UserAccounts.FindPersonalAccount(grant.Identity.Realm, grant.Identity.CityId, grant.Name);
                }
                else account = TShock.UserAccounts.ResolveSurvival(grant.Identity.Realm, grant.Identity.CityId,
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
