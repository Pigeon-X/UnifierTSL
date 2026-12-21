using System.Runtime.CompilerServices;
using System.Text;
using TShockAPI.DB;

namespace TShockAPI;

// The city provider selects enrollment mode and supplies the prompt. Only TShock handles the password.
public static class JoinRegistration
{
    public static Func<TSPlayer, string?>? Prompt { get; set; }
    private sealed record Offer(Func<TSPlayer, string?> Provider, string Name, string Device, WorldVisit Visit);
    private static readonly ConditionalWeakTable<TSPlayer, Offer> Pending = new();

    internal static string? Begin(TSPlayer player) {
        if (Prompt is not { } provider || !DimensionTransfer.Enabled || DimensionTransfer.Live ||
            player.IsLoggedIn || player.RequiresPassword || player.GetCurrentServer().Main.ServerSideCharacter ||
            provider(player) is not { Length: > 0 } text) return null;
        Pending.AddOrUpdate(player, new(provider, player.Name, player.UUID, new(player)));
        return text;
    }

    internal static bool Complete(TSPlayer player, string password, ref UserAccount? account) {
        if (!Pending.TryGetValue(player, out var offer)) return true;
        Pending.Remove(player);
        if (account != null || !offer.Visit.Current || !ReferenceEquals(offer.Provider, Prompt) ||
            offer.Name != player.Name || offer.Device != player.UUID || !DimensionTransfer.Enabled ||
            DimensionTransfer.Live || player.IsLoggedIn || offer.Provider(player) == null) {
            player.Disconnect("注册状态已变化，请重新进入主城。");
            return false;
        }
        int minimum = Math.Max(4, TShock.Config.GlobalSettings.MinimumPasswordLength);
        if (string.IsNullOrWhiteSpace(password) || password.Trim().Length < minimum ||
            Encoding.UTF8.GetByteCount(password) > 72 || password.Any(char.IsControl)) {
            player.Disconnect($"请设置至少 {minimum} 个字符、最多 72 字节的角色密码。");
            return false;
        }
        try {
            var created = new UserAccount { Name = offer.Name, Group = "default", UUID = offer.Device };
            created.CreateBCryptHash(password);
            if (!offer.Visit.Current || !ReferenceEquals(offer.Provider, Prompt)) return false;
            TShock.UserAccounts.AddUserAccount(created);
            account = TShock.UserAccounts.GetUserAccountByName(offer.Name);
            if (account is { ID: > 0, Group: "default" } && account.Name == offer.Name &&
                account.Password == created.Password && offer.Visit.Current) return true;
        }
        catch (Exception ex) {
            TShock.Log.Warning("Join registration failed: " + ex.GetType().Name);
        }
        player.Disconnect("未能确认注册结果，请重新连接。");
        return false;
    }
}
