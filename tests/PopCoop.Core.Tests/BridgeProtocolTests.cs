using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PopCoop.Bridge;
using Xunit;

namespace PopCoop.Core.Tests;

public class BridgeProtocolTests
{
    private sealed class FakeHost : ICommandHost
    {
        public string Game => "popcoop";
        public string Version => "0.1.0-m0";
        public IReadOnlyCollection<string> Methods { get; } = new[] { "exec", "state" };
        public List<string> Executed { get; } = new();
        public BridgeReply Execute(string command)
        {
            Executed.Add(command);
            return new BridgeReply(true, "ok:" + command);
        }
    }

    private static async Task<string> RoundTripAsync(int port, string line)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, 0, bytes.Length);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return (await reader.ReadLineAsync())!;
    }

    [Fact]
    public async Task Ping_answers_ok_with_game_and_version()
    {
        var host = new FakeHost();
        using var server = BridgeServer.Start(IPAddress.Loopback, 0, host);

        using var doc = JsonDocument.Parse(await RoundTripAsync(server.Port, "{\"id\":1,\"method\":\"ping\"}"));

        Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
        var result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("pong").GetBoolean());
        Assert.Equal(1, result.GetProperty("protocol").GetInt32());
        Assert.Equal("popcoop", result.GetProperty("game").GetString());
    }

    [Fact]
    public async Task Unknown_method_answers_minus_32601()
    {
        using var server = BridgeServer.Start(IPAddress.Loopback, 0, new FakeHost());

        using var doc = JsonDocument.Parse(await RoundTripAsync(server.Port, "{\"id\":2,\"method\":\"nope\"}"));

        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Malformed_json_answers_minus_32700()
    {
        using var server = BridgeServer.Start(IPAddress.Loopback, 0, new FakeHost());

        using var doc = JsonDocument.Parse(await RoundTripAsync(server.Port, "not json at all"));

        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("id").ValueKind);
        Assert.Equal(-32700, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Exec_queues_to_host_and_echoes_id_as_string()
    {
        var host = new FakeHost();
        using var server = BridgeServer.Start(IPAddress.Loopback, 0, host);

        using var doc = JsonDocument.Parse(await RoundTripAsync(server.Port, "{\"id\":\"abc\",\"method\":\"exec\",\"params\":{\"cmd\":\"set quest 10\"}}"));

        Assert.Equal("abc", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("ok:set quest 10", doc.RootElement.GetProperty("result").GetProperty("output").GetString());
        Assert.Single(host.Executed);
    }

    [Fact]
    public async Task Requests_on_one_connection_are_answered_in_order()
    {
        var host = new FakeHost();
        using var server = BridgeServer.Start(IPAddress.Loopback, 0, host);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        using var stream = client.GetStream();
        using var writer = new StreamWriter(stream, Encoding.UTF8) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(stream, Encoding.UTF8);

        for (var i = 0; i < 20; i++) await writer.WriteLineAsync($"{{\"id\":{i},\"method\":\"ping\"}}");
        for (var i = 0; i < 20; i++)
        {
            using var doc = JsonDocument.Parse((await reader.ReadLineAsync())!);
            Assert.Equal(i, doc.RootElement.GetProperty("id").GetInt32());
        }
    }

    [Fact]
    public void Non_loopback_bind_is_refused()
    {
        Assert.Throws<ArgumentException>(() => BridgeServer.Start(IPAddress.Any, 0, new FakeHost()));
    }
}
