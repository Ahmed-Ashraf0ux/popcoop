using Alkawa.Gameplay;
using HarmonyLib;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Per-frame heartbeat on Unity's main thread. Custom MonoBehaviours cannot be injected on this
/// build, and <c>Time.get_deltaTime</c> is not managed here, so the pump rides two methods the
/// engine calls every frame from the main thread.
///
/// Deliberately NOT hooked: <c>InputSystem.Update</c>. In the Input System's dynamic update mode
/// that runs on the input thread, and draining the queue there touches Unity objects off the main
/// thread, which crashes the game during scene loads.
/// </summary>
[HarmonyPatch(typeof(LoadSaveManager), "AlkawaUpdate")]
internal static class LoadSaveUpdateHook
{
    [HarmonyPostfix] private static void Postfix() => MainThreadPump.Tick();
}

[HarmonyPatch(typeof(Camera), "get_main")]
internal static class CameraMainHook
{
    [HarmonyPostfix]
    private static void Postfix(Camera __result)
    {
        MainThreadPump.MainCamera = __result;
        MainThreadPump.Tick();
    }
}

[HarmonyPatch(typeof(UnityEngine.SceneManagement.SceneManager), "Internal_SceneLoaded")]
internal static class SceneLoadedHook
{
    [HarmonyPostfix] private static void Postfix() => CoopSession.OnSceneLoaded();
}

