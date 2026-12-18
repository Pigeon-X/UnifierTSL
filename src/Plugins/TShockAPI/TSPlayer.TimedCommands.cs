using Microsoft.Xna.Framework;
using UnifierTSL.Servers;

namespace TShockAPI;

public partial class TSPlayer
{
    private sealed record Grant(Group Group, long Until);
    private sealed record Effect(ServerContext World, long Until) {
        internal long Next;
    }
    private sealed record Preview(ServerContext World, Rectangle Area, long Until = 0);

    private readonly object commandSync = new();
    private volatile Grant? grant;
    private volatile Effect? effect;
    private Preview? pendingPreview;
    private Preview? displayedPreview;

    internal bool HasTimedCommands => grant != null || effect != null ||
        Volatile.Read(ref pendingPreview) != null || displayedPreview != null;

    // Permission reads can precede the next update. Never extend a grant by a slow tick.
    internal Group? EffectiveTemporaryGroup {
        get {
            var current = tempGroup;
            if (current == null) return null;
            var timed = grant;
            return timed != null && ReferenceEquals(timed.Group, current) &&
                Environment.TickCount64 >= timed.Until ? null : current;
        }
    }

    internal void SetTemporaryGroup(Group? value, int seconds = 0) {
        lock (commandSync) {
            tempGroupTimer?.Stop();
            tempGroupTimer = null;
            grant = value != null && seconds > 0 ? new(value, Environment.TickCount64 + seconds * 1000L) : null;
            tempGroup = value;
        }
    }

    internal void RequestRegionPreview(ServerContext world, Rectangle area) =>
        Interlocked.Exchange(ref pendingPreview, new(world, area));

    internal void CancelWorldCommands() {
        effect = null;
        Interlocked.Exchange(ref pendingPreview, null);
        displayedPreview = null;
    }

    internal void CancelTimedCommands() {
        SetTemporaryGroup(null);
        CancelWorldCommands();
    }

    internal void UpdateTimedCommands(ServerContext world, long now) {
        if (grant is { } timed && now >= timed.Until) {
            bool notify = false;
            lock (commandSync) {
                if (ReferenceEquals(grant, timed)) {
                    if (ReferenceEquals(tempGroup, timed.Group)) {
                        tempGroup = null;
                        notify = true;
                    }
                    grant = null;
                }
            }
            if (notify) SendWarningMessage(GetString("Your temporary group access has expired."));
        }

        if (effect is { } pulse) {
            if (pulse.World != world || now >= pulse.Until) {
                Interlocked.CompareExchange(ref effect, null, pulse);
            }
            else if (now >= pulse.Next) {
                pulse.Next = now + 50;
                SendData(PacketTypes.NpcSpecial, number: Index, number2: 2f);
            }
        }

        if (displayedPreview == null && Volatile.Read(ref pendingPreview) == null) return;
        var request = Interlocked.Exchange(ref pendingPreview, null);
        if (request?.World != world) request = null;
        if (displayedPreview is { } previous) {
            if (previous.World != world) displayedPreview = null;
            else if (request?.Area == previous.Area) {
                displayedPreview = previous with { Until = now + 5000 };
                return;
            }
            else if (request != null || now >= previous.Until) {
                displayedPreview = null;
                SendBoundary(world, previous.Area, false);
            }
        }
        if (request != null) {
            displayedPreview = request with { Until = now + 5000 };
            SendBoundary(world, request.Area, true);
        }
    }

    private void SendBoundary(ServerContext world, Rectangle area, bool highlight) {
        foreach (var point in Utils.EnumerateRegionBoundaries(area)) {
            if (((point.X + point.Y) & 1) != 0 || (uint)point.X >= world.Main.maxTilesX ||
                (uint)point.Y >= world.Main.maxTilesY) continue;
            if (!highlight) {
                SendTileSquareCentered(point.X, point.Y, 1);
                continue;
            }
            ref var tile = ref world.Main.tile[point.X, point.Y];
            var wire = tile.wire();
            tile.wire(true);
            try { SendTileSquareCentered(point.X, point.Y, 1); }
            finally { tile.wire(wire); }
        }
    }
}
