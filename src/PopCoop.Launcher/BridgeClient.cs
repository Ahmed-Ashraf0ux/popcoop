using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PopCoop.Launcher;

internal sealed class BridgeReply
{
    public bool Ok { get; init; }
    public string Output { get; init; } = "";
    public string? Error { get; init; }
}

/// <summary>
/// Minimal client for the mod's loopback bridge: one JSON object per line, replies in request
/// order. Protocol v1 lives in <c>src/PopCoop.Bridge/BridgeServer.cs</c>.
/// </summary>
internal sealed class BridgeClient : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _nextId;

    private BridgeClient(TcpClient tcp)
    {
        _tcp = tcp;
        var stream = tcp.GetStream();
        _reader = new StreamReader(stream, new UTF8Encoding(false));
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
    }

    public static async Task<BridgeClient> ConnectAsync(string endpoint, int timeoutMs = 4000)
    {
        var (host, port) = ParseEndpoint(endpoint);
        var tcp = new TcpClient();
        using var cts = new CancellationTokenSource(timeoutMs);
        await tcp.ConnectAsync(host, port, cts.Token);

        var client = new BridgeClient(tcp);
        var ping = await client.CallAsync("ping", null);
        if (ping.Error is not null)
        {
            client.Dispose();
            throw new InvalidOperationException("bridge did not answer ping: " + ping.Error);
        }
        return client;
    }

    public Task<BridgeReply> ExecAsync(string command) =>
        CallAsync("exec", new Dictionary<string, object?> { ["cmd"] = command });

    private async Task<BridgeReply> CallAsync(string method, object? parameters)
    {
        await _gate.WaitAsync();
        try
        {
            var request = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = Interlocked.Increment(ref _nextId),
                ["method"] = method,
                ["params"] = parameters
            });

            await _writer.WriteLineAsync(request);
            var line = await _reader.ReadLineAsync();
            if (line is null) return new BridgeReply { Ok = false, Error = "bridge closed the connection" };

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var error))
            {
                var message = error.TryGetProperty("message", out var m) ? m.GetString() : error.ToString();
                return new BridgeReply { Ok = false, Error = message };
            }

            if (!root.TryGetProperty("result", out var result))
                return new BridgeReply { Ok = false, Error = "reply has no result" };

            var ok = result.TryGetProperty("ok", out var okElement) && okElement.GetBoolean();
            var output = result.TryGetProperty("output", out var outElement) ? outElement.GetString() ?? "" : "";
            return new BridgeReply { Ok = ok, Output = output };
        }
        catch (Exception ex)
        {
            return new BridgeReply { Ok = false, Error = ex.GetType().Name + ": " + ex.Message };
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (string Host, int Port) ParseEndpoint(string endpoint)
    {
        var text = endpoint.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)
            ? endpoint.Substring(6)
            : endpoint;
        var colon = text.LastIndexOf(':');
        if (colon <= 0) throw new FormatException("bad bridge endpoint: " + endpoint);
        return (text.Substring(0, colon), int.Parse(text.Substring(colon + 1)));
    }

    public void Dispose()
    {
        try { _tcp.Close(); } catch (Exception) { }
        _gate.Dispose();
    }
}
