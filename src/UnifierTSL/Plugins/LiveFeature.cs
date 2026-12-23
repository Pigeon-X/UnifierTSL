namespace UnifierTSL.Plugins;

// The stable plugin keeps every hook, world, player and database handle. A replaceable
// function receives only values. A reader already in flight can finish on the old delegate.
public interface ILiveFeatureOwner
{
    LiveFeature Feature { get; }
}

public abstract class LiveFeature
{
    public abstract string Description { get; }
    public abstract string Contract { get; }
    public abstract long Generation { get; }
    public abstract void Reinitialize();
    public abstract void Validate(string contract, Delegate candidate);
    public abstract void Install(object owner, string contract, Func<Delegate> factory);
    public abstract void Remove(object owner);
}

public sealed class LiveFeature<T> : LiveFeature where T : Delegate
{
    private readonly object gate = new();
    private readonly Func<T> original;
    private readonly Action<T> check;
    private T active;
    private object? owner;
    private Func<Delegate>? replacement;
    private long generation = 1;
    public override string Description { get; }
    public override string Contract { get; }
    public override long Generation => Interlocked.Read(ref generation);
    public T Current => Volatile.Read(ref active);

    public LiveFeature(string description, string contract, Func<T> factory, Action<T> validate)
    {
        Description = description;
        Contract = contract;
        original = factory;
        check = validate;
        active = factory();
        Validate(contract, active);
    }

    public override void Validate(string contract, Delegate candidate)
    {
        if (contract != Contract || candidate is not T implementation || candidate.GetType() != typeof(T))
            throw new InvalidOperationException("功能接口或版本不匹配。");
        check(implementation);
    }

    private void Publish(object? next, string contract, Func<Delegate>? create)
    {
        var candidate = create == null ? original() : create();
        Validate(contract, candidate);
        owner = next;
        replacement = create;
        Volatile.Write(ref active, (T)candidate);
        Interlocked.Increment(ref generation);
    }

    public override void Install(object next, string contract, Func<Delegate> factory)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(factory);
        lock (gate) {
            if (owner != null && !ReferenceEquals(owner, next)) throw new InvalidOperationException("功能已有独立版本。");
            Publish(next, contract, factory);
        }
    }
    public override void Remove(object current)
    {
        lock (gate) {
            if (owner != null && ReferenceEquals(owner, current)) Publish(null, Contract, null);
        }
    }
    public override void Reinitialize()
    {
        lock (gate) Publish(owner, Contract, replacement);
    }
}
