using System.Net;
using System.Net.Sockets;
using Terraria.Net.Sockets;
using TShockAPI.Sockets;

// Each read owns one completion. The coordinator waits for this callback before reusing a slot.
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
foreach (string scenario in new[] { "data", "eof", "close-pending", "closed-before-read", "peer-reset" }) {
    using var peer = new TcpClient();
    await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
    using var accepted = await listener.AcceptTcpClientAsync();
    ISocket transport = new LinuxTcpSocket(accepted);
    var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var state = new object();
    int calls = 0;
    var bytes = new byte[16];
    if (scenario == "closed-before-read") transport.Close(null!);
    transport.AsyncReceive(null!, bytes, 2, 8, (actual, n) => {
        Interlocked.Increment(ref calls);
        completed.TrySetResult(ReferenceEquals(actual, state) ? n : -1);
    }, state);
    switch (scenario) {
        case "data": peer.GetStream().WriteByte(42); break;
        case "eof": peer.Client.Shutdown(SocketShutdown.Send); break;
        case "close-pending": transport.Close(null!); break;
        case "peer-reset": peer.LingerState = new LingerOption(true, 0); peer.Dispose(); break;
    }
    int length;
    try { length = await completed.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
    catch (TimeoutException) { throw new Exception($"{scenario}: missing receive completion"); }
    if (length != (scenario == "data" ? 1 : 0) || (length == 1 && bytes[2] != 42) || calls != 1)
        throw new Exception($"{scenario}: length={length} calls={calls}");
    Console.WriteLine($"PASS {scenario}");
}
