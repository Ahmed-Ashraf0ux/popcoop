using System;
using Alkawa.Engine;
using Alkawa.Gameplay;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Drives the title screen and main menu without real input, so automated clients can run
/// offscreen while a human uses the PC. Clicks and SendInput need the window in the foreground
/// on this machine; these game-side calls do not.
///
/// Static reverse engineering (GameAssembly build 1.4.3+TU16...):
/// - UIScriptPressAnyButton.Update_Internal (entry RVA 0xC39380, body 0x9918BE0) advances when
///   its m_hasInputTriggered byte is set; no InputControl is required.
/// - UIScriptMainMenu.Update_Internal (RVA 0xC31BE0) checks the static
///   LatestSaveLoadRequested flag and calls TriggerLatestSaveLoadingOrNot (RVA 0xC32590), which
///   loads the most recent save. That is the intended "continue latest save" path.
/// UIScript instances are plain managed objects; they are enumerated through the
/// UIScreensBehavior MonoBehaviour (see UiScripts).
/// </summary>
internal static class BackgroundFlow
{
    private static int _ticks;
    private static string _status = "idle";
    private static bool _sawPressAny;
    private static bool _sawMainMenu;
    private static bool _sawSaveSlot;

    public static string Status => _status;

    public static void Arm()
    {
        _ticks = 0;
        _sawPressAny = false;
        _sawMainMenu = false;
        _sawSaveSlot = false;
        _status = "armed: waiting for UI scripts";
        MainThreadPump.PerFrame = Tick;
    }

    public static void Disarm()
    {
        MainThreadPump.PerFrame = null;
        _status = "disarmed";
    }

    private static void Tick()
    {
        _ticks++;
        if (_ticks > 60 * 180)
        {
            _status = "timeout: no gameplay scene after 180 s";
            MainThreadPump.PerFrame = null;
            return;
        }

        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        if (!string.IsNullOrEmpty(scene) && scene.StartsWith("KIN_"))
        {
            _status = "done: in " + scene;
            MainThreadPump.PerFrame = null;
            return;
        }

        if (_ticks % 10 != 0 && _ticks % 30 != 0) return;

        try
        {
            var scripts = UiScripts.Active();

            // 1. Press-any-button screen: its own update advances once this byte is set.
            var pressed = 0;
            foreach (var script in scripts)
            {
                var press = UiScripts.TryCast<UIScriptPressAnyButton>(script);
                if (press == null) continue;
                press.m_hasInputTriggered = true;
                pressed++;
            }
            if (pressed > 0)
            {
                _sawPressAny = true;
                _status = "pressed any-key on " + pressed + " script(s)";
            }

            // 2. Main menu: ask the game to continue the latest save.
            var menu = false;
            var slotScreen = false;
            foreach (var script in scripts)
            {
                if (UiScripts.TryCast<UIScriptMainMenu>(script) != null) menu = true;
                if (UiScripts.TryCast<UIScriptSaveSlot>(script) != null) slotScreen = true;
            }
            if (menu)
            {
                _sawMainMenu = true;
                UIScriptMainMenu.LatestSaveLoadRequested = true;
                _status = "main menu seen, latest-save requested";
            }

            // 3. Save-slot screen fallback: ask the save manager to load slot 1 directly.
            if (slotScreen && _ticks % 30 == 0)
            {
                _sawSaveSlot = true;
                try
                {
                    Alkawa.Core.Singleton<LoadSaveManager>.Instance.OnTriggerMenuLoad(ESaveSlotType.Game1, 0u, null!);
                    _status = "save-slot screen seen, load of Game1 requested";
                }
                catch (Exception ex)
                {
                    _status = "save-slot load not ready: " + ex.GetType().Name;
                }
            }

            if (!_sawPressAny && !_sawMainMenu && !_sawSaveSlot)
            {
                _status = "armed: 0 UI scripts visible (scene=" + scene + ")";
            }
        }
        catch (Exception ex)
        {
            _status = "ui flow failed: " + ex.GetType().Name + ": " + ex.Message;
        }
    }
}
