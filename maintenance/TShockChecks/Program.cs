using TShockAPI;

int checks = 0;
int resumed = 0;
bool current = true;
bool Verify(string credential) { resumed++; return credential == "fixture"; }
var accepted = new DeferredJoin(() => current, Verify);
Check(!accepted.Complete("fixture") && resumed == 0, "no approval before an offer");
accepted.Arm();
Check(accepted.Complete("fixture") && !accepted.Complete("fixture") && resumed == 1, "only one confirmation");
var changed = new DeferredJoin(() => current, Verify);
changed.Arm();
current = false;
Check(!changed.Complete("fixture") && resumed == 1, "connection changed before approval");
current = true;
Check(!changed.Complete("fixture") && resumed == 1, "no reuse on reconnect");
var denied = new DeferredJoin(() => current, Verify);
denied.Arm();
Check(!denied.Complete("wrong") && !denied.Complete("fixture") && resumed == 2, "normal password verification still required");
void Check(bool result, string subject) {
    if (!result) throw new Exception(subject);
    checks++;
}
Check(MainlineRules.AllowUuid("default", false, true), "regular");
Check(!MainlineRules.AllowUuid("SuperAdmin", false, true), "admin");
Check(!MainlineRules.AllowUuid("default", true, false), "global off");
Check(!MainlineRules.AllowUuid("superadmin", true, false), "global off includes admin");
Check(!MainlineRules.AllowUuid("superadmin", true, true), "both disabled");
Check(!MainlineRules.AllowUuid(null, false, false), "null group");
Check(!MainlineRules.AllowUuid("", false, false), "missing group");
Check(MainlineRules.AllowUuid("superadmin", false, false), "explicit config");
for (int mask = 0; mask < 32; mask++) {
    bool Flag(int bit) => (mask & (1 << bit)) != 0;
    Check(MainlineRules.AllowEarlyRespawn(Flag(0), Flag(1), Flag(2), Flag(3), Flag(4)) == (mask == 0), "respawn");
    Check(MainlineRules.AllowChestResize(Flag(0), Flag(1), Flag(2), Flag(3), Flag(4) ? -1 : 40) == (mask == 12), "chest");
}
Check(MainlineRules.NeedsPortalBolt(false, false), "new gate");
Check(MainlineRules.NeedsPortalBolt(true, false), "changed type");
Check(!MainlineRules.NeedsPortalBolt(true, true), "existing gate");
var stamp = TShockAPI.DB.DeviceStamp.Create(12, "Test", "default", "hash-1", "device1");
foreach (var other in new[] {
    TShockAPI.DB.DeviceStamp.Create(12, "Test", "default", "hash-2", "device1"),
    TShockAPI.DB.DeviceStamp.Create(12, "Test", "default", "hash-1", "device2"),
    TShockAPI.DB.DeviceStamp.Create(13, "Test", "default", "hash-1", "device1"),
    TShockAPI.DB.DeviceStamp.Create(12, "Renamed", "default", "hash-1", "device1"),
    TShockAPI.DB.DeviceStamp.Create(12, "Test", "superadmin", "hash-1", "device1")
}) Check(stamp != other, "trust must be invalidated");
Check(stamp == TShockAPI.DB.DeviceStamp.Create(12, "Test", "default", "hash-1", "device1"), "stable login");
Check(!TShockAPI.DB.DeviceStamp.Matches("", ""), "empty");
Check(!TShockAPI.DB.DeviceStamp.Matches(" ", " "), "whitespace");
Check(!TShockAPI.DB.DeviceStamp.Matches(null, null), "no stored or supplied device");
Check(!TShockAPI.DB.DeviceStamp.Matches("device1", null), "missing client device");
Check(!TShockAPI.DB.DeviceStamp.Matches("a", "b"), "mismatch");
Check(TShockAPI.DB.DeviceStamp.Matches("device1", "device1"), "same device");
Console.WriteLine($"{checks} mainline checks passed");
