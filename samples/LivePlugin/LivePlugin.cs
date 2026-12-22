using System.Collections.Immutable;
using Newtonsoft.Json.Linq;
using UnifierTSL;
using UnifierTSL.Events.Core;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Plugins;

namespace Samples;

[PluginMetadata("LivePlugin", "1.0.0")]
public sealed class LivePlugin : BasePlugin, IHotReloadPlugin
{
    private readonly object gate = new();
    private bool attached;
    private long ticks;

    // First install and ordinary startup use the same initializer.
    public override Task InitializeAsync(IPluginConfigRegistrar config,
        ImmutableArray<PluginInitInfo> prior, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Start();
        return Task.CompletedTask;
    }

    private void Start()
    {
        lock (gate)
        {
            if (attached) return;
            UnifierApi.EventHub.Game.PostUpdate.Register(OnUpdate, HandlerPriority.Normal);
            attached = true;
        }
    }

    private void OnUpdate(ref ReadonlyNoCancelEventArgs<ServerEvent> args)
    {
        // World thread. Count only, never keep a reference to a world or player.
        lock (gate) { if (attached) ticks++; }
    }

    public override Task ShutdownAsync(CancellationToken token = default)
    {
        lock (gate)
        {
            if (!attached) return Task.CompletedTask;
            attached = false;
        }
        UnifierApi.EventHub.Game.PostUpdate.UnRegister(OnUpdate);
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync(bool disposing) =>
        disposing ? new ValueTask(ShutdownAsync()) : ValueTask.CompletedTask;

    // Only a diagnostic sample is copied. Never hand over timers, delegates or game objects.
    public ValueTask<HotReloadExportResult> ExportHotReloadStateAsync(
        HotReloadExportContext context, CancellationToken token = default)
    {
        lock (gate)
            return ValueTask.FromResult(context.SchemaVersion == 1
                ? HotReloadExportResult.Success(new JObject { ["sampleTicks"] = ticks })
                : HotReloadExportResult.Reject(HotReloadReasonCode.UnsupportedSchema));
    }

    public Task<HotReloadPrepareResult> PrepareHotReloadAsync(
        HotReloadPrepareContext context, CancellationToken token = default)
    {
        if (context.Envelope.SchemaVersion != 1)
            return Task.FromResult(HotReloadPrepareResult.Reject(HotReloadReasonCode.UnsupportedSchema));
        var value = context.Envelope.State["sampleTicks"];
        if (value?.Type != JTokenType.Integer || value.Value<long>() < 0)
            return Task.FromResult(HotReloadPrepareResult.Reject(HotReloadReasonCode.MissingRequiredState));
        ticks = value.Value<long>();
        return Task.FromResult(HotReloadPrepareResult.Success());
    }

    public Task<HotReloadActivateResult> ActivateHotReloadAsync(
        HotReloadActivateContext context, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Start();
        return Task.FromResult(HotReloadActivateResult.Success());
    }

    public Task<HotReloadAbortResult> ResumeAfterHotReloadAbortAsync(
        HotReloadAbortContext context, CancellationToken token = default)
    {
        Start();
        return Task.FromResult(HotReloadAbortResult.Success());
    }
}
