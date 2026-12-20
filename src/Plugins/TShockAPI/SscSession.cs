namespace TShockAPI;

// 一次核验只选一次。角色来源跟随 TSPlayer，不以世界、槽位、显示名或当前组为键。
internal enum SscSource { Pending, Disabled, Restoring, Server, Personal, Rejected }

internal sealed class SscSession
{
    internal SscSource Source { get; private set; }
    private int account;
    private string? character;
    private bool used;
    internal bool CanUpload { get; private set; }

    internal SscSource Begin(int id, string name, bool enabled, bool bypass, bool viaDimension, bool completeJoin)
    {
        if (Source != SscSource.Pending || id <= 0 || string.IsNullOrWhiteSpace(name))
            return Reject();
        account = id;
        character = name;
        // 维度目前只重放身份帧。即使收齐槽位也不能证明它们不是上一服 SSC。
        bool personal = !viaDimension && !used && completeJoin;
        used = true;
        CanUpload = enabled && !bypass && personal;
        return Source = !enabled ? SscSource.Disabled :
            !bypass ? SscSource.Restoring : personal ? SscSource.Personal : SscSource.Rejected;
    }

    internal bool AcceptPersonal(int id, string name, SscVisit visit)
    {
        if (Source != SscSource.Pending || used || id <= 0 || !visit.Personal ||
            !visit.Current || visit.Phase != SscPhase.Sending || visit.Route.Name != name) return false;
        used = true;
        account = id;
        character = name;
        Source = SscSource.Personal;
        CanUpload = false;
        return true;
    }

    internal bool Owns(int id, string name) => id == account && name == character && id > 0;

    internal void Restored()
    {
        if (Source != SscSource.Restoring) throw new InvalidOperationException("当前角色未在恢复 SSC。");
        Source = SscSource.Server;
    }

    internal bool Recheck(int id, string name, bool bypass)
    {
        if (!Owns(id, name) || Source == SscSource.Personal && !bypass) Reject();
        // 已经恢复 SSC 的角色本次继续使用、保存本服数据，在线提权不改变来源。
        return Source is SscSource.Server or SscSource.Personal or SscSource.Disabled;
    }

    internal SscSource Reject()
    {
        CanUpload = false;
        return Source = SscSource.Rejected;
    }

    internal void Logout()
    {
        account = 0;
        character = null;
        CanUpload = false;
        if (Source != SscSource.Rejected) Source = SscSource.Pending;
        // used 保持到整条连接结束。不能用 /logout + /login 重用选角证据。
    }
}

// 只认可首次请求世界之前、原版处理成功的网络槽位。保留槽不计，重复槽不补缺失槽。
internal sealed class SscJoinEvidence(int slotCount, TimeProvider? clock = null)
{
    private readonly long started = (clock ?? TimeProvider.System).GetTimestamp();
    private bool conflict;
    private readonly NetItem?[] slots = new NetItem?[slotCount];
    private int received;
    internal Func<bool>? Appearance;
    private int Life, Health, CurrentMana = -1, Mana, Loadout = -1;

    internal void RecordHealth(int current, int maximum)
    {
        if (Health != 0 && (Life != current || Health != maximum)) conflict = true;
        if (current <= 0 || maximum <= 0) conflict = true;
        Life = current;
        Health = maximum;
    }

    internal void RecordMana(int current, int maximum)
    {
        if (Mana != 0 && (CurrentMana != current || Mana != maximum)) conflict = true;
        if (current < 0 || maximum <= 0) conflict = true;
        CurrentMana = current;
        Mana = maximum;
    }

    internal void RecordLoadout(int index)
    {
        if (Loadout != -1 && Loadout != index || index is < 0 or > 2) conflict = true;
        Loadout = index;
    }

    internal bool Expired => (clock ?? TimeProvider.System).GetElapsedTime(started) >= TimeSpan.FromSeconds(10);

    internal void Slot(int index, NetItem item)
    {
        if ((uint)index >= slots.Length) {
            // 宿主保留槽不补缺口；若实际携物，当前格式无法完整交接。
            if (item.NetId != 0 || item.Stack is < 0 or > 1 || item.PrefixId != 0 || item.Favorited) conflict = true;
            return;
        }
        if (slots[index] is { } prior) {
            if (!Same(prior, item)) conflict = true;
            return;
        }
        received++;
        slots[index] = item;
    }

    private static bool Same(NetItem a, NetItem b) => a.NetId == b.NetId && a.Stack == b.Stack &&
        a.PrefixId == b.PrefixId && a.Favorited == b.Favorited;

    internal bool Matches(PlayerData data)
    {
        if (conflict || Expired || Life <= 0 || Life != data.health || CurrentMana < 0 || CurrentMana != data.mana ||
            received != slots.Length || received == 0 || data.inventory.Length != received ||
            Health <= 0 || Health != data.maxHealth || Mana <= 0 || Mana != data.maxMana ||
            Loadout is < 0 or > 2 || Loadout != data.currentLoadoutIndex || Appearance?.Invoke() != true)
            return false;

        for (int i = 0; i < received; i++) {
            if (slots[i] is not { } expected || !Same(expected, data.inventory[i])) return false;
        }
        return true;
    }
}
