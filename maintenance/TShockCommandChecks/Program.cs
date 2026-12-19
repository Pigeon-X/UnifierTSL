using PacketTypes = TrProtocol.MessageID;
using System.Reflection;
using TShockAPI;
using System.Runtime.CompilerServices;
using UnifierTSL.Servers;
using Microsoft.Xna.Framework;
using Terraria;

var count = 0;
void Check(bool ok, string name) {
    if (!ok) throw new InvalidOperationException(name);
    count++;
}

Terraria.Program.SavePath = AppContext.BaseDirectory;
var player = new ProbePlayer();
var original = new Group("base");
var temporary = new Group("temporary", permissions: "fixture.temporary");
player.Group = original;
var command = typeof(TSPlayer).Assembly.GetType("TShockAPI.Commanding.V2.TempGroupCommand", true)!
    .GetMethod("Execute", BindingFlags.Public | BindingFlags.Static)!;
void Grant(Group group, string duration) => command.Invoke(null, [player, group, duration]);
Grant(temporary, "2s");
Check(player.Group == temporary, "temporary grant is effective");
Check(player.tempGroupTimer == null, "a command still started a background timer");
var world = (ServerContext)RuntimeHelpers.GetUninitializedObject(typeof(ServerContext));
var other = (ServerContext)RuntimeHelpers.GetUninitializedObject(typeof(ServerContext));
player.World = world;
player.TPlayer.active = true;
bool Owns(ServerContext target) => (bool)typeof(MiscHandler)
    .GetMethod("OwnsActivePlayer", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [target, player])!;
Check(Owns(world) && !Owns(other), "only owning world performs per-second updates");
player.TPlayer.active = false;
Check(!Owns(world), "inactive player skipped");
player.TPlayer.active = true;
long now = Environment.TickCount64;
void Call(string name, params object[] args) => typeof(TSPlayer)
    .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, args);
void Tick(long offset) => Call("UpdateTimedCommands", world, now + offset);
Grant(temporary, "1h");
Tick(3000);
Check(player.Group == temporary && player.Warnings == 0, "old deadline cannot end renewal");
Tick(3601000);
Tick(3602000);
Check(player.Group == original && player.Warnings == 1, "restore and notify once");
Grant(temporary, "1h");
var grantField = typeof(TSPlayer).GetField("grant", BindingFlags.NonPublic | BindingFlags.Instance)!;
grantField.SetValue(player, Activator.CreateInstance(grantField.FieldType, temporary, Environment.TickCount64 - 1));
Check(player.Group == original && !player.HasPermission("fixture.temporary"),
    "expired permissions are denied before another update");
Grant(temporary, "1h");
Call("CancelWorldCommands");
Check(player.Group == temporary, "a world transfer preserves the active group");
Grant(temporary, "2s");
Grant(temporary, "");
Tick(5000);
Check(player.Group == temporary && player.Warnings == 1, "untimed replacement has no stale deadline");
Grant(original, "0s");
Check(player.Group == temporary, "zero duration cannot replace an active grant");
Grant(temporary, "2s");
player.tempGroup = original;
Tick(5000);
Check(player.tempGroup == original && player.Warnings == 1, "preserve another plugin's replacement");
player.Whoopie(2);
now = Environment.TickCount64;
Tick(0);
Tick(1);
Tick(51);
Tick(1500);
Tick(2200);
Check(player.Pulses == 3, "50ms cadence, no backlog, bounded duration");
player.Whoopie(2);
Call("CancelWorldCommands");
Tick(100);
Check(player.Pulses == 3, "no effects after transfer");
Grant(temporary, "1h");
player.Whoopie(2);
Call("CancelTimedCommands");
Tick(100);
Check(player.Group == original && player.Pulses == 3, "logout cancels outstanding commands");
var main = (MainSystemContext)RuntimeHelpers.GetUninitializedObject(typeof(MainSystemContext));
typeof(ServerContext).GetField("Main")!.SetValue(world, main);
main.maxTilesX = main.maxTilesY = 400;
main.tile = new TileCollection.DefaultTileCollection(400,400);
var area = new Rectangle(10, 10, 2, 2);
var regions = (TShockAPI.DB.RegionManager)RuntimeHelpers.GetUninitializedObject(typeof(TShockAPI.DB.RegionManager));
main.ActiveWorldFileData = new();
var localId = main.worldID.ToString();
player.Group = new Group("builder", permissions: Permissions.canbuild);
player.HasBeenNaggedAboutLoggingIn = true;
regions.Regions = [new(1, area, "west", "owner", true, "200", 9)];
Check(regions.CanBuild(world, 11, 11, player), "a west region must not block the same coordinates on center");
regions.Regions.Add(new(2, area, "center", "owner", true, localId, 1));
Check(!regions.CanBuild(world, 11, 11, player), "current world still protected");
regions.Regions.Add(new(3, area, "local", "owner", false, localId, 3));
Check(regions.CanBuild(world, 11, 11, player), "only local priorities compete");
player.Group = original;
main.tile[12, 12].wire(true);
Call("RequestRegionPreview", world, area);
Tick(0);
Check(player.Tiles == 4 && player.Wired == 4, "show boundary wire to one player");
Check(!main.tile[10, 10].wire() && main.tile[12, 12].wire(), "restore world wire state");
Call("RequestRegionPreview", world, area);
Tick(4000);
Tick(6000);
Check(player.Tiles == 4, "renew preview without flicker");
Tick(9000);
Tick(10000);
Check(player.Tiles == 8 && player.Wired == 5, "restore preview once at five seconds");
Call("RequestRegionPreview", other, area);
Tick(11000);
Check(player.Tiles == 8, "ignore another world's preview");
Call("RequestRegionPreview", world, area);
Tick(12000);
Call("CancelWorldCommands");
Tick(18000);
Check(player.Tiles == 12, "transfer discards preview without sending old tiles");
player.FailTile = true;
Call("RequestRegionPreview", world, area);
try {
    Tick(20000);
    throw new Exception("expected simulated tile transport failure");
}
catch (TargetInvocationException error) when (error.InnerException is IOException) { }
Check(!main.tile[10,10].wire(), "tile send failure restores the world's wire");
player.FailTile = false;
Call("CancelWorldCommands");
Call("RequestRegionPreview", world, new Rectangle(-2,-2,2,2));
Tick(22000);
Check(player.Tiles == 13, "skip coordinates outside the world");
Call("RequestRegionPreview", world, area);
Tick(23000);
Check(player.Tiles == 18, "replace the previous preview, restoring old tiles first");
Check(TShockAPI.Utils.TryParseTime("10h-30m+2m", out ulong normal) && normal == 34320, "compound duration");
Grant(temporary, "50000d");
Check(player.Group == original, "reject duration beyond the supported range");
Check(!TShockAPI.Utils.TryParseTime("50000d", out ulong huge) || huge == 50000UL * 86400,
    "parsed duration must not wrap");
