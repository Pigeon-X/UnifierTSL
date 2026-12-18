using System.Security.Cryptography;
using System.Text;

namespace TShockAPI.DB;

internal static class DeviceStamp
{
    internal static bool Matches(string? recorded, string? current) =>
        !string.IsNullOrWhiteSpace(recorded) && string.Equals(recorded, current, StringComparison.Ordinal);

    // Only a digest is persisted. A password change through another service also invalidates it.
    internal static string Create(int id, string name, string group, string passwordHash, string uuid) {
        using var data = new MemoryStream();
        using (var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true)) {
            writer.Write(id);
            writer.Write(name);
            writer.Write(group);
            writer.Write(passwordHash);
            writer.Write(uuid);
        }
        return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
    }
}
