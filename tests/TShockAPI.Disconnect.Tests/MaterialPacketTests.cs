using System.Reflection;
using System.Runtime.CompilerServices;
using TShockAPI.Configuration;
using TShockAPI;
using UnifierTSL.Events.Core;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Network;
using UnifierTSL.Servers;

internal static class MaterialPacketTests
{
    // 真实 DLL 和宿主入包结构，固定的合成帧只在同步回调期间借用。
    internal static unsafe void Run(TestPlayer p, ServerContext server, Terraria.Player entity,
        Terraria.RemoteClient socket, Action<bool, string> check)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var onGetData = typeof(MiscHandler).GetMethod("OnGetData", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<ReadonlyEventDelegate<ProcessPacketEvent>>();
        var field = typeof(TSPlayer).GetField("Ssc", flags)!;
        var session = Activator.CreateInstance(field.FieldType)!;
        field.SetValue(p, session);
        var source = field.FieldType.GetProperty("Source", flags)!;
        TShock.Players[p.Index] = p;
        entity.active = true;
        entity.chest = p.ActiveChest = -1;
        socket.State = 10;
        typeof(Terraria.RemoteClient).GetField("_status", flags | BindingFlags.Public)!.SetValue(socket, (int)Terraria.RemoteClient.ConnStatus.Active);
        var receiver = new ClientPacketReceiver(server);
        var sender = new LocalClientSender(p.Index);
        bool Blocked(byte[] bytes, bool viaHub = false)
        {
            fixed (byte* ptr = bytes) {
                var info = new ReceiveBytesInfo(sender, receiver, ptr, ptr + bytes.Length);
                var packet = new ProcessPacketEvent(in info, ProcessPacketEventType.BeforeAllLogic);
                if (viaHub) {
                    NetPacketHandler.ProcessPacketEvent.Invoke(in packet, out bool handled);
                    return handled;
                }
                var args = new ReadonlyEventArgs<ProcessPacketEvent>(in packet);
                onGetData(ref args);
                check(args.Handled == args.StopPropagation, "must stop propagation on deny");
                return args.Handled;
            }
        }
        foreach (var mode in new[] { "Server", "Personal" }) {
            source.SetValue(session, Enum.Parse(source.PropertyType, mode));
            foreach (byte id in new byte[] { 21, 31, 32, 33, 69, 80, 85, 90, 145, 148, 155 })
                check(Blocked([id, 144, 1]) == (mode == "Personal"), $"BeforeAllLogic {mode} {id}");
            foreach (byte id in new byte[] { 5, 17, 34, 79, 82, 151 })
                check(!Blocked([id]), $"unchanged {mode} {id}");
        }
        // 用真实的 Start/Stop、会话和原版网络槽号验证卸载、回包与箱子后备钩子。
        static T Empty<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        var assembly = typeof(TShock).Assembly;
        var transfer = assembly.GetType("TShockAPI.DimensionTransfer")!;
        const BindingFlags statics = BindingFlags.NonPublic | BindingFlags.Static;
        var start = transfer.GetMethod("Start", statics)!.CreateDelegate<Action<bool>>();
        var stop = transfer.GetMethod("Stop", statics)!.CreateDelegate<Action>();
        TShock.ServerSideCharacterConfig = Empty<ServerSideConfig>();
        typeof(ConfigFile<SscSettings>).GetField("settings", flags)!.SetValue(TShock.ServerSideCharacterConfig, new SscSettings());
        start(false);
        check(!TShock.ServerSideCharacterConfig.Settings.EnablePersonalSscCandidate, "default off");
        try {
            typeof(TSPlayer).GetField("materialEpoch", flags)!.SetValue(p, transfer.GetProperty("SessionEpoch", statics)!.GetValue(null));
            entity.name = "合成";
            entity.statLife = 100;
            p.Account = new() { ID = 1, Name = entity.name };
            typeof(TSPlayer).GetField("materialAccount", flags)!.SetValue(p, p.Account);
            field.FieldType.GetField("account", flags)!.SetValue(session, 1);
            field.FieldType.GetField("character", flags)!.SetValue(session, entity.name);
            p.IsLoggedIn = p.FinishedHandshake = true;
            p.IsDisabledForSSC = p.IsDisabledForBannedWearable = p.IsDisabledForStackDetection = p.IsDisabledPendingTrashRemoval = false;
            typeof(ServerContext).GetProperty("IsRunning")!.SetValue(server, true);
            var main = Empty<Terraria.MainSystemContext>();
            typeof(ServerContext).GetField("Main")!.SetValue(server, main);
            main.ServerSideCharacter = true;
            int bank = Terraria.ID.PlayerItemSlotID.Bank4_0;
            check(bank == 700 && Terraria.Main.maxItems == 400, "native network layout");
            byte[] stack = [85, 2, 0, 0, 0, 10, 0, (byte)bank, (byte)(bank >> 8), 1];
            check(Blocked(stack) && p.Sent != null && p.Sent.SequenceEqual([(5, p.Index, 10, 1), (5, p.Index, bank, 1)]),
                "quick stack only sends correction to owner");
            check(!Blocked([33, 251, 255, 0, 0, 0, 0, 0]) && Blocked([33, 255, 255, 0, 0, 0, 0, 1]),
                "bank vs rename on close");
            var detach = typeof(MiscHandler).GetMethod("DetachPacketHandler", statics)!.CreateDelegate<Action>();
            for (int i = 0; i < 2; i++) {
                NetPacketHandler.ProcessPacketEvent.Register(onGetData, default);
                check(Blocked([31, 0, 0, 0, 0], true), "registered packet guard");
                detach();
                check(!Blocked([31, 0, 0, 0, 0], true), "unregistered packet guard");
            }
            var bouncerType = assembly.GetType("TShockAPI.Bouncer")!;
            var bouncer = RuntimeHelpers.GetUninitializedObject(bouncerType);
            bool ChestHook(string method, params object[] tail)
            {
                var hook = bouncerType.GetMethod(method, flags)!;
                var context = RuntimeHelpers.GetUninitializedObject(hook.GetParameters()[1].ParameterType);
                context.GetType().GetField("root")!.SetValue(context, server);
                return (bool)hook.Invoke(bouncer, [null, context, ..tail])!;
            }
            check(!ChestHook("OnQuickStack", p.Index, Empty<Terraria.Item>(), 0), "quick stack fallback");
            check(!ChestHook("OnChestCraftRequest", Empty<Terraria.Chest>(), p.Index), "craft from world chest");
            check(!p.CanUsePaidBlueprint, "personal blocked");
            var newItem = new byte[25];
            newItem[0] = 21;
            newItem[1] = 144;
            newItem[2] = newItem[19] = newItem[23] = 1;
            check(Blocked(newItem), "full drop frame");
            p.ActiveChest = entity.chest = 1;
            check(Blocked([32, 1, 0, 0, 0, 0, 0, 0, 0]) && p.Sent![^1] == (33, -1, 0, 0) &&
                p.ActiveChest == -1 && entity.chest == -1, "withdraw from public chest");
            foreach (int first in new[] { Terraria.ID.PlayerItemSlotID.Bank1_0, Terraria.ID.PlayerItemSlotID.Bank2_0,
                Terraria.ID.PlayerItemSlotID.Bank3_0, Terraria.ID.PlayerItemSlotID.Bank4_0 })
                check(!Blocked([5, (byte)p.Index, (byte)first, (byte)(first >> 8), 1, 0, 0, 1, 0, 0]), "private bank");
            source.SetValue(session, Enum.Parse(source.PropertyType, "Server"));
            check(p.CanUsePaidBlueprint, "ordinary server SSC eligible");
            var visit = new WorldVisit(p);
            check(visit.Current, "current visit");
            typeof(TSPlayer).GetField("TravelRevision", flags)!.SetValue(p, 2L);
            check(!visit.Current && p.CanUsePaidBlueprint, "returning to map requires fresh construction request");
            stop();
            check(!p.CanUsePaidBlueprint, "unloaded");
            start(false);
            check(!p.CanUsePaidBlueprint, "stale player after reload");
        }
        finally {
            stop();
            TShock.Players[p.Index] = null;
        }
    }
}
