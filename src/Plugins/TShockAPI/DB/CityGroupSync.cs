using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace TShockAPI.DB;

// Resolve only after the existing city identity has been authenticated.
// The transport never supplies a group. The city's Users row owns it.
internal static class CityGroupSync
{
    internal static string Resolve(Guid realm, int cityId, string name) {
        string file = Path.Combine(TShock.SavePath, "city-groups.json");
        if (!File.Exists(file)) return "default";
        return Read(file, realm, cityId, name);
    }

    internal static string Read(string file, Guid realm, int cityId, string name) {
        using var settings = JsonDocument.Parse(File.ReadAllBytes(file));
        var root = settings.RootElement;
        string source = root.GetProperty("CityDatabase").GetString() ?? "";
        if (realm == Guid.Empty || cityId <= 0 || string.IsNullOrWhiteSpace(name)
            || root.GetProperty("Realm").GetGuid() != realm || !Path.IsPathFullyQualified(source)
            || !string.Equals(Path.GetFileName(source), "tshock.sqlite", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("主城组同步来源无效");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT Username,Usergroup FROM Users WHERE ID = $id";
        command.Parameters.AddWithValue("$id", cityId);
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != name) throw new InvalidDataException("主城账号映射不一致");
        string group = row.GetString(1);
        if (group == "default") return group;
        // Require an explicit local ID/name approval for privileged assignments.
        if (group == "superadmin" && root.GetProperty("Administrators").EnumerateArray().Any(a =>
            a.GetProperty("Id").GetInt32() == cityId && a.GetProperty("Name").GetString() == name))
            return group;
        return "default";
    }
}
