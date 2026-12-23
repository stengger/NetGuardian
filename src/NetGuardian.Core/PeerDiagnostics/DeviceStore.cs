using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using NetGuardian.Core.Runtime;

namespace NetGuardian.Core.PeerDiagnostics;

public sealed record Device(Guid Id, string Name, string Address, bool Host, string? CoordinatorHost = null)
{
    public bool UsesCoordinator => !string.IsNullOrWhiteSpace(CoordinatorHost);
}

public interface IPeerCoordinator
{
    Task<IReadOnlyList<IPEndPoint>> ResolveAsync(Guid device, CancellationToken token);
}

public sealed class DeviceStore(string directory)
{
    internal sealed record CoordinatorBinding(
        string ServerUrl,
        string? ServerCertPin,
        Guid PairId,
        Guid LocalDeviceId,
        Guid PeerDeviceId,
        string CoordinatorToken,
        string E2eeKeyHex);
    internal sealed record Trust(Device Device, string Pin, string Token, CoordinatorBinding? Coordinator = null);
    private sealed record State(string? Identity, Trust[] Devices);
    private readonly string _file = Path.Combine(directory, "devices.bin");
    private readonly object _gate = new();

    private State Load()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!File.Exists(_file)) return new(null, []);
        var text = File.ReadAllText(_file);
        if (!text.StartsWith("dpapi:v1:", StringComparison.Ordinal)) throw new InvalidDataException();
        return JsonSerializer.Deserialize<State>(DpapiSecretProtection.Unprotect(text)) ?? throw new InvalidDataException();
    }

    private void Save(State state)
    {
        Directory.CreateDirectory(directory);
        var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var data = JsonSerializer.Serialize(state);
            File.WriteAllText(temp, DpapiSecretProtection.Protect(data, currentUserOnly: true));
            if (DpapiSecretProtection.Unprotect(File.ReadAllText(temp)) != data) throw new IOException();
            File.Move(temp, _file, true);
        }
        finally { File.Delete(temp); }
    }

    internal X509Certificate2 Identity()
    {
        lock (_gate)
        {
            var state = Load();
            if (state.Identity != null) return new X509Certificate2(Convert.FromBase64String(state.Identity));
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=NetGuardian-Peer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
            var data = cert.Export(X509ContentType.Pfx);
            Save(state with { Identity = Convert.ToBase64String(data) });
            return new X509Certificate2(data);
        }
    }

    public Device[] List()
    {
        lock (_gate) return Load().Devices.Select(t => t.Device).ToArray();
    }

    internal Trust Get(Guid id)
    {
        lock (_gate) return Load().Devices.SingleOrDefault(t => t.Device.Id == id) ?? throw new UnauthorizedAccessException();
    }

    internal CoordinatorBinding? TryGetCoordinatorBinding(Guid id)
    {
        lock (_gate) return Load().Devices.SingleOrDefault(t => t.Device.Id == id)?.Coordinator;
    }

    internal void Add(Trust trust)
    {
        lock (_gate)
        {
            var state = Load();
            if (state.Devices.Length >= 64 || state.Devices.Any(t => t.Device.Id == trust.Device.Id))
                throw new InvalidOperationException();
            Save(state with { Devices = [.. state.Devices, trust] });
        }
    }

    public void Revoke(Guid id)
    {
        lock (_gate)
        {
            var state = Load();
            Save(state with { Devices = state.Devices.Where(t => t.Device.Id != id).ToArray() });
        }
    }

    public void Update(Guid id, string name, string address)
    {
        lock (_gate)
        {
            var state = Load();
            var item = state.Devices.Single(t => t.Device.Id == id);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 40 || name.Any(char.IsControl))
                throw new ArgumentException(nameof(name));
            var host = item.Device.Host;
            var updatedAddress = host || item.Device.UsesCoordinator
                ? item.Device.Address
                : DirectSession.ParseAddress(address).ToString();
            var device = item.Device with { Name = name.Trim(), Address = updatedAddress };
            Save(state with { Devices = state.Devices.Select(t => t == item ? t with { Device = device } : t).ToArray() });
        }
    }
}
