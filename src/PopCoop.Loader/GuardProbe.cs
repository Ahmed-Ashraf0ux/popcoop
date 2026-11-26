using System;
using Alkawa.Core;
using Alkawa.Engine;
using HarmonyLib;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Diagnostics for the two single-instance paths. The game's own guard is in
/// UbiconnectPCManager.PreInitialize (see MultiInstance); the crack / Ubisoft Connect emulator may
/// have another one. These patches only log (and optionally suppress the error dialog / quit) so a
/// background client's exit is explained in plugin.log instead of a modal window.
///
/// Applied one by one on purpose: some Unity methods are icalls without a managed body, and a
/// failing patch must not abort the rest. Env knobs:
/// - POPCOOP_SUPPRESS_DIALOGS=1  log the game's error dialogs and do not show them;
/// - POPCOOP_BLOCK_QUIT=1        make Application.Quit a no-op (diagnostics only).
/// </summary>
internal static class GuardProbe
{
    public static void Apply(Harmony harmony)
    {
        Try(harmony, "DisplayOSError", typeof(WindowsInvoke), "DisplayOSError",
            new HarmonyMethod(typeof(GuardProbe), nameof(DisplayOsErrorPrefix)), null);

        Try(harmony, "IsMutexNamedExists", typeof(WindowsInvoke), "IsMutexNamedExists",
            null, new HarmonyMethod(typeof(GuardProbe), nameof(MutexPostfix)));

        Try(harmony, "PreInitialize", typeof(UbiconnectPCManager), "PreInitialize",
            new HarmonyMethod(typeof(GuardProbe), nameof(PreInitializePrefix)),
            new HarmonyMethod(typeof(GuardProbe), nameof(PreInitializePostfix)));

        Try(harmony, "Initialize", typeof(UbiconnectPCManager), "Initialize",
            new HarmonyMethod(typeof(GuardProbe), nameof(InitializePrefix)), null);

        Try(harmony, "Quit()", typeof(Application), "Quit",
            new HarmonyMethod(typeof(GuardProbe), nameof(QuitPrefix)), null);

        Try(harmony, "Quit(int)", typeof(Application), "Quit",
            new HarmonyMethod(typeof(GuardProbe), nameof(QuitIntPrefix)), null,
            new[] { typeof(int) });
    }

    private static void Try(Harmony harmony, string label, Type type, string method,
        HarmonyMethod? prefix, HarmonyMethod? postfix, Type[]? args = null)
    {
        try
        {
            var target = args is null ? AccessTools.Method(type, method) : AccessTools.Method(type, method, args);
            if (target is null)
            {
                Diag.Log("guard probe: " + label + " not found");
                return;
            }
            harmony.Patch(target, prefix, postfix);
            Diag.Log("guard probe: patched " + label);
        }
        catch (Exception ex)
        {
            Diag.Log("guard probe: " + label + " failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool SuppressDialogs =>
        Environment.GetEnvironmentVariable("POPCOOP_SUPPRESS_DIALOGS") == "1" ||
        Environment.GetEnvironmentVariable("POPCOOP_MULTI_INSTANCE") == "1";

    private static bool BlockQuit => Environment.GetEnvironmentVariable("POPCOOP_BLOCK_QUIT") == "1";

    private static bool DisplayOsErrorPrefix(string title, string content)
    {
        Diag.Log("DisplayOSError title='" + title + "' content='" + content + "'");
        return !SuppressDialogs;
    }

    private static void MutexPostfix(string name, ref bool __result)
    {
        Diag.Log("IsMutexNamedExists('" + name + "') -> " + __result);
    }

    private static void PreInitializePrefix()
    {
        Diag.Log("UbiconnectPCManager.PreInitialize enter");
    }

    private static void PreInitializePostfix(ref bool __result)
    {
        Diag.Log("UbiconnectPCManager.PreInitialize exit -> " + __result);
    }

    private static void InitializePrefix()
    {
        Diag.Log("UbiconnectPCManager.Initialize enter");
    }

    private static bool QuitPrefix()
    {
        Diag.Log("Application.Quit() called\n" + Environment.StackTrace);
        return !BlockQuit;
    }

    private static bool QuitIntPrefix(int exitCode)
    {
        Diag.Log("Application.Quit(" + exitCode + ") called\n" + Environment.StackTrace);
        return !BlockQuit;
    }
}
