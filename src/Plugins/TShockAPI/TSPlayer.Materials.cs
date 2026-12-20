using System.Buffers.Binary;
using TShockAPI.DB;
using UnifierTSL.Servers;

namespace TShockAPI;

public partial class TSPlayer
{
    private readonly object? materialEpoch = DimensionTransfer.SessionEpoch;
    private UserAccount? materialAccount;
    // 主城首连撤权或 /logout 会清除导出许可，但仍携带原物品。只随这条连接释放。
    private bool cityPersonalInventory;
    private bool materialNoticeSent;

    internal bool RestrictPersonalMaterials => cityPersonalInventory || UsesPersonalCharacter ||
        AwaitingPersonal || Ssc.Source == SscSource.Rejected ||
        DimensionTransfer.PersonalCandidate && Ssc.Source is SscSource.Pending or SscSource.Restoring;

    private bool CurrentMaterialSession => materialEpoch != null &&
        ReferenceEquals(materialEpoch, DimensionTransfer.SessionEpoch) && CurrentSlot &&
        GetCurrentServer() is { IsRunning: true } && ConnectionAlive && Active && IsLoggedIn &&
        FinishedHandshake && State == (int)ConnectionState.Complete &&
        ReferenceEquals(materialAccount, Account) && OwnsSscSession && Account.Name == Name;

    /// <summary>
    /// 在所属世界回调内，每次扣料或退料前复核。仅表示当前本服 SSC 具备结算资格。
    /// 仍需校验 WorldVisit.Current、施工和区域权限，且必须确认实际保存成功。
    /// </summary>
    public bool CanUsePaidBlueprint => !RestrictPersonalMaterials && CurrentMaterialSession &&
        CanSaveServerCharacter && !IsBeingDisabled() && !Dead && !TPlayer.dead && !TPlayer.ghost &&
        TPlayer.statLife > 0;

    internal void NotifyMaterialPolicy(ServerContext server)
    {
        if (materialNoticeSent || !(UsesPersonalCharacter || cityPersonalInventory) ||
            !CurrentMaterialSession || GetCurrentServer() != server) return;
        materialNoticeSent = true;
        SendWarningMessage("单人角色请勿丢物，客户端可能扣除物品。公共箱存取和收费蓝图施工暂停，个人仓库及原建造权限保留。");
    }

    // BeforeAllLogic 的首字节是消息号。先于解析、权限豁免、开箱状态修改及原生写入。
    internal bool BlockMaterialPacket(ServerContext server, ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty || packet[0] is not (21 or 31 or 32 or 33 or 69 or 80 or 85 or 90 or 145 or 148 or 155)
            || !RestrictPersonalMaterials) return false;
        if (!CurrentMaterialSession || GetCurrentServer() != server) return true;

        switch (packet[0]) {
            case 21: // SyncItem：只允许原有保留物品的部分拾取，完整拾取走 151。
                return !PartialPickup(server, packet);
            case 90: // SpawnInstancedItem
            case 145: case 148: // 旧版掉落同步
                return true;
            case 85: // QuickStackChests
                RestoreQuickStackSlots(server, packet);
                return true;
            case 33: // 关闭或个人仓库；非零名称长度可借关闭修改原箱名。
                if (packet.Length == 8 && packet[7] == 0 &&
                    BinaryPrimitives.ReadInt16LittleEndian(packet[1..]) is >= -5 and <= -1) return false;
                break;
            // 31 请求内容、32 存取（含取空）、69 名称、80 索引、155 容量。
        }
        if (ActiveChest >= 0 || TPlayer.chest >= 0) {
            if (ActiveChest >= 0) ActiveChest = -1;
            if (TPlayer.chest >= 0) TPlayer.chest = -1;
            if (TPlayer.chest == -1) SendData(PacketTypes.ChestOpen, "", -1);
        }
        return true;
    }

    private bool PartialPickup(ServerContext server, ReadOnlySpan<byte> packet)
    {
        // slot + 两个向量 + stack + prefix + flags + type，flags 的两段扩展可选。
        if (packet.Length < 25 || packet.Length != 25 + ((packet[22] & 4) != 0 ? 5 : 0) +
            ((packet[22] & 8) != 0 ? 1 : 0)) return false;
        int slot = BinaryPrimitives.ReadInt16LittleEndian(packet[1..]);
        if ((uint)slot >= 400 || server.Main.item[slot] is not { active: true } item ||
            item.playerIndexTheItemIsReservedFor != Index) return false;
        int remaining = BinaryPrimitives.ReadInt16LittleEndian(packet[19..]);
        return remaining > 0 && remaining < item.stack && item.prefix == packet[21] &&
            item.type == BinaryPrimitives.ReadInt16LittleEndian(packet[23..]);
    }

    private void RestoreQuickStackSlots(ServerContext server, ReadOnlySpan<byte> packet)
    {
        // 客户端先锁定槽位。完整核对原生 PackQuickStackableItems 的两段网络槽号，
        // 再仅向本人回发服务端原值及 blocked 标记，不从请求构造物品。
        if (packet.Length < 6 || packet[^1] > 1) return;
        int count = BinaryPrimitives.ReadInt32LittleEndian(packet[1..]);
        if (count is < 1 or > 80 || packet.Length != 6 + 2 * count) return;
        var revision = TravelRevision;
        Span<short> slots = stackalloc short[count];
        UInt128 seen = 0;
        for (int i = 0; i < count; i++) {
            short slot = BinaryPrimitives.ReadInt16LittleEndian(packet[(5 + 2 * i)..]);
            int index = slot switch {
                >= 10 and <= 49 => slot - 10,
                >= 700 and <= 739 => slot - 700 + 40, // 虚空袋
                _ => -1
            };
            if (index < 0 || (seen & ((UInt128)1 << index)) != 0) return;
            seen |= (UInt128)1 << index;
            slots[i] = slot;
        }
        foreach (short slot in slots) {
            if (revision != TravelRevision || !CurrentMaterialSession || GetCurrentServer() != server) return;
            SendData(PacketTypes.PlayerSlot, "", Index, slot, 1);
        }
    }
}
