namespace PopCoop.Launcher.Steam;

/// <summary>In-process transport pair for <c>--relay-selftest</c>; no Steam account needed.</summary>
internal sealed class LoopbackTransport : IRelayTransport
{
    private readonly Queue<byte[]> _inbox = new();
    private LoopbackTransport? _peer;
    private int _sent;
    private int _received;

    public bool Connected => _peer is not null;
    public string Status => "loopback";
    public int MessagesSent => _sent;
    public int MessagesReceived => _received;

    public static (LoopbackTransport A, LoopbackTransport B) CreatePair()
    {
        var a = new LoopbackTransport();
        var b = new LoopbackTransport();
        a._peer = b;
        b._peer = a;
        return (a, b);
    }

    public void Send(byte[] data)
    {
        var peer = _peer;
        if (peer is null || data.Length == 0) return;
        lock (peer._inbox) peer._inbox.Enqueue(data);
        _sent++;
    }

    public bool TryReceive(out byte[] data)
    {
        lock (_inbox)
        {
            if (_inbox.Count > 0)
            {
                data = _inbox.Dequeue();
                _received++;
                return true;
            }
        }
        data = Array.Empty<byte>();
        return false;
    }

    public void Pump() { }

    public void Dispose()
    {
        var peer = _peer;
        _peer = null;
        if (peer is not null) peer._peer = null;
    }
}
