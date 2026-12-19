using Microsoft.Xna.Framework;
using TShockAPI.DB;
using UnifierTSL;
using UnifierTSL.Servers;

namespace TShockAPI;

/// <summary>Optional world group supplied by the active game mode. Other servers keep local commands.</summary>
public interface IWorldTeleport {
    string? Label(ServerContext world);
    bool Start(TSPlayer mover, ServerContext target, Func<Vector2?> resolve, Action arrived, Action failed);
}

/// <summary>A pending request belongs to a character and a visit, even if the player returns to the same map.</summary>
public sealed class WorldVisit(TSPlayer player) {
    private readonly object? account = player.Account;
    private readonly string name = player.Name;
    private readonly long revision = player.TravelRevision;
    public ServerContext World { get; } = player.GetCurrentServer();
    public bool Connected => ReferenceEquals(TShock.Players[player.Index], player) && player.ConnectionAlive &&
        ReferenceEquals(account, player.Account) && player.Name == name;
    public bool Current => Connected && revision == player.TravelRevision && player.GetCurrentServer() == World;
}

public partial class TSPlayer {
    internal long TravelRevision;
}

public static class WorldTeleport {
    public static volatile IWorldTeleport? Provider;

    public static bool Linked(ServerContext? from, ServerContext? to) {
        if (from == null || to == null) return false;
        var provider = Provider;
        return from == to || (provider?.Label(from) != null && provider.Label(to) != null);
    }

    // Selection is by persistent world ID, never launcher order or a guessed suffix.
    internal static IEnumerable<(ServerContext World, string Label)> Maps(ServerContext scope) {
        var provider = Provider;
        if (provider?.Label(scope) == null) {
            yield return (scope, "");
            yield break;
        }
        foreach (var world in UnifiedServerCoordinator.Servers) {
            if (world.IsRunning && provider.Label(world) is { } label) yield return (world, label);
        }
    }

    internal static Warp[] Lookup(Warp[] snapshot, (string Id, string Label)[] maps, string text) {
        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool qualified = parts.Length == 2 && parts[0] is "西" or "中" or "东";
        string name = qualified ? parts[1] : text;
        // Private points are omitted only when listing. Never reveal their locations in ambiguity errors.
        return (from map in maps
                where !qualified || map.Label == parts[0]
                from warp in snapshot
                where warp.WorldID == map.Id && warp.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                select warp).Take(2).ToArray();
    }

    internal static ServerContext? Destination(ServerContext scope, Warp warp) {
        var maps = Maps(scope).Where(m => m.World.Main.worldID.ToString() == warp.WorldID).Take(2).ToArray();
        return maps.Length == 1 ? maps[0].World : null;
    }

    // Delay only by the source dispatch queue. The provider confirms actual client arrival.
    public static void Move(TSPlayer mover, ServerContext target, Func<bool> allowed,
        Func<Vector2?> resolve, Action arrived, Action failed) {
        var visit = new WorldVisit(mover);
        var source = visit.World;
        var provider = Provider;
        void Start() {
            if (!visit.Current || !mover.Active || mover.TPlayer.dead || mover.TPlayer.ghost ||
                !target.IsRunning || !allowed() || !Linked(source, target) || provider != Provider) {
                failed();
                return;
            }
            if (source == target) {
                if (resolve() is Vector2 pos && mover.Teleport(pos.X, pos.Y, 1)) arrived();
                else failed();
                return;
            }
            if (provider == null || !mover.IsLoggedIn ||
                !target.CheckPlayerCanJoinIn(mover.TPlayer, UnifiedServerCoordinator.globalClients[mover.Index], out _) ||
                !provider.Start(mover, target, resolve, arrived, failed)) failed();
        }
        if (source == null || !source.IsRunning) { failed(); return; }
        if (source.Dispatcher.CheckAccess()) Start();
        else {
            try { source.Dispatcher.Post(Start); }
            catch (InvalidOperationException) { failed(); }
        }
    }
}
