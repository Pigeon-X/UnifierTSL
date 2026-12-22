using System.Net.Sockets;
using System.Text.Json;

namespace TShockAPI;

internal sealed partial class DimensionPipe
{
    private static object Reply(string mode) => new {
        Ok = mode is "Server" or "Personal" or "Waiting" or "Ready" or "Applied" or "Pull" or "Aborted",
        Mode = mode
    };

    private static string? Mode(byte[] data) {
        var reply = Parse(data, "Ok", "Mode");
        var mode = reply.GetProperty("Mode").GetString();
        return reply.GetProperty("Ok").GetBoolean() || mode == "Unbound" ? mode : null;
    }

    private object Header(string command, SscRoute route, uint proxy, bool personal) => new {
        Action = config.Unified ? "ssc-peer-session" : "ssc-peer", Command = command, route.Name, route.Attempt, ClientPort = route.Next,
        PeerPort = route.Source, SourcePort = route.Client, Proxy = proxy, Personal = personal, route.Deadline,
        route.Identity.CityId, route.Identity.Realm, route.Identity.Generation, route.Identity.Session
    };

    private SscRoute DecodeHeader(byte[] data, JsonElement request, string name, int port, int peer,
        out string command, out uint proxy) {
        Parse(data, "Action", "Command", "Name", "Attempt", "ClientPort", "PeerPort", "SourcePort",
            "Proxy", "Personal", "Deadline", "CityId", "Realm", "Generation", "Session");
        command = request.GetProperty("Command").GetString() ?? "";
        proxy = request.GetProperty("Proxy").GetUInt32();
        return new(request.GetProperty("Attempt").GetGuid(), name, peer, request.GetProperty("SourcePort").GetInt32(),
            config.Port, port, new(request.GetProperty("CityId").GetInt32(), request.GetProperty("Realm").GetGuid(),
                request.GetProperty("Generation").GetGuid(), request.GetProperty("Session").GetGuid()),
            request.GetProperty("Deadline").GetInt64());
    }

    // TCP 建连返回时宿主可能还未挂接该连接。只等待既有世界回调，不新建轮询任务。
    private Socket? AcceptedSocket(int port, CancellationToken ct)
    {
        long until = Environment.TickCount64 + 300;
        while (true) {
            var socket = findSocket(port);
            if (socket != null) return Matches(socket, config.Port, port) ? socket : null;
            if (Transit == null || Environment.TickCount64 >= until ||
                !Transit.OnWorld(null, () => true, ct)) return null;
        }
    }

    private string PrepareTarget(SscRoute route, Socket socket, uint peer, uint proxy, bool personal, Guid bindingGeneration, CancellationToken ct)
    {
        var visit = new SscVisit(route, socket, peer) { Peer = proxy, BindingGeneration = bindingGeneration };
        if (Transit == null || !Transit.Add(visit)) return "Denied";
        bool issued = false;
        try {
            if (!Transit.OnWorld(null, () => {
                if (!visit.Current || !ReferenceEquals(config, DimensionTransfer.Active)) return false;
                var id = route.Identity;
                string? group = config.Live ? config.ResolveGroup(id.Realm, id.CityId, route.Name)
                    : DimensionTransfer.CityGroup(id.CityId, route.Name);
                if (group == null || config.Live && group is not ("superadmin" or "default")) return false;
                visit.Personal = group == "superadmin";
                return visit.Personal == personal;
            }, ct)) return "Denied";

            lock (pending) {
                if (!visit.Current || stop.IsCancellationRequested || ct.IsCancellationRequested ||
                    !ReferenceEquals(socket, findSocket(route.Next)) || !Matches(socket, config.Port, route.Next))
                    return "Denied";
                foreach (var key in pending.Where(x => Expired(x.Value.Start)).Select(x => x.Key).ToArray()) pending.Remove(key);
                foreach (var key in used.Where(x => Expired(x.Value)).Select(x => x.Key).ToArray()) used.Remove(key);
                if (used.Count >= 1024 || pending.ContainsKey(route.Next) || used.ContainsKey(route.Identity.Session))
                    return "Denied";
                long start = time.GetTimestamp();
                pending.Add(route.Next, new(route.Name, socket, route.Next, route.Identity with { Generation = bindingGeneration }, start, visit.Personal ? visit : null));
                used.Add(route.Identity.Session, start);
                issued = true;
                return visit.Personal ? "Personal" : "Server";
            }
        }
        finally {
            if (!issued || !visit.Personal) Transit.Remove(visit);
        }
    }

