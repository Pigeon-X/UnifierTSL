namespace TShockAPI;

// 只做拒绝性预检。v1 的 accept 只有账号身份，并无可消费的单人来源。
// 即使源端收齐人物，目标也不能仅凭 Session 或一个布尔值签发单人许可。
internal sealed class SscAdmission(TransferConfig policy)
{
    internal enum Result { Waiting, ServerOnly, Refused }

    internal sealed class Request(SscAdmission owner, TransferIdentity identity, string name, CancellationToken lifetime)
    {
        internal readonly SscAdmission Owner = owner;
        internal readonly TransferIdentity Identity = identity;
        internal readonly string Name = name;
        internal readonly CancellationToken Lifetime = lifetime;
        internal volatile Result State;
    }

    private readonly object gate = new();
    private readonly Queue<Request> waiting = new();
    private bool disposed;
    private bool checking;

    internal Request Submit(TransferIdentity identity, string name, CancellationToken lifetime)
    {
        var request = new Request(this, identity, name, lifetime);
        lock (gate) {
            if (disposed || lifetime.IsCancellationRequested || waiting.Count >= 16 ||
                identity.Realm != policy.Realm || identity.CityId <= 0 || identity.Session == Guid.Empty ||
                identity.Generation == Guid.Empty || string.IsNullOrWhiteSpace(name))
                request.State = Result.Refused;
            else waiting.Enqueue(request);
        }
        return request;
    }

    // 由已有世界更新调用。尚未分配玩家槽，仅读实例账号策略，不访问其他图的人物。
    internal void CheckOne()
    {
        Request request;
        lock (gate) {
            if (disposed || checking || waiting.Count == 0) return;
            request = waiting.Dequeue();
            if (request.State != Result.Waiting || request.Lifetime.IsCancellationRequested) {
                request.State = Result.Refused;
                return;
            }
            checking = true;
        }
        bool ordinary = false;
        try {
            var id = request.Identity;
            ordinary = policy.ResolveGroup(id.Realm, id.CityId, request.Name) == "default";
        }
        catch (Exception) { /* 策略不可用时不能降级为普通授权。 */ }
        finally {
            lock (gate) {
                checking = false;
                if (request.State == Result.Waiting)
                    request.State = ordinary && !disposed && !request.Lifetime.IsCancellationRequested
                        ? Result.ServerOnly : Result.Refused;
            }
        }
    }

    internal bool AllowsServer(Request? request, TransferIdentity identity, string name)
    {
        lock (gate) {
            return !disposed && request != null && ReferenceEquals(this, request.Owner) &&
                request.Identity == identity && request.Name == name && !request.Lifetime.IsCancellationRequested &&
                request.State == Result.ServerOnly;
        }
    }

    internal void Cancel(Request request)
    {
        lock (gate) {
            request.State = Result.Refused;
            int count = waiting.Count;
            while (count-- > 0) {
                var next = waiting.Dequeue();
                if (!ReferenceEquals(request, next)) waiting.Enqueue(next);
            }
        }
    }

    internal void Stop()
    {
        lock (gate) {
            disposed = true;
            while (waiting.TryDequeue(out var item)) item.State = Result.Refused;
        }
    }
}
