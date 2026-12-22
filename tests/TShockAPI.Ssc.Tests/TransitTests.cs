using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using TShockAPI;
using TShockAPI.DB;

// 真实 Windows 管道、TCP 回环和生产交接代码。两个模拟宿主由本线程逐个驱动已有世界回调。
internal static class TransitTests
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, int size,
        IntPtr read, out int available, IntPtr remaining);

    private sealed class Link : IDisposable
    {
        private readonly TcpClient proxy = new();
        public readonly Socket Server;
        public readonly int Port, Client;
        public Link()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            proxy.Connect(endpoint);
            Server = listener.AcceptSocket();
            Port = endpoint.Port;
            Client = ((IPEndPoint)Server.RemoteEndPoint!).Port;
        }
        public void Dispose() { proxy.Dispose(); Server.Dispose(); }
    }

    internal static void Run(Action<bool,string> check, Func<TSPlayer> joinCity, CharacterManager other)
    {
        int reads = 0;
        uint Growing(byte[]? data, ref int size, int family)
        {
            reads++;
            if (data == null) { size = 28; return 122; }
            if (reads == 2) { size = 52; return 122; }
            return 0;
        }
        check(SscLocalPeer.ReadSnapshot(2, Growing, out int capacity) is { Length: 52 } &&
            reads == 3 && capacity == 52, "连接增长只采用最后一次完整快照");
        foreach (var result in new[] { 0u, 5u, 122u }) {
            reads = 0;
            uint FailedRead(byte[]? data, ref int size, int family)
            {
                reads++;
                size += 56;
                return data == null ? 122 : result;
            }
            check(SscLocalPeer.ReadSnapshot(23, FailedRead, out _) == null &&
                reads == (result == 122 ? 4 : 2), "长度异常、读取失败或持续增长时拒绝 " + result);
        }
        using var a = new Link();
        using var b = new Link();
        using var c = new Link();
        var first = TShock.CharacterDB;
        uint pid = (uint)Environment.ProcessId;
        check(SscLocalPeer.Owns(pid, a.Client, a.Port) && SscLocalPeer.Owns(pid, a.Port, a.Client) &&
            !SscLocalPeer.Owns(pid + 1, a.Port, a.Client) && !SscLocalPeer.Owns(pid, a.Port, b.Client),
            "双向真实回环的 PID 与端口");
        var realm = Guid.NewGuid();
        var generation = Guid.NewGuid();
        var identity = new TransferIdentity(1, realm, generation, Guid.NewGuid());
        string group = "superadmin";
        TransferConfig Config(Link local, bool live, params Link[] peers) => new(live, local.Port,
            peers.Select(p => p.Port).ToHashSet(), realm, (_, _, _) => Task.FromResult<Guid?>(generation),
            (_, _, _) => group);
        int grantReads = 0;
        Guid? allowed = generation;
        var home = Config(a, false, b) with { Verify = (_, _, _) => throw new Exception("主城不查 Bot") };
        var live = Config(b, true, a, c) with { Verify = (_, _, _) => { grantReads++; return Task.FromResult(allowed); } };
        var sky = Config(c, true, b);
        var open = sky with { RequireBinding = false, Verify = home.Verify };
        var free = open.Outgoing(identity);
        check(open.Admit("合成甲", free, default).Result == free.Generation, "开放子服不查 Bot");
        check(live.Admit("合成甲", free, default).Result == generation, "开放子服不能代替目标服绑定");
        check(live.Admit("合成甲", identity with { Generation = Guid.NewGuid() }, default).Result == null,
            "受限服之间不沿用已替换的绑定");
        grantReads = 0;
        home = home with { Unified = true };
        live = live with { Unified = true, Verify = home.Verify };
        sky = sky with { Unified = true, Verify = home.Verify };
        bool mismatch = false, malformed = false;
        using var source = new DimensionPipe(home, (_, _) => identity,
            port => port == a.Client ? a.Server : null, personalCandidate: true);
        using var target = new DimensionPipe(live, (_, _) => identity,
            port => port == b.Client ? b.Server : null, personalCandidate: true);
        using var third = new DimensionPipe(sky, (_, _) => identity,
            port => port == c.Client ? c.Server : null, personalCandidate: true);
        third.Start();
        source.Start();
        target.Start();
        TSPlayer? city = null;
        var guest = new TSPlayer { Index = 7 };
        var visitor = new TSPlayer { Index = 5 };
        void Select(TransferConfig config)
        {
            TShock.CharacterDB = ReferenceEquals(config, sky) ? other : first;
            DimensionTransfer.Active = config;
            DimensionTransfer.Live = config.Live;
        }
        int stallTargetMs = 0;
        var attempt = Guid.NewGuid();
        Link from = a, to = b;
        JsonElement Request(string action)
        {
            using var pipe = new NamedPipeClientStream(".", $"PigeonUTSL-Transfer-v1-{from.Port}",
                PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(1500);
            object request = action == "ssc-origin" ? new { Action = action, ClientPort = a.Client } :
                new { Action = action, Name = "合成甲", ClientPort = from.Client, PeerPort = to.Port,
                    TargetPort = to.Client, Attempt = attempt };
            pipe.Write(JsonSerializer.SerializeToUtf8Bytes(request));
            pipe.WriteByte(10);
            long end = Environment.TickCount64 + 4000;
            bool answered = false;
            using var reader = new StreamReader(pipe);
            while (true) {
                while (true) {
                    if (!PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out int bytes, IntPtr.Zero) ||
                        Environment.TickCount64 > end) throw new InvalidOperationException(action + " 本机管道未响应");
                    if (bytes > 0) break;
                    Select(home);
                    if (city != null) source.UpdateTransit(city.World);
                    Select(live);
                    if (action != "ssc-commit" || Environment.TickCount64 >= end - 4000 + stallTargetMs)
                        target.UpdateTransit(guest.World);
                    Select(sky);
                    third.UpdateTransit(visitor.World);
                }
                using var result = JsonDocument.Parse(reader.ReadLine()!);
                var json = result.RootElement;
                if (json.TryGetProperty("Challenge", out var challenge)) {
                    check(!answered && challenge.GetGuid() == attempt && json.GetProperty("Source").GetInt32() == from.Port &&
                        json.GetProperty("Client").GetInt32() == from.Client && json.GetProperty("Target").GetInt32() == to.Port &&
                        json.GetProperty("Next").GetInt32() == to.Client && json.GetProperty("Realm").GetGuid() == realm &&
                        json.GetProperty("CityId").GetInt32() == 1 && json.GetProperty("Commit").GetBoolean() == (action == "ssc-commit"),
                        "统一会话绑定来源、目标、账号、阶段和尝试号");
                    answered = true;
                    if (to != a) grantReads++;
                    Guid? value = to == a ? generation : allowed;
                    if (malformed) pipe.Write("{}"u8);
                    else pipe.Write(JsonSerializer.SerializeToUtf8Bytes(new { Attempt = mismatch ? Guid.NewGuid() : attempt,
                        Grant = value ?? Guid.Empty, Commit = action == "ssc-commit", Unbound = value == null }));
                    pipe.WriteByte(10);
                    continue;
                }
                return json.Clone();
            }
        }
        void Expect(string action, string mode)
        {
            var response = Request(action);
            string? actual = response.TryGetProperty("Mode", out var field) ? field.GetString() : null;
            check(actual == mode && response.GetProperty("Ok").GetBoolean() == (mode is not ("Stay" or "Denied" or "Unbound")),
                $"{action} 应为 {mode} 实为 {actual}");
        }
        check(Request("ssc-origin").GetProperty("Ok").GetBoolean(), "主城首次标记");
        check(!Request("ssc-origin").GetProperty("Ok").GetBoolean(), "禁止重复主城标记");
        check(source.Transit!.TakeOrigin(a.Server) == pid && source.Transit.TakeOrigin(a.Server) == 0, "标记一次消费");

        void NewCity()
        {
            Select(home);
            city = joinCity();
            city.Socket = a.Server;
            city.Identity = identity = identity with { Session = Guid.NewGuid() };
            attempt = Guid.NewGuid();
        }
        void Prepare()
        {
            NewCity();
            Expect("handoff-ssc", "Personal");
            Expect("ssc-ready", "Waiting");
            check(target.Take(b.Server, "合成甲", out var admission) && admission?.Visit != null &&
                !target.Take(b.Server, "合成甲", out _), "目标连接仅能取单一次");
            guest = TShock.Players[7] = new() { Index = 7, Visit = admission!.Visit, Socket = b.Server, State = 2 };
            Select(live);
            guest.CaptureJoin(guest.World, true);
            check(guest.PreparePersonal(guest.Visit!, new UserAccount(1, guest.Name, "superadmin"), TShock.Groups.Admin)
                && guest.World.Sent == 0 && !guest.IsLoggedIn && guest.Account == null, "仅预检，不登录、不发 7");
            Expect("ssc-ready", "Ready");
        }

        Select(home);
        city = TShock.Players[6] = new TSPlayer { Index = 6, Socket = a.Server, PermissionOverride = true,
            Account = new(1, "合成甲"), IsLoggedIn = true };
        city.World.ServerSideCharacter = false;
        city.Ssc.Begin(1, city.Name, false, false, true, false);
        city.SetTemporaryGroup(TShock.Groups.Admin);
        group = "default";
        allowed = null;
        Expect("handoff-ssc", "Unbound");
        check(grantReads == 1 && !target.Take(b.Server, city.Name, out _), "无绑定不发放入服凭据");
        allowed = generation;
        attempt = Guid.NewGuid();
        Expect("handoff-ssc", "Server");
        check(grantReads == 2, "普通玩家仅向维度请求一次授权");
        check(target.Take(b.Server, city.Name, out var normal) && normal is { Visit: null }, "临时组和权限不附人物");
        mismatch = true;
        attempt = Guid.NewGuid();
        Expect("handoff-ssc", "Denied");
        mismatch = false;
        group = "superadmin";
        attempt = Guid.NewGuid();
        identity = identity with { Session = Guid.NewGuid() };
        Expect("handoff-ssc", "Denied");
        check(city.IsLoggedIn && city.TPlayer.Items[0].NetId == 1, "普通来源不能进入目标个人分支");
        NewCity();
        city!.PermissionOverride = false;
        Expect("handoff-ssc", "Denied");
        NewCity();
        group = "default";
        Expect("handoff-ssc", "Denied");
        group = "superadmin";
        NewCity();
        city!.Identity = identity with { Session = Guid.NewGuid() };
        Expect("handoff-ssc", "Denied");

        Prepare();
        Expect("ssc-abort", "Aborted");
        guest.ExpirePersonal(Environment.TickCount64);
        check(guest.Disconnects == 1 && !guest.AwaitingPersonal && city!.TPlayer.Items[0].NetId == 1 &&
            city.IsLoggedIn, "取消只清目标");
        Expect("ssc-commit", "Denied");

        // 已撤销的交接号和尝试均不可复用，同一个主城连接可以立即重新申请。
        var spent = identity;
        identity = city!.Identity!;
        check(identity.Session != spent.Session, "已确认撤销后源端换发交接号");
        Expect("handoff-ssc", "Denied");
        attempt = Guid.NewGuid();
        Expect("handoff-ssc", "Personal");
        Expect("ssc-abort", "Aborted");
        check(!target.Take(b.Server, city.Name, out _), "未进图撤销不残留授权");
        attempt = Guid.NewGuid();
        Expect("handoff-ssc", "Denied");

        Prepare();
        malformed = true;
        Expect("ssc-commit", "Stay");
        malformed = false;
        guest.ExpirePersonal(Environment.TickCount64);
        check(city!.IsLoggedIn && !guest.IsLoggedIn && guest.World.Sent == 0, "不完整会话回执取消预留，源服保留角色");

        foreach (var changed in new Guid?[] { null, Guid.NewGuid() })
        {
            Prepare();
            allowed = changed;
            Expect("ssc-commit", "Stay");
            guest.ExpirePersonal(Environment.TickCount64);
            check(city!.IsLoggedIn && city.TPlayer.Items[0].NetId == 1 && guest.World.Sent == 0 && !guest.IsLoggedIn,
                "提交前解绑或重新绑定保留源角色");
            allowed = generation;
        }

        Prepare();
        guest.PermissionOverride = false;
        Expect("ssc-commit", "Stay");
        guest.ExpirePersonal(Environment.TickCount64);
        check(city!.IsLoggedIn && guest.World.Sent == 0 && !guest.IsLoggedIn, "目标撤权留原服");

        Prepare();
        city!.TravelRevision++;
        Expect("ssc-commit", "Stay");
        check(city.IsLoggedIn && city.TPlayer.Items[0].NetId == 1, "换图拒交");
        Prepare();
        city!.PermissionOverride = false;
        Expect("ssc-commit", "Stay");
        check(city.IsLoggedIn && city.TPlayer.Items[0].NetId == 1, "源服撤权拒交");

        Prepare();
        guest.ConnectionAlive = false;
        target.Transit!.Leave(guest);
        guest.ExpirePersonal(Environment.TickCount64);
        Expect("ssc-commit", "Stay");
        check(city!.IsLoggedIn && !guest.IsLoggedIn && guest.World.Sent == 0, "目标断开留原服");
        Prepare();
        city!.ActiveChest = 3;
        Expect("ssc-commit", "Stay");
        check(city.IsLoggedIn, "打开世界箱时不取人物");
        Prepare();
        city!.TPlayer.Items[2] = new(-1);
        Expect("ssc-commit", "Stay");
        check(city.IsLoggedIn && city.TPlayer.Items[2].NetId == -1, "源端编码校验失败保持原人物");
        Prepare();
        guest.FailRestore = true;
        Expect("ssc-commit", "Denied");
        check(!city!.IsLoggedIn && !guest.IsLoggedIn && guest.Synced == 0 && !guest.CanSaveServerCharacter,
            "提交后目标应用失败不得复制回退");
        Prepare();
        guest.Post = () => guest.PermissionOverride = false;
        Expect("ssc-commit", "Denied");
        check(!city!.IsLoggedIn && !guest.IsLoggedIn && guest.World.Sent == 0 && guest.Synced == 0 &&
            guest.TPlayer.Items.All(i => i.NetId == 0) && city.TPlayer.Items.All(i => i.NetId == 0),
            "登录钩子否决不下发、不恢复副本");

        Prepare();
        Expect("ssc-commit", "Applied");
        guest.ExpirePersonal(long.MaxValue);
        city!.ExpirePersonal(long.MaxValue);
        check(guest.Disconnects == 1 && city.Disconnects == 1 && !guest.IsLoggedIn && guest.Logouts == 1 && !guest.UsesPersonalCharacter &&
            !guest.CanSaveServerCharacter && guest.TPlayer.Items.All(i => i.NetId == 0), "丢失提交回执后两端不能挂起");
        Prepare();
        city!.TPlayer.Items[349] = new(901, 9, 2, true);
        city.TPlayer.Items[0] = default;
        city.TPlayer.usedAmbrosia = true;
        city.TPlayer.CurrentLoadoutIndex = 1;
        var expected = city.TPlayer.Items.ToArray();
        stallTargetMs = 1100;
        Expect("ssc-commit", "Applied");
        stallTargetMs = 0;
        check(!city.IsLoggedIn && city.Logouts == 1 && city.TPlayer.Items.All(i => i.NetId == 0) &&
            city.Ssc.Source == SscSource.Rejected && !city.MayExportPersonal(), "交出后清空且不能二次导出");
        check(city.RestrictPersonalMaterials && guest.RestrictPersonalMaterials &&
            !city.CanUsePaidBlueprint && !guest.CanUsePaidBlueprint, "交接两端物资限制");
        check(guest.PrivateInventory, "交接后的个人角色不允许查实时物品");
        check(guest.UsesPersonalCharacter && guest.IsLoggedIn && guest.Completed == 1 && guest.Synced == 1 &&
            guest.World.Sent == 1 && guest.TPlayer.usedAmbrosia && guest.TPlayer.CurrentLoadoutIndex == 1 &&
            guest.TPlayer.Items.SequenceEqual(expected), "仅交付当前 350 槽、永久属性和套装");
        check(!guest.CanSaveServerCharacter && !guest.TryUploadJoin(out _) && !guest.SaveServerCharacter() &&
            guest.BlockEarlyCharacter(5) && !guest.BlockEarlyCharacter(8), "不落盘、早到物品隔离");
        Expect("ssc-commit", "Denied");
        Expect("handoff-ssc", "Denied");
        guest.State = 10;
        guest.ExpirePersonal(long.MaxValue);
        check(!guest.BlockEarlyCharacter(5) && guest.MayExportPersonal(), "完全登录后才可再次交接");
        // 在三个独立监听端点上切换，模拟主城 → 生存 → 苍穹 → 生存 → 主城。
        // 回程重用测试回环以隔离会话检查，每次必须重新取单，换入新的玩家对象。
        void Go(TSPlayer owner, TSPlayer next, DimensionPipe destination, TransferConfig policy)
        {
            attempt = Guid.NewGuid();
            owner.Identity = identity = identity with { Session = Guid.NewGuid() };
            var items = owner.TPlayer.Items.ToArray();
            Expect("handoff-ssc", "Personal");
            check(destination.Take(to.Server, next.Name, out var admission) && admission?.Visit != null,
                "同为 SSC 也必须一次性准入");
            Select(policy);
            next.Visit = admission!.Visit;
            next.CaptureJoin(next.World, true);
            check(next.PreparePersonal(next.Visit!, new(1, next.Name, "superadmin"), TShock.Groups.Admin),
                "两 SSC 个人准入");
            check(next.RestrictPersonalMaterials && !next.CanUsePaidBlueprint, "预检至实际交付之间受限");
            Expect("ssc-ready", "Ready");
            Expect("ssc-commit", "Applied");
            Select(policy);
            next.State = 10;
            next.ExpirePersonal(long.MaxValue);
            check(owner.RestrictPersonalMaterials && next.RestrictPersonalMaterials && !next.CanUsePaidBlueprint,
                "两 SSC 换服完成后仍按个人档限制");
            check(next.World.ServerSideCharacter && next.MayExportPersonal() && !next.CanSaveServerCharacter &&
                !next.SaveServerCharacter() && next.TPlayer.Items.SequenceEqual(items) && next.TPlayer.usedAmbrosia &&
                !owner.IsLoggedIn && owner.TPlayer.Items.All(i => i.NetId == 0), "跨 SSC 不覆盖服档、不复制回退");
        }
        from = b;
        to = c;
        visitor = TShock.Players[5] = new TSPlayer { Index = 5, Socket = c.Server, State = 2 };
        guest.TPlayer.Items[24] = new(61, 4);
        Go(guest, visitor, third, sky);
        from = c;
        to = b;
        guest = TShock.Players[7] = new TSPlayer { Index = 7, Socket = b.Server, State = 2 };
        visitor.TPlayer.Items[216] = new(85, 8);
        Go(visitor, guest, target, live);
        from = b;
        to = a;
        attempt = Guid.NewGuid();
        guest.Identity = identity = identity with { Session = Guid.NewGuid() };
        city = TShock.Players[6] = new TSPlayer { Index = 6, Socket = a.Server, State = 2 };
        city.World.ServerSideCharacter = false;
        guest.TPlayer.Items[130] = new(112, 7);
        allowed = null; // 解绑后仍可回城，原服、目标主城均不应查询绑定。
        Expect("handoff-ssc", "Personal");
        check(source.Take(a.Server, city.Name, out var back) && back?.Visit != null, "回城须新凭据");
        Select(home);
        city.Visit = back!.Visit;
        city.CaptureJoin(city.World, true);
        check(city.PreparePersonal(city.Visit!, new(1, city.Name, "superadmin"), TShock.Groups.Admin), "主城回程预检");
        Expect("ssc-ready", "Ready");
        Expect("ssc-commit", "Applied");
        Select(home);
        city.State = 10;
        check(!guest.IsLoggedIn && city.UsesPersonalCharacter && city.MayExportPersonal() &&
            !city.HasCompleteCityUplink && city.TPlayer.Items[130].Stack == 7 &&
            city.TPlayer.Items[349].NetId == 901 && city.TPlayer.Items[24].NetId == 61 &&
            city.TPlayer.Items[216].Stack == 8 && !city.CanSaveServerCharacter,
            "已授权 SSC 回非 SSC 主城，保持变化、不重建首次来源");
        check(city.RestrictPersonalMaterials && !city.CanUsePaidBlueprint, "非 SSC 回城沿用个人限制");
        city.Policy = false;
        check(!city.CheckPersonalCharacter(true) && !city.IsLoggedIn &&
            city.TPlayer.Items.All(i => i.NetId == 0), "目标映射撤销清空");
        city.EndPersonalSession();
        check(!city.MayExportPersonal(), "断开后不能再次发出");
        var old = new SscVisit(new(Guid.NewGuid(), "合成甲", a.Port, a.Client, b.Port, b.Client,
            identity, Environment.TickCount64), a.Server, pid);
        check(!old.Current && !source.Transit.Add(old) && !old.Move(SscPhase.Preparing, SscPhase.Ready), "过期不接受");

        var soon = new SscVisit(old.Route with { Attempt = Guid.NewGuid(), Deadline = Environment.TickCount64 + 30 },
            b.Server, pid) { Personal = true };
        guest = TShock.Players[7] = new TSPlayer { Index = 7, Visit = soon, Socket = b.Server };
        Select(live);
        check(target.Transit!.Add(soon) && guest.PreparePersonal(soon, new(1, guest.Name, "superadmin"),
            TShock.Groups.Admin), "到期前已准备");
        while (soon.Current) target.UpdateTransit(guest.World);
        guest.ExpirePersonal(Environment.TickCount64);
        check(!guest.AwaitingPersonal && !guest.IsLoggedIn && guest.Disconnects == 1 &&
            target.Transit.Find(soon.Route.Attempt, pid) == null, "就绪超时主动清除");

        var bytes = new byte[SscImage.Size];
        var data = new PlayerData(false);
        var synthetic = new TSPlayer();
        data.CopyCharacter(synthetic);
        SscImage.Encode(bytes, data, 0, 0);
        bool Invalid(byte[] image, byte difficulty) {
            try { SscImage.Decode(image, new PlayerData(false), difficulty, out _); return false; }
            catch (InvalidDataException) { return true; }
        }
        check(Invalid(bytes[..^1], 0) && Invalid(bytes, 2), "截断或难度不符");
        bytes[^1] = 2;
        check(Invalid(bytes, 0), "物品标记越界");
        Array.Clear(bytes);
        SscImage.Clear(data);
        check(data.inventory.All(i => i.NetId == 0) && data.hideVisuals!.All(x => !x), "临时数组清零");
        Console.WriteLine("PASS city -> SSC1 -> SSC2 -> SSC1 -> city, local Windows pipes, loopback PID, simulated source/target world callbacks and fail-closed transfer");
    }
}
