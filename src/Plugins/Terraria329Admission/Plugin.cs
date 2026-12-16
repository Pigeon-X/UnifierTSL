using System.Collections.Immutable;
using System.Net;
using Terraria;
using Terraria.Net;
using UnifierTSL;
using UnifierTSL.Events.Core;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Module;
using UnifierTSL.Plugins;

[assembly: CoreModule]

namespace Terraria329Admission;

public sealed class AdmissionConfig
{
    public int LoopbackBackendPort { get; init; }
}

[PluginMetadata("Terraria329Admission", "0.1.0", "Pigeon", "Opt-in local proxy handshake compatibility for Terraria329")]
public sealed class Plugin : BasePlugin
{
    private int loopbackBackendPort;

    public override async Task InitializeAsync(
        IPluginConfigRegistrar configRegistrar,
        ImmutableArray<PluginInitInfo> priorInitializations,
        CancellationToken cancellationToken = default)
    {
        var handle = configRegistrar.CreateConfigRegistration<AdmissionConfig>("config.json", ConfigFormat.SystemTextJson)
            .WithDefault(static () => new AdmissionConfig())
            .Complete();
        var config = await handle.RequestAsync(cancellationToken: cancellationToken);
        if (config.LoopbackBackendPort is > 0 and <= ushort.MaxValue)
        {
            loopbackBackendPort = config.LoopbackBackendPort;
            UnifierApi.EventHub.Coordinator.CheckVersion.Register(CheckVersion, HandlerPriority.High);
        }
    }

    public override Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        Disable();
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync(bool isDisposing)
    {
        if (isDisposing)
            Disable();
        return base.DisposeAsync(isDisposing);
    }

    private void Disable()
    {
        if (Interlocked.Exchange(ref loopbackBackendPort, 0) != 0)
            UnifierApi.EventHub.Coordinator.CheckVersion.UnRegister(CheckVersion);
    }

    private void CheckVersion(ref ValueEventNoCancelArgs<CheckVersion> args)
    {
        int configuredPort = Volatile.Read(ref loopbackBackendPort);
        if (!args.Content.CanJoin
            && configuredPort != 0
            && UnifiedServerCoordinator.ListenPort == configuredPort
            && Main.curRelease == 326
            && args.Content.CurRelease == "Terraria329"
            && args.Content.Client.Socket?.GetRemoteAddress() is TcpAddress peer
            && IPAddress.IsLoopback(peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address))
        {
            args.Content.CanJoin = true;
        }
    }
}
