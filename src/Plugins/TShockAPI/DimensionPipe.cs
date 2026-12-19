using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TShockAPI;

internal sealed record TransferConfig(bool Live, int Port, IReadOnlySet<int> PeerPorts, Guid Realm,
    Func<string, int, CancellationToken, Task<Guid?>> Verify, Func<Guid, int, string, string> ResolveGroup);

/// <summary>Only the account provider decides admission and group policy. TShock owns the socket and SSC.</summary>
public static class AccountService
{
    public static bool Required => DimensionTransfer.Enabled;
    public static bool Ready => DimensionTransfer.Active != null;
    public static bool Survival => DimensionTransfer.Active?.Live ?? throw new InvalidOperationException("账号服务未就绪");

    public static IDisposable Register(bool survival, int port, int peerPort, Guid realm,
        Func<string, int, CancellationToken, Task<Guid?>> verify, Func<Guid, int, string, string> resolveGroup)
    {
        return Register(survival, port, peerPort, realm, verify, resolveGroup, []);
    }

    public static IDisposable Register(bool survival, int port, int peerPort, Guid realm,
        Func<string, int, CancellationToken, Task<Guid?>> verify, Func<Guid, int, string, string> resolveGroup,
        int[] additionalPeers)
    {
        ArgumentNullException.ThrowIfNull(additionalPeers);
        var peers = additionalPeers.Append(peerPort).ToHashSet();
        if (port is < 1 or > 65535 || realm == Guid.Empty || peers.Count != additionalPeers.Length + 1 ||
            peers.Any(p => p is < 1 or > 65535 || p == port))
            throw new ArgumentException("账号服务配置无效");
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(resolveGroup);
        return DimensionTransfer.Install(new(survival, port, peers, realm, verify, resolveGroup));
    }
}
internal sealed record TransferIdentity(int CityId, Guid Realm, Guid Generation, Guid Session);
internal sealed record Admission(string Name, Socket Socket, int Port, TransferIdentity Identity, long Start);

