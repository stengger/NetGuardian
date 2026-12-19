using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetGuardian.Tests;

// 仅监听回环地址。更新路由和签名测试使用明文回环传输，避免测试依赖当前账户的 Schannel 凭据存储。
internal sealed class UpdateLoopbackServer : IAsyncDisposable
{
    internal sealed record Reply(int Status, byte[] Body, int? Advertised = null, string? ExtraHeader = null, bool Stall = false);
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentBag<Task> connections = new();
    private readonly Task accept;
    internal Uri Root { get; }
    internal ConcurrentQueue<(string Path, string? Range)> Requests { get; } = new();
    internal Func<string, string?, Reply> Respond { get; set; } = (_, _) => new(503, []);

    internal UpdateLoopbackServer()
    {
        listener.Start();
        // 保持受信任更新端点的 HTTPS 形态，由测试传输适配器在回环内映射到明文监听器。
        Root = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
                connections.Add(ServeAsync(await listener.AcceptTcpClientAsync(stop.Token)));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient socket)
    {
        using (socket)
        {
            try
            {
                using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? line = await reader.ReadLineAsync(stop.Token);
                if (line is null) return;
                string path = line.Split(' ')[1];
                string? range = null;
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } header)
                    if (header.StartsWith("Range: ", StringComparison.OrdinalIgnoreCase)) range = header[7..];
                Requests.Enqueue((path, range));
                var reply = Respond(path, range);
                var headers = $"HTTP/1.1 {reply.Status} Test\r\nContent-Length: {reply.Advertised ?? reply.Body.Length}\r\nConnection: close\r\n{reply.ExtraHeader}\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), stop.Token);
                await stream.WriteAsync(reply.Body, stop.Token);
                if (reply.Stall) await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await accept;
        listener.Stop();
        await Task.WhenAll(connections);
        stop.Dispose();
    }
}
