using System.Buffers.Binary;
using TShockAPI;

internal static class MaterialTests
{
    private static byte[] Item(short slot, short count, short type)
    {
        byte[] packet = new byte[25];
        packet[0] = 21;
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(1), slot);
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(19), count);
        BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(23), type);
        return packet;
    }

    private static byte[] Stack(params short[] slots)
    {
        byte[] packet = new byte[6 + 2 * slots.Length];
        packet[0] = 85;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1), slots.Length);
        for (int i = 0; i < slots.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(5 + i * 2), slots[i]);
        return packet;
    }

    internal static void Personal(TSPlayer p, Action<bool, string> check)
    {
        bool Denied(byte[] packet) => p.BlockMaterialPacket(p.World, packet);
        check(p.RestrictPersonalMaterials && !p.CanUsePaidBlueprint, "换图仍按个人档");
        var original = p.TPlayer.Items.ToArray();
        int warnings = p.Warnings;
        p.NotifyMaterialPolicy(new());
        check(p.Warnings == warnings, "旧图不得提示");
        p.NotifyMaterialPolicy(p.World);
        p.NotifyMaterialPolicy(p.World);
        check(p.Warnings == warnings + 1, "单人档丢弃风险只提示一次");
        foreach (byte id in new byte[] { 21, 90, 145, 148 }) {
            var packet = Item(400, 1, 7);
            packet[0] = id;
            check(Denied(packet) && Denied([id]), $"新掉落和截断包 {id}");
        }
        p.World.item[9] = new() { active = true, type = 7, stack = 12, playerIndexTheItemIsReservedFor = p.Index };
        check(!Denied(Item(9, 4, 7)) && !Denied([151, 9, 0]), "允许部分拾取和原生移除");
        var changed = Item(9, 3, 7);
        changed[21] = 1;
        check(Denied(changed) && Denied(Item(9, 3, 8)) && Denied(Item(9, 13, 7)) &&
            Denied(Item(9, -1, 7)) && Denied(Item(8, 1, 7)) && Denied(Item(-1, 1, 7)), "禁止改物、增量和非法槽");
        p.World.item[9].playerIndexTheItemIsReservedFor++;
        check(Denied(Item(9, 4, 7)), "非本人保留物品");
        foreach (byte id in new byte[] { 5, 17, 22, 34, 39, 79, 82, 160 })
            check(!Denied([id]), $"个人槽、建造和其它原生处理 {id}");
        for (short bank = -1; bank >= -5; bank--)
            check(!Denied([33, (byte)bank, 255, 0, 0, 0, 0, 0]), "允许关箱或打开个人仓库");
        p.ActiveChest = p.TPlayer.chest = -5;
        foreach (byte id in new byte[] { 31, 32, 33, 69, 80, 155 })
            check(Denied([id, 0, 0, 0, 0, 0, 0, 0]) && Denied([id]), $"公共箱拦截 {id}");
        check(Denied([33, 255, 255, 0, 0, 0, 0, 255]) && Denied([33, 250, 255, 0, 0, 0, 0, 0]),
            "关箱夹带改名及非法负槽");
        check(p.TPlayer.chest == -5 && p.ActiveChest == -5 && p.Replies.Count == 0, "公共箱操作不关闭私人仓库");
        p.ActiveChest = p.TPlayer.chest = 0;
        check(Denied([32, 0, 0, 0, 0, 0, 0, 0, 0]) && p.TPlayer.chest == -1 && p.ActiveChest == -1 &&
            p.Replies.SequenceEqual([(33, -1, 0, 0)]), "取空也受限并收回旧公共箱");
        p.Replies.Clear();
        short[] all = [..Enumerable.Range(10, 40).Concat(Enumerable.Range(700, 40)).Select(i => (short)i)];
        check(Denied(Stack(all)) && p.Replies.SequenceEqual(all.Select(i => (5, p.Index, (int)i, 1))),
            "原生 80 槽完整快捷堆叠");
        p.Replies.Clear();
        var stack = Stack(10, 49, 700, 739);
        check(Denied(stack) && p.Replies.SequenceEqual(new[] { 10, 49, 700, 739 }.Select(i => (5, p.Index, i, 1))),
            "公共快捷堆叠拒绝并只向本人回同步背包与虚空袋");
        p.Replies.Clear();
        p.AfterReply = () => p.TravelRevision++;
        check(Denied(stack) && p.Replies.Count == 1, "回包中切图后续槽位失效");
        p.AfterReply = null;
        p.Replies.Clear();
        foreach (var bad in new byte[][] { Stack(-1), Stack(10, 10), Stack(10, 740), Stack(99),
            Stack(9), Stack(50), Stack(699), stack[..^1], [..stack, 0], [85, 255, 255, 255, 127, 0] })
            check(Denied(bad) && p.Replies.Count == 0, "错误列表不得部分发包");
        check(p.BlockMaterialPacket(new(), stack) && p.Replies.Count == 0, "跨图旧回调不响应");
        p.World.IsRunning = false;
        check(Denied(stack) && p.Replies.Count == 0, "世界停机不响应");
        p.World.IsRunning = true;
        p.ConnectionAlive = false;
        check(Denied(stack) && p.Replies.Count == 0, "离线不发包");
        p.ConnectionAlive = true;
        TShock.Players[p.Index] = new TSPlayer();
        check(Denied(stack) && p.Replies.Count == 0, "换人后绝不发给新连接");
        TShock.Players[p.Index] = p;
        check(p.TPlayer.Items.SequenceEqual(original), "个人物品不改写");
    }

    internal static void Server(TSPlayer p, Action<bool, string> check)
    {
        check(!p.RestrictPersonalMaterials && p.CanUsePaidBlueprint, "普通服档允许原有施工");
        foreach (var packet in new byte[][] { Item(400, 1, 7), [31], [32], [33], [69], [80], Stack(10), [155] })
            check(!p.BlockMaterialPacket(p.World, packet) && p.Replies.Count == 0, "普通档交给原有校验");
        p.FinishedHandshake = false;
        check(!p.CanUsePaidBlueprint, "未收到出生确认不结算");
        p.FinishedHandshake = true;
        p.NotifyMaterialPolicy(p.World);
        check(p.Warnings == 0, "普通角色不提示");
        p.World.IsRunning = false;
        check(!p.CanUsePaidBlueprint, "世界停机");
        p.World.IsRunning = true;
        p.Dead = true;
        check(!p.CanUsePaidBlueprint, "死亡");
        p.Dead = false;
        p.TPlayer.dead = true;
        check(!p.CanUsePaidBlueprint, "实体死亡");
        p.TPlayer.dead = false;
        p.TPlayer.statLife = 0;
        check(!p.CanUsePaidBlueprint, "尚未触发死亡回调");
        p.TPlayer.statLife = 100;
        p.TPlayer.ghost = true;
        check(!p.CanUsePaidBlueprint, "幽灵");
        p.TPlayer.ghost = false;
        p.IsDisabledForStackDetection = true;
        check(!p.CanUsePaidBlueprint, "受限状态");
        p.IsDisabledForStackDetection = false;
        p.ConnectionAlive = false;
        check(!p.CanUsePaidBlueprint, "断开");
        p.ConnectionAlive = true;
        p.Active = false;
        check(!p.CanUsePaidBlueprint, "未激活");
        p.Active = true;
        var account = p.Account;
        p.Account = account with { };
        check(!p.CanUsePaidBlueprint, "同名同号替换账号对象");
        p.Account = account;
        p.World.ServerSideCharacter = false;
        check(!p.CanUsePaidBlueprint, "切到非 SSC");
        p.World.ServerSideCharacter = true;
    }
}
