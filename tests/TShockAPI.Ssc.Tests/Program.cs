using LinqToDB;
using LinqToDB.Data;
using Microsoft.Data.Sqlite;
using TShockAPI;
using TShockAPI.DB;

SQLitePCL.Batteries_V2.Init();
int checks = 0;
void Check(bool pass, string label)
{
    if (!pass) throw new InvalidOperationException(label);
    checks++;
}

// 独立进程内的两个合成服，只有保持打开的连接可见，不读取已有库。
using var first = Open("first");
using var second = Open("second");
static SqliteConnection Open(string name)
{
    var c = new SqliteConnection($"Data Source={name};Mode=Memory;Cache=Shared;Pooling=False");
    c.Open();
    return c;
}
static CharacterManager Store(SqliteConnection c) => new(new DataConnection(ProviderName.SQLiteMS, c.ConnectionString));
static object[] Row(SqliteConnection c, int id)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = "SELECT * FROM tsCharacter WHERE Account=$id";
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    if (!r.Read()) return [];
    var fields = new object[r.FieldCount];
    r.GetValues(fields);
    return fields;
}
TSPlayer Join(int slot, bool direct = true, int missing = -1, Action<SscJoinEvidence>? change = null, bool city = false)
{
    var p = TShock.Players[slot] = new TSPlayer { Index = slot, FinishedHandshake = true };
    DimensionTransfer.Enabled = !direct || city;
    DimensionTransfer.Live = !direct;
    p.LocalCity = city;
    p.World.ServerSideCharacter = !city;
    if (direct) {
        p.RememberJoinAppearance(() => p.TPlayer.hair == 3);
        var e = p.CollectJoin(p.World)!;
        e.RecordHealth(100, 400);
        e.RecordMana(20, 200);
        e.RecordLoadout(2);
        for (int i = 0; i < NetItem.MaxInventory; i++)
            if (i != missing) e.Slot(i, p.TPlayer.Items[i]);
        e.Slot(-1, default);
        e.Slot(NetItem.MaxInventory, default);
        int duplicate = missing == 0 ? 1 : 0;
        e.Slot(duplicate, p.TPlayer.Items[duplicate]);
        change?.Invoke(e);
    }
    p.CaptureJoin(p.World, !direct);
    return p;
}
static bool Login(TSPlayer p, int id, bool bypass, bool transfer = false) =>
    p.BeginCharacterLogin(p.World, new(id, p.Name, bypass ? "superadmin" : "default"),
        bypass ? TShock.Groups.Admin : Group.DefaultGroup, transfer, true, out _);

var db = TShock.CharacterDB = Store(first);
var other = Store(second);
if (args is ["--offline-load"]) {
    // Single-threaded, in-memory only. No sockets, named pipes or external databases.
    DimensionTransfer.PersonalCandidate = true;
    var times = new List<double>();
    foreach (var store in new[] { db, other })
        for (int id = 1; id <= TShock.Players.Length; id++)
            Check(store.SeedInitialData(new UserAccount(id, id == 1 ? "合成甲" : $"模拟{id}")), "初始化");
    var protectedRows = new[] { Row(first, 1), Row(second, 1) };
    for (int round = 0; round < 10; round++) {
        int server = round % 2;
        TShock.CharacterDB = server == 0 ? db : other;
        var world = new UnifierTSL.Servers.ServerContext { ServerSideCharacter = true };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < TShock.Players.Length; i++) {
            var player = Join(i);
            player.World = world;
            if (i != 0) player.Name = $"模拟{i + 1}";
            Check(Login(player, i + 1, i == 0), "登录");
            Check(player.UsesPersonalCharacter == (i == 0), "角色来源");
            if (i > 0 && round >= 2)
                Check(player.TPlayer.Items[0].NetId == 100 + round - 2 + i, "本服上次退出存档");
            player.TPlayer.Items[0] = new(100 + round + i);
        }
        Check(TSPlayer.SaveCharacters(world) == (199, 1, 0), "批量保存");
        foreach (var player in TShock.Players) {
            player!.State = 0;
            Check(player.SaveServerCharacterOnLeave() == (player.Index != 0), "离线保存");
        }
        Check(protectedRows[server].SequenceEqual(Row(server == 0 ? first : second, 1)), "原超管档不变");
        times.Add(watch.Elapsed.TotalMilliseconds);
    }
    times.Sort();
    Console.WriteLine($"PASS offline players=200 rounds=10 stores=2 checks={checks} slots={NetItem.MaxInventory} columns={protectedRows[0].Length} median_ms={(times[4]+times[5])/2:F1} max_ms={times[^1]:F1}");
    return;
}
var account = new UserAccount(1, "合成甲");
Check(db.SeedInitialData(account) && other.SeedInitialData(account), "双服种档");
var original = Row(first, 1);
Check(original.Length > 35, "旧档逐列读取");
var disabled = Join(0);
Check(!DimensionTransfer.PersonalCandidate && Login(disabled, 1, true) && !disabled.UsesPersonalCharacter &&
    disabled.Restores == 1 && disabled.CanSaveServerCharacter, "默认关闭时使用普通 SSC");
