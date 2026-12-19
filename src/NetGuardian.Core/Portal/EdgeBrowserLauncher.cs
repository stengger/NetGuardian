using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NetGuardian.Core.Portal;

/// <summary>为门户浏览器准备独立的运行身份、临时目录和管道句柄。宿主始终保留原身份。</summary>
[SupportedOSPlatform("windows")]
internal static class EdgeBrowserLauncher
{
    private const int Logon32LogonService = 5;
    private const int ProcThreadAttributeHandleList = 0x00020002;
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateSuspendedFlag = 0x00000004;
    private const uint CreateNewProcessGroup = 0x00000200;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;

    public static SafeAccessTokenHandle? OpenServiceTokenIfSystem()
    {
        using var host = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (!host.IsSystem) return null;

        // Edge 159 直接以 SYSTEM 启动时可能在 CDP 握手前退出。只降低浏览器权限，
        // 不依赖已登录用户，不让浏览器读取机器配置，失败时也不退回 SYSTEM。
        if (!LogonUserW("LocalService", "NT AUTHORITY", null, Logon32LogonService, 0, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法为 Edge 建立低权限服务会话。");
        return token;
    }

    public static void CreateProfile(string path, bool forService)
    {
        // 原子创建最终目录。已存在的目录不能接管、改权限或在退出时删除。
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件系统异常消息包含本机路径，只向认证和探测入口返回错误码。
            throw new Win32Exception(ex.HResult & 0xffff, "无法准备 Edge 临时配置的上级目录。");
        }
        var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>() };
        GCHandle descriptor = default;
        try
        {
            if (forService)
            {
                descriptor = GCHandle.Alloc(ServiceProfileSecurity().GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
                attributes.Descriptor = descriptor.AddrOfPinnedObject();
            }
            if (!CreateDirectoryW(path, ref attributes))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建独立的 Edge 临时配置目录。");
        }
        finally
        {
            if (descriptor.IsAllocated) descriptor.Free();
        }
    }

    internal static DirectorySecurity ServiceProfileSecurity()
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        const InheritanceFlags children = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var browser = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        acl.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
            children, PropagationFlags.None, AccessControlType.Allow));
        // 仅允许在本次目录内创建和修改文件，根目录的删除和权限变更由宿主负责。
        acl.AddAccessRule(new FileSystemAccessRule(browser, FileSystemRights.ReadAndExecute |
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(browser, FileSystemRights.Modify,
            children, PropagationFlags.InheritOnly, AccessControlType.Allow));
        return acl;
    }

    public static ProcessInformation CreateSuspended(string edgePath, string commandLine,
        IntPtr readHandle, IntPtr writeHandle, SafeAccessTokenHandle? serviceToken)
    {
        const uint flags = CreateNoWindow | CreateSuspendedFlag | CreateNewProcessGroup |
            CreateUnicodeEnvironment | ExtendedStartupInfoPresent;
        var startup = new StartupInfoEx { Size = Marshal.SizeOf<StartupInfoEx>() };
        var environment = IntPtr.Zero;
        var handles = IntPtr.Zero;
        var initialized = false;
        try
        {
            // bInheritHandles 必须为 true，但绝不能把宿主的其他可继承句柄交给低权限进程。
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            if (size == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确定 Edge 句柄列表大小。");
            startup.Attributes = Marshal.AllocHGlobal(checked((nint)size));
            initialized = InitializeProcThreadAttributeList(startup.Attributes, 1, 0, ref size);
            if (!initialized)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法初始化 Edge 句柄列表。");
            handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
            Marshal.WriteIntPtr(handles, readHandle);
            Marshal.WriteIntPtr(handles, IntPtr.Size, writeHandle);
            if (!UpdateProcThreadAttribute(startup.Attributes, 0, ProcThreadAttributeHandleList,
                    handles, (nuint)(2 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法限制 Edge 继承的管道句柄。");

            var command = new StringBuilder(commandLine);
            var workingDirectory = Path.GetDirectoryName(edgePath);
            ProcessInformation process;
            if (serviceToken is not null)
            {
                if (!CreateEnvironmentBlock(out environment, serviceToken, false))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建 Edge 服务环境。");
                // 空字符串让系统为该登录会话选择非交互桌面，无需开放宿主桌面权限。
                startup.Desktop = Marshal.StringToHGlobalUni(string.Empty);
                if (!CreateProcessAsUserW(serviceToken, edgePath, command, IntPtr.Zero, IntPtr.Zero, true,
                        flags, environment, workingDirectory, ref startup, out process))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "启动低权限 Edge 进程失败。");
            }
            else
            {
                // 宿主的应用健康检测兼容层会令 Edge 在初始化 CDP 前退出。仅从子进程环境移除。
                var variables = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                    .Where(entry => !string.Equals((string)entry.Key, "__COMPAT_LAYER", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(entry => (string)entry.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => $"{entry.Key}={entry.Value}");
                environment = Marshal.StringToHGlobalUni(string.Join('\0', variables) + '\0');
                if (!CreateProcessW(edgePath, command, IntPtr.Zero, IntPtr.Zero, true,
                        flags, environment, workingDirectory, ref startup, out process))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "启动受限浏览器进程失败。");
            }
            return process;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(startup.Attributes);
            Marshal.FreeHGlobal(startup.Attributes);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(startup.Desktop);
            if (serviceToken is null) Marshal.FreeHGlobal(environment);
            else if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedLength;
        public IntPtr ReservedBytes, StdInput, StdOutput, StdError;
        public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string domain, string? password, int logonType,
        int provider, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

    [DllImport("userenv.dll")]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, nuint attribute, IntPtr value,
        nuint size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string? directory,
        ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, StringBuilder command,
        IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment,
        string? directory, ref StartupInfoEx startup, out ProcessInformation process);
}
