using System.Collections.Immutable;
using UnifierTSL.Plugins;
namespace Review;
[PluginMetadata("ProbeProvider","1.0.0","Local","Synthetic dependency")]
public sealed class ProbeProvider : BasePlugin {
    public static string NameFromProvider() => "provider";
    public override Task InitializeAsync(IPluginConfigRegistrar registrar, ImmutableArray<PluginInitInfo> prior,CancellationToken token=default) => Task.CompletedTask;
}
