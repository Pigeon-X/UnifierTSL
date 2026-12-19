using Microsoft.Xna.Framework;
using TShockAPI.DB;
using UnifierTSL.Commanding;
using UnifierTSL.Servers;

namespace TShockAPI.Commanding.V2;

internal static class TravelCommand {
    internal enum Kind { Self, Pair, Here }

    internal static CommandOutcome ToPlayer(TSExecutionContext context, TSPlayer mover, TSPlayer target, Kind kind) {
        var executor = context.Executor;
        var anchor = new WorldVisit(target);
        bool Allowed() {
            if (!anchor.Current || !target.Active || target.TPlayer.dead) return false;
            if (kind == Kind.Here) return executor.HasPermission(Permissions.tpothers);
            if (!executor.HasPermission(Permissions.tp)) return false;
            if (kind == Kind.Pair && !executor.HasPermission(Permissions.tpothers)) return false;
            return (target.TPAllow && (kind != Kind.Pair || mover.TPAllow)) || executor.HasPermission(Permissions.tpoverride);
        }
        var actor = context.Player!;
        string by = executor.Name;
        bool silent = executor.HasPermission(Permissions.tpsilent);
        string name = target.Name;
        Vector2? Resolve() => anchor.Current && target.Active && !target.TPlayer.dead
            ? target.TPlayer.Bottom - new Vector2(mover.TPlayer.width / 2f, mover.TPlayer.height) : null;
        return Start(context, mover, anchor.World, Allowed, Resolve, name, () => {
            if (actor != mover)
                mover.SendSuccessMessage(silent || kind == Kind.Here ? $"已传送到 {name}。" : $"{by} 将你传送到 {name}。");
            if (actor != target && anchor.Current && (actor != mover || kind == Kind.Pair || !silent))
                target.SendInfoMessage(actor == mover || silent ? $"{mover.Name} 已传送到你的位置。" : $"{by} 将 {mover.Name} 传送到你的位置。");
        });
    }

    internal static CommandOutcome ToWarp(TSExecutionContext context, TSPlayer mover, Warp warp, bool send) {
        var destination = WorldTeleport.Destination(context.Server!, warp);
        if (destination == null) return CommandOutcome.Error("传送点所在地图不可用。");
        var actor = context.Player;
        var by = context.Executor.Name;
        bool Exists() => warp.Position.X >= 0 && warp.Position.X < destination.Main.maxTilesX &&
            warp.Position.Y >= 0 && warp.Position.Y < destination.Main.maxTilesY &&
            TShock.Warps.Find(warp.WorldID, warp.Name)?.Position == warp.Position;
        bool Allowed() => Exists() && context.Executor.HasPermission(Permissions.warp)
            && (!send || context.Executor.HasPermission(Permissions.tpothers));
        Vector2? Resolve() => Exists() ? new Vector2(warp.Position.X * 16f,
            (warp.Position.Y + 3f) * 16 - mover.TPlayer.height) : null;
        return Start(context, mover, destination, Allowed, Resolve, warp.Name, () => {
            if (actor != mover) mover.SendSuccessMessage($"{by} 将你传送到 {warp.Name}。");
        });
    }

    private static CommandOutcome Start(TSExecutionContext context, TSPlayer mover, ServerContext target,
        Func<bool> allowed, Func<Vector2?> resolve, string name, Action notify) {
        var actor = context.Player;
        var visit = actor == null ? null : new WorldVisit(actor);
        var moverVisit = new WorldVisit(mover);
        bool Valid() => (visit == null || visit.Current) && WorldTeleport.Linked(context.Server, moverVisit.World) &&
            WorldTeleport.Linked(context.Server, target) && allowed();
        void Receipt(string message, Color color) {
            if (!context.Silent && (visit == null || visit.Connected)) context.Executor.SendMessage(message, color);
        }
        Vector2? ResolveOnTarget() => (visit == null || (actor == mover ? visit.Connected : visit.Current)) &&
            allowed() ? resolve() : null;
        WorldTeleport.Move(mover, target, Valid, ResolveOnTarget, () => {
            if (!moverVisit.Connected) return;
            Receipt($"已将 {mover.Name} 传送到 {name}。", Color.LightGreen);
            notify();
        }, () => {
            if (actor != mover || moverVisit.Current)
                Receipt("传送未完成，请确认玩家、地图和落点后重试。", Color.OrangeRed);
        });
        return CommandOutcome.Empty;
    }
}
