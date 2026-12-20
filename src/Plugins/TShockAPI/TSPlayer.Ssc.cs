using TShockAPI.DB;
using UnifierTSL.Servers;

namespace TShockAPI;

public partial class TSPlayer
{
    internal readonly SscSession Ssc = new();
    private SscJoinEvidence? joinEvidence;
    private bool joinSealed;
    private PlayerData? verifiedJoin;
    private PlayerData? uploadSnapshot;
    private UserAccount? personalAccount;
    private bool personalWorldSsc = true;
    private bool observingCity;
    private bool completeCityUplink;
    /// <summary>实时物品不可用于查包。调用方可另查本服上一次 SSC，不得拼接两种来源。</summary>
    public bool PrivateInventory => UsesPersonalCharacter || completeCityUplink ||
        DimensionTransfer.PersonalCandidate && (!IsLoggedIn || !OwnsSscSession ||
            Ssc.Source is not (SscSource.Disabled or SscSource.Server) ||
            Ssc.Source == SscSource.Disabled && Account?.Group == "superadmin");

    // 仅供本服世界回调核对首次上行，不能充当跨维度许可。没有缓存可导出的人物副本。
    internal bool HasCompleteCityUplink => completeCityUplink && IsLoggedIn && OwnsSscSession &&
        Ssc.Source == SscSource.Disabled && ReferenceEquals(Account, personalAccount) &&
        GetCurrentServer()?.Main.ServerSideCharacter == false && DimensionTransfer.CanObserveCityJoin(this);

    internal bool MayExportPersonal() => (HasCompleteCityUplink || UsesPersonalCharacter) &&
        IsLoggedIn && OwnsSscSession && ReferenceEquals(Account, personalAccount) && IsRealSuperAdmin(true) &&
        DimensionTransfer.CurrentPersonalPolicy(this) && State == (int)ConnectionState.Complete &&
        (UsesPersonalCharacter ? GetCurrentServer()?.Main.ServerSideCharacter == personalWorldSsc : HasCompleteCityUplink);

    private bool IsRealSuperAdmin(bool recheckAccount)
    {
        if (!DimensionTransfer.PersonalCandidate || !CurrentSlot || !RealPlayer || !ConnectionAlive ||
            Account is not { ID: > 0, Group: "superadmin" } account || account.Name != Name ||
            group is not SuperAdminGroup || !ReferenceEquals(group, TShock.Groups.GetGroupByName("superadmin")) ||
            !HasPermission(Permissions.bypassssc)) return false;
        return !recheckAccount || TShock.UserAccounts.IsCurrentSuperAdmin(account.ID, account.Name);
    }

    /// <summary>仅表示本次登录已选用单人角色，不授予任何权限。</summary>
    public bool UsesPersonalCharacter => Ssc.Source == SscSource.Personal;

    private bool CurrentSlot => (uint)Index < TShock.Players.Length && ReferenceEquals(TShock.Players[Index], this);
    internal bool OwnsSscSession => CurrentSlot && Account != null && Ssc.Owns(Account.ID, Name);

    /// <summary>调用方在扣料前检查。true 只表示有保存资格，仍须检查实际写入结果。</summary>
    public bool CanSaveServerCharacter => CanPersistSsc && State >= (int)ConnectionState.Complete;

    private bool CanPersistSsc => Ssc.Source == SscSource.Server && IsLoggedIn &&
        OwnsSscSession && !IsDisabledPendingTrashRemoval &&
        GetCurrentServer()?.Main.ServerSideCharacter == true;

    // ApproveTermination clears State before Reset dispatches the final leave callback.
    // Do not grant this exception to commands, trading, uploads or periodic saves.
    internal bool CanSaveOnLeave => CanPersistSsc && (State >= (int)ConnectionState.Complete ||
        (State == 0 && FinishedHandshake));

    internal bool CanRestoreSsc => OwnsSscSession && GetCurrentServer()?.Main.ServerSideCharacter == true &&
        (Ssc.Source == SscSource.Restoring || Ssc.Source == SscSource.Server && IsLoggedIn);

    internal bool CanUploadJoin => CanSaveServerCharacter && Ssc.CanUpload && !DimensionTransfer.Enabled &&
        uploadSnapshot != null && verifiedJoin != null && ReferenceEquals(DataWhenJoined, verifiedJoin);

    internal void RememberJoinAppearance(Func<bool> check)
    {
        if (joinSealed || joinEvidence != null || !CurrentSlot) return;
        observingCity = DimensionTransfer.CanObserveCityJoin(this);
        if (!DimensionTransfer.Enabled || observingCity)
            joinEvidence = new(NetItem.MaxInventory) { Appearance = check };
    }

    internal SscJoinEvidence? CollectJoin(ServerContext server)
    {
        if (joinSealed || IsLoggedIn || joinEvidence == null || !CurrentSlot || GetCurrentServer() != server ||
            (observingCity ? server.Main.ServerSideCharacter : DimensionTransfer.Enabled || !server.Main.ServerSideCharacter))
            return null;
        return joinEvidence;
    }

