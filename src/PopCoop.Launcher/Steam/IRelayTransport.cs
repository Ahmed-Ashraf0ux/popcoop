namespace PopCoop.Launcher.Steam;

/// <summary>
/// Byte transport the UDP relay sits on. The Steam implementation carries packets over
/// Spacewar (AppID 480) lobbies and Valve's relay network; the loopback implementation exists
/// only for the relay self-test.
/// </summary>
internal interface IRelayTransport : IDisposable
{
    bool Connected { get; }
    string Status { get; }
    int MessagesSent { get; }
    int MessagesReceived { get; }

    void Send(byte[] data);
    bool TryReceive(out byte[] data);
    void Pump();
}