Check(!disabled.RestrictPersonalMaterials && disabled.CanUsePaidBlueprint, "默认关闭时超管也按普通档结算");
var oldTransfer = Join(0, false);
Check(Login(oldTransfer, 1, true, true) && oldTransfer.Restores == 1 &&
    !oldTransfer.UsesPersonalCharacter && oldTransfer.CanSaveServerCharacter, "未启用候选的目标服不拦截原生服档");
original = Row(first, 1);
DimensionTransfer.PersonalCandidate = true;
for (int i = 0; i < NetItem.MaxInventory; i++) {
    var missing = Join(0, missing: i);
    Check(!Login(missing, 1, true) && missing.World.Sent == 0 && missing.Restores == 0, $"缺槽 {i}");
}
foreach (var change in new Action<SscJoinEvidence>[] {
    e => e.Slot(-1, new(1)), e => e.RecordHealth(0, 400), e => e.RecordMana(-1, 200), e => e.RecordLoadout(-1), e => e.Appearance = null,
    e => { e.RecordHealth(99, 400); e.RecordHealth(100, 400); },
    e => { e.RecordMana(19, 200); e.RecordMana(20, 200); },
    e => { e.RecordLoadout(0); e.RecordLoadout(2); },
    e => e.Slot(12, new(13, 3, 2, false)), e => e.Slot(50, new(51, 3, 1, true))
}) Check(!Login(Join(0, change: change), 1, true), "缺失或不匹配的选角数据");

var delayed = Join(0);
delayed.TPlayer.Items[20] = new(900);
Check(!Login(delayed, 1, true), "延迟登录背包变化");
delayed = Join(0);
delayed.TPlayer.hair++;
Check(!Login(delayed, 1, true), "延迟登录外观变化");
var personal = Join(0);
Check(Login(personal, 1, true) && personal.UsesPersonalCharacter && personal.Restores == 0, "直连个人");
Check(personal.World.ServerSideCharacter && personal.TPlayer.Items[0].NetId == 1, "同图 SSC 开启");
int before = personal.PlayerData.Copies;
Check(!personal.SaveServerCharacter() && !db.InsertPlayerData(personal, true) &&
    !db.InsertSpecificPlayerData(personal, new(false)) && !db.SyncSeededAppearance(account, personal), "禁止强制写入");
