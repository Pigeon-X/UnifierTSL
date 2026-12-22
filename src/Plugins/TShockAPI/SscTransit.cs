using System.Net.Sockets;
using UnifierTSL.Servers;

namespace TShockAPI;

// 两端分别持有控制状态，准备阶段没有物品。仅在源端放弃控制后传送一帧。
internal sealed record SscRoute(Guid Attempt, string Name, int Source, int Client, int Target, int Next,
    TransferIdentity Identity, long Deadline)
{
    internal bool Current => Attempt != Guid.Empty && Identity.Session != Guid.Empty &&
        Identity.Generation != Guid.Empty && Identity.Realm != Guid.Empty && Identity.CityId > 0 &&
        Deadline - Environment.TickCount64 is > 0 and <= 10000;
}

internal enum SscPhase { Preparing, Ready, Sending, Applied, Closed }

internal sealed class SscVisit(SscRoute route, Socket socket, uint caller)
{
    internal readonly SscRoute Route = route;
    internal readonly Socket Socket = socket;
    internal readonly uint Caller = caller;
    internal uint Peer;
    internal TSPlayer? Player;
    internal object? Account;
    internal long Revision;
    internal Guid BindingGeneration;
    internal bool Personal;
    internal volatile bool Relinquished;
    private int busy;
    internal bool Enter() => Interlocked.CompareExchange(ref busy, 1, 0) == 0;
    internal void Exit() => Volatile.Write(ref busy, 0);
    private int phase;
    internal SscPhase Phase => (SscPhase)Volatile.Read(ref phase);
    internal bool Current => Route.Current && Phase != SscPhase.Closed;
    internal bool Move(SscPhase from, SscPhase to) =>
        Route.Current && Interlocked.CompareExchange(ref phase, (int)to, (int)from) == (int)from;
    internal void Close() => Interlocked.Exchange(ref phase, (int)SscPhase.Closed);
}

// 由现有管道服务提交，只有宿主世界更新可以执行。世界线程不等待其他世界或管道。
internal sealed class SscTransit
{
    private sealed class Work(TSPlayer? owner, Func<bool> body, CancellationToken lifetime)
    {
        internal readonly TSPlayer? Owner = owner;
        internal readonly Func<bool> Body = body;
        internal readonly CancellationToken Lifetime = lifetime;
        internal bool Done, Result, Running;
    }

    private readonly object gate = new();
    private readonly Dictionary<Guid, SscVisit> visits = new();
    private readonly Dictionary<Guid, long> spent = new();
    private readonly Dictionary<Socket, (long Deadline, uint Owner)> origins = new();
    private readonly List<Work> queue = [];
    private bool stopped;
    private long nextSweep;

    internal bool Origin(Socket socket, uint owner)
    {
        lock (gate) {
            Sweep();
            return !stopped && owner != 0 && origins.Count < 256 &&
                origins.TryAdd(socket, (Environment.TickCount64 + 10000, owner));
        }
    }

    internal uint TakeOrigin(Socket socket)
    {
        lock (gate)
            return !stopped && origins.Remove(socket, out var item) &&
                item.Deadline > Environment.TickCount64 ? item.Owner : 0;
    }

    internal bool Add(SscVisit visit)
    {
        lock (gate) {
            Sweep();
            var route = visit.Route;
            if (stopped || !visit.Current || visit.Caller == 0 || visits.Count >= 64 ||
                spent.Count >= 1024 || spent.ContainsKey(route.Attempt) ||
                visits.Values.Any(v => v.Current && ReferenceEquals(v.Socket, visit.Socket))) return false;
            visits.Add(route.Attempt, visit);
            spent.Add(route.Attempt, route.Deadline + 10000);
            return true;
        }
    }

    internal SscVisit? Find(Guid attempt, uint caller)
    {
        lock (gate)
            return !stopped && visits.TryGetValue(attempt, out var v) && v.Current && v.Caller == caller ? v : null;
    }

    internal void Remove(SscVisit visit)
    {
        lock (gate) {
            if (visits.TryGetValue(visit.Route.Attempt, out var found) && ReferenceEquals(visit, found))
                visits.Remove(visit.Route.Attempt);
            visit.Close();
        }
    }

    internal void Leave(TSPlayer player)
    {
        lock (gate)
            foreach (var visit in visits.Values)
                if (ReferenceEquals(visit.Player, player)) visit.Close();
    }

    // 只供服务端管道处理入口调用。超时的排队请求直接删除，不能稍后作用于新连接。
    internal bool OnWorld(TSPlayer? owner, Func<bool> body, CancellationToken ct, int queueTimeoutMs = 850)
    {
        var work = new Work(owner, body, ct);
        lock (gate) {
            if (stopped || ct.IsCancellationRequested || queue.Count >= 16) return false;
            queue.Add(work);
            long until = Environment.TickCount64 + queueTimeoutMs;
            while (!work.Done && !work.Running && !stopped && !ct.IsCancellationRequested) {
                long left = until - Environment.TickCount64;
                if (left <= 0) break;
                Monitor.Wait(gate, (int)Math.Min(left, 100));
            }
            if (!work.Done && !work.Running) queue.Remove(work);
            // 回调正在用管道帧。由回调本身检查期限，返回后才可清零，不能并发清空。
            while (work.Running) Monitor.Wait(gate);
            return work.Done && work.Result && !ct.IsCancellationRequested && !stopped;
        }
    }

    internal void Update(ServerContext world)
    {
        Work? work;
        lock (gate) {
            if (stopped) return;
            Sweep();
            if (queue.Count == 0) return;
            work = queue.Find(w => w.Owner == null ||
                ReferenceEquals(TShock.Players[w.Owner.Index], w.Owner) && w.Owner.GetCurrentServer() == world);
            if (work == null) return;
            queue.Remove(work);
            work.Running = true;
        }
        bool success = false;
        try {
            success = !work.Lifetime.IsCancellationRequested && work.Body();
        }
        catch (Exception) { /* 不记录载荷、身份或异常正文。 */ }
        finally {
            lock (gate) {
                work.Result = success;
                work.Running = false;
                work.Done = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    private void Sweep()
    {
        long now = Environment.TickCount64;
        if (nextSweep > now) return;
        nextSweep = now + 250;
        foreach (var pair in visits)
            if (!pair.Value.Current) { pair.Value.Close(); visits.Remove(pair.Key); }
        foreach (var pair in spent) if (pair.Value <= now) spent.Remove(pair.Key);
        foreach (var pair in origins) if (pair.Value.Deadline <= now) origins.Remove(pair.Key);
    }

    internal void Stop()
    {
        lock (gate) {
            stopped = true;
            foreach (var visit in visits.Values) visit.Close();
            visits.Clear();
            spent.Clear();
            origins.Clear();
            queue.Clear();
            Monitor.PulseAll(gate);
        }
    }
}
