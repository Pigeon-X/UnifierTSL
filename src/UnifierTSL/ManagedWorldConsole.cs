using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using UnifierTSL.Events.Handlers;
using UnifierTSL.Servers;

namespace UnifierTSL;

internal static class ManagedWorldConsole
{
    private sealed record Request(string Action, string? World, string? Value, long Cursor);
    private sealed record Chunk(long Sequence, string Text);
    private sealed class History {
        internal readonly Queue<Chunk> Lines = new();
        internal long Cursor;
    }
    private static readonly ConditionalWeakTable<ServerContext, History> logs = new();
    private static readonly JsonSerializerOptions json = new() { PropertyNameCaseInsensitive = true };
    private static bool enabled;

    internal static void Start() {
        string? pipe = Environment.GetEnvironmentVariable("UTSL_MANAGER_PIPE");
        if (Environment.GetEnvironmentVariable("UTSL_CONSOLE_MODE") != "unified" || string.IsNullOrWhiteSpace(pipe)) return;
        ServerContext.DefaultConsoleMode = ServerContext.ConsoleMode.Headless;
        enabled = true;
        _ = Task.Run(() => ListenAsync(pipe));
    }

    internal static void Append(ServerContext server, string? text, bool newline) {
        if (!enabled || (!newline && string.IsNullOrEmpty(text))) return;
        var log = logs.GetOrCreateValue(server);
        lock (log) {
            if (log.Lines.Count == 512) log.Lines.Dequeue();
            log.Lines.Enqueue(new(++log.Cursor, newline ? text + "\r\n" : text!));
        }
    }

    private static async Task ListenAsync(string name) {
        while (true) {
            try {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync();
                using var timeout = new CancellationTokenSource(1800);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                string? line = await reader.ReadLineAsync(timeout.Token);
                if (line is null) continue;
                var request = JsonSerializer.Deserialize<Request>(line, json);
                if (request is null) continue;
                if (request.Action.StartsWith("plugin-", StringComparison.Ordinal))
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                object reply = await HandleAsync(request, timeout.Token);
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), timeout.Token);
            }
            catch (OperationCanceledException) { }
            catch (JsonException) { }
            catch (Exception error) {
                Console.Error.WriteLine($"World console: {error.Message}");
                await Task.Delay(250);
            }
        }
    }

    private static async Task<object> HandleAsync(Request request, CancellationToken token) {
        if (request.Action.StartsWith("plugin-", StringComparison.Ordinal)) {
            if (request.Cursor != Environment.ProcessId)
                return new { Ok=false, Status="error", Message="实例已变化，请重新检查" };
            return await PluginConsole.ExecuteAsync(request.Action,request.Value);
        }
        var servers = UnifiedServerCoordinator.Servers;
        var matches = servers.Where(s => s.Name == request.World).ToArray();
        var server = matches.Length == 1 ? matches[0] : null;
        if (request.Action == "send") {
            string? command = request.Value;
            if (server is null || !server.IsRunning || string.IsNullOrWhiteSpace(command)
                || command.IndexOfAny(['\r', '\n', '\0']) >= 0) return new { Ok = false, Message = "世界或命令无效" };
            bool accepted = await server.Dispatcher.InvokeAsync(() => {
                if (token.IsCancellationRequested || !server.IsRunning || !UnifiedServerCoordinator.Servers.Contains(server)) return false;
                UnifierApi.EventHub.Chat.MessageEvent.Invoke(new MessageEvent(new(server, byte.MaxValue), command, command), out bool handled);
                return handled;
            }, token);
            return new { Ok = accepted, Message = accepted ? "" : "世界未处理该命令" };
        }
        if (request.Action != "read" || (request.World != null && server is null)) return new { Ok = false };
        var worlds = servers.Select((s, index) => new { Index = index + 1, s.Name, Running = s.IsRunning }).ToArray();
        if (server is null) return new { Ok = true, Worlds = worlds };
        var log = logs.GetOrCreateValue(server);
        lock (log) {
            bool truncated = request.Cursor > log.Cursor || request.Cursor < log.Cursor - log.Lines.Count;
            var chunks = log.Lines.Where(c => truncated || c.Sequence > request.Cursor).ToArray();
            return new { Ok = true, Worlds = worlds, Log = new { log.Cursor, Truncated = truncated, Chunks = chunks } };
        }
    }
}
