using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Pipes;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using TShockAPI;
using UnifierTSL;
using UnifierTSL.Events.Core;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Module;
using UnifierTSL.PluginHost.Hosts.Dotnet;
using UnifierTSL.Plugins;
using UnifierTSL.PluginService;

[assembly: CoreModule]

[PluginMetadata("ManagedLauncherShutdown", "0.1.0", "Pigeon", "Local Manager Host shutdown")]
public sealed class ManagedLauncherShutdown : BasePlugin
{
    private readonly CancellationTokenSource stopListening = new();
    private bool stopping;

    public override Task InitializeAsync(IPluginConfigRegistrar registrar,
        ImmutableArray<PluginInitInfo> previous, CancellationToken cancellationToken = default)
    {
        string? pipe = Environment.GetEnvironmentVariable("UTSL_MANAGED_SHUTDOWN_PIPE");
        string? parent = Environment.GetEnvironmentVariable("UTSL_MANAGED_SHUTDOWN_PARENT");
        Environment.SetEnvironmentVariable("UTSL_MANAGED_SHUTDOWN_PIPE", null);
        Environment.SetEnvironmentVariable("UTSL_MANAGED_SHUTDOWN_PARENT", null);
        if (pipe is null && parent is null)
            return Task.CompletedTask;
        var identity = parent?.Split(':');
        if (pipe is null || !pipe.StartsWith("UTSLShutdown_", StringComparison.Ordinal) ||
            !Guid.TryParseExact(pipe["UTSLShutdown_".Length..], "N", out _) ||
            identity is not { Length: 2 } || !int.TryParse(identity[0], out int pid) ||
            !long.TryParse(identity[1], out long started))
            throw new InvalidOperationException("Managed shutdown launch metadata is invalid.");

        _ = Task.Run(() => ListenAsync(pipe, pid, started));
        return Task.CompletedTask;
    }

