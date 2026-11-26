using System;
using System.IO;
using System.Text;
using BepInEx;

namespace PopCoop.Loader;

/// <summary>
/// Tiny append-only diagnostic log next to the bridge endpoint file. BepInEx disk logging is off
/// on this build (UnityLogListening must stay false, and the chainloader is silent), so this is
/// the only reliable way to see what happened in a client that exits early.
/// </summary>
internal static class Diag
{
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _disabled;

    public static void Init()
    {
        try
        {
            var dir = Path.Combine(Paths.ConfigPath, "popcoop");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "plugin.log");
            File.WriteAllText(_path, "", Encoding.UTF8);
            _disabled = Environment.GetEnvironmentVariable("POPCOOP_DIAG") == "0";
            Log($"diag start pid={Environment.ProcessId} at {DateTime.UtcNow:O}");
        }
        catch
        {
            _disabled = true;
        }
    }

    public static void Log(string message)
    {
        if (_disabled || _path is null) return;
        try
        {
            lock (Gate) File.AppendAllText(_path, $"{DateTime.UtcNow:HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
        }
        catch
        {
            // diagnostics must never take the game down
        }
    }
}
