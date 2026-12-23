using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NetGuardian.Coordinator;
using NetGuardian.Core.PeerDiagnostics;

return await CoordinatorCli.RunAsync(args);

public static class CoordinatorCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length > 0 && args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            var cmd = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : "serve";
            var rest = args.Length > 0 && cmd == args[0] ? args[1..] : args;
            return cmd switch
            {
                "serve" => await RunServerAsync(rest),
                "init-admin" => RunInitAdmin(rest),
                "self-signed-cert" => RunSelfSignedCert(rest),
                "invite" => await RunInviteAsync(rest),
                "list-pairs" => await RunListPairsAsync(rest),
                "revoke" => await RunRevokeAsync(rest),
                "health" => await RunHealthAsync(rest),
                _ => throw new ArgumentException($"未知子命令：{cmd}")
            };
        }
        catch (Exception ex)
        {
            var detail = ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;
            Console.Error.WriteLine("错误：" + CoordinatorRedaction.Sanitize(detail));
            return 1;
        }
    }

    private static async Task<int> RunServerAsync(string[] args)
    {
        var options = CoordinatorOptions.FromEnvironmentAndArgs(args);
        var app = CoordinatorAppBuilder.Build(options);
        await app.RunAsync();
        return 0;
    }

    private static int RunInitAdmin(string[] args)
    {
        string? output = null, hashOutput = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--output": output = Next(args, ref i); break;
                case "--hash-output": hashOutput = Next(args, ref i); break;
                default: throw new ArgumentException($"未知参数：{args[i]}");
            }
        }
        if (string.IsNullOrWhiteSpace(output)) throw new ArgumentException("必须指定 --output <令牌文件路径>。");
        var fullOutput = Path.GetFullPath(output);
        var fullHashOutput = string.IsNullOrWhiteSpace(hashOutput) ? null : Path.GetFullPath(hashOutput);
        if (fullHashOutput != null && string.Equals(fullOutput, fullHashOutput, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--output 与 --hash-output 不能指向同一路径。");
        if (File.Exists(fullOutput))
            throw new InvalidOperationException("目标令牌文件已存在，拒绝覆盖。");
        if (fullHashOutput != null && File.Exists(fullHashOutput))
            throw new InvalidOperationException("目标哈希文件已存在，拒绝覆盖。");

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = CoordinatorProtocol.HashSecretHex(token);
        WriteNewFile(fullOutput, token, restricted: true);
        if (fullHashOutput != null)
            WriteNewFile(fullHashOutput, hash, restricted: true);

        Console.WriteLine($"已生成管理员令牌文件：{fullOutput}");
        Console.WriteLine($"管理员令牌 SHA-256 哈希：{hash}");
        return 0;
    }

    private static int RunSelfSignedCert(string[] args)
    {
        string? host = null, certPath = null, keyPath = null;
        var days = 365;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--host": host = Next(args, ref i); break;
                case "--cert": certPath = Next(args, ref i); break;
                case "--key": keyPath = Next(args, ref i); break;
                case "--days": days = Math.Clamp(int.Parse(Next(args, ref i)), 1, 825); break;
                default: throw new ArgumentException($"未知参数：{args[i]}");
            }
        }
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(certPath) || string.IsNullOrWhiteSpace(keyPath))
            throw new ArgumentException("必须指定 --host <域名或IP> --cert <cert.pem> --key <key.pem>。");

        var fullCert = Path.GetFullPath(certPath);
        var fullKey = Path.GetFullPath(keyPath);
        if (string.Equals(fullCert, fullKey, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--cert 与 --key 不能指向同一路径。");
        if (File.Exists(fullCert))
            throw new InvalidOperationException("目标证书文件已存在，拒绝覆盖。");
        if (File.Exists(fullKey))
            throw new InvalidOperationException("目标私钥文件已存在，拒绝覆盖。");

        var (certPem, keyPem, pin) = CreateSelfSignedCertificatePem(host, days);
        WriteNewFile(fullCert, certPem, restricted: false);
        try
        {
            WriteNewFile(fullKey, keyPem, restricted: true);
        }
        catch
        {
            if (File.Exists(fullCert)) File.Delete(fullCert);
            throw;
        }
        Console.WriteLine($"已生成自签证书：{fullCert}");
        Console.WriteLine($"证书 SHA-256 指纹：{pin}");
        return 0;
    }

    public static (string CertPem, string KeyPem, string Sha256Pin) CreateSelfSignedCertificatePem(string host, int days = 365)
    {
        using var rsa = RSA.Create(2048);
        using var created = BuildSelfSigned(rsa, host, days);
        return (
            created.ExportCertificatePem(),
            rsa.ExportPkcs8PrivateKeyPem(),
            created.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant());
    }

    public static X509Certificate2 CreateSelfSignedCertificate(string host, int days = 365)
    {
        using var rsa = RSA.Create(2048);
        using var created = BuildSelfSigned(rsa, host, days);
        return new X509Certificate2(created.Export(X509ContentType.Pfx));
    }

    private static X509Certificate2 BuildSelfSigned(RSA rsa, string host, int days)
    {
        var request = new CertificateRequest($"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(host, out var ip)) san.AddIpAddress(ip);
        else san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(days));
    }

    private static async Task<int> RunInviteAsync(string[] args)
    {
        var (server, token, pin, ttl, _, connectAddress) = ParseAdminClientArgs(args, requireToken: true);
        using var client = new CoordinatorHttpClient(server, pin, connectOverride: connectAddress);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var created = await client.CreateInvitationAsync(token!, ttl, cts.Token);
        Console.WriteLine($"邀请编号：{created.InviteId:N}");
        Console.WriteLine($"过期时间（UTC）：{created.ExpiresAtUtc:O}");
        Console.WriteLine($"一次性邀请：{created.Invitation}");
        Console.WriteLine("提示：请通过私密渠道发给待配对的两台电脑，双方核对 6 位数字确认后即失效。");
        return 0;
    }

    private static async Task<int> RunListPairsAsync(string[] args)
    {
        var (server, token, pin, _, _, connectAddress) = ParseAdminClientArgs(args, requireToken: true);
        using var client = new CoordinatorHttpClient(server, pin, connectOverride: connectAddress);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var all = new List<PairSummaryInfo>();
        var offset = 0;
        while (true)
        {
            var page = await client.ListPairsAsync(token!, cts.Token, offset, CoordinatorProtocol.DefaultPairsPageLimit);
            all.AddRange(page.Pairs);
            if (!page.HasMore || page.Pairs.Length == 0 || all.Count >= 1024) break;
            offset += page.Pairs.Length;
        }
        if (all.Count == 0)
        {
            Console.WriteLine("当前无已配对设备记录。");
            return 0;
        }
        foreach (var pair in all)
        {
            var status = pair.Revoked ? $"已撤销 ({pair.RevokedAtUtc:O})" : "有效";
            Console.WriteLine($"{pair.PairId:N}  状态={status}  创建={pair.CreatedAtUtc:O}  最近活跃={pair.LastSeenUtc?.ToString("O") ?? "-"}");
        }
        return 0;
    }

    private static async Task<int> RunRevokeAsync(string[] args)
    {
        var (server, token, pin, _, pairId, connectAddress) = ParseAdminClientArgs(args, requireToken: true, requirePair: true);
        using var client = new CoordinatorHttpClient(server, pin, connectOverride: connectAddress);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await client.AdminRevokePairAsync(token!, pairId!.Value, cts.Token);
        Console.WriteLine(result.Revoked ? $"已撤销配对：{pairId.Value:N}" : "未找到指定配对。");
        return 0;
    }

    private static async Task<int> RunHealthAsync(string[] args)
    {
        var (server, _, pin, _, _, connectAddress) = ParseAdminClientArgs(args, requireToken: false);
        using var client = new CoordinatorHttpClient(server, pin, connectOverride: connectAddress);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var health = await client.GetHealthAsync(cts.Token);
        Console.WriteLine($"状态：{health.Status}  协议：v{health.Protocol}  版本：{health.Version}");
        return 0;
    }

    private static (string Server, string? AdminToken, string? Pin, int Ttl, Guid? PairId, IPEndPoint? ConnectAddress) ParseAdminClientArgs(
        string[] args, bool requireToken, bool requirePair = false)
    {
        string? server = Environment.GetEnvironmentVariable("NG_COORD_PUBLIC_URL");
        string? token = null, pin = Environment.GetEnvironmentVariable("NG_COORD_PUBLIC_CERT_PIN");
        IPEndPoint? connectAddress = null;
        var ttl = CoordinatorProtocol.DefaultInviteTtlSeconds;
        Guid? pairId = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--server": server = Next(args, ref i); break;
                case "--admin-token-file": token = File.ReadAllText(Next(args, ref i)).Trim(); break;
                case "--admin-token": token = Next(args, ref i).Trim(); break;
                case "--pin": pin = Next(args, ref i).Trim(); break;
                case "--connect-address": connectAddress = IPEndPoint.Parse(Next(args, ref i).Trim()); break;
                case "--ttl-seconds": ttl = int.Parse(Next(args, ref i)); break;
                case "--pair": pairId = Guid.Parse(Next(args, ref i)); break;
                default: throw new ArgumentException($"未知参数：{args[i]}");
            }
        }
        if (string.IsNullOrWhiteSpace(server)) throw new ArgumentException("必须指定 --server <https://...>。");
        if (requireToken && string.IsNullOrWhiteSpace(token))
        {
            var tokenFile = Environment.GetEnvironmentVariable("NG_COORD_ADMIN_TOKEN_FILE");
            token = !string.IsNullOrWhiteSpace(tokenFile) ? File.ReadAllText(tokenFile).Trim() : Environment.GetEnvironmentVariable("NG_COORD_ADMIN_TOKEN")?.Trim();
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("必须指定 --admin-token-file <路径>。");
        }
        if (requirePair && (!pairId.HasValue || pairId.Value == Guid.Empty))
            throw new ArgumentException("必须指定 --pair <配对ID>。");
        return (server, token, pin, ttl, pairId, connectAddress);
    }

    private static string Next(string[] args, ref int index) =>
        index + 1 < args.Length ? args[++index] : throw new ArgumentException($"参数 {args[index]} 缺少值。");

    private static void WriteNewFile(string path, string content, bool restricted)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = restricted
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        }
        using var fs = new FileStream(path, options);
        using var writer = new StreamWriter(fs);
        writer.Write(content + "\n");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            NetGuardian 自建协调节点（仅用于双端诊断端点发现与端到端加密摘要交换）

            用法：
              NetGuardian.Coordinator serve [选项]                启动协调节点服务（默认强制 HTTPS）
              NetGuardian.Coordinator init-admin --output <文件>  生成高强度管理员令牌及哈希（不覆盖已有文件）
              NetGuardian.Coordinator self-signed-cert --host <主机> --cert <cert.pem> --key <key.pem>
              NetGuardian.Coordinator invite --server <https://...> --admin-token-file <文件> [--pin <SHA256>] [--connect-address <IP:端口>] [--ttl-seconds 300]
              NetGuardian.Coordinator list-pairs --server <https://...> --admin-token-file <文件> [--pin <SHA256>] [--connect-address <IP:端口>]
              NetGuardian.Coordinator revoke --server <https://...> --admin-token-file <文件> --pair <ID> [--pin <SHA256>] [--connect-address <IP:端口>]
              NetGuardian.Coordinator health --server <https://...> [--pin <SHA256>] [--connect-address <IP:端口>]
            """);
    }
}
