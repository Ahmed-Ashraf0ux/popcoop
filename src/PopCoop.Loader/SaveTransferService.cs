using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using PopCoop.Core;

namespace PopCoop.Loader;

/// <summary>
/// Save-content transfer over a TCP side channel. The host serves its live slot; a peer pulls it
/// into the staging directory and the existing <see cref="SaveImporter"/> applies it at the next
/// plugin load (with a timestamped backup). Nothing here writes the live save.
/// </summary>
internal static class SaveTransferService
{
    private const int ConnectTimeoutMs = 5000;
    private const int ReadTimeoutMs = 15000;

    private static readonly object Gate = new();
    private static TcpListener? _listener;
    private static Thread? _thread;
    private static volatile bool _running;
    private static int _port;
    private static string _lastError = "";
    private static long _served;
    private static long _bytesServed;

    public static bool Running => _running;
    public static int Port => _port;
    public static long Served => Interlocked.Read(ref _served);
    public static long BytesServed => Interlocked.Read(ref _bytesServed);

    public static string Status()
    {
        if (_running) return $"save serve=on port={_port} served={Served} bytes={BytesServed}";
        return "save serve=off" + (string.IsNullOrEmpty(_lastError) ? "" : " lastError=" + _lastError);
    }

    /// <summary>Starts the TCP listener. Bind defaults to every interface so a LAN peer can pull.</summary>
    public static (bool Ok, string Detail) Start(int port)
    {
        if (Plugin.MutantNoSaveTransfer) return (false, "mutant: save transfer disabled");
        if (port <= 0) return (false, "save serve needs a port");
        lock (Gate)
        {
            if (_running) return (true, $"already serving on {_port}");
            try
            {
                var bindText = Environment.GetEnvironmentVariable("POPCOOP_SAVE_BIND");
                var bind = string.IsNullOrWhiteSpace(bindText) ? IPAddress.Any : IPAddress.Parse(bindText);
                var listener = new TcpListener(bind, port);
                listener.Start();
                _listener = listener;
                _port = port;
                _running = true;
                _lastError = "";
                _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "PopCoop save serve" };
                _thread.Start();
                Diag.Log($"save transfer: serving on {bind}:{port}");
                return (true, $"serving on {bind}:{port}");
            }
            catch (Exception ex)
            {
                _lastError = ex.GetType().Name + ": " + ex.Message;
                Diag.Log("save transfer: start failed: " + _lastError);
                return (false, "save serve failed: " + _lastError);
            }
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _running = false;
            try { _listener?.Stop(); } catch (Exception) { }
            _listener = null;
            _thread = null;
            Diag.Log("save transfer: stopped");
        }
    }

    private static void AcceptLoop()
    {
        while (_running)
        {
            TcpClient? client = null;
            try
            {
                client = _listener!.AcceptTcpClient();
                client.ReceiveTimeout = ReadTimeoutMs;
                client.SendTimeout = ReadTimeoutMs;
                HandleClient(client);
            }
            catch (Exception ex)
            {
                if (!_running) break;
                _lastError = ex.GetType().Name + ": " + ex.Message;
                Diag.Log("save transfer: accept/handle failed: " + _lastError);
            }
            finally
            {
                try { client?.Close(); } catch (Exception) { }
            }
        }
    }

    private static void HandleClient(TcpClient client)
    {
        using var stream = client.GetStream();

        var request = new byte[SaveTransferProtocol.RequestSize];
        if (!SaveTransferProtocol.TryReadExactly(stream, request, 0, request.Length)) return;
        if (!SaveTransferProtocol.TryParseRequest(request, out var fingerprint))
        {
            WriteDeny(stream, "bad request");
            return;
        }

        var expected = Plugin.Fingerprint ?? "";
        if (!string.IsNullOrEmpty(expected) && !string.Equals(expected, fingerprint, StringComparison.Ordinal))
        {
            WriteDeny(stream, "content fingerprint mismatch: " + fingerprint + " != " + expected);
            Diag.Log("save transfer: denied " + fingerprint + " (expected " + expected + ")");
            return;
        }

        var livePath = SaveAuthoritySync.LiveSlotPath();
        if (!File.Exists(livePath))
        {
            WriteDeny(stream, "no live save at " + livePath);
            return;
        }

        byte[] data;
        try
        {
            // The game keeps the slot open; share both read and write and hash one snapshot.
            using var fs = new FileStream(livePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            data = ms.ToArray();
        }
        catch (Exception ex)
        {
            WriteDeny(stream, "read failed: " + ex.GetType().Name + ": " + ex.Message);
            return;
        }

        if (data.Length == 0)
        {
            WriteDeny(stream, "empty save");
            return;
        }

        var hash = SaveTransferProtocol.Sha256(data);
        var header = SaveTransferProtocol.BuildHeader(data.Length, hash);
        stream.Write(header, 0, header.Length);
        stream.Write(data, 0, data.Length);
        stream.Flush();

        Interlocked.Increment(ref _served);
        Interlocked.Add(ref _bytesServed, data.Length);
        Diag.Log($"save transfer: served {data.Length} bytes sha={SaveTransferProtocol.ToHex(hash)} to {fingerprint}");
    }

    private static void WriteDeny(Stream stream, string reason)
    {
        try
        {
            var packet = SaveTransferProtocol.BuildDeny(reason);
            stream.Write(packet, 0, packet.Length);
            stream.Flush();
            Diag.Log("save transfer: denied: " + reason);
        }
        catch (Exception) { }
    }

    /// <summary>Pulls the peer's save into the staging directory. The live save is not touched.</summary>
    public static (bool Ok, string Detail) Pull(string host, int port, SaveImporter importer)
    {
        if (Plugin.MutantNoSaveTransfer) return (false, "mutant: save transfer disabled");
        if (string.IsNullOrWhiteSpace(host)) return (false, "usage: save pull <host> [port]");
        if (port <= 0) return (false, "save pull needs a port");

        byte[]? payload = null;
        byte[]? expectedHash = null;

        try
        {
            using var client = new TcpClient();
            var connect = client.BeginConnect(host, port, null, null);
            if (!connect.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
                return (false, $"connect to {host}:{port} timed out");
            client.EndConnect(connect);
            client.ReceiveTimeout = ReadTimeoutMs;
            client.SendTimeout = ReadTimeoutMs;

            using var stream = client.GetStream();
            var request = SaveTransferProtocol.BuildRequest(Plugin.Fingerprint);
            stream.Write(request, 0, request.Length);
            stream.Flush();

            var head = new byte[SaveTransferProtocol.HeaderSize];
            if (!SaveTransferProtocol.TryReadExactly(stream, head, 0, 4))
                return (false, "peer closed before the response");

            if (head[0] == (byte)'D' && head[1] == (byte)'E' && head[2] == (byte)'N' && head[3] == (byte)'Y')
            {
                // Read the rest of the deny header (version + length) and the reason.
                if (!SaveTransferProtocol.TryReadExactly(stream, head, 4, SaveTransferProtocol.DenyHeaderSize - 4))
                    return (false, "peer sent a truncated denial");
                var reasonLength = BitConverter.ToInt32(head, 5);
                if (reasonLength < 0 || reasonLength > 4096) return (false, "peer sent a malformed denial");
                var reason = new byte[reasonLength];
                if (reasonLength > 0 && !SaveTransferProtocol.TryReadExactly(stream, reason, 0, reasonLength))
                    return (false, "peer sent a truncated denial");
                return (false, "peer denied the pull: " + System.Text.Encoding.UTF8.GetString(reason));
            }

            if (!SaveTransferProtocol.TryReadExactly(stream, head, 4, head.Length - 4))
                return (false, "peer closed during the response header");
            if (!SaveTransferProtocol.TryParseHeader(head, out var length, out var sha))
                return (false, "peer sent an invalid response header");
            if (length <= 0 || length > 64L * 1024 * 1024)
                return (false, "peer announced an unreasonable save size: " + length);

            payload = new byte[length];
            if (!SaveTransferProtocol.TryReadExactly(stream, payload, 0, payload.Length))
                return (false, "peer closed during the payload");
            expectedHash = sha;
        }
        catch (Exception ex)
        {
            return (false, "save pull failed: " + ex.GetType().Name + ": " + ex.Message);
        }

        var actualHash = SaveTransferProtocol.Sha256(payload);
        if (expectedHash is null || !ByteEquals(expectedHash, actualHash))
            return (false, "hash mismatch: expected " + SaveTransferProtocol.ToHex(expectedHash ?? Array.Empty<byte>()) +
                           " got " + SaveTransferProtocol.ToHex(actualHash));

        try
        {
            // Character progression is saved per machine: keep this player's sheet so the
            // host's story/world save does not overwrite it. The Loader re-applies it after load.
            var captured = CharacterSnapshotStore.Capture();
            if (!captured.Ok) Diag.Log("save transfer: character snapshot not captured: " + captured.Detail);

            var stagingDir = Path.GetDirectoryName(importer.StagingPath) ?? ".";
            Directory.CreateDirectory(stagingDir);

            var tempPath = importer.StagingPath + ".popcoop-download";
            File.WriteAllBytes(tempPath, payload);
            File.Move(tempPath, importer.StagingPath, overwrite: true);

            // No baseline line: the peer's save intentionally differs from this machine's live
            // slot, and the staged hash is the integrity check. A baseline would reject the pull.
            File.WriteAllText(importer.ManifestPath, SaveTransferProtocol.ToHex(actualHash) + "\n");

            var inspect = importer.Inspect();
            var detail = $"staged {payload.Length} bytes sha={SaveTransferProtocol.ToHex(actualHash)} " +
                         $"status={inspect.Status}: {inspect.Detail} | character {captured.Detail}";
            Diag.Log("save transfer: " + detail);
            return (inspect.Status == SaveImportStatus.Ready, detail);
        }
        catch (Exception ex)
        {
            return (false, "save staging failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool ByteEquals(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }
}
