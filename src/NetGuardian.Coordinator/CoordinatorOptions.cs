using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NetGuardian.Core.PeerDiagnostics;

namespace NetGuardian.Coordinator;

public sealed class CoordinatorOptions
{
    public const int DefaultPrincipalRateLimit = 120;
    public const int DefaultIpRateLimit = 360;
    public const int DefaultLeaseSeconds = 20;

    public string ListenUrl { get; set; } = "https://0.0.0.0:8443";
    public string? PublicUrl { get; set; }
    public string? PublicCertPin { get; set; }
    public bool PinServerCertificate { get; set; }
    public string DataDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "data");
    public string AdminTokenHashHex { get; set; } = string.Empty;
    public string? TlsCertPath { get; set; }
    public string? TlsKeyPath { get; set; }
    public string? TlsPfxPath { get; set; }
    public string? TlsPfxPassword { get; set; }
    public X509Certificate2? InMemoryCertificate { get; set; }
    public bool AllowHttpLoopback { get; set; }
    public int MaxPairs { get; set; } = 128;
    public int MaxPendingInvites { get; set; } = 32;
    /// <summary>单主体（单设备或管理员）每分钟限流阈值（默认 120）。</summary>
    public int RateLimitPerMinute { get; set; } = DefaultPrincipalRateLimit;
    /// <summary>单源 IP / 反向代理入口每分钟限流阈值（默认 360，容纳同 IP 完整一对与配对突发）。</summary>
    public int IpRateLimitPerMinute { get; set; } = DefaultIpRateLimit;
    /// <summary>单次协调同步授予的直连授权租约有效期（秒，默认 20）。</summary>
    public int LeaseSeconds { get; set; } = DefaultLeaseSeconds;
    public int MaxConcurrentConnections { get; set; } = 128;
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    public static CoordinatorOptions FromEnvironmentAndArgs(string[] args)
    {
        var rate = ParseInt(Env("NG_COORD_RATE_LIMIT_PER_MIN"), DefaultPrincipalRateLimit);
        var ipRateEnv = Env("NG_COORD_IP_RATE_LIMIT_PER_MIN");
        var ipRate = string.IsNullOrWhiteSpace(ipRateEnv) ? Math.Max(rate * 3, DefaultIpRateLimit) : ParseInt(ipRateEnv, DefaultIpRateLimit);

        var opt = new CoordinatorOptions
        {
            ListenUrl = Env("NG_COORD_LISTEN") ?? "https://0.0.0.0:8443",
            PublicUrl = Env("NG_COORD_PUBLIC_URL"),
            PublicCertPin = Env("NG_COORD_PUBLIC_CERT_PIN"),
            PinServerCertificate = ParseBool(Env("NG_COORD_PIN_CERT")),
            DataDirectory = Env("NG_COORD_DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data"),
            TlsCertPath = Env("NG_COORD_TLS_CERT"),
            TlsKeyPath = Env("NG_COORD_TLS_KEY"),
            TlsPfxPath = Env("NG_COORD_TLS_PFX"),
            TlsPfxPassword = ReadSecret(Env("NG_COORD_TLS_PASSWORD_FILE"), Env("NG_COORD_TLS_PASSWORD")),
            AllowHttpLoopback = ParseBool(Env("NG_COORD_ALLOW_HTTP_LOOPBACK")),
            MaxPairs = ParseInt(Env("NG_COORD_MAX_PAIRS"), 128),
            MaxPendingInvites = ParseInt(Env("NG_COORD_MAX_INVITES"), 32),
            RateLimitPerMinute = rate,
            IpRateLimitPerMinute = ipRate,
            LeaseSeconds = ParseInt(Env("NG_COORD_LEASE_SECONDS"), DefaultLeaseSeconds),
            MaxConcurrentConnections = ParseInt(Env("NG_COORD_MAX_CONNECTIONS"), 128)
        };

        var adminHash = Env("NG_COORD_ADMIN_TOKEN_HASH");
        var adminRaw = ReadSecret(Env("NG_COORD_ADMIN_TOKEN_FILE"), Env("NG_COORD_ADMIN_TOKEN"));

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"参数 {arg} 缺少值。");
            switch (arg)
            {
                case "--listen": opt.ListenUrl = Next(); break;
                case "--public-url": opt.PublicUrl = Next(); break;
                case "--public-cert-pin": opt.PublicCertPin = Next(); break;
                case "--pin-cert": opt.PinServerCertificate = true; break;
                case "--data-dir": opt.DataDirectory = Next(); break;
                case "--tls-cert": opt.TlsCertPath = Next(); break;
                case "--tls-key": opt.TlsKeyPath = Next(); break;
                case "--tls-pfx": opt.TlsPfxPath = Next(); break;
                case "--tls-password-file": opt.TlsPfxPassword = ReadFileSecret(Next()); break;
                case "--admin-token-file": adminRaw = ReadFileSecret(Next()); break;
                case "--admin-token-hash": adminHash = Next(); break;
                case "--allow-http-loopback": opt.AllowHttpLoopback = true; break;
                case "--max-pairs": opt.MaxPairs = ParseInt(Next(), 128); break;
                case "--max-invites": opt.MaxPendingInvites = ParseInt(Next(), 32); break;
                case "--rate-limit": opt.RateLimitPerMinute = ParseInt(Next(), DefaultPrincipalRateLimit); break;
                case "--ip-rate-limit": opt.IpRateLimitPerMinute = ParseInt(Next(), DefaultIpRateLimit); break;
                case "--lease-seconds": opt.LeaseSeconds = ParseInt(Next(), DefaultLeaseSeconds); break;
                case "serve": break;
                default: throw new ArgumentException($"未知参数：{arg}");
            }
        }

        if (!string.IsNullOrWhiteSpace(adminHash))
        {
            opt.AdminTokenHashHex = CoordinatorInvitation.NormalizeHex(adminHash.Trim(), 64, "admin-token-hash");
        }
        else if (!string.IsNullOrWhiteSpace(adminRaw))
        {
            if (adminRaw.Length < 32)
                throw new InvalidOperationException("管理员令牌长度不足，至少需要 32 个字符。");
            opt.AdminTokenHashHex = CoordinatorProtocol.HashSecretHex(adminRaw);
        }

        return opt;
    }

    public (Uri ListenUri, X509Certificate2? Certificate, string ResolvedPublicUrl, string? ResolvedPublicCertPin) ValidateAndResolve()
    {
        if (string.IsNullOrWhiteSpace(AdminTokenHashHex) || AdminTokenHashHex.Length != 64 || !AdminTokenHashHex.All(Uri.IsHexDigit))
            throw new InvalidOperationException("必须配置管理员令牌（NG_COORD_ADMIN_TOKEN_FILE / NG_COORD_ADMIN_TOKEN_HASH），拒绝无鉴权启动。");
        _ = Convert.FromHexString(AdminTokenHashHex);

        if (!Uri.TryCreate(ListenUrl, UriKind.Absolute, out var listenUri) || listenUri.Port is < 0 or > 65535)
            throw new InvalidOperationException("监听地址格式无效。");

        MaxPairs = Math.Clamp(MaxPairs, 1, 512);
        MaxPendingInvites = Math.Clamp(MaxPendingInvites, 1, 128);
        RateLimitPerMinute = Math.Clamp(RateLimitPerMinute, 10, 600);
        IpRateLimitPerMinute = Math.Clamp(IpRateLimitPerMinute, Math.Max(20, RateLimitPerMinute), 1800);
        LeaseSeconds = Math.Clamp(LeaseSeconds, 10, 45);
        MaxConcurrentConnections = Math.Clamp(MaxConcurrentConnections, 8, 512);

        X509Certificate2? cert = null;
        if (listenUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            cert = LoadCertificate();
        }
        else if (listenUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            if (!AllowHttpLoopback)
                throw new InvalidOperationException("默认禁止明文 HTTP。请配置 HTTPS 证书，或仅在同机反向代理后显式开启 --allow-http-loopback 且绑定 127.0.0.1 / ::1。");
            if (!IPAddress.TryParse(listenUri.Host, out var ip) || !IPAddress.IsLoopback(ip))
                throw new InvalidOperationException("反向代理 HTTP 模式仅允许监听回环地址（127.0.0.1 或 ::1），禁止暴露到非本机接口。");
        }
        else
        {
            throw new InvalidOperationException("监听协议仅支持 https（或显式反向代理回环 http）。");
        }

        var publicUrl = string.IsNullOrWhiteSpace(PublicUrl)
            ? (listenUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && listenUri.Host != "0.0.0.0" && listenUri.Host != "::"
                ? listenUri.GetLeftPart(UriPartial.Authority)
                : throw new InvalidOperationException("请配置对外 HTTPS 地址（NG_COORD_PUBLIC_URL / --public-url）。"))
            : PublicUrl;
        var normalizedPublicUrl = CoordinatorInvitation.NormalizeServerUrl(publicUrl);

        var pin = CoordinatorInvitation.NormalizeOptionalPin(PublicCertPin);
        if (pin == null && PinServerCertificate && cert != null)
            pin = cert.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();

        return (listenUri, cert, normalizedPublicUrl, pin);
    }

    private X509Certificate2 LoadCertificate()
    {
        if (InMemoryCertificate != null) return InMemoryCertificate;
        if (!string.IsNullOrWhiteSpace(TlsPfxPath))
            return new X509Certificate2(TlsPfxPath, TlsPfxPassword);
        if (!string.IsNullOrWhiteSpace(TlsCertPath) && !string.IsNullOrWhiteSpace(TlsKeyPath))
        {
            using var pem = X509Certificate2.CreateFromPemFile(TlsCertPath, TlsKeyPath);
            // Windows Kestrel 需要带私钥的 PFX 副本以兼容 Schannel。
            return new X509Certificate2(pem.Export(X509ContentType.Pfx));
        }
        throw new InvalidOperationException("HTTPS 监听模式必须提供 TLS 证书（--tls-cert/--tls-key 或 --tls-pfx）。");
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);
    private static bool ParseBool(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
    private static int ParseInt(string? value, int fallback) => int.TryParse(value, out var n) ? n : fallback;
    private static string? ReadSecret(string? filePath, string? direct) =>
        !string.IsNullOrWhiteSpace(filePath) ? ReadFileSecret(filePath) : direct?.Trim();
    private static string ReadFileSecret(string path) => File.ReadAllText(path).Trim();
}
