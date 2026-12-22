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
    Func<string, int, CancellationToken, Task<Guid?>> Verify, Func<Guid, int, string, string> ResolveGroup)
{
    internal bool Unified { get; init; }
    public bool RequireBinding { get; init; } = Live;

    // Only the destination decides admission. A free source passes the connection
    // nonce in place of a grant. It can never authorize entry to a restricted world.
    internal TransferIdentity Outgoing(TransferIdentity id) =>
        RequireBinding ? id : id with { Generation = id.Session };

    internal async Task<Guid?> Admit(string name, TransferIdentity id, CancellationToken ct)
    {
        if (!RequireBinding) return id.Generation;
        var proof = await Verify(name, id.CityId, ct).ConfigureAwait(false);
        if (proof == null || proof == Guid.Empty || ct.IsCancellationRequested) return null;
        return id.Generation == id.Session || id.Generation == proof ? proof : null;
    }
}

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
        int[] additionalPeers) =>
        Register(survival, port, peerPort, realm, verify, resolveGroup, additionalPeers, survival);

    public static IDisposable Register(bool survival, int port, int peerPort, Guid realm,
        Func<string, int, CancellationToken, Task<Guid?>> verify, Func<Guid, int, string, string> resolveGroup,
        int[] additionalPeers, bool requireBinding) =>
        RegisterCore(survival, port, peerPort, realm, verify, resolveGroup, additionalPeers, requireBinding, false);

    public static IDisposable RegisterUnified(bool survival, int port, int peerPort, Guid realm,
        Func<Guid, int, string, string> resolveGroup, int[] additionalPeers) =>
        RegisterCore(survival, port, peerPort, realm, (_, _, _) => throw new InvalidOperationException(),
            resolveGroup, additionalPeers, survival, true);

    private static IDisposable RegisterCore(bool survival, int port, int peerPort, Guid realm,
        Func<string, int, CancellationToken, Task<Guid?>> verify, Func<Guid, int, string, string> resolveGroup,
        int[] additionalPeers, bool requireBinding, bool unified)
    {
        if (unified && !DimensionTransfer.PersonalCandidate)
            throw new InvalidOperationException("统一会话需要启用本机 SSC 交接");
        if (!survival && requireBinding) throw new ArgumentException("主城不检查 QQ 绑定");
        ArgumentNullException.ThrowIfNull(additionalPeers);
        var peers = additionalPeers.Append(peerPort).ToHashSet();
        if (port is < 1 or > 65535 || realm == Guid.Empty || peers.Count != additionalPeers.Length + 1 ||
            peers.Any(p => p is < 1 or > 65535 || p == port))
            throw new ArgumentException("账号服务配置无效");
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(resolveGroup);
        return DimensionTransfer.Install(new(survival, port, peers, realm, verify, resolveGroup) { RequireBinding = requireBinding, Unified = unified });
    }
}
internal sealed record TransferIdentity(int CityId, Guid Realm, Guid Generation, Guid Session);
internal sealed record Admission(string Name, Socket Socket, int Port, TransferIdentity Identity, long Start,
    SscVisit? Visit = null);

