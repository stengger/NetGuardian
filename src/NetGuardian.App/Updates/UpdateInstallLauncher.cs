using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NetGuardian.Core.Updates;

namespace NetGuardian.App.Updates;

internal sealed class UpdateInstallLauncher(UpdateStorage storage)
{
    internal static bool IsInstalledDirectory(string directory)
    {
        var prefix = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(directory).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public async Task PrepareAndExitAsync(DownloadedUpdate update, Func<CancellationToken, Task> exit,
        Action waitingForExit, CancellationToken token)
    {
        var directory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (!IsInstalledDirectory(directory)) throw new InvalidOperationException("当前运行目录不支持原地安装，请从已安装版本打开。");
        UpdateStorage.AssertProtected(new DirectoryInfo(directory));
        var downloads = storage.PrepareDownloads();
        if (!Path.GetFullPath(update.InstallerPath).StartsWith(downloads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("安装包不在受保护下载目录中。");
        UpdateStorage.AssertProtected(new FileInfo(update.InstallerPath));
        var job = storage.CreateJob();
        var source = Path.Combine(directory, "scripts", "update-netguardian.ps1");
        UpdateStorage.AssertProtected(new FileInfo(source));
        var script = Path.Combine(job, "update-netguardian.ps1");
        File.Copy(source, script);
        UpdateStorage.ProtectFile(script);
        var ownershipSource = Path.Combine(directory, "scripts", "guardian-task-ownership.ps1");
        UpdateStorage.AssertProtected(new FileInfo(ownershipSource));
        var ownershipScript = Path.Combine(job, "guardian-task-ownership.ps1");
        File.Copy(ownershipSource, ownershipScript);
        UpdateStorage.ProtectFile(ownershipScript);
        using var parent = Process.GetCurrentProcess();
        var request = new
        {
            InstallDirectory = directory, update.InstallerPath, update.Sha256, Version = update.Version.ToString(),
            ParentProcessId = parent.Id, ParentStartedAt = parent.StartTime.ToUniversalTime().ToString("O"), JobDirectory = job
        };
        var requestFile = Path.Combine(job, "request.json");
        await File.WriteAllTextAsync(requestFile, JsonSerializer.Serialize(request), new UTF8Encoding(true), token);
        UpdateStorage.ProtectFile(requestFile);
        using var process = Process.Start(UpdateCoordinatorProcess.CreateStartInfo(script, requestFile, job))
            ?? throw new IOException("无法启动更新协调进程。");
        // 立即异步排空错误流，防止协助进程因管道缓冲区写满而阻塞。
        var errorOutput = process.StandardError.ReadToEndAsync();
        var prepared = false;
        try
        {
            async Task VerifyJobAsync(CancellationToken verificationToken)
            {
                var resultFile = Path.Combine(job, "result.json");
                if (File.Exists(resultFile))
                {
                    using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultFile, verificationToken));
                    throw new IOException(result.RootElement.GetProperty("Message").GetString() ?? "更新准备失败。");
                }
                if (process.HasExited) throw await UpdateCoordinatorProcess.ReadFailureAsync(process, errorOutput, job);
            }
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (DateTime.UtcNow < deadline)
            {
                token.ThrowIfCancellationRequested();
                await VerifyJobAsync(token);
                var readyFile = Path.Combine(job, "ready.json");
                if (File.Exists(readyFile))
                {
                    using var ready = JsonDocument.Parse(await File.ReadAllTextAsync(readyFile, token));
                    if (ready.RootElement.GetProperty("Ready").GetBoolean() && ready.RootElement.GetProperty("Version").GetString() == update.Version.ToString())
                    {
                        waitingForExit();
                        await UpdateExitCoordinator.WaitAsync(exit, VerifyJobAsync, token, TimeSpan.FromMinutes(1));
                        prepared = true;
                        return;
                    }
                    throw new IOException("更新准备信号无效。");
                }
                await Task.Delay(200, token);
            }
            throw new TimeoutException("更新准备超时，界面将保持打开。");
        }
        finally
        {
            // 备份或退出交接失败都撤销握手，避免稍后退出触发遗留安装请求。
            if (!prepared)
            {
                var cancel = Path.Combine(job, "cancel.request");
                await File.WriteAllTextAsync(cancel, "", CancellationToken.None);
                UpdateStorage.ProtectFile(cancel);
            }
        }
    }
}
