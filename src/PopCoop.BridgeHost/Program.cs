using System;
using System.Collections.Generic;
using System.Net;
using PopCoop.Bridge;

// Runs the bridge outside the game, so the protocol can be tested with the repo's Python client
// (tools/bridge/bridge_client.py) without launching anything.
var host = new DemoHost();
using var server = BridgeServer.Start(IPAddress.Loopback, 0, host);
Console.WriteLine(server.TcpEndpoint);
Console.Out.Flush();

// Blocked stdin (redirected, tests) makes ReadLine return immediately, so hold by sleeping
// unless the caller asked for interactive input.
if (args.Contains("--interactive")) Console.ReadLine();
else System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);

internal sealed class DemoHost : ICommandHost
{
    public string Game => "popcoop";
    public string Version => "0.1.0-m0";
    public IReadOnlyCollection<string> Methods { get; } = new[] { "state" };

    public BridgeReply Execute(string command)
        => command == "fail" ? new BridgeReply(false, "demo failure") : new BridgeReply(true, "ok:" + command);
}