var saveQueueType = typeof(SaveManager).Assembly.GetType("TShockAPI.WorldSaveQueue`1");
Check(saveQueueType != null, "save calls need per-request completion");
var order = new List<string>();
var failed = new List<string>();
Action<string> save = id => {
    order.Add(id);
    if (id == "failed") throw new IOException("test write error");
};
Action<string, Exception> onError = (id, _) => failed.Add(id);
var queueType = saveQueueType!.MakeGenericType(typeof(string));
using var queue = (IDisposable)Activator.CreateInstance(queueType, save, onError)!;
bool Save(string id, bool wait) => (bool)queueType.GetMethod("Submit")!.Invoke(queue, [id, wait])!;
Check(Save("west", false) && Save("center", true) && order.SequenceEqual(["west", "center"]),
    "wait for this save after prior work");
Check(!Save("failed", true) && failed.SequenceEqual(["failed"]), "surface failed save");
Check(Save("retry", true), "worker continues after a failed save");
Check(Save("east", false), "accept asynchronous save");
queue.Dispose();
Check(order.SequenceEqual(["west", "center", "failed", "retry", "east"]), "drain accepted jobs on shutdown");
Check(!Save("late", true), "reject submission after shutdown");
var path = Path.Combine(Path.GetTempPath(), $"warp-{Guid.NewGuid():N}.sqlite");
try {
    using var db = new LinqToDB.Data.DataConnection(LinqToDB.ProviderName.SQLiteMS, $"Data Source={path};Pooling=False");
    var warps = new TShockAPI.DB.WarpManager(db);
    Check(warps.Add("10", 100, 200, "港口") && warps.Add("20", 300, 400, "港口"), "same name across worlds");
    Check(warps.Hide("20", "港口", true) && warps.Find("20", "港口")!.IsPrivate &&
        !warps.Find("10", "港口")!.IsPrivate, "hide must scope by world");
    Check(warps.Position("20", "港口", 123, 234) && warps.Find("10", "港口")!.Position.X == 100 &&
        warps.Find("20", "港口")!.Position.X == 123, "move must scope by world");
    Check(!warps.Add("20", 1, 1, "港口"), "no duplicates within a world");
    var lookup = typeof(WorldTeleport).GetMethod("Lookup", BindingFlags.Static | BindingFlags.NonPublic)!;
    TShockAPI.DB.Warp[] snapshot = [warps.Find("10", "港口")!, warps.Find("20", "港口")!,
        new("30", default, "Rare Place", true), new("99", default, "副本")];
    TShockAPI.DB.Warp[] Resolve(string text) => (TShockAPI.DB.Warp[])lookup.Invoke(null,
        [snapshot, new[] { ("30", "中"), ("10", "西"), ("20", "东") }, text])!;
    Check(Resolve("港口").Length == 2, "no implicit current-world tie break");
    Check(Resolve("东 港口").Single().IsPrivate, "known private destination remains usable");
    Check(Resolve("西   港口").Single().WorldID == "10", "qualified west independent of boot order");
    Check(Resolve("中 港口").Length == 0, "no fallback on explicit direction");
    Check(Resolve("副本").Length == 0, "no private instance in mainland routing");
    Check(Resolve("rare place").Single().WorldID == "30" && Resolve("Rare").Length == 0, "exact phrase only");
    Check(warps.Remove("10", "港口") && warps.Find("20", "港口") != null, "delete must scope by world");
    warps.ReloadWarps();
    Check(warps.Find("10", "港口") == null && warps.Find("20", "港口") is { IsPrivate: true, Position.X: 123 },
        "world, position and privacy survive reload");
} finally { File.Delete(path); }
Console.WriteLine($"{count} command checks passed");

sealed class ProbePlayer : TSPlayer {
    public ProbePlayer() : base("fixture") { }
    public int Warnings;
    public int Pulses;
    public int Tiles, Wired;
    public bool FailTile;
    public override bool SendTileSquareCentered(int x, int y, byte size) {
        if (FailTile) throw new IOException("fixture transport");
        Tiles++;
        if (World.Main.tile[x, y].wire()) Wired++;
        return true;
    }
    public ServerContext World = null!;
    public override ServerContext GetCurrentServer() => World;
    public override void SendData(PacketTypes msgType, string text, int number, float number2,
        float number3, float number4, int number5) {
        if (msgType == PacketTypes.NpcSpecial) Pulses++;
    }
    public override void SendWarningMessage(string message) => Warnings++;
}
