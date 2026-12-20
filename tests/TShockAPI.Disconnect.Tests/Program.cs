using System.Reflection;
using System.Runtime.CompilerServices;
using TShockAPI;
using UnifierTSL.Servers;
using UnifierTSL.Events.Core;
using UnifierTSL.Events.Handlers;

static T Stub<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

Terraria.Program.SavePath = AppContext.BaseDirectory;
typeof(UnifierTSL.UnifierApi).GetProperty("EventHub")!.SetValue(null, new UnifierTSL.EventHub());
RuntimeHelpers.RunClassConstructor(typeof(TShock).TypeHandle);
var p = Stub<TestPlayer>();
try
{
    Check(p.IsBeingDisabled(), "unbound guest must remain blocked");
}
catch (NullReferenceException)
{
    Console.Error.WriteLine("FAIL IsBeingDisabled dereferenced detached world");
    return 1;
}

var owner = Stub<ServerContext>();
var other = Stub<ServerContext>();
var entity = Stub<Terraria.Player>();
entity.active = true;
typeof(TSPlayer).GetField("FakePlayer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(p, entity);
var owns = typeof(MiscHandler).GetMethod("OwnsActivePlayer", BindingFlags.NonPublic | BindingFlags.Static)!
    .CreateDelegate<Func<ServerContext, TSPlayer, bool>>();
var disabled = typeof(TSPlayer).GetMethod("IsBeingDisabled", BindingFlags.Instance | BindingFlags.NonPublic,
    null, [typeof(bool)], null)!.CreateDelegate<Func<TSPlayer, bool, bool>>();
TShock.Players[p.Index] = p;
p.World = owner;
Check(owns(owner, p), "active owner");
Check(!owns(other, p), "other world");
p.World = null;
Check(!owns(owner, p), "detached between checks");
p.World = owner;
entity.active = false;
Check(!owns(owner, p), "inactive");
entity.active = true;
TShock.Players[p.Index] = Stub<TestPlayer>();
Check(!owns(owner, p), "slot reused");
TShock.Players[p.Index] = null;
Check(!owns(owner, p), "slot released");

var reset = typeof(MiscHandler).GetMethod("OwnsTerminatedSocket", BindingFlags.NonPublic | BindingFlags.Static);
if (reset == null)
{
    Console.Error.WriteLine("FAIL no cleanup for a terminated socket whose LeaveEvent was skipped");
    return 1;
}
var isOwner = reset.CreateDelegate<Func<ServerContext, int, Terraria.RemoteClient, bool>>();
var socket = Stub<Terraria.RemoteClient>();
socket.Id = p.Index;
UnifierTSL.UnifiedServerCoordinator.globalClients[p.Index] = socket;
TShock.Players[p.Index] = p;
entity.active = false;
typeof(Terraria.RemoteClient).GetField("_status", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!
    .SetValue(socket, (int)Terraria.RemoteClient.ConnStatus.PendingTermination);
socket.State = 10;
Check(!isOwner(owner, p.Index, socket), "not terminated yet");
socket.ApproveTermination();
Check(!socket.IsActive && socket.State == 0, "termination clears the login state before reset");
Check(isOwner(owner, p.Index, socket), "owner is inactive on transport teardown");
Check(!isOwner(other, p.Index, socket), "wrong world");
var onLeave = typeof(MiscHandler).GetMethod("OnLeave", BindingFlags.NonPublic | BindingFlags.Static)!
    .CreateDelegate<LeaveHandler>();
var stale = new LeaveEvent(p.Index, other);
var staleArgs = new ReadonlyNoCancelEventArgs<LeaveEvent>(in stale);
onLeave(ref staleArgs);
Check(ReferenceEquals(TShock.Players[p.Index], p), "an old world's leave must not clear the current player");
Check(!isOwner(owner, -1, socket), "bad slot");
UnifierTSL.UnifiedServerCoordinator.globalClients[p.Index] = Stub<Terraria.RemoteClient>();
Check(!isOwner(owner, p.Index, socket), "socket replaced");
UnifierTSL.UnifiedServerCoordinator.globalClients[p.Index] = socket;
TShock.Players[p.Index] = null;
Check(!isOwner(owner, p.Index, socket), "leave already processed");

for (int mask = 0; mask < 64; mask++)
{
    p.IsDisabledForSSC = (mask & 1) != 0;
    p.IsDisabledForStackDetection = (mask & 2) != 0;
    p.IsDisabledForBannedWearable = (mask & 4) != 0;
    p.IsDisabledPendingTrashRemoval = (mask & 8) != 0;
    p.IsLoggedIn = (mask & 16) != 0;
    bool requireLogin = (mask & 32) != 0;
    Check(disabled(p, requireLogin) == ((mask & 15) != 0 || (!p.IsLoggedIn && requireLogin)), "login and disable flags");
}
MaterialPacketTests.Run(p, owner, entity, socket, Check);
CritterPacketTests.Run(p, owner, entity, Check);
Console.WriteLine($"PASS {checks} checks");
return 0;

delegate void LeaveHandler(ref ReadonlyNoCancelEventArgs<LeaveEvent> args);

sealed class TestPlayer : TSPlayer
{
    public TestPlayer() : base(0) { }
    public ServerContext? World;
    public List<(int, int, int, int)>? Sent;
    public override void SendData(TrProtocol.MessageID msgType, string text, int number, float number2,
        float number3, float number4, int number5) =>
        (Sent ??= []).Add(((int)msgType, number, (int)number2, (int)number3));
    public override ServerContext GetCurrentServer() => World!;
}