    internal void CaptureJoin(ServerContext server, bool transfer)
    {
        if (joinSealed) return;
        joinSealed = true;
        DataWhenJoined = new PlayerData(false);
        PlayerData = new PlayerData(false);
        if (!server.Main.ServerSideCharacter) {
            DataWhenJoined.CopyCharacter(this);
            PlayerData.CopyCharacter(this);
            if (!transfer && observingCity && DimensionTransfer.CanObserveCityJoin(this) &&
                joinEvidence?.Matches(DataWhenJoined) == true) verifiedJoin = DataWhenJoined;
        }
        else if (!transfer && !DimensionTransfer.Enabled && joinEvidence != null) {
            DataWhenJoined.CopyCharacter(this);
            if (joinEvidence.Matches(DataWhenJoined)) verifiedJoin = DataWhenJoined;
            else DataWhenJoined = new PlayerData(false);
        }
    }

    private bool VerifyPersonalJoin(UserAccount account)
    {
        if (verifiedJoin == null || !ReferenceEquals(verifiedJoin, DataWhenJoined) || account.Name != Name ||
            joinEvidence == null || !joinEvidence.Matches(verifiedJoin)) return false;
        // 密码或 /login 可能晚于世界请求。期间物品或人物属性改变时不能再视作原选角。
        PlayerData.CopyCharacter(this);
        return joinEvidence.Matches(PlayerData);
    }

    internal void RejectCharacterLogin(string reason)
    {
        if (CurrentSlot) Disconnect(reason);
    }

    // 只有账号、准入和目标组均已通过的三个登录入口可以调用。
    internal bool BeginCharacterLogin(ServerContext server, UserAccount account, Group targetGroup,
        bool transfer, bool sendWorld, out string error)
    {
        error = "角色核验失败，请重新选角后进入。";
        if (IsLoggedIn || !CurrentSlot || GetCurrentServer() != server ||
            DimensionTransfer.Live && !transfer) return false;

        var previousGroup = group;
        var previousAccount = Account;
        bool committed = false;
        try {
            SetTemporaryGroup(null);
            Group = targetGroup;
            Account = account;
            bool enabled = server.Main.ServerSideCharacter;
            bool bypass = enabled && IsRealSuperAdmin(recheckAccount: true);
            // v1 只证明身份。即使来源宣称收齐上行，也不能把目标服刚收到的 SSC 当成个人角色。
            if (enabled && DimensionTransfer.PersonalCandidate && (transfer || DimensionTransfer.Enabled) &&
                account.Group == "superadmin") {
                error = "本次交接未确认单人角色，请重新选角后进入。";
                return false;
            }
            var source = Ssc.Begin(account.ID, Name, enabled, bypass, transfer || DimensionTransfer.Enabled,
                enabled && VerifyPersonalJoin(account));
            if (source == SscSource.Rejected) {
                error = "无法确认本次单人角色，未加载或覆盖 SSC。请重新选角后进入。";
                return false;
            }

            if (source == SscSource.Personal) personalAccount = account;
            if (source == SscSource.Disabled && observingCity && !transfer && verifiedJoin != null) {
                try {
                    completeCityUplink = DimensionTransfer.CanObserveCityJoin(this) && IsRealSuperAdmin(true) &&
                        VerifyPersonalJoin(account);
                    if (completeCityUplink) personalAccount = account;
                }
                catch (Exception) { completeCityUplink = false; } // 观察失败不影响主城原有登录。
            }

            // DataWhenJoined 对插件公开且可修改。仅保留核验时独立复制的上传内容。
            if (Ssc.CanUpload) uploadSnapshot = PlayerData;
            if (source == SscSource.Personal || completeCityUplink) {
                SscImage.Clear(DataWhenJoined);
                SscImage.Clear(PlayerData);
            }
            else {
                var data = enabled ? TShock.CharacterDB.ReadCharacter(account.ID)
                    : TShock.CharacterDB.GetPlayerData(this, account.ID);
                if (enabled && data != null && TShock.CharacterDB.IsSeededAppearanceMissing(data)) {
                    TShock.CharacterDB.SyncSeededAppearance(account, this);
                    data = TShock.CharacterDB.ReadCharacter(account.ID);
                }
                if (data == null || transfer && enabled && !data.exists) {
                    error = "本服 SSC 不可用，请重新进入。";
                    return false;
                }
                PlayerData = data;
            }

            if (!OwnsSscSession || GetCurrentServer() != server) return false;
            if (sendWorld) server.NetMessage.SendData((int)PacketTypes.WorldInfo, Index);
            if (source == SscSource.Restoring) {
                if (!PlayerData.TryRestoreCharacter(this, transfer)) {
                    error = "本服 SSC 恢复失败，请重新进入。";
                    return false;
                }
                Ssc.Restored();
            }
            if (!OwnsSscSession || GetCurrentServer() != server) return false;
            if (source == SscSource.Personal && TShock.ServerSideCharacterConfig.Settings.WarnPlayersAboutBypassPermission)
                SendWarningMessage("本次使用单人角色，不读取或保存本服 SSC。");
            IsDisabledForSSC = false;
            IsLoggedIn = true;
            materialAccount = account;
            cityPersonalInventory |= completeCityUplink;
            committed = true;
            return true;
        }
        catch (Exception ex) {
            TShock.Log.Error($"SSC 登录核验失败，{ex.GetType().Name}");
            return false;
        }
        finally {
            joinEvidence = null;
            if (!Ssc.CanUpload) verifiedJoin = null;
            if (!committed) {
                completeCityUplink = false;
                personalAccount = null;
                uploadSnapshot = null;
                Ssc.Reject();
                IsDisabledForSSC = true;
                Account = previousAccount;
                Group = previousGroup;
            }
        }
    }

