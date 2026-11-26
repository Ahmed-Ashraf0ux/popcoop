using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PopCoop.Bridge;

/// <summary>
/// Bridge protocol v1 over loopback TCP: one JSON object per line, replies in request order,
/// <c>result</c> xor <c>error</c>. Binds loopback only, on purpose.
/// </summary>
public sealed class BridgeServer : IDisposable
{
    public const int ProtocolVersion = 1;

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    private const int InternalError = -32603;

    private readonly TcpListener _listener;
    private readonly ICommandHost _host;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private long _frames;

    private BridgeServer(TcpListener listener, ICommandHost host)
    {
        _listener = listener;
        _host = host;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string TcpEndpoint => $"tcp://127.0.0.1:{Port}";

    /// <summary>Call once per frame from the game's main thread; drives <c>frames</c> in ping.</summary>
    public void Pump() => System.Threading.Interlocked.Increment(ref _frames);

    public static BridgeServer Start(IPAddress address, int port, ICommandHost host, bool allowNonLoopback = false)
    {
        if (!allowNonLoopback && !IPAddress.IsLoopback(address))
            throw new ArgumentException("the bridge binds loopback only", nameof(address));

        var listener = new TcpListener(address, port);
        listener.Start();
        return new BridgeServer(listener, host);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var stream = client.GetStream())
        using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" })
        {
            while (!_cts.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync();
                }
                catch (Exception)
                {
                    return;
                }

                if (line is null) return;
                if (line.Length == 0) continue;

                string reply;
                try
                {
                    reply = Handle(line);
                }
                catch (Exception ex)
                {
                    reply = Error(null, InternalError, ex.Message);
                }

                try
                {
                    await writer.WriteLineAsync(reply);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }
    }

    private string Handle(string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return Error(null, ParseError, "line is not valid JSON");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Error(null, InvalidRequest, "request must be a JSON object");

            var id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : (JsonElement?)null;
            if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String)
                return Error(id, InvalidRequest, "request needs a string 'method'");

            var method = methodElement.GetString()!;
            var parameters = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : (JsonElement?)null;

            switch (method)
            {
                case "ping":
                    return Result(id, w =>
                    {
                        w.WriteBoolean("pong", true);
                        w.WriteNumber("protocol", ProtocolVersion);
                        w.WriteString("game", _host.Game);
                        w.WriteNumber("pid", Environment.ProcessId);
                        w.WriteNumber("frames", _frames);
                        w.WriteNumber("mainLoopAgeMs", -1);
                        w.WriteBoolean("ready", true);
                        w.WriteNumber("loadedCount", 0);
                    });

                case "version":
                    return Result(id, w =>
                    {
                        w.WriteNumber("protocol", ProtocolVersion);
                        w.WriteString("game", _host.Game);
                        w.WriteString("build", _host.Version);
                        w.WriteString("server", "popcoop-csharp 1");
                        w.WriteNumber("pid", Environment.ProcessId);
                    });

                case "methods":
                    return Result(id, w => WriteMethods(w));

                case "exec":
                {
                    if (parameters is null || !parameters.Value.TryGetProperty("cmd", out var cmdElement) ||
                        cmdElement.ValueKind != JsonValueKind.String)
                        return Error(id, InvalidParams, "exec requires string param 'cmd'");

                    var reply = _host.Execute(cmdElement.GetString()!);
                    return Result(id, w =>
                    {
                        w.WriteBoolean("ok", reply.Ok);
                        w.WriteString("output", reply.Output);
                    });
                }

                default:
                    return Error(id, MethodNotFound, $"unknown method '{method}'");
            }
        }
    }

    private void WriteMethods(Utf8JsonWriter w)
    {
        w.WriteStartArray("methods");
        w.WriteStringValue("ping");
        w.WriteStringValue("version");
        w.WriteStringValue("methods");
        w.WriteStringValue("exec");
        foreach (var m in _host.Methods) w.WriteStringValue(m);
        w.WriteEndArray();
    }

    private static string Result(JsonElement? id, Action<Utf8JsonWriter> writeResult)
        => Envelope(id, w =>
        {
            w.WriteStartObject("result");
            writeResult(w);
            w.WriteEndObject();
        });

    private static string Error(JsonElement? id, int code, string message)
        => Envelope(id, w =>
        {
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
        });

    private static string Envelope(JsonElement? id, Action<Utf8JsonWriter> writeBody)
    {
        using var buffer = new System.IO.MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            if (id is { } value)
            {
                w.WritePropertyName("id");
                WriteRaw(w, value);
            }
            else
            {
                w.WriteNull("id");
            }
            writeBody(w);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteRaw(Utf8JsonWriter w, JsonElement element) => element.WriteTo(w);

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        _cts.Dispose();
    }
}