Check(personal.PlayerData.Copies == before, "跳过在复制人物之前");
Check(!personal.TryUploadJoin(out _) && !personal.CanRestoreSsc && personal.Restores == 0, "不假报上传成功");
personal.World = new();
Check(personal.PrivateInventory, "单人档不公开实时物品");
Check(personal.UsesPersonalCharacter && personal.CheckPersonalCharacter(), "换图");
MaterialTests.Personal(personal, Check);
var normal = Join(1);
normal.World = personal.World;
normal.PermissionOverride = false;
Check(Login(normal, 2, true) && normal.CanSaveServerCharacter && normal.TPlayer.Items[0].NetId == 7, "有效拒绝及直连新档");
Check(!normal.PrivateInventory, "本服 SSC 可按原规则查包");
MaterialTests.Server(normal, Check);
normal.TPlayer.Items[0] = new(88);
normal.PermissionOverride = true;
Check(TSPlayer.SaveCharacters(normal.World) == (1, 1, 0), "提权不换档与混合批量保存");
Check(db.GetPlayerData(normal, 2).inventory[0].NetId == 88, "普通档实际写入");
Check(!normal.RestrictPersonalMaterials && normal.CanUsePaidBlueprint, "普通档在线升权不改变物资策略");
normal.FinishedHandshake = personal.FinishedHandshake = false;
normal.State = personal.State = 0;
normal.TPlayer.Items[0] = new(89);
Check(!normal.SaveServerCharacterOnLeave(), "未完成握手不得在退出时保存");
Check(!normal.CanUsePaidBlueprint && !personal.CanUsePaidBlueprint, "离线保存例外不能用于结算");
normal.FinishedHandshake = personal.FinishedHandshake = true;
Check(!personal.SaveServerCharacterOnLeave() && original.SequenceEqual(Row(first, 1)), "个人档离线不写原档");
Check(!normal.CanSaveServerCharacter && !normal.SaveServerCharacter(), "终止时插件仍不能交易或保存");
Check(normal.SaveServerCharacterOnLeave() && db.GetPlayerData(normal, 2).inventory[0].NetId == 89, "终止时保存已核验的普通档");
normal.State = personal.State = 10;
normal.DataWhenJoined.inventory[0] = new(999);
Check(normal.TryUploadJoin(out _) && db.GetPlayerData(normal, 2).inventory[^1].NetId == NetItem.MaxInventory &&
    normal.PlayerData.inventory[0].NetId == 1, "显式上传与恢复同步");
normal.DataWhenJoined = new(false);
Check(!normal.TryUploadJoin(out _), "替换快照拒绝");
normal.Account = new(3, normal.Name);
Check(!normal.SaveServerCharacter() && !normal.CanUsePaidBlueprint, "账号变化");
normal.Account = new(2, normal.Name);
normal.Name = "合成乙";
Check(!normal.CanSaveServerCharacter && !normal.CanUsePaidBlueprint, "角色变化");
normal.Name = "合成甲";
var fresh = Join(1);
Check(!normal.SaveServerCharacter() && !fresh.CanSaveServerCharacter, "槽位复用");
Check(!normal.CanUsePaidBlueprint && !fresh.CanUsePaidBlueprint, "新旧连接不能沿用原结算资格");
personal.PermissionOverride = false;
Check(!personal.CheckPersonalCharacter() && !personal.IsLoggedIn && personal.Disconnects == 1 &&
    personal.Logouts == 1 && !personal.SaveServerCharacter() && !personal.CheckPersonalCharacter(), "撤权只中止一次");
Check(personal.RestrictPersonalMaterials && !personal.CanUsePaidBlueprint, "撤权后离线窗口仍受限");
Check(original.SequenceEqual(Row(first, 1)), "旧档所有列不变");

var untrusted = Join(2);
Check(!Login(untrusted, 1, true, true) && untrusted.World.Sent == 0, "即使收到全部槽，转服也不可信");
var transfer = Join(2, false);
Check(!Login(transfer, 1, true, true) && transfer.World.Sent == 0 && transfer.Restores == 0 &&
    !transfer.CanSaveServerCharacter && original.SequenceEqual(Row(first, 1)), "维度豁免安全拒绝");
