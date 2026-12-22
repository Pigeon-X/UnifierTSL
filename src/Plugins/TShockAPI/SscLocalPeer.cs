using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TShockAPI;

internal static class SscLocalPeer
{
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(byte[]? table, ref int size, bool sort, int family, int type, int reserved);

    internal static uint Client(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id) ? id : 0;
    internal static uint Server(NamedPipeClientStream pipe) =>
        GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint id) ? id : 0;

    internal static bool TrustedRelay(uint pid)
    {
        if (pid == 0) return false;
        if (pid == Environment.ProcessId) return true; // In-process integration host.
        using var process = System.Diagnostics.Process.GetProcessById(checked((int)pid));
        string root = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!Path.IsPathFullyQualified(root)) return false;
        var expected = Path.Combine(root, "AurDimension", "Program", "AurDimension.Host.exe");
        var unified = Path.Combine(root, "流光控制台", "AurDimension", "Program", "AurDimension.Host.exe");
        var path = process.MainModule?.FileName;
        return string.Equals(path, expected, StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, unified, StringComparison.OrdinalIgnoreCase);
    }

    internal delegate uint ReadTable(byte[]? table, ref int size, int family);

    private static uint ReadOwnerTable(byte[]? table, ref int size, int family) =>
        GetExtendedTcpTable(table, ref size, false, family, 5, 0);

    // 两次系统调用之间连接数可能增长。仅在系统明确要求更大缓冲区时重读，
    // 任何错误、长度异常或持续增长均拒绝交接，不使用上一次的连接表。
    internal static byte[]? ReadSnapshot(int family, ReadTable read, out int size)
    {
        const uint InsufficientBuffer = 122;
        const int MaxBytes = 16 * 1024 * 1024;
        size = 0;
        if (read(null, ref size, family) != InsufficientBuffer) return null;
        for (int attempt = 0; attempt < 3 && size is >= 4 and <= MaxBytes; attempt++) {
            var table = new byte[size];
            uint result = read(table, ref size, family);
            if (result == 0) return size >= 4 && size <= table.Length ? table : null;
            if (result != InsufficientBuffer || size <= table.Length) return null;
        }
        return null;
    }

    // 同一用户仍可能运行多个进程。核对对端管道 PID 确实持有这条 ESTABLISHED 回环连接。
    internal static bool Owns(uint pid, int local, int remote)
    {
        if (pid == 0 || local is < 1 or > 65535 || remote is < 1 or > 65535 || local == remote) return false;
        int count = 0;
        foreach (int family in new[] { 2, 23 }) {
            byte[]? table = ReadSnapshot(family, ReadOwnerTable, out int size);
            if (table == null) return false;
            bool v6 = family == 23;
            int stride = v6 ? 56 : 24;
            int rows = BitConverter.ToInt32(table);
            if (rows < 0 || rows > (size - 4) / stride) return false;
            for (int i = 0; i < rows; i++) {
                var row = table.AsSpan(4 + i * stride, stride);
                if (BitConverter.ToInt32(row[(v6 ? 48 : 0)..]) != 5 ||
                    BinaryPrimitives.ReadUInt16BigEndian(row[(v6 ? 20 : 8)..]) != local ||
                    BinaryPrimitives.ReadUInt16BigEndian(row[(v6 ? 44 : 16)..]) != remote) continue;
                static bool Local(IPAddress ip) => IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
                if (!Local(new IPAddress(v6 ? row[..16] : row[4..8])) ||
                    !Local(new IPAddress(v6 ? row[24..40] : row[12..16]))) continue;
                if (BitConverter.ToUInt32(row[^4..]) != pid || ++count > 1) return false;
            }
        }
        return count == 1;
    }
}
