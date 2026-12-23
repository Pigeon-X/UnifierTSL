using System.Collections.Immutable;
using UnifierTSL.Plugins;
namespace Review;
[PluginMetadata("ProbeProvider","1.0.0","Local","Synthetic dependency")]
public sealed class ProbeProvider : BasePlugin, ILiveFeatureOwner {
    public LiveFeature Feature { get; } = new LiveFeature<Func<int,int>>("probe", "probe/1",
        () => value => value + 1, f => { if (f(1) != 2) throw new InvalidOperationException(); });
    public static string NameFromProvider() => "provider";
    public override Task InitializeAsync(IPluginConfigRegistrar registrar, ImmutableArray<PluginInitInfo> prior,CancellationToken token=default) => Task.CompletedTask;
}
