using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NetGuardian.Core.SystemCommands;

public sealed record SystemCommandResult(int ExitCode, string Output)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>
/// Runs an external system command (e.g. ipconfig) and captures its output.
/// </summary>
public interface ISystemCommandRunner
{
    Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}

public sealed class ProcessCommandRunner : ISystemCommandRunner
{
    private const int MaxOutputBytes = 4 * 1024 * 1024;
    private const int OutputReadBufferSize = 81920;
    private readonly TimeSpan _timeout;
    private readonly Encoding? _outputEncoding;
    private readonly Encoding? _fallbackOutputEncoding;
    private readonly Func<byte[], string>? _outputDecoder;

    public ProcessCommandRunner(TimeSpan? timeout = null, Encoding? outputEncoding = null, Encoding? fallbackOutputEncoding = null, Func<byte[], string>? outputDecoder = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _outputEncoding = outputEncoding;
        _fallbackOutputEncoding = fallbackOutputEncoding;
        _outputDecoder = outputDecoder;
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    /// <summary>创建优先 UTF-8、解码失败时回退到系统 OEM 代码页（如中文 Windows GBK）的命令执行器。</summary>
    public static ProcessCommandRunner CreateWindowsDefault(TimeSpan? timeout = null)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var codePage = OperatingSystem.IsWindows() ? (int)GetOEMCP() : 65001;
        var fallback = Encoding.GetEncoding(codePage);
        return new ProcessCommandRunner(timeout, outputEncoding: Encoding.UTF8, fallbackOutputEncoding: fallback);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    public async Task<SystemCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = _outputEncoding,
            StandardErrorEncoding = _outputEncoding,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        cancellationToken.ThrowIfCancellationRequested();
        process.Start();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        var outputTask = ReadOutputAsync(process.StandardOutput, deadline.Token);
        var errorTask = ReadOutputAsync(process.StandardError, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var output = await Task.WhenAll(
                outputTask.WaitAsync(deadline.Token),
                errorTask.WaitAsync(deadline.Token));
            return new SystemCommandResult(process.ExitCode, (output[0] + output[1]).Trim());
        }
        catch (OperationCanceledException)
        {
            // 取消等待不能留下仍会修改网络的子进程。
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { }
            try { process.StandardOutput.Dispose(); process.StandardError.Dispose(); }
            catch (ObjectDisposedException) { }
            try { await Task.WhenAll(outputTask, errorTask).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or ObjectDisposedException or IOException) { }
            cancellationToken.ThrowIfCancellationRequested();
            return new SystemCommandResult(124, $"系统命令超时（{_timeout.TotalSeconds:g} 秒）：{fileName}");
        }
    }

    private async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[OutputReadBufferSize];
        var captured = 0;
        var truncated = false;
        int read;
        while ((read = await reader.BaseStream.ReadAsync(chunk.AsMemory(), cancellationToken)) > 0)
        {
            if (captured >= MaxOutputBytes)
            {
                truncated = true;
                continue;
            }

            var take = Math.Min(read, MaxOutputBytes - captured);
            buffer.Write(chunk, 0, take);
            captured += take;
            truncated |= take < read;
        }

        var bytes = buffer.ToArray();
        var text = DecodeOutput(bytes, reader);
        return truncated ? text + Environment.NewLine + "[系统命令输出已截断，已限制为4MiB。]" : text;
    }

    private string DecodeOutput(byte[] bytes, StreamReader reader)
    {
        if (_outputDecoder is not null) return _outputDecoder(bytes);
        var strict = (Encoding)(_outputEncoding ?? reader.CurrentEncoding).Clone();
        if (_fallbackOutputEncoding is null) return strict.GetString(bytes).TrimStart('\uFEFF');
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        try { return strict.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return _fallbackOutputEncoding!.GetString(bytes); }
    }
}
