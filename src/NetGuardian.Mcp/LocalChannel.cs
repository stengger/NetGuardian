using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace NetGuardian.Mcp;

public static class LocalChannel
{
    public static readonly string Name = PipeName();

    private static string PipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var key = $"{identity.User!.Value}|{process.SessionId}|{AppContext.BaseDirectory.ToUpperInvariant()}";
        return "NetGuardian.Mcp." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static async Task<int> Main()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(2500).ConfigureAwait(false);
            // 标准输入可能一直阻塞。桌面退出或撤销授权时，由返回流独立唤醒退出。
            var output = pipe.CopyToAsync(Console.OpenStandardOutput());
            var input = Task.Run(() => Console.OpenStandardInput().CopyTo(pipe));
            var completed = await Task.WhenAny(input, output).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine("请在同一用户的 NetGuardian 桌面端打开「诊断 → 双端诊断 → AI 诊断」，允许读取后重新连接。");
            return 1;
        }
    }
}
