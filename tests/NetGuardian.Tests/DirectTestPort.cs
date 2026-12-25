using System.Net;
using System.Net.Sockets;

namespace NetGuardian;

internal static class DirectTestPort
{
    // 直连在同一端口上进行 TCP 配对和 UDP 探测。Windows 两种协议的保留端口段可能不同。
    public static int Find()
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = Random.Shared.Next(49152, 65536);
            using var tcp = new TcpListener(IPAddress.Loopback, port);
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                tcp.Start();
                udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException ex) when (attempt < 32 &&
                ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                // 仅在准备测试资源时换候选端口，实际会话仍只执行一次。
            }
        }
    }
}
