using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace NetGuardian.App.Mcp;

// 仅在桌面明确授权后监听。每个客户端占一个独立会话，断开即释放，不经 TCP。
internal static class LocalMcpPipe
{
    private const int Slots = 4;

    private static NamedPipeServerStream Open()
    {
        using var user = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetOwner(user.User!);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(NetGuardian.Mcp.LocalChannel.Name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl);
    }

    public static async Task ListenAsync(Func<Guid, McpCall, CancellationToken, Task<McpReply>> invoke,
        Func<Guid, Task> disconnected, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var slots = Enumerable.Range(0, Slots).Select(_ => RunSlotAsync()).ToArray();
        await Task.WhenAll(slots).ConfigureAwait(false);

        async Task RunSlotAsync()
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    using var pipe = Open();
                    var client = Guid.NewGuid();
                    try
                    {
                        await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                        await McpProtocol.RunAsync(pipe, call => invoke(client, call, lifetime.Token), lifetime.Token)
                            .ConfigureAwait(false);
                    }
                    catch (IOException) { /* 客户端断开或消息超过上限。 */ }
                    catch (InvalidOperationException) { /* 无效的编码或客户端状态仅终止本次连接。 */ }
                    finally { await disconnected(client).ConfigureAwait(false); }
                }
            }
            finally { lifetime.Cancel(); }
        }
    }
}
