namespace TShockAPI;

// Only the original, still-pending connection may continue a password login.
internal sealed class DeferredJoin(Func<bool> current, Func<string,bool> verify)
{
    private int state;
    internal void Arm() => Interlocked.CompareExchange(ref state, 1, 0);
    internal bool Complete(string credential) =>
        Interlocked.CompareExchange(ref state, 2, 1) == 1 && current() && verify(credential);
}