internal sealed partial class DimensionPipe(TransferConfig config, Func<string, int, TransferIdentity?> lookup,
    Func<int, Socket?> findSocket, TimeProvider? clock = null, bool personalCandidate = false) : IDisposable
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly CancellationTokenSource stop = new();
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<int, Admission> pending = new();
    private readonly Dictionary<Guid, long> used = new();
    private readonly SemaphoreSlim capacity = new(16);
    internal readonly SscTransit? Transit = personalCandidate ? new() : null;
    private readonly SscAdmission? admissions = personalCandidate && config.Live ? new(config) : null;
    private long nextExpiry;
    internal void UpdateTransit(UnifierTSL.Servers.ServerContext world) {
        if (Transit == null) return;
        Transit.Update(world);
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref nextExpiry) || !Monitor.TryEnter(pending)) return;
        try {
            Volatile.Write(ref nextExpiry, now + 250);
            foreach (var entry in pending)
                if (Expired(entry.Value.Start) || entry.Value.Visit?.Current == false)
                    pending.Remove(entry.Key);
            foreach (var entry in used)
                if (Expired(entry.Value)) used.Remove(entry.Key);
        }
        finally { Monitor.Exit(pending); }
    }

    internal void CheckAdmissionOnWorld() => admissions?.CheckOne();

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
        !stop.IsCancellationRequested && grant.Visit?.Current != false && grant.Name == name && ReferenceEquals(grant.Socket, socket) && !Expired(grant.Start)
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

    // Only on the already PID/socket-checked relay pipe. Tokens never enter game packets.
    private static async Task<string?> AuthorizeRoute(NamedPipeServerStream relay, SscVisit visit, bool commit, CancellationToken ct)
    {
        var r = visit.Route;
        if (!r.Current) return "Denied";
        await Write(relay, new { Challenge = r.Attempt, r.Source, r.Client, r.Target, r.Next, r.Name,
            r.Identity.Realm, r.Identity.CityId, Commit = commit }, ct).ConfigureAwait(false);
        var answer = Parse(await Read(relay, ct).ConfigureAwait(false), "Attempt", "Grant", "Commit", "Unbound");
        if (!r.Current || answer.GetProperty("Attempt").GetGuid() != r.Attempt ||
            answer.GetProperty("Commit").GetBoolean() != commit) return "Denied";
        var value = answer.GetProperty("Grant").GetGuid();
        if (answer.GetProperty("Unbound").GetBoolean()) return value == Guid.Empty ? "Unbound" : "Denied";
        if (value == Guid.Empty || commit && value != visit.BindingGeneration) return "Denied";
        visit.BindingGeneration = value;
        return null;
    }

    private async Task<object> Process(byte[] data, CancellationToken ct, NamedPipeServerStream client) {
        var request = Parse(data);
        var action = request.GetProperty("Action").GetString();
        if (action == "ssc-origin" && Transit != null && !config.Live) {
            Parse(data, "Action", "ClientPort");
            int origin = request.GetProperty("ClientPort").GetInt32();
            uint proxy = SscLocalPeer.Client(client);
            return new { Ok = (!config.Unified || SscLocalPeer.TrustedRelay(proxy)) && SscLocalPeer.Owns(proxy, origin, config.Port) &&
                AcceptedSocket(origin, ct) is { } fresh && DimensionTransfer.LocalPlayer(fresh) == null &&
                Transit.Origin(fresh, proxy) };
        }
        var name = request.GetProperty("Name").GetString();
        int port = request.GetProperty("ClientPort").GetInt32();
        int peerPort = request.GetProperty("PeerPort").GetInt32();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 32 || name.Any(char.IsControl) ||
            port is < 1 or > 65535 || !config.PeerPorts.Contains(peerPort))
            return new { Ok = false };
        if (Transit != null && action is "handoff-ssc" or "ssc-ready" or "ssc-commit" or "ssc-abort") {
            Parse(data, "Action", "Name", "ClientPort", "PeerPort", "TargetPort", "Attempt");
            var attempt = request.GetProperty("Attempt").GetGuid();
            int next = request.GetProperty("TargetPort").GetInt32();
            uint proxy = SscLocalPeer.Client(client);
            if (config.Unified && !SscLocalPeer.TrustedRelay(proxy)) return Reply("Denied");
            if (attempt == Guid.Empty || !SscLocalPeer.Owns(proxy, port, config.Port) ||
                findSocket(port) is not { } outgoing)
                return Reply("Denied");
            var visit = Transit.Find(attempt, proxy);
            if (action == "handoff-ssc") {
                if (visit != null || !SscLocalPeer.Owns(proxy, next, peerPort) || lookup(name, port) is not { } session) return Reply("Denied");
                long deadline = Environment.TickCount64 + 10000;
                if (session.Realm != config.Realm || lookup(name, port) != session) return Reply("Denied");
                var route = new SscRoute(attempt, name, config.Port, port, peerPort, next,
                    config.Outgoing(session), deadline);
                visit = new(route, outgoing, proxy);
                if (!visit.Enter() || !Transit.Add(visit)) return Reply("Denied");
            }
            if (visit == null || !ReferenceEquals(visit.Socket, outgoing) || visit.Route.Name != name ||
                visit.Route.Target != peerPort || visit.Route.Next != next || visit.Route.Client != port ||
                visit.Route.Source != config.Port || action != "handoff-ssc" && !visit.Enter()) return Reply("Denied");
            var key = visit.Route;
            bool keep = false;
            try {
                if (!visit.Current || visit.Relinquished) return Reply("Denied");
                if (action != "handoff-ssc" && !SscLocalPeer.Owns(proxy, next, peerPort))
                    return Reply(action == "ssc-commit" && !visit.Relinquished ? "Stay" : "Denied");
                if (action == "handoff-ssc" && !SelectSource(visit, ct)) return Reply("Denied");
                if (action == "ssc-commit" && !visit.Move(SscPhase.Ready, SscPhase.Sending))
                    return Reply("Stay");
                bool cancelCommit = false;
                if (config.Unified && action is "handoff-ssc" or "ssc-commit") {
                    string? reject;
                    try { reject = await AuthorizeRoute(client, visit, action == "ssc-commit", ct).ConfigureAwait(false); }
                    catch (Exception) when (action == "ssc-commit" && !ct.IsCancellationRequested) {
                        reject = "Denied"; // discard the target reservation before letting the source continue
                    }
                    if (reject != null) {
                        if (action != "ssc-commit") return Reply(reject);
                        cancelCommit = true;
                    }
                    if (lookup(name, port)?.Session != key.Identity.Session || !visit.Current) {
                        if (action != "ssc-commit") return Reply("Denied");
                        cancelCommit = true;
                    }
                }
                using var peer = new NamedPipeClientStream(".", $"PigeonUTSL-Transfer-v1-{peerPort}",
                    PipeDirection.InOut, Options, TokenImpersonationLevel.Identification);
                await peer.ConnectAsync(650, ct).ConfigureAwait(false);
                uint pid = SscLocalPeer.Server(peer);
                if (!SscLocalPeer.Owns(pid, peerPort, next) || visit.Peer != 0 && visit.Peer != pid)
                    return Reply(action == "ssc-commit" ? "Stay" : "Denied");
                visit.Peer = pid;
                var signedRoute = !config.Unified ? key : key with { Identity = key.Identity with { Generation = visit.BindingGeneration } };
                await Write(peer, Header(cancelCommit ? "ssc-abort" : action, signedRoute, proxy, visit.Personal), ct).ConfigureAwait(false);
                string? mode = Mode(await Read(peer, ct).ConfigureAwait(false));
                if (cancelCommit) return Reply("Stay");
                if (action == "handoff-ssc") {
                    if (lookup(name, port)?.Session != key.Identity.Session) return Reply("Denied");
                    if (mode == "Unbound") return Reply("Unbound");
                    if (mode == "Server" && !visit.Personal) return Reply("Server");
                    if (!visit.Personal || mode != "Personal" || !CheckSource(visit, false, null, ct)) return Reply("Denied");
                    keep = true;
                    return Reply("Personal");
                }
                if (action == "ssc-ready" && mode is "Waiting" or "Ready") {
                    if (mode == "Ready" && !CheckSource(visit, false, null, ct)) return Reply("Denied");
                    if (mode == "Ready" && visit.Phase != SscPhase.Ready &&
                        !visit.Move(SscPhase.Preparing, SscPhase.Ready)) return Reply("Denied");
                    keep = true;
                    return Reply(mode);
                }
                if (action == "ssc-abort" && mode == "Aborted") return Reply("Aborted");
                if (action != "ssc-commit" || mode != "Pull") return Reply(action == "ssc-commit" ? "Stay" : "Denied");
                byte[] image = new byte[SscImage.Size];
                try {
                    if (!visit.Current || !SscLocalPeer.Owns(proxy, next, peerPort) ||
                        !SscLocalPeer.Owns(pid, peerPort, next) || !CheckSource(visit, true, image, ct))
                        return Reply(visit.Relinquished ? "Denied" : "Stay");
                    await peer.WriteAsync(image.AsMemory(), ct).ConfigureAwait(false);
                    Array.Clear(image);
                    return Reply(Mode(await Read(peer, ct).ConfigureAwait(false)) == "Applied" &&
                        !ct.IsCancellationRequested ? "Applied" : "Denied");
                }
                finally { Array.Clear(image); }
            }
            catch (Exception) when (action == "ssc-commit" && !visit.Relinquished && !ct.IsCancellationRequested) {
                return Reply("Stay");
            }
            finally {
                if (!keep) {
                    Transit.Remove(visit);
                    if (visit.Personal && !visit.Relinquished && visit.Peer != 0)
                        DimensionTransfer.RenewAfterCancellation(visit);
                }
                visit.Exit();
            }
        }
        if (Transit != null && action == (config.Unified ? "ssc-peer-session" : "ssc-peer")) {
            var route = DecodeHeader(data, request, name, port, peerPort, out string command, out uint proxy);
            uint pid = SscLocalPeer.Client(client);
            if (config.Unified && !SscLocalPeer.TrustedRelay(proxy)) return Reply("Denied");
            if (!route.Current || route.Target != config.Port || route.Identity.Realm != config.Realm ||
                !SscLocalPeer.Owns(pid, peerPort, route.Client) || !SscLocalPeer.Owns(proxy, route.Client, peerPort) ||
                !SscLocalPeer.Owns(proxy, port, config.Port) || AcceptedSocket(port, ct) is not { } incoming)
                return Reply("Denied");
            if (command == "handoff-ssc") {
                Guid? grant = config.Unified ? route.Identity.Generation : await config.Admit(name, route.Identity, ct).ConfigureAwait(false);
                if (grant == null) return Reply("Unbound");
                return Reply(PrepareTarget(route, incoming, pid, proxy, request.GetProperty("Personal").GetBoolean(), grant.Value, ct));
            }
            var visit = Transit.Find(route.Attempt, pid);
            if (visit == null || visit.Route != route || !visit.Personal || !request.GetProperty("Personal").GetBoolean() ||
                visit.Peer != proxy || !ReferenceEquals(incoming, visit.Socket))
                return Reply("Denied");
            if (command == "ssc-ready")
                return Reply(visit.Phase == SscPhase.Ready ? "Ready" :
                    visit.Phase == SscPhase.Preparing ? "Waiting" : "Denied");
            if (command == "ssc-abort" && (visit.Move(SscPhase.Preparing, SscPhase.Closed) ||
                visit.Move(SscPhase.Ready, SscPhase.Closed))) {
                Transit.Remove(visit);
                lock (pending) {
                    if (pending.TryGetValue(route.Next, out var grant) && ReferenceEquals(grant.Visit, visit))
                        pending.Remove(route.Next);
                }
                return Reply("Aborted");
            }
            if (command != "ssc-commit" || !visit.Move(SscPhase.Ready, SscPhase.Sending)) return Reply("Denied");
            byte[] image = new byte[SscImage.Size];
            try {
                if ((config.Unified ? route.Identity.Generation : await config.Admit(name, route.Identity, ct).ConfigureAwait(false)) != visit.BindingGeneration ||
                    !CheckTarget(visit, null, ct)) return Reply("Denied");
                await Write(client, Reply("Pull"), ct).ConfigureAwait(false);
                await client.ReadExactlyAsync(image.AsMemory(), ct).ConfigureAwait(false);
                return Reply(CheckTarget(visit, image, ct) ? "Applied" : "Denied");
            }
            finally {
                Array.Clear(image);
                Transit.Remove(visit);
            }
        }
        if (config.Unified) return new { Ok = false, Message = "需要统一会话交接，请重新登录。" };
        switch (action) {
            case "handoff":
                Parse(data, "Action", "Name", "ClientPort", "PeerPort", "TargetPort");
                int target = request.GetProperty("TargetPort").GetInt32();
                if (target is < 1 or > 65535) return new { Ok = false };
                var current = lookup(name, port);
                var denied = new { Ok = false, Message = "请先登录当前角色，再切换服务器。" };
                if (current == null || current.Realm != config.Realm) return denied;
                if (Transit != null && (findSocket(port) is not { } connected ||
                    DimensionTransfer.LocalPlayer(connected) is not { } owner ||
                    !Transit.OnWorld(owner, () => owner.IsLoggedIn && owner.Account?.Group != "superadmin" &&
                        !owner.UsesPersonalCharacter && !owner.HasCompleteCityUplink, ct))) return denied;
                if (lookup(name, port) != current) return denied;
                bool ready = await PreparePeer(name, target, peerPort, config.Outgoing(current), ct)
                    .ConfigureAwait(false);
                if (!ready && personalCandidate)
                    return new { Ok = false, Message = "目标服未确认本次交接，已取消传送。请重新选角后进入。" };
                return new { Ok = ready && lookup(name, port) == current };
            case "accept":
                Parse(data, "Action", "Name", "ClientPort", "PeerPort", "CityId", "Realm", "Generation", "Session");
                var identity = new TransferIdentity(request.GetProperty("CityId").GetInt32(),
                    Guid.Parse(request.GetProperty("Realm").GetString()!), Guid.Parse(request.GetProperty("Generation").GetString()!),
                    Guid.Parse(request.GetProperty("Session").GetString()!));
                if (identity.CityId <= 0 || identity.Realm != config.Realm || identity.Generation == Guid.Empty ||
                    identity.Session == Guid.Empty) return new { Ok = false };
                // 复用原来的套接字就绪窗口，不另起轮询。窗口内始终绑定第一次匹配的连接。
                Socket? socket = null;
                SscAdmission.Request? check = null;
                try {
                    for (int attempt = 0; ; attempt++) {
                        if (socket == null && (socket = findSocket(port)) != null) {
                            if (!Matches(socket, config.Port, port)) return new { Ok = false };
                            var grant = await config.Admit(name, identity, ct).ConfigureAwait(false);
                            if (grant == null) return new { Ok = false };
                            identity = identity with { Generation = grant.Value };
                            check = admissions?.Submit(identity, name, ct);
                        }
                        if (socket != null && (check == null || check.State != SscAdmission.Result.Waiting))
                            return new { Ok = TryIssue(name, socket, port, identity, check, ct) };
                        if (attempt >= 30) return new { Ok = false };
                        await Task.Delay(10, ct).ConfigureAwait(false);
                    }
                }
                finally {
                    if (check != null) admissions!.Cancel(check);
                }
            default: return new { Ok = false };
        }
    }

    // 最终签发前同时复核预检归属、取消状态和活连接。预检不能跳过原有的一次性 Session。
    private bool TryIssue(string name, Socket socket, int port, TransferIdentity identity,
        SscAdmission.Request? check, CancellationToken ct) {
        lock (pending) {
            if (ct.IsCancellationRequested || stop.IsCancellationRequested ||
                admissions != null && !admissions.AllowsServer(check, identity, name)) return false;
            foreach (var key in pending.Where(x => Expired(x.Value.Start)).Select(x => x.Key).ToArray()) pending.Remove(key);
            foreach (var key in used.Where(x => Expired(x.Value)).Select(x => x.Key).ToArray()) used.Remove(key);
            if (used.Count >= 1024 || pending.ContainsKey(port) || used.ContainsKey(identity.Session)
                || !ReferenceEquals(socket, findSocket(port)) || !Matches(socket, config.Port, port))
                return false;
            var start = time.GetTimestamp();
            used.Add(identity.Session, start);
            pending.Add(port, new(name, socket, port, identity, start));
            return true;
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
                try { result = await Process(data, ct, client).ConfigureAwait(false); }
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
    public void Dispose() {
        stop.Cancel();
        admissions?.Stop();
        Transit?.Stop();
        lock (pending) {
            pending.Clear();
            used.Clear();
        }
    }
}
