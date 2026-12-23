using System.Collections.Immutable;
using Newtonsoft.Json.Linq;
using UnifierTSL;
using UnifierTSL.Plugins;
using UnifierTSL.PluginService;
using UnifierTSL.PluginHost.Hosts.Dotnet;

namespace UtslFeatures;

[PluginMetadata(Feature.Owner + ".Live", Feature.Version, "UTSL", Feature.Description)]
public sealed class Entry : BasePlugin, IHotReloadPlugin
{
    private LiveFeature? slot;
    public override int InitializationOrder => int.MaxValue;

    private static bool Matches(IPluginContainer container) =>
        container.Plugin.GetType().Assembly.GetName().Name == Feature.Owner;
    private static LiveFeature Resolve(IPluginContainer container)
    {
        if (typeof(Entry).Assembly.GetName().Name != Feature.Owner + ".Live" ||
            container.LoadStatus != PluginLoadStatus.Loaded || container.Plugin is not ILiveFeatureOwner owner)
            throw new InvalidOperationException("未加载配套核心 " + Feature.Owner);
        return owner.Feature;
    }

    private void Start()
    {
        if (UnifierApi.PluginHosts.GetPluginHost("dotnet") is not DotnetPluginHost host)
            throw new InvalidOperationException("缺少 Dotnet 插件宿主");
        slot = Resolve(host.Plugins.Single(Matches));
        slot.Install(this, Feature.Contract, () => Feature.Create());
    }

    public override async Task InitializeAsync(IPluginConfigRegistrar config,
        ImmutableArray<PluginInitInfo> prior, CancellationToken token = default)
    {
        var owner = prior.Single(x => Matches(x.Plugin));
        await owner.InitializationTask.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Start();
    }

    public override Task ShutdownAsync(CancellationToken token = default)
    {
        slot?.Remove(this);
        slot = null;
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync(bool disposing) =>
        disposing ? new ValueTask(ShutdownAsync()) : ValueTask.CompletedTask;

    public ValueTask<HotReloadExportResult> ExportHotReloadStateAsync(HotReloadExportContext context, CancellationToken token = default)
        => ValueTask.FromResult(slot == null || context.SchemaVersion != 1
            ? HotReloadExportResult.Reject(HotReloadReasonCode.UnsupportedSchema)
            : HotReloadExportResult.Success(new JObject { ["contract"] = slot.Contract }));

    public Task<HotReloadPrepareResult> PrepareHotReloadAsync(HotReloadPrepareContext context, CancellationToken token = default)
    {
        if (context.Envelope.SchemaVersion != 1 || (string?)context.Envelope.State["contract"] != Feature.Contract ||
            UnifierApi.PluginHosts.GetPluginHost("dotnet") is not DotnetPluginHost host)
            return Task.FromResult(HotReloadPrepareResult.Reject(HotReloadReasonCode.UnsupportedSchema));
        Resolve(host.Plugins.Single(Matches)).Validate(Feature.Contract, Feature.Create());
        return Task.FromResult(HotReloadPrepareResult.Success());
    }

    public Task<HotReloadActivateResult> ActivateHotReloadAsync(HotReloadActivateContext context, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Start();
        return Task.FromResult(HotReloadActivateResult.Success());
    }
    public Task<HotReloadAbortResult> ResumeAfterHotReloadAbortAsync(HotReloadAbortContext context, CancellationToken token = default)
    {
        Start();
        return Task.FromResult(HotReloadAbortResult.Success());
    }
}
