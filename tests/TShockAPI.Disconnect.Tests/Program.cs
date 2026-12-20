using System.Reflection;
using System.Runtime.CompilerServices;
using TShockAPI;
using UnifierTSL.Servers;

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
Console.WriteLine($"PASS {checks} checks");
return 0;

sealed class TestPlayer : TSPlayer
{
    public TestPlayer() : base(0) { }
    public ServerContext? World;
    public override ServerContext GetCurrentServer() => World!;
}
