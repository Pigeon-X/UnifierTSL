using LinqToDB;
using LinqToDB.Mapping;

namespace TShockAPI.DB;

public partial class UserAccountManager
{
    [Table("VerifiedLoginDevices")]
    private sealed class VerifiedDevice
    {
        [PrimaryKey] public int AccountId { get; set; }
        [Column(DataType = DataType.VarChar, Length = 64)] public string Stamp { get; set; } = "";
    }

    private bool devicesReady;

    private void EnsureDevices() {
        if (devicesReady) return;
        using var db = _dbFactory();
        db.CreateTable<VerifiedDevice>(tableOptions: TableOptions.CreateIfNotExists);
        devicesReady = true;
    }

    internal bool IsVerifiedDevice(UserAccount account, string uuid) {
        if (account.ID <= 0 || string.IsNullOrEmpty(account.Password) || !DeviceStamp.Matches(account.UUID, uuid))
            return false;
        try {
            EnsureDevices();
            using var db = _dbFactory();
            string? stamp = db.GetTable<VerifiedDevice>().Where(d => d.AccountId == account.ID)
                .Select(d => d.Stamp).FirstOrDefault();
            return stamp == DeviceStamp.Create(account.ID, account.Name, account.Group, account.Password, uuid);
        }
        catch (Exception ex) {
            TShock.Log.Warning($"Device lookup unavailable ({ex.GetType().Name}). Password required.");
            return false;
        }
    }

    // A password-only login must not leave an older, lower-privilege stamp reusable.
    internal void ForgetVerifiedDevice(UserAccount account) {
        if (account.ID <= 0) return;
        EnsureDevices();
        using var db = _dbFactory();
        db.GetTable<VerifiedDevice>().Where(d => d.AccountId == account.ID).Delete();
    }

    // Only after a successful password challenge or verified new-account enrollment. Never on a transfer.
    internal void RememberPasswordLogin(UserAccount account, string uuid) {
        if (account.ID <= 0 || string.IsNullOrEmpty(account.Password) || string.IsNullOrWhiteSpace(uuid))
            return;
        try {
            EnsureDevices();
            using var db = _dbFactory();
            using var tx = db.BeginTransaction();
            var target = db.GetTable<UserTable>().Where(u => u.ID == account.ID);
            var current = target.FirstOrDefault();
            if (current == null || current.Password != account.Password || current.Username != account.Name ||
                current.Usergroup != account.Group) return;
            target.Set(u => u.UUID, uuid).Update();
            db.InsertOrReplace(new VerifiedDevice {
                AccountId = account.ID,
                Stamp = DeviceStamp.Create(account.ID, account.Name, account.Group, account.Password, uuid)
            });
            tx.Commit();
            account.UUID = uuid;
        }
        catch (Exception ex) {
            TShock.Log.Warning($"Device update unavailable ({ex.GetType().Name}). Password may be required next time.");
        }
    }
}
