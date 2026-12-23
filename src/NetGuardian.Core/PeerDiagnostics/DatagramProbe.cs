using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace NetGuardian.Core.PeerDiagnostics;

// 只对已由 TLS 确认发出的序号结算。给乱序留出 3 秒，控制连接中断时未结算部分保持未知。
internal sealed class Receipts
{
    private readonly HashSet<long> _received = [];
    private readonly Queue<(long At, long Through)> _announced = new();
    private readonly Queue<bool> _window = new();
    private long _through, _reported;
    public Delivery? Result => _window.Count == 0 ? null : new(_window.Count(v => !v), _window.Count);

    public bool Accept(long sequence) => sequence > _through && sequence <= _through + 128 && _received.Add(sequence);

    public void Announce(long through, long now)
    {
        if (through < _reported || through > _through + 128) throw new InvalidDataException();
        if (through > _reported) _announced.Enqueue((now, through));
        _reported = through;
        while (_announced.TryPeek(out var item) && now - item.At >= 3000)
        {
            _announced.Dequeue();
            while (_through < item.Through)
            {
                _window.Enqueue(_received.Remove(++_through));
                if (_window.Count > 30) _window.Dequeue();
            }
        }
    }
}

internal sealed class DatagramProbe : IDisposable
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _remote;
    private readonly byte[] _sendKey, _receiveKey;
    private readonly Receipts _receipts = new();
    private readonly Dictionary<long, long> _times = [];
    private long _sent, _lastEcho;
    private int _rtt;

    public DatagramProbe(IPEndPoint local, IPEndPoint remote, byte[] keys, bool host)
    {
        _udp = new UdpClient(local);
        _remote = remote;
        _sendKey = host ? keys[..32] : keys[32..];
        _receiveKey = host ? keys[32..] : keys[..32];
    }

    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    public void SetPort(int port) => _remote.Port = port;

    // UDP 中只有方向独立的会话认证标签、序号和请求/应答位，所有指标走 TLS。
    private byte[] Packet(long sequence, bool echo)
    {
        var data = new byte[41];
        data[0] = echo ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(1), sequence);
        HMACSHA256.HashData(_sendKey, data.AsSpan(0, 9), data.AsSpan(9));
        return data;
    }

    public async Task SendAsync(CancellationToken token)
    {
        var start = Environment.TickCount64;
        var seq = _sent + 1;
        lock (_receipts)
        {
            _times.Remove(seq - 10);
            _times[seq] = start;
        }
        try
        {
            await _udp.SendAsync(Packet(seq, false), _remote, token);
            _sent = seq;
        }
        catch (SocketException) { lock (_receipts) _times.Remove(seq); }
    }

    public async Task ReceiveAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var packet = await _udp.ReceiveAsync(token);
                var data = packet.Buffer;
                if (data.Length != 41 || !_remote.Equals(packet.RemoteEndPoint) || data[0] > 1 ||
                    !CryptographicOperations.FixedTimeEquals(data.AsSpan(9), HMACSHA256.HashData(_receiveKey, data.AsSpan(0, 9)))) continue;
                var seq = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(1));
                lock (_receipts)
                {
                    if (data[0] == 1)
                    {
                        if (_times.Remove(seq, out var start) && Environment.TickCount64 - start < 10000)
                        {
                            _lastEcho = Environment.TickCount64;
                            _rtt = (int)(_lastEcho - start);
                        }
                        continue;
                    }
                    if (!_receipts.Accept(seq)) continue;
                }
                await _udp.SendAsync(Packet(seq, true), _remote, token);
            }
            catch (SocketException) { await Task.Delay(100, token); }
        }
    }

    public (long Sent, Delivery? Received, int? Rtt) Snapshot(long announced)
    {
        lock (_receipts)
        {
            var now = Environment.TickCount64;
            _receipts.Announce(announced, now);
            return (_sent, _receipts.Result, _lastEcho != 0 && now - _lastEcho < 3000 ? _rtt : null);
        }
    }

    public void Dispose()
    {
        _udp.Dispose();
        CryptographicOperations.ZeroMemory(_sendKey);
        CryptographicOperations.ZeroMemory(_receiveKey);
    }
}