    public override Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        stopListening.Cancel();
        return Task.CompletedTask;
    }

    private async Task ListenAsync(string name, int pid, long started)
    {
        try
        {
            while (!stopListening.IsCancellationRequested)
            {
                using var pipe = CreateLocalPipe(name);
                await pipe.WaitForConnectionAsync(stopListening.Token);
                try
                {
                    if (!IsManager(pipe, pid, started))
                    {
                        UnifierApi.Logger.Warning("MANAGED_SHUTDOWN_PEER_REJECTED");
                        continue;
                    }
                    using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopListening.Token);
                    requestTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    byte[] request = new byte[1];
                    if (await pipe.ReadAsync(request, requestTimeout.Token) != 1 ||
                        request[0] is not (1 or 2) || UnifierApi.CurrentPhase != UnifierApi.LifecyclePhase.Running)
                    {
                        await pipe.WriteAsync(new byte[] { 0 }, requestTimeout.Token);
                        continue;
                    }
                    var worlds = UnifiedServerCoordinator.Servers;
                    if (worlds.Any(world => !world.IsRunning && world.RunningThread?.IsAlive == true))
                    {
                        await pipe.WriteAsync(new byte[] { 0 }, requestTimeout.Token);
                        continue;
                    }
                    await pipe.WriteAsync(new byte[] { 1 }, requestTimeout.Token);
                    await StopAsync(request[0] == 2);
                    return;
                }
                catch (IOException) when (!stopping) { }
                catch (OperationCanceledException) when (!stopping && !stopListening.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (stopListening.IsCancellationRequested && !stopping) { }
        catch (Exception error)
        {
            UnifierApi.Logger.Error("MANAGED_SHUTDOWN_FAILED " + error);
        }
    }

    private static bool IsManager(NamedPipeServerStream pipe, int pid, long started)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint actualPid) || actualPid != pid)
            return false;

        try
        {
            using var manager = Process.GetProcessById(pid);
            return !manager.HasExited && manager.StartTime.ToUniversalTime().Ticks == started;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private async Task StopAsync(bool saveWorlds)
    {
        stopping = true;
        UnifierApi.EventHub.Netplay.ConnectEvent.Register(RejectJoin, HandlerPriority.VeryHigh);
        UnifierApi.EventHub.Coordinator.ServerCheckPlayerCanJoinIn.Register(RejectWorldJoin, HandlerPriority.VeryLow);
        UnifierApi.Logger.Info($"MANAGED_SHUTDOWN_BEGIN saveWorlds={saveWorlds}");

        var worlds = UnifiedServerCoordinator.Servers;
        // Stop() joins and then clears RunningThread. Keep the original thread
        // references so a missed IsRunning reset cannot strand the launcher.
        var threads = worlds.Select(world => world.RunningThread).ToArray();
        if (worlds.Any(world => world.IsRunning && world.RunningThread == null))
            throw new InvalidOperationException("Running world has no thread identity.");
        foreach (var world in worlds.Where(world => world.IsRunning))
        {
            world.Netplay.SaveOnServerExit = false;
            Utils.StopServer(world, saveWorlds, "Server shutting down!");
        }
        await Task.WhenAll(worlds.Select(world => world.Stop())).WaitAsync(TimeSpan.FromSeconds(60));
        var remaining = UnifiedServerCoordinator.Servers;
        if (threads.Any(thread => thread?.IsAlive == true) ||
            worlds.Any(world => world.RunningThread != null) ||
            remaining.Any(world => !worlds.Any(original => ReferenceEquals(world, original)) ||
                                   world.RunningThread != null))
            throw new InvalidOperationException("World shutdown is incomplete.");
        if (remaining.Any(world => world.IsRunning))
            UnifierApi.Logger.Warning("MANAGED_SHUTDOWN_STALE_FLAG_AFTER_JOIN");
        UnifierApi.Logger.Info($"MANAGED_SHUTDOWN_WORLDS_JOINED count={worlds.Length}");

        var exitCode = 0;
        foreach (var host in UnifierApi.PluginHosts.RegisteredPluginHosts)
        {
            if (host is not DotnetPluginHost dotnet)
            {
                try { await host.ShutdownAsync(); }
                catch (Exception error) { Report(error); }
                continue;
            }
            var plugins = dotnet.Plugins.Where(container => container.LoadStatus == PluginLoadStatus.Loaded)
                .OrderByDescending(container => container.Plugin.InitializationOrder)
                .ThenByDescending(container => container.Plugin.GetType().Name, StringComparer.Ordinal).ToArray();
            foreach (var container in plugins)
            {
                try { await container.Plugin.ShutdownAsync(CancellationToken.None); }
                catch (Exception error) { Report(error); }
            }
            foreach (var container in plugins)
            {
                try
                {
                    await container.Plugin.DisposeAsync();
                    UnifierApi.Logger.Info("MANAGED_SHUTDOWN_PLUGIN_DISPOSED " + container.Name);
                }
                catch (Exception error) { Report(error); }
            }
        }
        UnifierApi.Logger.Info($"MANAGED_SHUTDOWN_COMPLETE exitCode={exitCode}");
        Environment.Exit(exitCode);

        void Report(Exception error)
        {
            exitCode = 1;
            UnifierApi.Logger.Error("MANAGED_SHUTDOWN_PLUGIN_ERROR " + error);
        }
    }

    private static void RejectJoin(ref ReadonlyEventArgs<Connect> args)
    {
        args.Content.Client.RequestTermination("Server shutting down.");
        args.Handled = args.StopPropagation = true;
    }

    private static void RejectWorldJoin(ref ValueEventNoCancelArgs<ServerCheckPlayerCanJoinIn> args)
    {
        args.Content.CanJoin = false;
    }

    private static NamedPipeServerStream CreateLocalPipe(string name)
    {
        const uint duplexOverlappedFirstInstance = 0x00000003 | 0x40000000 | 0x00080000;
        const uint rejectRemoteClients = 0x00000008;
        using var owner = WindowsIdentity.GetCurrent();
        var sid = owner.User?.Value ?? throw new InvalidOperationException("Missing Windows user SID.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"O:{sid}D:P(A;;GA;;;{sid})", 1, out nint descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateNamedPipe(@"\\.\pipe\" + name, duplexOverlappedFirstInstance, rejectRemoteClients,
                1, 64, 64, 0, ref security);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint Descriptor;
        public int InheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateNamedPipeW")]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes security);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision,
        out nint descriptor, out uint size);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
