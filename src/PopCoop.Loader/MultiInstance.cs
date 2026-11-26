using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PopCoop.Loader;

/// <summary>
/// Local two-client testing only: the game's own single-instance guard refuses to start a second
/// copy on the same Windows session.
///
/// Static reverse engineering of build 1.4.3+TU16.421692.3046900
/// (GameAssembly.dll, exe SHA-256 447BC0A6...7B0ED8) shows the guard in
/// <c>Alkawa.Engine.UbiconnectPCManager.PreInitialize</c> (RVA 0x51DA60): it creates the named
/// mutex <c>Global\7b2c96eb-fc18-48de-947e-9b67534a8f03</c>; when CreateMutex reports
/// ERROR_ALREADY_EXISTS it shows "Game already running!" via
/// <c>Alkawa.Core.WindowsInvoke.DisplayOSError</c> and returns without initialising Ubisoft
/// Connect PC. The conditional branch is at RVA 0x51DC03 (<c>74 05</c>), followed by the
/// unconditional jump to the normal path. NOP-ing those two bytes makes PreInitialize always
/// take the normal path; behaviour for a first instance is unchanged (it already takes the jump).
///
/// This is opt-in via POPCOOP_MULTI_INSTANCE=1 and is not needed for two-machine co-op. The
/// patch is applied in memory only; no game file is modified.
/// </summary>
internal static class MultiInstance
{
    // The RVA is specific to this build; the observed original bytes (74 05) are the hard check.
    // Recorded build: 1.4.3+TU16.421692.3046900, GameAssembly.dll 249,985,544 bytes.
    private const uint GuardBranchRva = 0x51DC03;
    private static readonly byte[] OriginalBytes = { 0x74, 0x05 };
    private static readonly byte[] PatchedBytes = { 0x90, 0x90 };

    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageExecuteRead = 0x20;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint newProtect, out uint oldProtect);

    public static bool Requested { get; private set; }
    public static bool Applied { get; private set; }
    public static string Status { get; private set; } = "not requested";

    public static void TryApply()
    {
        if (Environment.GetEnvironmentVariable("POPCOOP_MULTI_INSTANCE") != "1")
        {
            Status = "not requested (set POPCOOP_MULTI_INSTANCE=1 for local two-client testing)";
            return;
        }

        Requested = true;
        try
        {
            var version = GameBuild.ExeVersion();
            var module = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                .FirstOrDefault(m => string.Equals(m.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase));
            if (module is null)
            {
                Status = "refused: GameAssembly.dll not loaded";
                Diag.Log("multi-instance " + Status);
                return;
            }

            var address = module.BaseAddress + (int)GuardBranchRva;
            var current = ReadBytes(address, 2);
            if (current.SequenceEqual(PatchedBytes))
            {
                Applied = true;
                Status = "already patched";
                Diag.Log("multi-instance: guard already patched");
                return;
            }

            if (!current.SequenceEqual(OriginalBytes))
            {
                Status = "refused: unexpected bytes " + Convert.ToHexString(current) + " at guard branch";
                Diag.Log("multi-instance " + Status);
                return;
            }

            if (!VirtualProtect(address, (UIntPtr)2, PageExecuteReadWrite, out var oldProtect))
            {
                Status = "failed: VirtualProtect (error " + Marshal.GetLastWin32Error() + ")";
                Diag.Log("multi-instance " + Status);
                return;
            }

            Marshal.Copy(PatchedBytes, 0, address, PatchedBytes.Length);
            VirtualProtect(address, (UIntPtr)2, oldProtect, out _);
            Applied = true;
            Status = $"applied: NOP at GameAssembly+0x{GuardBranchRva:X} (was {Convert.ToHexString(OriginalBytes)}), exe {version}";
            Diag.Log("multi-instance " + Status);
        }
        catch (Exception ex)
        {
            Status = "failed: " + ex.GetType().Name + ": " + ex.Message;
            Diag.Log("multi-instance " + Status);
        }
    }

    private static byte[] ReadBytes(IntPtr address, int count)
    {
        var bytes = new byte[count];
        Marshal.Copy(address, bytes, 0, count);
        return bytes;
    }
}