    /// <summary>仅在本次使用目标服 SSC 且确实写入时返回 true。</summary>
    public bool SaveServerCharacter() => SaveCharacter(false);
    internal bool SaveServerCharacterOnLeave() => SaveCharacter(true);

    private bool SaveCharacter(bool leaving)
    {
        if (!(leaving ? CanSaveOnLeave : CanSaveServerCharacter)) return false;
        try {
            PlayerData.CopyCharacter(this);
            return leaving ? TShock.CharacterDB.InsertOnLeave(this) : TShock.CharacterDB.InsertPlayerData(this);
        }
        catch (Exception ex) {
            TShock.Log.Error(ex.Message);
            return false;
        }
    }

    internal static (int Saved, int Skipped, int Failed) SaveCharacters(ServerContext? scope)
    {
        int saved = 0, skipped = 0, failed = 0;
        foreach (var player in TShock.Players) {
            if (player == null || !player.IsLoggedIn) continue;
            var world = player.GetCurrentServer();
            if (world?.Main.ServerSideCharacter != true || scope != null && world != scope) continue;
            if (!player.CanSaveServerCharacter) skipped++;
            else if (player.SaveServerCharacter()) saved++;
            else failed++;
        }
        return (saved, skipped, failed);
    }

    internal bool TryUploadJoin(out string error)
    {
        error = "本次角色来源不允许上传，未覆盖 SSC。";
        var snapshot = uploadSnapshot;
        if (!CanUploadJoin || snapshot == null) return false;
        if (!TShock.CharacterDB.InsertSpecificPlayerData(this, snapshot)) {
            error = "SSC 写入失败，未恢复角色。";
            return false;
        }
        if (!snapshot.TryRestoreCharacter(this, false)) {
            Ssc.Reject();
            IsDisabledForSSC = true;
            if (CurrentSlot) Disconnect("SSC 已写入但恢复失败，请重新进入。");
            error = "SSC 已写入但恢复失败，已停止本次角色保存。";
            return false;
        }
        PlayerData.CopyCharacter(this);
        error = "";
        return true;
    }

    // 登录后插件可以补充拒绝规则；在线权限消失只结束会话，不在背包使用中途切换来源。
    internal bool CheckPersonalCharacter(bool recheckAccount = false)
    {
        if (Ssc.Source == SscSource.Rejected) return false;
        if (completeCityUplink) {
            try {
                if (HasCompleteCityUplink && IsRealSuperAdmin(recheckAccount)) return true;
            }
            catch (Exception) { /* 来源失效后不因再次升权恢复。 */ }
            completeCityUplink = false;
            personalAccount = null;
        }
        if (!UsesPersonalCharacter) return true;
        bool allowed = false;
        try {
            allowed = IsLoggedIn && OwnsSscSession && GetCurrentServer()?.Main.ServerSideCharacter == personalWorldSsc &&
                ReferenceEquals(Account, personalAccount) && IsRealSuperAdmin(recheckAccount) &&
                (!recheckAccount || DimensionTransfer.CurrentPersonalPolicy(this));
        }
        catch (Exception ex) {
            TShock.Log.Error($"SSC 豁免复核失败，{ex.GetType().Name}");
        }
        if (OwnsSscSession && Ssc.Recheck(Account.ID, Name, allowed)) return true;
        RevokePersonal("单人角色授权已变化，请重新选角后进入。");
        return false;
    }

    private void RevokePersonal(string reason)
    {
        incomingDeadline = 0;
        Ssc.Reject();
        personalAccount = null;
        IsDisabledForSSC = true;
        IsLoggedIn = false;
        if (!CurrentSlot) return;
        try {
            Hooks.PlayerHooks.OnPlayerLogout(this);
        }
        catch (Exception ex) {
            TShock.Log.Error($"SSC 撤权退出钩子失败，{ex.GetType().Name}");
        }
        finally {
            SetTemporaryGroup(null);
            Group = Group.DefaultGroup!;
            Account = null!;
            CancelTimedCommands();
            if (CurrentSlot) {
                try { if (RealPlayer && GetCurrentServer() != null) ClearPersonalItems(); }
                finally { if (ConnectionAlive) Disconnect(reason); }
            }
        }
    }
}
