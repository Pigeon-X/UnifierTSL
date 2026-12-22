using System.Collections.Immutable;
using Newtonsoft.Json.Linq;
using UnifierTSL.Plugins;
namespace Review;
#if V1
[PluginMetadata("LiveProbe","1.0.0")]
#elif V2
[PluginMetadata("LiveProbe","2.0.0")]
#else
[PluginMetadata("LiveProbe","3.0.0")]
#endif
public sealed class LiveProbe : BasePlugin, IHotReloadPlugin {
    readonly int version =
#if V1
        1;
#elif V2
        2;
#else
        3;
#endif
    bool active;
    void Record(string text) => File.AppendAllText("events.log", version + " " + text + Environment.NewLine);
    public override Task InitializeAsync(IPluginConfigRegistrar registrar, ImmutableArray<PluginInitInfo> prior, CancellationToken token=default) {
        active=true; Record("init "+ProbeProvider.NameFromProvider()); return Task.CompletedTask;
    }
    public override Task ShutdownAsync(CancellationToken token=default) { active=false; Record("stop"); return Task.CompletedTask; }
    public override ValueTask DisposeAsync(bool disposing) { Record("dispose");return ValueTask.CompletedTask; }
    public ValueTask<HotReloadExportResult> ExportHotReloadStateAsync(HotReloadExportContext c,CancellationToken token=default) {
        Record("export "+active);return ValueTask.FromResult(HotReloadExportResult.Success(new JObject { ["active"]=active }));
    }
    public Task<HotReloadPrepareResult> PrepareHotReloadAsync(HotReloadPrepareContext c,CancellationToken token=default) {
        Record("prepare "+ProbeProvider.NameFromProvider());return Task.FromResult(c.Envelope.State.Value<bool>("active") ? HotReloadPrepareResult.Success():HotReloadPrepareResult.Reject(HotReloadReasonCode.MissingRequiredState));
    }
    public Task<HotReloadActivateResult> ActivateHotReloadAsync(HotReloadActivateContext c,CancellationToken token=default) {
        Record("activate");active=version!=3;return Task.FromResult(active?HotReloadActivateResult.Success():HotReloadActivateResult.Reject(HotReloadReasonCode.ActivateFailed,"simulated failure"));
    }
    public Task<HotReloadAbortResult> ResumeAfterHotReloadAbortAsync(HotReloadAbortContext c,CancellationToken token=default) {
        Record("resume");active=true;return Task.FromResult(HotReloadAbortResult.Success());
    }
}
