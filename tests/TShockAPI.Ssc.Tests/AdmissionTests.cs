using System.Net;
using System.Net.Sockets;
using TShockAPI;

// 不启动管道服务。实际回环套接字只验证已有连接归属，不发送游戏帧或凭据。
internal static class AdmissionTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    internal static void Run(Action<bool, string> check)
    {
        var clock = new Clock();
        var evidence = new SscJoinEvidence(NetItem.MaxInventory, clock) {
            Appearance = () => true
        };
        evidence.RecordHealth(100, 100);
        evidence.RecordMana(20, 20);
        evidence.RecordLoadout(0);
        var data = new PlayerData(false);
        for (int i = 0; i < NetItem.MaxInventory; i++) evidence.Slot(i, data.inventory[i]);
        check(evidence.Matches(data), "完整空槽与未上报槽区分");
        clock.Seconds = 10;
        check(!evidence.Matches(data), "选角证据到期");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var source = new TcpClient();
        source.Connect(endpoint);
        using var target = listener.AcceptSocket();
        int port = ((IPEndPoint)target.RemoteEndPoint!).Port;
        check(DimensionPipe.Matches(target, endpoint.Port, port) &&
            !DimensionPipe.Matches(target, endpoint.Port, endpoint.Port), "仅接受实际回环端口");

        var identity = new TransferIdentity(3, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        string group = "superadmin";
        int calls = 0;
        var config = new TransferConfig(true, endpoint.Port, new HashSet<int> { port }, identity.Realm,
            (_, _, _) => throw new NotSupportedException(), (realm, id, name) => {
                calls++;
                if (realm != identity.Realm || id != 3 || name != "合成甲" || group == "异常")
                    throw new InvalidDataException();
                return group;
            });
        using var pipe = new DimensionPipe(config, (_, _) => null, _ => target, clock, true);
        var grant = new Admission("合成甲", target, port, identity, clock.GetTimestamp());
        check(pipe.Valid(grant, "合成甲", target) && !pipe.Valid(grant, "合成乙", target) &&
            !pipe.Valid(grant, "合成甲", source.Client), "交接绑定角色名及同一套接字");
        clock.Seconds += 10;
        check(!pipe.Valid(grant, "合成甲", target), "交接到期拒绝");

        // 用生产管道的签发入口复核预检和取单。避免为测试开放额外的生产授权入口。
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic;
        var issuer = typeof(DimensionPipe).GetMethod("TryIssue", flags)!;
        bool Issue(DimensionPipe owner, SscAdmission.Request? ticket, TransferIdentity id) =>
            (bool)issuer.Invoke(owner, ["合成甲", target, port, id, ticket, CancellationToken.None])!;
        var preflight = (SscAdmission)typeof(DimensionPipe).GetField("admissions", flags)!.GetValue(pipe)!;
        check(!Issue(pipe, null, identity), "开关开启后缺预检不得签发");
        using (var legacy = new DimensionPipe(config, (_, _) => null, _ => target, clock)) {
            check(Issue(legacy, null, identity) && legacy.Take(target, "合成甲", out var valid) &&
                valid?.Identity == identity && !legacy.Take(target, "合成甲", out _), "默认关闭沿用 v1 单次准入");
        }
        var rejected = preflight.Submit(identity, "合成甲", default);
        check(calls == 0 && rejected.State == SscAdmission.Result.Waiting, "管道不读目标权限");
        check(!Issue(pipe, rejected, identity), "世界尚未预检不能提交");
        pipe.CheckAdmissionOnWorld();
        check(!Issue(pipe, rejected, identity) && !pipe.Take(target, "合成甲", out _), "无个人来源，管道不产生可用准入单");
        check(rejected.State == SscAdmission.Result.Refused && calls == 1, "真实目标超管仍缺少来源，不能提交");
        group = "default";
        var ordinary = preflight.Submit(identity, "合成甲", default);
        preflight.CheckOne();
        check(ordinary.State == SscAdmission.Result.ServerOnly, "普通服档预检通过");
        check(!Issue(pipe, ordinary, identity with { Session = Guid.NewGuid() }), "换 Session 不得利用上一份预检");
        using (var other = new DimensionPipe(config, (_, _) => null, _ => target, clock, true))
            check(!Issue(other, ordinary, identity), "跨实例复用预检拒绝");
        check(Issue(pipe, ordinary, identity) && pipe.Take(target, "合成甲", out var accepted) &&
            accepted?.Identity == identity && !pipe.Take(target, "合成甲", out _), "普通服档可取单一次");
        check(!Issue(pipe, ordinary, identity), "同一 Session 重放拒绝");
        preflight.Cancel(ordinary);
        clock.Seconds += 11;
        check(!Issue(pipe, ordinary, identity), "已消费的预检不能在 Session 冷却后再用");
        foreach (var invalid in new[] { "管理员", "赞助", "异常", "SUPERADMIN", "" }) {
            group = invalid;
            var unknown = preflight.Submit(identity, "合成甲", default);
            preflight.CheckOne();
            check(unknown.State == SscAdmission.Result.Refused, "非标准或失效策略不推断授权");
        }
        var expired = preflight.Submit(identity, "合成甲", default);
        preflight.Cancel(expired);
        group = "default";
        preflight.CheckOne();
        check(expired.State == SscAdmission.Result.Refused, "超时后迟到的世界回调不能重新授权");
        foreach (var bad in new[] { identity with { CityId = 0 }, identity with { Realm = Guid.NewGuid() },
            identity with { Session = Guid.Empty }, identity with { Generation = Guid.Empty } })
            check(preflight.Submit(bad, "合成甲", default).State == SscAdmission.Result.Refused, "无效身份");
        var pending = preflight.Submit(identity, "合成甲", default);
        preflight.Stop();
        check(pending.State == SscAdmission.Result.Refused &&
            preflight.Submit(identity, "合成甲", default).State == SscAdmission.Result.Refused, "卸载清空交接");
    }
}
