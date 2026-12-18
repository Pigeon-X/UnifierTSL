namespace TShockAPI;

internal static class MainlineRules
{
    internal static bool AllowUuid(string? group, bool disabled, bool disableSuperAdmin) =>
        !disabled && !string.IsNullOrWhiteSpace(group)
        && !(disableSuperAdmin && string.Equals(group, "superadmin", StringComparison.OrdinalIgnoreCase));

    internal static bool AllowEarlyRespawn(bool ghost, bool pvp, bool nearbyBlocker, bool boss, bool invasion) =>
        !ghost && !pvp && !nearbyBlocker && !boss && !invasion;

    internal static bool AllowChestResize(bool disabled, bool throttled, bool permission, bool canBuild, int size) =>
        !disabled && !throttled && permission && canBuild && size >= 0;

    internal static bool NeedsPortalBolt(bool active, bool gate) => !active || !gate;
}
