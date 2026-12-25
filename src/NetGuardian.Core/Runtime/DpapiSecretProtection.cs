using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;

namespace NetGuardian.Core.Runtime;

/// <summary>使用 Windows DPAPI 保护配置中的短字符串秘密。</summary>
internal static class DpapiSecretProtection
{
    private const string Prefix = "dpapi:v1:";
    private const uint CryptProtectUiForbidden = 0x01;
    private const uint CryptProtectLocalMachine = 0x04;
    private static readonly byte[] Entropy = "NetGuardian.SettingsSecret.v1"u8.ToArray();

    public static string Protect(string value, bool currentUserOnly = false)
    {
        if (string.IsNullOrEmpty(value) || !OperatingSystem.IsWindows()) return value;

        var plainBytes = Encoding.UTF8.GetBytes(value);
        try
        {
            var protectedBytes = ProtectBytes(plainBytes, Entropy, currentUserOnly);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string Unprotect(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix, StringComparison.Ordinal)) return value;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI 配置秘密仅支持 Windows。");

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(value[Prefix.Length..]);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Webhook 配置密文格式无效。", ex);
        }

        byte[]? plainBytes = null;
        try
        {
            plainBytes = UnprotectBytes(protectedBytes, Entropy);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBytes);
            if (plainBytes is not null) CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static byte[] ProtectBytes(byte[] plainBytes, byte[] entropy, bool currentUserOnly)
    {
        var inHandle = GCHandle.Alloc(plainBytes, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var outBlob = default(DataBlob);
        try
        {
            var inBlob = new DataBlob { cbData = plainBytes.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { cbData = entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            var flags = currentUserOnly ? CryptProtectUiForbidden : CryptProtectUiForbidden | CryptProtectLocalMachine;
            if (!NativeMethods.CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, flags, out outBlob))
                throw new CryptographicException(new Win32Exception(Marshal.GetLastWin32Error()).Message);

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            inHandle.Free();
            entropyHandle.Free();
            if (outBlob.pbData != IntPtr.Zero) NativeMethods.LocalFree(outBlob.pbData);
        }
    }

    [SupportedOSPlatform("windows")]
    internal static byte[] UnprotectBytes(byte[] protectedBytes, byte[] entropy)
    {
        var inHandle = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        var outBlob = default(DataBlob);
        try
        {
            var inBlob = new DataBlob { cbData = protectedBytes.Length, pbData = inHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { cbData = entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            if (!NativeMethods.CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out outBlob))
                throw new CryptographicException(new Win32Exception(Marshal.GetLastWin32Error()).Message);

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            inHandle.Free();
            entropyHandle.Free();
            if (outBlob.pbData != IntPtr.Zero)
            {
                for (var i = 0; i < outBlob.cbData; i++) Marshal.WriteByte(outBlob.pbData, i, 0);
                NativeMethods.LocalFree(outBlob.pbData);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    private static class NativeMethods
    {
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? description,
            ref DataBlob pOptionalEntropy,
            IntPtr reserved,
            IntPtr prompt,
            uint flags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr description,
            ref DataBlob pOptionalEntropy,
            IntPtr reserved,
            IntPtr prompt,
            uint flags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr LocalFree(IntPtr hMem);
    }
}
