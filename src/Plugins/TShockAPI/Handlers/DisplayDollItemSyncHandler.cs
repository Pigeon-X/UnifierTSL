using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using TrProtocol.NetPackets;
using TShockAPI.Extension;
using UnifierTSL.Events.Handlers;

namespace TShockAPI.Handlers
{
    internal class DisplayDollItemSyncHandler : IPacketHandler<TEDisplayDollItemSync>
    {
        public void OnReceive(ref ReceivePacketEvent<TEDisplayDollItemSync> args) {
            var player = args.GetTSPlayer();
            var server = args.LocalReceiver.Server;

            if (!server.TileEntity.ByID.TryGetValue(args.Packet.TileEntityID, out var tileEntity) || tileEntity is not TEDisplayDoll displayDoll) {
                args.HandleMode = PacketHandleMode.Cancel;
                args.StopPropagation = true;
                return;
            }
            // Keep the existing silent protection policy for both inventory and pose edits.
            if (!player.HasBuildPermissionForTileObject(displayDoll.Position.X, displayDoll.Position.Y,
                    TEDisplayDoll.entityTileWidth, TEDisplayDoll.entityTileHeight, false)) {
                // Both inventory and pose changes use the same tile entity packet.
                const int pose = 2;
                if (args.RawData.Length >= 8 && args.RawData[6] == pose)
                    player.SendData(PacketTypes.TEDisplayDollItemSync, "", 255, args.Packet.TileEntityID, 0, pose);
                args.StopPropagation = true;
                args.HandleMode = PacketHandleMode.Cancel;
                return;
            }
        }
    }
}