internal sealed class DimensionPipe(TransferConfig config, Func<string, int, TransferIdentity?> lookup,
    Func<int, Socket?> findSocket, TimeProvider? clock = null) : IDisposable
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource stop = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<int, Admission> pending = new();
    private readonly Dictionary<Guid, long> used = new();
    private readonly SemaphoreSlim capacity = new(16);

    internal static JsonElement Parse(byte[] data, params string[] keys) {
        if (data.Length > 4096) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 2 });
        var obj = doc.RootElement;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in obj.EnumerateObject())
            if (!seen.Add(field.Name)) throw new InvalidDataException();
        if (keys.Length != 0 && !seen.SetEquals(keys)) throw new InvalidDataException();
        return obj.Clone();
    }

    private static async Task<byte[]> Read(Stream stream, CancellationToken ct) {
        byte[] data = new byte[4097];
        int count = 0;
        while (count < data.Length) {
            int n = await stream.ReadAsync(data.AsMemory(count), ct).ConfigureAwait(false);
            if (n == 0 || Array.IndexOf(data, (byte)13, count, n) >= 0) throw new InvalidDataException();
            int end = Array.IndexOf(data, (byte)10, count, n);
            count += n;
            if (end >= 0) return end == count - 1 ? data[..end] : throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }

    private static ValueTask Write(Stream stream, object value, CancellationToken ct) =>
        stream.WriteAsync(new ReadOnlyMemory<byte>([.. JsonSerializer.SerializeToUtf8Bytes(value), 10]), ct);

    internal static bool Matches(Socket? socket, int gamePort, int clientPort) {
        static bool Local(IPAddress ip) => IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
        try {
            return socket is { Connected: true, LocalEndPoint: IPEndPoint local, RemoteEndPoint: IPEndPoint remote }
                && local.Port == gamePort && remote.Port == clientPort && Local(local.Address) && Local(remote.Address)
                && !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return false; }
    }

    private bool Expired(long start) => time.GetElapsedTime(start) >= TimeSpan.FromSeconds(10);
    internal bool Valid(Admission grant, string name, Socket? socket) =>
        grant.Name == name && ReferenceEquals(grant.Socket, socket) && !Expired(grant.Start)
        && Matches(socket, config.Port, grant.Port);

    internal bool Take(Socket? socket, string name, out Admission? grant) {
        grant = null;
        if (socket?.RemoteEndPoint is not IPEndPoint remote || !Matches(socket, config.Port, remote.Port))
            return !config.Live;
        lock (pending) {
            if (!pending.Remove(remote.Port, out grant)) return !config.Live;
            return Valid(grant, name, socket);
        }
    }

    // The relay supplies only the two loopback connections. Account and
    // whitelist data stay inside the two UTSL processes and the local bot.
    private async Task<bool> PreparePeer(string name, int port, int peerPort, TransferIdentity identity, CancellationToken ct) {
        using var peer = new NamedPipeClientStream(".", $"PigeonUTSL-Transfer-v1-{peerPort}",
            PipeDirection.InOut, Options, TokenImpersonationLevel.Identification);
        await peer.ConnectAsync(1000, ct).ConfigureAwait(false);
        await Write(peer, new { Action = "accept", Name = name, ClientPort = port, PeerPort = config.Port,
            identity.CityId, identity.Realm, identity.Generation, identity.Session }, ct).ConfigureAwait(false);
        return Parse(await Read(peer, ct).ConfigureAwait(false), "Ok").GetProperty("Ok").GetBoolean();
    }

    private async Task<object> Process(byte[] data, CancellationToken ct) {
        var request = Parse(data);
        var name = request.GetProperty("Name").GetString();
        int port = request.GetProperty("ClientPort").GetInt32();
        int peerPort = request.GetProperty("PeerPort").GetInt32();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 32 || name.Any(char.IsControl) ||
            port is < 1 or > 65535 || !config.PeerPorts.Contains(peerPort))
            return new { Ok = false };
        switch (request.GetProperty("Action").GetString()) {
            case "handoff":
                Parse(data, "Action", "Name", "ClientPort", "PeerPort", "TargetPort");
                int target = request.GetProperty("TargetPort").GetInt32();
                if (target is < 1 or > 65535) return new { Ok = false };
                var current = lookup(name, port);
                var denied = new { Ok = false, Message = "请先登录当前角色，再切换服务器。" };
                if (current == null || current.Realm != config.Realm) return denied;
                Guid? generation = config.Live ? current.Generation : await config.Verify(name, current.CityId, ct).ConfigureAwait(false);
                if (generation == null)
                    return new { Ok = false, Message = "尚未加入白名单。请在白名单群发送 /绑定 玩家名。" };
                if (lookup(name, port) != current) return denied;
                bool ready = await PreparePeer(name, target, peerPort, current with { Generation = generation.Value }, ct)
                    .ConfigureAwait(false);
                return new { Ok = ready && lookup(name, port) == current };
            case "accept":
                Parse(data, "Action", "Name", "ClientPort", "PeerPort", "CityId", "Realm", "Generation", "Session");
                var identity = new TransferIdentity(request.GetProperty("CityId").GetInt32(),
                    Guid.Parse(request.GetProperty("Realm").GetString()!), Guid.Parse(request.GetProperty("Generation").GetString()!),
                    Guid.Parse(request.GetProperty("Session").GetString()!));
                if (identity.CityId <= 0 || identity.Realm != config.Realm || identity.Generation == Guid.Empty ||
                    identity.Session == Guid.Empty) return new { Ok = false };
                // TCP connect can finish before the coordinator publishes the accepted socket.
                Socket? socket = null;
                for (int attempt = 0; attempt < 30 && (socket = findSocket(port)) == null; attempt++)
                    await Task.Delay(10, ct).ConfigureAwait(false);
                if (socket == null || !Matches(socket, config.Port, port)) return new { Ok = false };
                if (config.Live && await config.Verify(name, identity.CityId, ct).ConfigureAwait(false) != identity.Generation)
                    return new { Ok = false };
                lock (pending) {
                    ct.ThrowIfCancellationRequested();
                    foreach (var key in pending.Where(x => Expired(x.Value.Start)).Select(x => x.Key).ToArray()) pending.Remove(key);
                    foreach (var key in used.Where(x => Expired(x.Value)).Select(x => x.Key).ToArray()) used.Remove(key);
                    if (used.Count >= 1024 || pending.ContainsKey(port) || used.ContainsKey(identity.Session)
                        || !ReferenceEquals(socket, findSocket(port)) || !Matches(socket, config.Port, port))
                        return new { Ok = false };
                    var start = time.GetTimestamp();
                    used.Add(identity.Session, start);
                    pending.Add(port, new(name, socket, port, identity, start));
                }
                return new { Ok = true };
            default: return new { Ok = false };
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetNamedPipeClientComputerName(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,
        System.Text.StringBuilder name, uint length);

    private async Task Serve(NamedPipeServerStream client, CancellationToken token) {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
            timeout.CancelAfter(3000);
            var ct = timeout.Token;
            try {
                var host = new System.Text.StringBuilder(256);
                // Windows returns ERROR_PIPE_LOCAL (229) for a local NPFS connection.
                if (GetNamedPipeClientComputerName(client.SafePipeHandle, host, 256) ||
                    Marshal.GetLastWin32Error() != 229) return;
                var data = await Read(client, ct).ConfigureAwait(false);
                object result;
                try { result = await Process(data, ct).ConfigureAwait(false); }
                catch { result = new { Ok = false }; }
                await Write(client, result, ct).ConfigureAwait(false);
            }
            catch { /* Closed, malformed or timed out. Never log frames or identities. */ }
            finally { capacity.Release(); }
        }
    }

    internal void Start() => _ = Listen(stop.Token);
    private async Task Listen(CancellationToken token) {
        while (!token.IsCancellationRequested) {
            NamedPipeServerStream? server = null;
            try {
                await capacity.WaitAsync(token).ConfigureAwait(false);
                try {
                    server = new($"PigeonUTSL-Transfer-v1-{config.Port}", PipeDirection.InOut,
                        17, PipeTransmissionMode.Byte, Options);
                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    _ = Serve(server, token);
                }
                catch { server?.Dispose(); capacity.Release(); throw; }
            }
            catch (OperationCanceledException) { return; }
            catch { await Task.Delay(500, token).ConfigureAwait(false); }
        }
    }
    public void Dispose() => stop.Cancel();
}
