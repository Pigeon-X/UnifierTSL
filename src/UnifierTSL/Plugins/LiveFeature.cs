using System.Reflection;
using System.Runtime.Loader;
using UnifierTSL.Packaging;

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
    internal virtual void SwitchPackage(byte[]? code, long expected, Action persist) =>
        throw new NotSupportedException("此插件不支持单文件功能交接。");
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
    private byte[]? currentCode;
    private FeatureContext? context;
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
        currentCode = FeaturePackage.Embedded(factory.Method.Module.Assembly);
        active = Create(currentCode, out context);
    }

    private sealed class FeatureContext() : AssemblyLoadContext(isCollectible:true) {
        protected override Assembly? Load(AssemblyName name) => Default.LoadFromAssemblyName(name);
    }

    private T Create(byte[]? code, out FeatureContext? next) {
        next = null;
        try {
            T candidate;
            if (code == null) candidate = original();
            else {
                next = new FeatureContext();
                using var stream = new MemoryStream(code, false);
                var type = next.LoadFromStream(stream).GetType("UtslFeatures.Feature", throwOnError:true)!;
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                if (type.GetField("Contract",flags)?.GetRawConstantValue() as string != Contract ||
                    type.GetField("Owner",flags)?.GetRawConstantValue() as string != original.Method.Module.Assembly.GetName().Name ||
                    type.GetMethod("Create",flags,Type.EmptyTypes)?.CreateDelegate<Func<T>>() is not { } factory)
                    throw new InvalidOperationException("功能所属插件、接口或版本不匹配。");
                candidate = factory();
            }
            Validate(Contract, candidate);
            return candidate;
        } catch {
            next?.Unload();
            throw;
        }
    }

    internal override void SwitchPackage(byte[]? code, long expected, Action persist) {
        lock (gate) {
            if (owner != null || expected != generation) throw new InvalidOperationException("功能已改变，请重新检查。");
            var candidate = Create(code, out var next);
            try { persist(); }
            catch { next?.Unload(); throw; }
            // Unload is cooperative. A reader holding the old delegate can finish.
            var prior = context;
            context = next;
            currentCode = code;
            Volatile.Write(ref active, candidate);
            Interlocked.Increment(ref generation);
            prior?.Unload();
        }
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
            if (currentCode != null) throw new InvalidOperationException("单 DLL 已含功能。");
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
        lock (gate) {
            if (owner != null) Publish(owner, Contract, replacement);
            else SwitchPackage(currentCode, generation, static () => { });
        }
    }
}