    // 由源端所属世界决定是否需要个人交接。已使用个人来源或真实超管丢失证明均不能降级。
    private bool SelectSource(SscVisit visit, CancellationToken ct)
    {
        var player = DimensionTransfer.LocalPlayer(visit.Socket);
        if (player == null || Transit == null) return false;
        return Transit.OnWorld(player, () => {
            if (!visit.Current || ct.IsCancellationRequested || !ReferenceEquals(config, DimensionTransfer.Active) ||
                !ReferenceEquals(player, DimensionTransfer.LocalPlayer(visit.Socket)) ||
                !player.IsLoggedIn || !player.ConnectionAlive || !player.OwnsSscSession ||
                !Matches(visit.Socket, config.Port, visit.Route.Client) || player.Name != visit.Route.Name)
                return false;
            visit.Personal = player.UsesPersonalCharacter || player.HasCompleteCityUplink ||
                player.Account.Group == "superadmin";
            if (visit.Personal && (!DimensionTransfer.SourceMatches(player, visit) || !player.MayExportPersonal()))
                return false;
            visit.Player = player;
            visit.Account = player.Account;
            visit.Revision = player.TravelRevision;
            return true;
        }, ct);
    }

    private bool CheckSource(SscVisit visit, bool commit, byte[]? frame, CancellationToken ct)
    {
        var player = DimensionTransfer.LocalPlayer(visit.Socket);
        if (player == null || Transit == null) return false;
        return Transit.OnWorld(player, () => {
            var route = visit.Route;
            if (!visit.Current || ct.IsCancellationRequested ||
                !ReferenceEquals(config, DimensionTransfer.Active) ||
                !ReferenceEquals(player, DimensionTransfer.LocalPlayer(visit.Socket)) ||
                !Matches(visit.Socket, config.Port, route.Client) ||
                !DimensionTransfer.SourceMatches(player, visit) || !player.MayExportPersonal()) return false;
            if (!ReferenceEquals(player, visit.Player) || !ReferenceEquals(visit.Account, player.Account) ||
                player.TravelRevision != visit.Revision) return false;
            if (!commit) return visit.Phase is SscPhase.Preparing or SscPhase.Ready;
            return frame != null && visit.Phase == SscPhase.Sending &&
                player.RelinquishPersonal(visit, frame, ct);
        }, ct);
    }

    private bool CheckTarget(SscVisit visit, byte[]? frame, CancellationToken ct)
    {
        var player = visit.Player;
        return player != null && Transit != null && Transit.OnWorld(player, () =>
            visit.Current && !ct.IsCancellationRequested && visit.Phase == SscPhase.Sending &&
            ReferenceEquals(config, DimensionTransfer.Active) &&
            ReferenceEquals(player, DimensionTransfer.LocalPlayer(visit.Socket)) &&
            Matches(visit.Socket, config.Port, visit.Route.Next) &&
            DimensionTransfer.TargetMatches(player, visit) && player.ReceivePersonal(visit, frame, ct), ct,
            // 冷服首次进图可能跨过一秒。只给尚未交出角色的目标预检留余量，
            // 仍受管道总期限、路由期限和所属世界复核约束。
            queueTimeoutMs: frame == null ? 1800 : 850);
    }
}
