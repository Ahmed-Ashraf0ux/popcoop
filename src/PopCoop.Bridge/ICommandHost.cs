using System.Collections.Generic;

namespace PopCoop.Bridge;

/// <summary>What the mod must provide for the bridge to be useful.</summary>
public interface ICommandHost
{
    /// <summary>Game name reported by <c>ping</c>.</summary>
    string Game { get; }

    /// <summary>Mod version reported by <c>ping</c>.</summary>
    string Version { get; }

    /// <summary>Methods this host answers, beyond the built-in ones.</summary>
    IReadOnlyCollection<string> Methods { get; }

    /// <summary>
    /// Runs one console line. In the real mod this is queued to the game's main thread;
    /// the bridge never touches game state from the transport thread.
    /// </summary>
    BridgeReply Execute(string command);
}

/// <summary>Result of one <c>exec</c>.</summary>
public sealed class BridgeReply
{
    public BridgeReply(bool ok, string output)
    {
        Ok = ok;
        Output = output;
    }

    public bool Ok { get; }
    public string Output { get; }
}
