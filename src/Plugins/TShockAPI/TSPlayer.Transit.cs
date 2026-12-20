using Terraria;
using Terraria.ID;
using TShockAPI.DB;

namespace TShockAPI;

public partial class TSPlayer
{
    private SscVisit? pendingPersonal;
    internal bool AwaitingPersonal => pendingPersonal != null;
    private long releaseDeadline;
    private long incomingDeadline;
    internal bool NeedsTransitCheck => AwaitingPersonal || releaseDeadline != 0 || incomingDeadline != 0;
    internal bool BlockEarlyCharacter(int type) => UsesPersonalCharacter && DimensionTransfer.Enabled &&
        State < (int)ConnectionState.Complete && type is 4 or 5 or 16 or 42 or 147;

    internal void ExpirePersonal(long now)
    {
        // 已发 7 但代理未收到 Applied 时，目标不能无限期保留一个未进图的登录。
        if (incomingDeadline != 0) {
            if (State >= (int)ConnectionState.RequestingWorldData) incomingDeadline = 0;
            else if (now >= incomingDeadline || !ConnectionAlive) {
                RevokePersonal("本次交接未完成，请重新选角后进入。");
                return;
            }
        }
        if (releaseDeadline != 0 && now >= releaseDeadline) {
            releaseDeadline = 0;
            if (CurrentSlot && ConnectionAlive) Disconnect("交接已结束，请重新选角后进入。");
        }
        if (pendingPersonal is not { } visit || visit.Current && ConnectionAlive &&
            visit.Revision == TravelRevision && ReferenceEquals(DimensionTransfer.Arrival(this), visit)) return;
        visit.Close();
        pendingPersonal = null;
        Ssc.Reject();
        IsDisabledForSSC = true;
        RejectCharacterLogin("本次交接已取消，请重新选角后进入。");
    }

    private bool CheckIncoming(UserAccount account, Group targetGroup)
    {
        if (!CurrentSlot || IsLoggedIn || Ssc.Source != SscSource.Pending || Account != null) return false;
        var original = group;
        try {
            SetTemporaryGroup(null);
            Account = account;
            Group = targetGroup;
            return IsRealSuperAdmin(true);
        }
        finally {
            Account = null!;
            Group = original;
        }
    }

    internal bool PreparePersonal(SscVisit visit, UserAccount account, Group targetGroup)
    {
        if (!visit.Personal || !ReferenceEquals(visit, DimensionTransfer.Arrival(this)) ||
            visit.Phase != SscPhase.Preparing || !visit.Current || AwaitingPersonal ||
            !CheckIncoming(account, targetGroup)) return false;
        visit.Player = this;
        visit.Account = account;
        visit.Revision = TravelRevision;
        pendingPersonal = visit;
        IsDisabledForSSC = true;
        return DimensionTransfer.TargetMatches(this, visit) && visit.Move(SscPhase.Preparing, SscPhase.Ready);
    }

    private void EncodeLive(byte[] bytes)
    {
        var current = new PlayerData(false);
        try {
            current.CopyCharacter(this);
            SscImage.Encode(bytes, current, TPlayer.difficulty, TPlayer.hideMisc);
        }
        finally { SscImage.Clear(current); }
    }

    internal bool RelinquishPersonal(SscVisit visit, byte[] bytes, CancellationToken ct)
    {
        if (Dead || TPlayer.dead || TPlayer.statLife <= 0 || ActiveChest != -1 || TPlayer.chest != -1 ||
            IsBeingDisabled() || !Active || !MayExportPersonal()) return false;
        EncodeLive(bytes);
        var validated = new PlayerData(false);
        try { SscImage.Decode(bytes, validated, TPlayer.difficulty, out _); }
        finally { SscImage.Clear(validated); }
        if (ct.IsCancellationRequested || !visit.Current || !CurrentSlot || !ConnectionAlive ||
            visit.Phase != SscPhase.Sending || visit.Revision != TravelRevision ||
            !ReferenceEquals(visit.Account, Account)) return false;
        // 此点后不再允许 Stay。原连接只供代理收尾，禁止输入和继续导出。
        visit.Relinquished = true;
        releaseDeadline = visit.Route.Deadline;
        Ssc.Reject();
        IsDisabledForSSC = true;
        completeCityUplink = false;
        personalAccount = null;
        CancelTimedCommands();
        IsLoggedIn = false;
        try { Hooks.PlayerHooks.OnPlayerLogout(this); }
        finally {
            SetTemporaryGroup(null);
            Group = Group.DefaultGroup!;
            Account = null!;
            if (CurrentSlot) {
                TPlayer.active = false;
                ClearPersonalItems();
            }
        }
        return CurrentSlot && visit.Current && !ct.IsCancellationRequested;
    }