Check(!Login(Join(2, false), 99, false, true) && Row(first, 99).Length == 0, "维度缺档");
var a = Join(2, false);
Check(Login(a, 1, false, true) && !a.TryUploadJoin(out _) && a.Restores == 1, "普通转服恢复");
a.TPlayer.Items[0] = new(501);
Check(a.SaveServerCharacter(), "服一保存");
TShock.CharacterDB = other;
var b = Join(2, false);
Check(Login(b, 1, false, true) && b.TPlayer.Items[0].NetId == 7, "服二独立档");
b.TPlayer.Items[0] = new(502);
Check(b.SaveServerCharacter(), "服二保存");
TShock.CharacterDB = db;
var back = Join(2, false);
Check(Login(back, 1, false, true) && back.TPlayer.Items[0].NetId == 501, "返回服一");
back.EndPersonalSession();
Check(!back.CanUsePaidBlueprint && back.CanSaveOnLeave, "开始离线清理后只保留最后保存资格");
var bad = Join(2, false);
bad.FailRestore = true;
Check(!Login(bad, 1, false, true) && !bad.IsLoggedIn && !bad.SaveServerCharacter(), "恢复失败禁止写回");
// 受信主城入口可以独立验证上行，但不能据此断言“已重选”。
var city = Join(3, city: true);
Check(Login(city, 3, true) && city.HasCompleteCityUplink && !city.UsesPersonalCharacter &&
    !city.CanUploadJoin && !city.CanSaveServerCharacter && city.Restores == 0, "主城完整上行只读观察");
Check(city.RestrictPersonalMaterials && !city.CanUsePaidBlueprint, "主城核验的上行个人档");
Check(city.CollectJoin(city.World) == null, "世界请求封口");
city.TPlayer.Items[7] = new(501);
Check(city.CheckPersonalCharacter() && city.HasCompleteCityUplink, "选角后活动不重用首帧物品");
city.Account = new(3, city.Name, "superadmin");
Check(city.CheckPersonalCharacter() && !city.HasCompleteCityUplink, "同号新账号对象不能继承源端证据");
for (int slot = 0; slot < NetItem.MaxInventory; slot++) {
    var incomplete = Join(3, missing: slot, city: true);
    Check(Login(incomplete, 3, true) && !incomplete.HasCompleteCityUplink, $"主城缺槽 {slot} 不授予来源");
}
city = Join(3, city: true);
city.PermissionOverride = true;
Check(Login(city, 3, false) && !city.HasCompleteCityUplink, "主城普通组即使具备权限也不建立来源");
Check(!city.RestrictPersonalMaterials && !city.CanUsePaidBlueprint, "普通非 SSC 维持原行为且不可扣 SSC");
city = Join(3, city: true);
city.PermissionOverride = false;
Check(Login(city, 3, true) && !city.HasCompleteCityUplink, "主城有效拒绝");
city = Join(3, city: true);
Check(Login(city, 3, true, true) && !city.HasCompleteCityUplink, "回城握手禁止重新建立来源");
city = Join(3, city: true);
Check(Login(city, 3, true) && city.HasCompleteCityUplink, "重新选角新会话");
TShock.UserAccounts.Revoked = true;
Check(city.CheckPersonalCharacter(true) && !city.HasCompleteCityUplink && city.IsLoggedIn, "主城持久撤权清除来源不改变主城玩法");
TShock.UserAccounts.Revoked = false;
Check(city.CheckPersonalCharacter(true) && !city.HasCompleteCityUplink, "同次连接升权不恢复来源");
Check(city.RestrictPersonalMaterials && !city.CanUsePaidBlueprint, "主城失去来源许可不能释放已携带物品");
var direct = Join(3);
Check(Login(direct, 3, true), "直连撤权准备");
TShock.UserAccounts.Revoked = true;
direct.SetTemporaryGroup(TShock.Groups.Admin);
Check(!direct.CheckPersonalCharacter(true) && direct.Disconnects == 1, "临时覆盖不能掩盖持久撤权");
TShock.UserAccounts.Revoked = false;
var forged = Join(3);
forged.PermissionOverride = true;
Check(forged.BeginCharacterLogin(forged.World, new(3, forged.Name, "superadmin"), new SuperAdminGroup(),
    false, true, out _) && !forged.UsesPersonalCharacter, "非注册基础组不能冒充超管");
