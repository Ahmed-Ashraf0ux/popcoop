using System.Net;
using System.Net.Sockets;

namespace PopCoop.Launcher.Steam;

/// <summary>
/// Moves the mod's own UDP packets over an <see cref="IRelayTransport"/>.
///
/// Host: a connected UDP socket to the game's listen port (127.0.0.1:27015); whatever the game
/// sends goes to Steam, and Steam packets are injected as if they came from that socket.
/// Client: a UDP socket on 127.0.0.1:27016; the game joins that address, the relay learns the
/// game's ephemeral source and forwards both ways.
/// </summary>
internal sealed class RelayCore : IDisposable
{
    // SIO_UDP_CONNRESET: stop Windows surfacing ICMP port-unreachable as a socket error while
    // the game has not started listening yet.
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    private readonly IRelayTransport _transport;
    private readonly UdpClient _game;
    private readonly bool _host;
    private readonly Thread _udpThread;
    private readonly Thread _peerThread;
    private readonly object _gate = new();
    private volatile bool _running = true;
    private IPEndPoint? _gameEndpoint;
    private long _toPeer;
    private long _toGame;
    private string _lastError = "";

    public int ListenPort { get; }
    public long ToPeer => Interlocked.Read(ref _toPeer);
    public long ToGame => Interlocked.Read(ref _toGame);

    public string Status
    {
        get
        {
            var error = _lastError.Length > 0 ? " | " + _lastError : "";
            return $"{_transport.Status} | up={ToPeer} down={ToGame}{error}";
        }
    }

    public static RelayCore Host(IRelayTransport transport, int gamePort) =>
        new(transport, host: true, gamePort, listenPort: 0);

    public static RelayCore Client(IRelayTransport transport, int listenPort) =>
        new(transport, host: false, gamePort: 0, listenPort);

    private RelayCore(IRelayTransport transport, bool host, int gamePort, int listenPort)
    {
        _transport = transport;
        _host = host;

        if (host)
        {
            _game = new UdpClient();
            _game.Connect(IPAddress.Loopback, gamePort);
            ListenPort = ((IPEndPoint)_game.Client.LocalEndPoint!).Port;
        }
        else
        {
            _game = new UdpClient(new IPEndPoint(IPAddress.Loopback, listenPort));
            ListenPort = ((IPEndPoint)_game.Client.LocalEndPoint!).Port;
        }

        try { _game.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); }
        catch (Exception) { }

        _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "PopCoop relay UDP" };
        _peerThread = new Thread(PeerLoop) { IsBackground = true, Name = "PopCoop relay Steam" };
        _udpThread.Start();
        _peerThread.Start();
    }

    private void UdpLoop()
    {
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (_running)
        {
            try
            {
                var data = _game.Receive(ref any);
                if (!_host)
                {
                    // Track the game's *current* source port. The mod reconnects with a fresh
                    // UdpClient(0) after a missed handshake, so keeping the first port would
                    // send every reply to a socket that no longer exists.
                    lock (_gate)
                    {
                        var next = new IPEndPoint(any.Address, any.Port);
                        if (_gameEndpoint is null || _gameEndpoint.Port != next.Port)
                            _gameEndpoint = next;
                    }
                }

                _transport.Send(data);
                Interlocked.Increment(ref _toPeer);
            }
            catch (SocketException ex)
            {
                if (!_running) return;
                _lastError = ex.SocketErrorCode.ToString();
                Thread.Sleep(10);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_running) return;
                _lastError = ex.GetType().Name + ": " + ex.Message;
                Thread.Sleep(10);
            }
        }
    }

    private void PeerLoop()
    {
        while (_running)
        {
            try
            {
                // Steam callbacks are pumped by the launcher's UI timer (single dispatch thread);
                // the relay only drains messages.
                while (_running && _transport.TryReceive(out var data))
                {
                    if (_host)
                    {
                        _game.Send(data, data.Length);
                    }
                    else
                    {
                        IPEndPoint? target;
                        lock (_gate) target = _gameEndpoint;
                        if (target is not null) _game.Send(data, data.Length, target);
                    }
                    Interlocked.Increment(ref _toGame);
                }
            }
            catch (SocketException ex)
            {
                if (!_running) return;
                _lastError = ex.SocketErrorCode.ToString();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_running) return;
                _lastError = ex.GetType().Name + ": " + ex.Message;
            }

            Thread.Sleep(5);
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _game.Close(); } catch (Exception) { }
        _transport.Dispose();
        _udpThread.Join(500);
        _peerThread.Join(500);
    }
}