    // 离线后旧 TSPlayer 不能重新成为来源，也不能触碰已复用槽位。
    internal void EndPersonalSession()
    {
        materialAccount = null;
        pendingPersonal?.Close();
        pendingPersonal = null;
        releaseDeadline = incomingDeadline = 0;
        if (!UsesPersonalCharacter && !completeCityUplink) return;
        completeCityUplink = false;
        personalAccount = null;
        Ssc.Reject();
        if (CurrentSlot && RealPlayer && GetCurrentServer() != null) ClearPersonalItems();
    }

    private void ClearPersonalItems()
    {
        var p = TPlayer;
        if (DataWhenJoined != null) SscImage.Clear(DataWhenJoined);
        if (PlayerData != null) SscImage.Clear(PlayerData);
        var server = GetCurrentServer();
        void Empty(Item[] items) {
            foreach (var item in items) item?.TurnToAir(server);
        }
        Empty(p.inventory);
        Empty(p.armor);
        Empty(p.dye);
        Empty(p.miscEquips);
        Empty(p.miscDyes);
        Empty(p.bank.item);
        Empty(p.bank2.item);
        Empty(p.bank3.item);
        Empty(p.bank4.item);
        p.trashItem?.TurnToAir(server);
        foreach (var loadout in p.Loadouts) { Empty(loadout.Armor); Empty(loadout.Dye); }
        ItemInHand = new Item();
    }

    internal bool ReceivePersonal(SscVisit visit, byte[]? bytes, CancellationToken ct)
    {
        if (!ReferenceEquals(pendingPersonal, visit) || visit.Account is not UserAccount account ||
            TShock.Groups.GetGroupByName("superadmin") is not SuperAdminGroup targetGroup ||
            !CheckIncoming(account, targetGroup)) return false;
        if (!visit.Current || visit.Phase != SscPhase.Sending || ct.IsCancellationRequested ||
            GetCurrentServer()?.Main.ServerSideCharacter != DimensionTransfer.Live) return false;
        if (bytes == null) return true;
        var data = new PlayerData(false);
        var verification = new byte[SscImage.Size];
        bool success = false;
        try {
            var server = GetCurrentServer();
            SscImage.Decode(bytes, data, TPlayer.difficulty, out var hideMisc);
            if (!Ssc.AcceptPersonal(account.ID, Name, visit)) return false;
            Account = personalAccount = materialAccount = account;
            Group = targetGroup;
            personalWorldSsc = server.Main.ServerSideCharacter;
            TPlayer.hideMisc = hideMisc;
            if (!data.ApplyPersonal(this)) return false;
            ItemInHand = TPlayer.inventory[58].Clone();
            EncodeLive(verification);
            if (!bytes.AsSpan().SequenceEqual(verification) || !DimensionTransfer.TargetMatches(this, visit) ||
                !visit.Current || ct.IsCancellationRequested || !CurrentSlot || !ConnectionAlive) return false;
            LoginFailsBySsi = false;
            IsDisabledForSSC = false;
            IsLoggedIn = true;
            if (HasPermission(Permissions.ignorestackhackdetection)) IsDisabledForStackDetection = false;
            if (HasPermission(Permissions.usebanneditem)) IsDisabledForBannedWearable = false;
            Hooks.PlayerHooks.OnPlayerPostLogin(this);
            if (!CheckPersonalCharacter(true) || !UsesPersonalCharacter || !OwnsSscSession ||
                !ConnectionAlive || !visit.Current || ct.IsCancellationRequested) return false;
            server.NetMessage.SendData((int)PacketTypes.WorldInfo, Index);
            data.SyncPersonal(this);
            if (!visit.Move(SscPhase.Sending, SscPhase.Applied)) return false;
            DimensionTransfer.Complete(this);
            incomingDeadline = Environment.TickCount64 + 10000;
            success = true;
            return true;
        }
        finally {
            pendingPersonal = null;
            Array.Clear(verification);
            SscImage.Clear(data);
            if (!success && Ssc.Source != SscSource.Rejected) {
                Ssc.Reject();
                IsDisabledForSSC = true;
                if (IsLoggedIn) {
                    IsLoggedIn = false;
                    try { Hooks.PlayerHooks.OnPlayerLogout(this); }
                    catch (Exception) { /* 清理仍须继续。 */ }
                }
                SetTemporaryGroup(null);
                Group = Group.DefaultGroup!;
                Account = personalAccount = null!;
                if (CurrentSlot) {
                    ClearPersonalItems();
                    if (ConnectionAlive) Disconnect("本次人物交接失败，请重新选角后进入。");
                }
            }
        }
    }
}
