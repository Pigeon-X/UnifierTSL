using System.Reflection;
using System.Runtime.CompilerServices;
using Terraria;
using Terraria.ID;
using TrProtocol.NetPackets;
using TShockAPI;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Network;
using UnifierTSL.Servers;

internal static class CritterPacketTests
{
    internal static unsafe void Run(TestPlayer p, ServerContext server, Player player, Action<bool, string> check)
    {
        static T Stub<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        var handler = typeof(GetDataHandlers).GetMethod("HandleCatchNpc", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<ReceivePacket<BugCatching>>();
        var npc = Stub<NPC>();
        npc.width = 16;
        npc.height = 12;
        npc.active = true;
        var net = Stub<Item>();
        net.stack = 1;
        typeof(MainSystemContext).GetField("npc")!.SetValue(server.Main, new NPC[] { npc });
        typeof(MainSystemContext).GetField("player")!.SetValue(server.Main, new Player[] { player });
        typeof(Player).GetField("inventory")!.SetValue(player, new Item[59]);
        player.width = 20;
        player.height = 42;
        void Select(int slot)
        {
            var field = typeof(Player).GetField("selectedItemState")!;
            var state = field.GetValue(player)!;
            field.FieldType.GetField("selected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(state, slot);
            field.SetValue(player, state);
        }
        Select(4);
        player.inventory[4] = net;
        player.position = new(1000, 1000);
        p.World = server;
        TShock.Players[p.Index] = p;
        void Expect(bool allow, string label, bool correct = true)
        {
            var info = new ReceiveBytesInfo(new LocalClientSender(p.Index), new ClientPacketReceiver(server), null, null);
            var args = new ReceivePacketEvent<BugCatching>(in info);
            p.Sent!.Clear();
            handler(ref args);
            check((args.HandleMode == PacketHandleMode.Cancel) == !allow && args.StopPropagation == !allow, label);
            check(!allow && correct ? p.Sent.SequenceEqual([(23, 0, 0, 0)]) : p.Sent.Count == 0, label + " resync");
        }
        try {
            foreach (var loot in new[] { ItemID.Worm, ItemID.Goldfish }) {
                npc.catchItem = loot;
                npc.position = new(1020, 1010);
                net.type = ItemID.CopperPickaxe;
                Expect(false, "no net");
                foreach (var kind in new[] { ItemID.BugNet, ItemID.GoldenBugNet, ItemID.FireproofBugNet }) {
                    net.type = kind;
                    foreach (var offset in new[] { 1, -1, 10, -10, 15, 20 }) {
                        npc.position.X = 1000 + 16 * offset;
                        Expect(Math.Abs(offset) == 1, $"loot={loot} net={kind} dx={offset}");
                        check(npc.active, "handler leaves live NPC intact");
                    }
                }
            }
            npc.position = new(1020, 1010);
            // 与原版 ItemCheck_CatchCritters 对齐。普通虫网不能抓熔岩鱼饵。
            int bait = Array.FindIndex(ItemID.Sets.IsLavaBait, value => value);
            check(bait > 0, "OTAPI lava bait table");
            npc.catchItem = checked((short)bait);
            net.type = ItemID.BugNet;
            Expect(false, "ordinary net cannot catch lava bait");
            net.type = ItemID.GoldenBugNet;
            Expect(true, "golden net catches lava bait");
            net.type = ItemID.FireproofBugNet;
            Expect(true, "fireproof net catches lava bait");
            npc.catchItem = ItemID.Worm;
            net.stack = 0;
            Expect(false, "empty stack");
            net.stack = 1;
            Select(58);
            player.inventory[58] = net;
            Expect(true, "cursor net");
            player.dead = true;
            Expect(false, "dead player");
            player.dead = false;
            p.IsDisabledForSSC = true;
            Expect(false, "disabled");
            p.IsDisabledForSSC = false;
            Select(59);
            Expect(false, "unknown slot");
            Select(4);
            npc.position.Y = float.NaN;
            Expect(false, "invalid position");
            npc.position.Y = 1010;
            npc.catchItem = 0;
            Expect(false, "uncatchable");
            npc.active = false;
            Expect(false, "inactive", false);
        }
        finally {
            TShock.Players[p.Index] = null;
        }
    }
}