Check(!forged.RestrictPersonalMaterials && forged.CanUsePaidBlueprint, "伪同名组仍然是本服档");
var home = Join(3);
home.World.ServerSideCharacter = false;
Check(Login(home, 1, true) && !home.UsesPersonalCharacter && home.Restores == 0 && !home.CanSaveServerCharacter, "非 SSC");
var reuse = new SscSession();
reuse.Begin(1, "甲", true, false, false, true);
reuse.Restored();
reuse.Logout();
Check(reuse.Begin(1, "甲", true, true, false, true) == SscSource.Rejected, "同一连接不复用选角证据");
Check(TShock.Log.Errors == 0, "正常路径没有异常");
var granted = Join(4);
granted.PermissionOverride = true;
TShock.ServerSideCharacterConfig.Settings.WarnPlayersAboutBypassPermission = true;
granted.SetTemporaryGroup(TShock.Groups.Admin);
Check(Login(granted, 4, false) && !granted.UsesPersonalCharacter && granted.Warnings == 0 &&
    granted.CanSaveServerCharacter && granted.Restores == 1, "临时超管、岗位、赞助及单独权限不授予豁免");
granted = Join(4);
Check(Login(granted, 4, true) && granted.UsesPersonalCharacter && granted.Warnings == 1 &&
    Row(first, 4).Length == 0, "已核验超级管理员单人分支不要求已有 SSC");
var replacement = Join(4);
Check(!granted.CheckPersonalCharacter() && granted.Logouts == 0 && replacement.Disconnects == 0, "旧槽撤权不影响新连接");
Check(Login(replacement, 4, false) && !replacement.RestrictPersonalMaterials && replacement.CanUsePaidBlueprint,
    "原个人档同槽重连普通 SSC");
DimensionTransfer.SessionEpoch = null;
Check(!replacement.CanUsePaidBlueprint && granted.RestrictPersonalMaterials, "停机禁止结算");
DimensionTransfer.SessionEpoch = new();
Check(!replacement.CanUsePaidBlueprint, "重新加载不能复用旧资格");
var failUpload = Join(5);
Check(Login(failUpload, 5, false), "上传故障准备");
failUpload.FailRestore = true;
Check(!failUpload.TryUploadJoin(out var reason) && reason.Contains("已写入") &&
    failUpload.Disconnects == 1 && !failUpload.CanSaveServerCharacter, "写后恢复失败不再保存");

var kept = Row(first, 1);
var keptOther = Row(second, 1);
TransitTests.Run(Check, () => {
    var player = Join(6, city: true);
    Check(Login(player, 1, true) && player.HasCompleteCityUplink, "本机交接主城来源");
    return player;
}, other);
Check(kept.SequenceEqual(Row(first, 1)) && keptOther.SequenceEqual(Row(second, 1)) &&
    !kept.SequenceEqual(keptOther), "两份不同的旧 SSC 档逐列保持不变");
using var broken = Open("broken");
TShock.CharacterDB = Store(broken);
var writeFail = Join(6);
Check(Login(writeFail, 6, false), "写入故障准备");
using (var cmd = broken.CreateCommand()) {
    cmd.CommandText = "DROP TABLE tsCharacter";
    cmd.ExecuteNonQuery();
}
Check(!writeFail.TryUploadJoin(out _) && writeFail.Restores == 1, "写入失败不触发恢复");
Check(TSPlayer.SaveCharacters(writeFail.World) == (0, 0, 1), "批量保存失败单独计数");
var failedRead = Join(7);
Check(!Login(failedRead, 7, false) && !failedRead.SaveServerCharacter() && failedRead.Restores == 0 &&
    failedRead.World.Sent == 0 && TShock.Log.Errors == 3, "读档错误不得用初始档覆盖");
Check(Login(Join(7), 7, true) && TShock.Log.Errors == 3, "单人路径不查角色表");
Check(!Login(Join(7, false), 7, true, true) && TShock.Log.Errors == 3, "跨服来源不明时读档前中止");
AdmissionTests.Run(Check);
Console.WriteLine($"PASS {checks} checks, {NetItem.MaxInventory} slots, {original.Length} SQLite columns, two in-memory servers plus one failure database.");
