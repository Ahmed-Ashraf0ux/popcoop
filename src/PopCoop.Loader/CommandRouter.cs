using System;
using System.Collections.Generic;
using System.Text;
using Alkawa.Core;
using Alkawa.Engine;
using Alkawa.Gameplay;
using Alkawa.Gameplay.Controller;
using Alkawa.Gameplay.Player.Components;
using Il2CppInterop.Runtime;
using PopCoop.Core;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Console lines the bridge accepts inside the game. Everything here runs on the game's main
/// thread. M0/M1 commands only read state and drive the game's own load path.
/// </summary>
internal static class CommandRouter
{
    public static (bool Ok, string Output) Run(string command)
    {
        var parts = command.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        switch (parts.Length == 0 ? "" : parts[0])
        {
            case "echo":
                return (true, parts.Length > 1 ? parts[1] : "");
            case "findplayer":
                return (true, DescribePlayers());
            case "scene":
                return (true, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
            case "ticks":
                return (true, MainThreadPump.Ticks.ToString());
            case "slots":
                return (true, DescribeSlots());
            case "newgame":
                return StartNewGame();
            case "quicknewgame":
                return QuickNewGame();
            case "saveui":
                return SaveUiInfo();
            case "focus":
                var focus = Keyboard.Focus();
                return (focus.Focused, focus.Detail);
            case "ui":
                return (true, ListUiScripts());
            case "cloneplayer":
                return ClonePlayer();
            case "comps2":
                return DescribeCloneComponents();
            case "move2":
                return MoveClone(parts.Length > 1 ? parts[1] : "2");
            case "recolor":
                return RecolorClone(parts.Length > 1 ? parts[1] : "cyan");
            case "matprops":
                return ListMaterialProperties();
            case "auto":
                CoopSession.Auto = parts.Length > 1 && parts[1].Trim() == "on";
                if (CoopSession.Auto) CoopSession.OnSceneLoaded();
                return (true, "auto player 2: " + (CoopSession.Auto ? "on" : "off"));
            case "reloadscene":
                return ReloadScene();
            case "fingerprint":
                return (true, Plugin.Fingerprint);
            case "multiinstance":
                return (MultiInstance.Applied, MultiInstance.Status);
            case "winbg":
            {
                var moved = Keyboard.MoveOffscreen();
                return (moved.Ok, moved.Detail);
            }
            case "givefocus":
            {
                if (parts.Length < 2 || !long.TryParse(parts[1].Trim(), out var hwnd)) return (false, "usage: givefocus <hwnd>");
                var fg = Keyboard.GiveFocus(hwnd);
                return (fg.Ok, fg.Detail);
            }
            case "foreground":
                return (true, "game_is_foreground=" + Keyboard.IsForeground());
            case "enterbg":
                BackgroundFlow.Arm();
                return (true, BackgroundFlow.Status);
            case "enterbgstatus":
                return (true, BackgroundFlow.Status);
            case "pressany":
                return PressAnyButtonBackground();
            case "probe":
                return ProbeUiDiscovery();
            case "animstate":
                return (true, NetSession.AnimStatus());
            case "autoload":
                return AutoLoad();
            case "net":
                return Net(parts.Length > 1 ? parts[1] : "status");
            case "tintstate":
                return TintState();
            case "hascomp":
                return DescribeCloneRig();
            case "testwalk":
                return TestWalk(parts.Length > 1 ? parts[1] : "1 3");
            case "ie":
                return Interact(parts.Length > 1 ? parts[1] : "scan");
            case "level":
                return Level(parts.Length > 1 ? parts[1] : "list");
            case "flow":
                return (true, "flow=" + Alkawa.Engine.GameFlow.ActiveGameFlowState +
                              " hasActive=" + Alkawa.Engine.GameFlow.HasActiveState);
            case "camera":
            {
                // Each game instance owns its own camera; the clone is only a remote body.
                var cam = UnityEngine.Camera.main;
                if (cam == null) return (false, "camera: none");
                var t = cam.transform;
                return (true, $"camera={cam.name} pos=({t.position.x:F1},{t.position.y:F1},{t.position.z:F1}) " +
                              $"fov={cam.fieldOfView:F1} active={cam.isActiveAndEnabled}");
            }
            case "conv":
                return Conversation(parts.Length > 1 ? parts[1] : "status");
            case "uiclose":
                return UiClose();
            case "fadeclear":
                return FadeClear();
            case "story":
                return StorySync.Command(parts.Length > 1 ? parts[1] : "read");
            case "pose":
                return Pose(parts.Length > 1 ? parts[1] : "all");
            case "clonedebug":
                return CloneDebug(parts.Length > 1 ? parts[1] : "abilities");
            case "walk2":
                return WalkClone(parts.Length > 1 ? parts[1] : "3 2");
            case "walk":
                return WalkLocal(parts.Length > 1 ? parts[1] : "3 2");
            case "setprop":
                return SetMaterialProperty(parts.Length > 1 ? parts[1] : "");
            case "setfloat":
                return SetMaterialFloat(parts.Length > 1 ? parts[1] : "");
            case "hasslot":
                {
                    var slots = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIScriptSaveSlot>());
                    return (slots.Length > 0, "save-slot screen: " + slots.Length);
                }
            case "uihas":
                return UiHas(parts.Length > 1 ? parts[1] : "SaveSlot");
            case "click":
            {
                var xy = (parts.Length > 1 ? parts[1] : "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (xy.Length < 2) return (false, "usage: click <x> <y>");
                Keyboard.Focus();
                return (Keyboard.Click(int.Parse(xy[0]), int.Parse(xy[1])), "clicked " + xy[0] + "," + xy[1]);
            }
            case "anykey":
                return PressAnyButton();
            case "key":
                return TapKey(parts.Length > 1 ? parts[1] : "13");
            case "shot":
                return Shoot(parts.Length > 1 ? parts[1] : "shot.png");
            case "load":
                return LoadSlot(parts.Length > 1 ? parts[1] : "1");
            case "save":
                return Save(parts.Length > 1 ? parts[1] : "export");
            default:
                return (false, "unknown command");
        }
    }

    private static string ListUiScripts()
    {
        return UiScripts.Describe();
    }

    private static (bool, string) PressAnyButton()
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIScriptPressAnyButton>());
        if (found.Length == 0) return (false, "no UIScriptPressAnyButton in this scene");
        foreach (var obj in found)
        {
            var script = obj.Cast<UIScriptPressAnyButton>();
            var control = UnityEngine.InputSystem.Keyboard.current != null
                ? (UnityEngine.InputSystem.InputControl)UnityEngine.InputSystem.Keyboard.current.enterKey
                : null;
            if (control != null) script.OnInputPressed(control);
            script.m_hasInputTriggered = true;
        }
        return (true, "pressed on " + found.Length + " press-any-button script(s)");
    }

    private static (bool, string) ProbeUiDiscovery()
    {
        var sb = new StringBuilder("scene=").Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        void Probe(string label, Func<string> probe)
        {
            sb.Append('\n').Append(label).Append(": ");
            try { sb.Append(probe()); }
            catch (Exception ex)
            {
                sb.Append("THREW ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
                var trace = (ex.StackTrace ?? "").Split('\n');
                foreach (var line in trace) { if (sb.Length > 1600) break; sb.Append("\n    ").Append(line.Trim()); }
            }
        }

        Probe("il2cpptype", () => Il2CppType.Of<UIScriptPressAnyButton>().ToString());
        Probe("find-holders", () => UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIScreensBehavior>()).Length.ToString());
        Probe("ui-scripts", UiScripts.Describe);
        Probe("findplayer", () => UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>()).Length.ToString());
        return (true, sb.ToString());
    }

    private static (bool, string) PressAnyButtonBackground()
    {
        var scripts = UiScripts.Active();
        var count = 0;
        foreach (var script in scripts)
        {
            var press = UiScripts.TryCast<UIScriptPressAnyButton>(script);
            if (press == null) continue;
            press.m_hasInputTriggered = true;
            count++;
        }
        return (count > 0, "press-any-button flag set on " + count + " script(s)");
    }

    private static (bool, string) TapKey(string raw)
    {
        if (!int.TryParse(raw, out var vk)) return (false, "vk must be a number, e.g. 13 for Enter");
        Keyboard.Tap(vk);
        return (true, "tapped vk " + vk);
    }

    private static (bool, string) Shoot(string name)
    {
        var path = System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, name);
        UnityEngine.ScreenCapture.CaptureScreenshot(path);
        return (true, path);
    }

    private static readonly ESaveSlotType[] GameSlots =
    {
        ESaveSlotType.Game1, ESaveSlotType.Game2, ESaveSlotType.Game3
    };

    private static string DescribeSlots()
    {
        var manager = Singleton<LoadSaveManager>.Instance;
        var sb = new StringBuilder();
        foreach (var slot in GameSlots)
        {
            try
            {
                var info = manager.BuildSaveGameDisplayInformation(slot);
                sb.Append(slot).Append(": title='").Append(info?.Title ?? "<null>")
                  .Append("' sub='").Append(info?.SubTitle ?? "<null>")
                  .Append("' detail='").Append(info?.Detail ?? "<null>").Append("'\n");
            }
            catch (Exception ex)
            {
                sb.Append(slot).Append(": ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append('\n');
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static (bool, string) StartNewGame()
    {
        var manager = Singleton<LoadSaveManager>.Instance;
        manager.OnStartGameAfterQuickNewGame(ESaveSlotType.Game1, 0u);
        return (true, "requested new game in Game1");
    }

    private static (bool, string) QuickNewGame()
    {
        foreach (var script in UiScripts.Active())
        {
            var slot = UiScripts.TryCast<UIScriptSaveSlot>(script);
            if (slot == null) continue;
            slot.QuickNewGame();
            return (true, "QuickNewGame called on the active save-slot script");
        }
        return (false, "no active UIScriptSaveSlot");
    }

    private static (bool, string) SaveUiInfo()
    {
        foreach (var script in UiScripts.Active())
        {
            var slot = UiScripts.TryCast<UIScriptSaveSlot>(script);
            if (slot == null) continue;
            var sb = new StringBuilder("saveui popup=").Append(slot.m_CurrentSavePopupConfirmationType);
            try { sb.Append(" nb=").Append(slot.GetNbSlots()); } catch (Exception ex) { sb.Append(" nb<").Append(ex.GetType().Name).Append('>'); }
            return (true, sb.ToString());
        }
        return (false, "no active UIScriptSaveSlot");
    }

    private static (bool, string) LoadSlot(string raw)
    {
        if (!int.TryParse(raw, out var index) || index < 1 || index > 3) return (false, "slot must be 1..3");
        var slot = GameSlots[index - 1];
        var manager = Singleton<LoadSaveManager>.Instance;
        manager.OnTriggerMenuLoad(slot, 0u, null!);
        return (true, "requested load of " + slot);
    }

    private static string DescribePlayers()
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
        var sb = new StringBuilder();
        sb.Append("count=").Append(found.Length).Append(" scene=")
          .Append(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        foreach (var obj in found)
        {
            var component = obj.Cast<PlayerComponent>();
            var go = component.Cast<UnityEngine.MonoBehaviour>().gameObject;
            // AlkawaBehaviour forbids .transform; the GameObject's transform is allowed.
            var p = go.transform.position;
            sb.Append("\n")
              .Append(go.name)
              .Append(" type=").Append(component.GetType().FullName)
              .Append(" active=").Append(go.activeInHierarchy)
              .Append(" pos=").Append(p.x.ToString("F2")).Append(',').Append(p.y.ToString("F2")).Append(',').Append(p.z.ToString("F2"));
        }
        return sb.ToString();
    }

    /// <summary>Read-only pose probe for animcheck: root yaw and the named skeleton bones of the
    /// local player and/or the clone. <c>pose bones</c> lists every child transform name.</summary>
    private static (bool, string) Pose(string which)
    {
        var sb = new StringBuilder("pose");
        var namesOnly = which == "bones";
        if (!namesOnly && which != "all" && which != "local" && which != "clone")
            return (false, "usage: pose [all|local|clone|bones]");

        if (namesOnly)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var player = FindLocalPlayer();
            if (player != null)
            {
                foreach (var t in player.GetComponentsInChildren(Il2CppType.Of<UnityEngine.Transform>()))
                {
                    var tr = t.Cast<UnityEngine.Transform>();
                    if (tr != null && seen.Add(tr.name)) sb.Append('\n').Append(tr.name);
                }
            }
            return (true, sb.ToString());
        }

        foreach (var obj in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>()))
        {
            var component = obj.Cast<PlayerComponent>();
            var go = ((UnityEngine.MonoBehaviour)component).gameObject;
            if (go == null) continue;
            var label = go.name.StartsWith("PopCoop Player", StringComparison.Ordinal) ? "clone" : "local";
            if (which != "all" && which != label) continue;
            AppendPose(sb, label, go);
        }
        return (true, sb.ToString());
    }

    private static PlayerComponent? FindLocalPlayer()
    {
        foreach (var obj in UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>()))
        {
            var component = obj.Cast<PlayerComponent>();
            var go = ((UnityEngine.MonoBehaviour)component).gameObject;
            if (go != null && !go.name.StartsWith("PopCoop Player", StringComparison.Ordinal))
                return component;
        }
        return null;
    }

    private static void AppendPose(StringBuilder sb, string label, UnityEngine.GameObject go)
    {
        var root = go.transform;
        sb.Append('\n').Append(label).Append(" yaw=")
          .Append(root.eulerAngles.y.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
          .Append(" pos=").Append(root.position.x.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
          .Append(',').Append(root.position.y.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
          .Append(',').Append(root.position.z.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        foreach (var t in go.GetComponentsInChildren(Il2CppType.Of<UnityEngine.Transform>()))
        {
            var tr = t.Cast<UnityEngine.Transform>();
            if (tr == null || !IsPoseBone(tr.name)) continue;
            var p = tr.position;
            sb.Append('\n').Append(label).Append(".bone.").Append(tr.name).Append('=')
              .Append(p.x.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(p.y.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(p.z.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static bool IsPoseBone(string name)
    {
        var lower = name.ToLowerInvariant();
        var suffix = lower.Substring(lower.LastIndexOf(':') + 1);
        switch (suffix)
        {
            case "hips":
            case "spine":
            case "spine1":
            case "spine2":
            case "neck":
            case "head":
            case "leftshoulder":
            case "leftarm":
            case "leftforearm":
            case "lefthand":
            case "rightshoulder":
            case "rightarm":
            case "rightforearm":
            case "righthand":
            case "leftupleg":
            case "leftleg":
            case "leftfoot":
            case "lefttoebase":
            case "rightupleg":
            case "rightleg":
            case "rightfoot":
            case "righttoebase":
                return true;
            default:
                return false;
        }
    }

    internal static UnityEngine.GameObject? FindClone()
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
        foreach (var obj in found)
        {
            var go = obj.Cast<PlayerComponent>().Cast<UnityEngine.MonoBehaviour>().gameObject;
            if (go.name.StartsWith("PopCoop Player")) return go;
        }
        return null;
    }

    private static (bool, string) DescribeCloneComponents()
    {
        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var sb = new StringBuilder("components on " + clone.name + ":");
        var components = clone.GetComponents(Il2CppType.Of<UnityEngine.Component>());
        foreach (var c in components)
        {
            if (c == null) continue;
            sb.Append("\n  ").Append(c.GetType().FullName);
        }
        return (true, sb.ToString());
    }

    private static (bool, string) SetMaterialFloat(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (bits.Length < 2) return (false, "usage: setfloat <name> <value>");
        var name = bits[0];
        var value = float.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture);

        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var writes = 0;
        foreach (var r in clone.GetComponentsInChildren(Il2CppType.Of<SkinnedMeshRenderer>()))
        {
            var smr = r.Cast<SkinnedMeshRenderer>();
            if (smr == null) continue;
            foreach (var m in smr.materials)
            {
                if (m == null || !m.HasProperty(name)) continue;
                m.SetFloat(name, value);
                writes++;
            }
        }
        return (writes > 0, $"set {name}={value} on {writes} material(s)");
    }

    private static (bool, string) SetMaterialProperty(string args)
    {
        // setprop <name> <r> <g> <b>
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (bits.Length < 4) return (false, "usage: setprop <name> <r> <g> <b>");
        var name = bits[0];
        var colour = new Color(
            float.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(bits[2], System.Globalization.CultureInfo.InvariantCulture),
            float.Parse(bits[3], System.Globalization.CultureInfo.InvariantCulture));

        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var writes = 0;
        foreach (var r in clone.GetComponentsInChildren(Il2CppType.Of<SkinnedMeshRenderer>()))
        {
            var smr = r.Cast<SkinnedMeshRenderer>();
            if (smr == null) continue;
            foreach (var m in smr.materials)
            {
                if (m == null || !m.HasProperty(name)) continue;
                m.SetColor(name, colour);
                writes++;
            }
        }
        return (writes > 0, $"set {name} on {writes} material(s)");
    }

    private static (bool, string) AiScan()
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        var sb = new StringBuilder("ai=" + found.Length);
        foreach (var o in found)
        {
            var ai = o.Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null) continue;
            var p = go.transform.position;
            sb.Append("\n  ").Append(go.name)
              .Append(" active=").Append(go.activeInHierarchy)
              .Append(" pos=").Append(p.x.ToString("F1")).Append(',').Append(p.y.ToString("F1"));
        }
        return (true, sb.ToString());
    }

    private static (bool, string) AiList()
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        var sb = new StringBuilder("ai=" + found.Length);
        foreach (var o in found)
        {
            var ai = o.Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null) continue;
            var p = go.transform.position;
            var key = EntityKey.StaticFor(scene, Interactables.ScenePath(go) + "#" + go.GetInstanceID());
            var hp = -1f;
            try { var info = ai.AIHealthStateInfo; if (info != null) hp = info.m_hpRatio; } catch (Exception) { }
            sb.Append("\n  key=0x").Append(key.ToString("X16"))
              .Append(" name=").Append(go.name)
              .Append(" active=").Append(go.activeInHierarchy)
              .Append(" hp=").Append(hp.ToString("F2"))
              .Append(" pos=").Append(p.x.ToString("F1")).Append(',').Append(p.y.ToString("F1")).Append(',').Append(p.z.ToString("F1"));
        }
        return (true, sb.ToString());
    }

    private static (bool, string) AiSetHp(string keyText, string hpText)
    {
        if (!ulong.TryParse(keyText.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var key))
            return (false, "usage: aisethp <0xkey> <hp>");
        if (!int.TryParse(hpText, out var hp)) return (false, "usage: aisethp <0xkey> <hp>");
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        foreach (var o in found)
        {
            var ai = o.Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null) continue;
            if (EntityKey.StaticFor(scene, Interactables.ScenePath(go) + "#" + go.GetInstanceID()) != key) continue;
            try
            {
                var info = ai.AIHealthStateInfo;
                if (info == null) return (false, "no AIHealthStateInfo");
                var before = info.m_hpRatio;
                info.m_CurrentHP = hp;
                return (true, $"hp {before:F2} -> {info.m_hpRatio:F2} (max={info.m_MaxHP}) key=0x{key:X16}");
            }
            catch (Exception ex)
            {
                return (false, "set hp failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        return (false, "no AI with key 0x" + key.ToString("X16"));
    }

    /// <summary>
    /// Calls the game's own death routine on one AI (protected method, so through the IL2CPP
    /// runtime-invoke entry point). Used to probe host-authoritative death application without a
    /// Harmony detour on the health pipeline.
    /// </summary>
    private static (bool, string) AiKill(string keyText, string methodName)
    {
        if (!ulong.TryParse(keyText.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var key))
            return (false, "usage: net aikill <0xkey> [ClassicDeath|OnDeath]");
        var name = string.IsNullOrEmpty(methodName) ? "ClassicDeath" : methodName;
        var argCount = name == "OnDeath" ? 1 : 0;
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        foreach (var o in found)
        {
            var ai = o.Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null) continue;
            if (EntityKey.StaticFor(scene, Interactables.ScenePath(go) + "#" + go.GetInstanceID()) != key) continue;
            var health = ai.AIHealthSC;
            if (health == null) return (false, "no AIHealthSC");
            var method = IL2CPP.il2cpp_class_get_method_from_name(
                Il2CppClassPointerStore<Alkawa.Gameplay.HealthSubComponent>.NativeClassPtr, name, argCount);
            if (method == IntPtr.Zero) return (false, "method not found: " + name);
            var exc = IntPtr.Zero;
            unsafe
            {
                if (argCount == 1)
                {
                    var argv = stackalloc IntPtr[1];
                    argv[0] = IntPtr.Zero;
                    IL2CPP.il2cpp_runtime_invoke(method, health.Pointer, (void**)argv, ref exc);
                }
                else
                {
                    IL2CPP.il2cpp_runtime_invoke(method, health.Pointer, null, ref exc);
                }
            }
            return (true, $"{name} invoked key=0x{key:X16} exc=0x{exc.ToInt64():X}");
        }
        return (false, "no AI with key 0x" + key.ToString("X16"));
    }

    private static (bool, string) AiHide(string keyText)
    {
        if (!ulong.TryParse(keyText.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out var key))
            return (false, "usage: net aihide <0xkey>");
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        foreach (var o in found)
        {
            var ai = o.Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null) continue;
            if (EntityKey.StaticFor(scene, Interactables.ScenePath(go) + "#" + go.GetInstanceID()) != key) continue;
            try
            {
                var info = ai.AIHealthStateInfo;
                if (info != null) info.m_CurrentHP = 0;
                go.SetActive(false);
                return (true, "hp=0 and hidden key=0x" + key.ToString("X16"));
            }
            catch (Exception ex)
            {
                return (false, "hide failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        return (false, "no AI with key 0x" + key.ToString("X16"));
    }

    private static (bool, string) PlayLocalAnim(string name)
    {
        if (!Enum.TryParse<Alkawa.GameSystems.EPlayerAnims>(name, true, out var anim))
            return (false, "unknown anim: " + name);
        var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
        foreach (var p in players)
        {
            var local = p.Cast<PlayerComponent>();
            var go = ((UnityEngine.MonoBehaviour)local).gameObject;
            if (go == null || go.name.StartsWith("PopCoop Player")) continue;
            var animation = local.PlayerAnimation;
            if (animation == null) return (false, "local player has no PlayerAnimation");
            animation.Play(anim, null, 0f, -1f);
            return (true, "played " + anim + " on " + go.name);
        }
        return (false, "no local player");
    }

    private static (bool, string) SendPlayerVisibility(bool alive)
    {
        var sent = NetSession.SendInteraction(0, (byte)(alive ? 19 : 18), 0);
        return (sent, "sent player " + (alive ? "alive" : "dead"));
    }

    private static (bool, string) UiHas(string needle)
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIScript>());
        var names = new StringBuilder();
        foreach (var o in found)
        {
            if (o == null) continue;
            var t = o.GetType().FullName;
            names.Append(t).Append(';');
            if (t != null && t.Contains(needle, StringComparison.OrdinalIgnoreCase)) return (true, t);
        }
        return (false, "not found. active: " + names);
    }

    private static int _autoloadTicks = -1;

    /// <summary>
    /// Loads save slot 1 without clicking the UI. Retries from the frame tick because the save
    /// manager only accepts a load once the menu is actually up.
    /// </summary>
    private static (bool, string) AutoLoad()
    {
        _autoloadTicks = 0;
        MainThreadPump.PerFrame = () =>
        {
            if (_autoloadTicks < 0) return;
            _autoloadTicks++;

            if (_autoloadTicks > 1800) { _autoloadTicks = -1; MainThreadPump.PerFrame = null; return; }
            if (_autoloadTicks % 60 != 0) return;

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (!string.IsNullOrEmpty(scene) && scene.StartsWith("KIN_"))
            {
                _autoloadTicks = -1;
                MainThreadPump.PerFrame = null;
                return;
            }

            try
            {
                var manager = Alkawa.Core.Singleton<LoadSaveManager>.Instance;
                manager.OnTriggerMenuLoad(ESaveSlotType.Game1, 0u, null!);
            }
            catch (Exception)
            {
                // Menu is not ready yet; the next tick tries again.
            }
        };

        return (true, "autoload armed for slot Game1");
    }

    private static (bool, string) Net(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0] : "status";

        switch (verb)
        {
            case "animsync":
            {
                NetSession.AnimSync = bits.Length > 1 && bits[1] == "on";
                return (true, "animsync: " + (NetSession.AnimSync ? "on" : "off"));
            }
            case "facingsync":
            {
                NetSession.FacingSync = bits.Length > 1 && bits[1] == "on";
                CloneDrive.MirrorFacing = NetSession.FacingSync;
                return (true, "facingsync: " + (NetSession.FacingSync ? "on" : "off"));
            }
            case "statereplay":
            {
                var sent = Interactables.SendWorldState();
                return (true, "world state replay sent " + sent + " entries");
            }
            case "intstate":
                return (true, Interactables.AppliedSummary);
            case "intsync":
            {
                NetSession.InteractionSync = bits.Length > 1 && bits[1] == "on";
                return (true, "intsync: " + (NetSession.InteractionSync ? "on" : "off"));
            }
            case "forceability":
            {
                CloneDrive.ForceAbility = bits.Length > 1 && bits[1] == "on";
                return (true, "forceability: " + (CloneDrive.ForceAbility ? "on" : "off"));
            }
            case "animstate":
                return (true, NetSession.AnimStatus());
            case "actors":
            {
                var sub = bits.Length > 1 ? bits[1] : "status";
                if (sub == "on") { NetSession.StreamActors = true; return (true, "actor streaming: on"); }
                if (sub == "off") { NetSession.StreamActors = false; return (true, "actor streaming: off"); }
                return (true, NetSession.ActorStatus());
            }
            case "fakeactors":
                NetSession.FakeActors = bits.Length > 1 && bits[1] == "on";
                NetSession.StreamActors = NetSession.FakeActors || NetSession.StreamActors;
                return (true, "fake actor streaming: " + (NetSession.FakeActors ? "on" : "off"));
            case "proxies":
            {
                var sub = bits.Length > 1 ? bits[1] : "status";
                if (sub == "on") { RemoteEnemies.Enabled = true; return (true, "proxies: on"); }
                if (sub == "off") { RemoteEnemies.Enabled = false; return (true, "proxies: off"); }
                if (sub != "status") return (false, "usage: net proxies on|off|status");
                return (true, RemoteEnemies.Describe());
            }
            case "enemies":
                NetSession.StreamEnemies = bits.Length > 1 && bits[1] == "on";
                return (true, "enemy streaming: " + (NetSession.StreamEnemies ? "on" : "off"));
            case "combat":
            {
                var sub = bits.Length > 1 ? bits[1] : "status";
                if (sub == "on") { NetSession.HitEventsEnabled = true; return (true, "hit events: on (live damage unverified)"); }
                if (sub == "off") { NetSession.HitEventsEnabled = false; return (true, "hit events: off"); }
                if (sub == "log") return (true, NetSession.CombatLog());
                if (sub != "status") return (false, "usage: net combat on|off|status|log");
                return (true, NetSession.CombatStatus());
            }
            case "fakeenemies":
                NetSession.FakeEnemies = bits.Length > 1 && (bits[1] == "on");
                NetSession.StreamEnemies = NetSession.FakeEnemies;
                return (true, "fake enemies: " + (NetSession.FakeEnemies ? "on" : "off"));
            case "aiscan":
                return AiScan();
            case "ailist":
                return AiList();
            case "aisethp":
                return AiSetHp(bits.Length > 1 ? bits[1] : "", bits.Length > 2 ? bits[2] : "0");
            case "aikill":
                return AiKill(bits.Length > 1 ? bits[1] : "", bits.Length > 2 ? bits[2] : "ClassicDeath");
            case "aihide":
                return AiHide(bits.Length > 1 ? bits[1] : "");
            case "playanim":
                return PlayLocalAnim(bits.Length > 1 ? bits[1] : "AttackCombo01");
            case "playerdie":
                return SendPlayerVisibility(false);
            case "playerrevive":
                return SendPlayerVisibility(true);
            case "host":
            {
                var port = bits.Length > 1 ? int.Parse(bits[1]) : 27015;
                return (NetSession.Host(port), NetSession.Status);
            }
            case "join":
            {
                if (bits.Length < 3) return (false, "usage: net join <ip> <port>");
                return (NetSession.Join(bits[1], int.Parse(bits[2])), NetSession.Status);
            }
            case "stop":
                NetSession.Stop();
                return (true, "net stopped");
            case "interact":
            {
                if (bits.Length < 4) return (false, "usage: net interact <key> <action> <value>");
                var sent = NetSession.SendInteraction(ulong.Parse(bits[1]), byte.Parse(bits[2]), int.Parse(bits[3]));
                return (sent, sent ? "interaction sent" : "not connected");
            }
            default:
                return (true, NetSession.Status + " | " + NetSession.CombatStatus());
        }
    }

    /// <summary>Save authority and staged-import commands. Strictly read-only on the live slot:
    /// the Load()-time import is the only path that replaces <c>data001Slot.bin</c>.</summary>
    private static (bool, string) Save(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0] : "export";
        switch (verb)
        {
            case "export":
            {
                var result = Plugin.CreateSaveImporter().Export();
                return (result.Status == SaveImportStatus.Exported, result.Detail);
            }
            case "status":
                return (true, SaveAuthoritySync.DescribeStatus() + " | " + SaveTransferService.Status());
            case "backup":
                return SaveAuthoritySync.CreateBackup();
            case "inspect":
            {
                var result = Plugin.CreateSaveImporter().Inspect();
                return (
                    result.Status == SaveImportStatus.Ready || result.Status == SaveImportStatus.NoStaging,
                    result.Status + ": " + result.Detail);
            }
            case "serve":
            {
                var port = bits.Length > 1 && int.TryParse(bits[1], out var parsed) ? parsed : 27016;
                return SaveTransferService.Start(port);
            }
            case "servestop":
                SaveTransferService.Stop();
                return (true, SaveTransferService.Status());
            case "pull":
            {
                if (bits.Length < 2) return (false, "usage: save pull <host> [port]");
                var port = bits.Length > 2 && int.TryParse(bits[2], out var parsed) ? parsed : 27016;
                return SaveTransferService.Pull(bits[1], port, Plugin.CreateSaveImporter());
            }
            default:
                return (false, "usage: save export|status|backup|inspect|serve [port]|servestop|pull <host> [port]");
        }
    }

    private static (bool, string) TintState()
    {
        var clone = FindClone();
        if (clone == null) return (false, "no clone");

        foreach (var r in clone.GetComponentsInChildren(Il2CppType.Of<SkinnedMeshRenderer>()))
        {
            var smr = r.Cast<SkinnedMeshRenderer>();
            if (smr == null) continue;
            foreach (var m in smr.materials)
            {
                if (m == null || !m.HasProperty("_BaseColorPremult")) continue;
                var c = m.GetColor("_BaseColorPremult");
                return (true, $"{m.name}: _BaseColorPremult=({c.r:F2},{c.g:F2},{c.b:F2}) emission={m.GetFloat("_EmissionEnabled"):F0}");
            }
        }
        return (false, "no tintable material found");
    }

    private static (bool, string) ReloadScene()
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (string.IsNullOrEmpty(scene.name)) return (false, "no active scene");
        UnityEngine.SceneManagement.SceneManager.LoadScene(scene.name, UnityEngine.SceneManagement.LoadSceneMode.Single);
        return (true, "reloading " + scene.name);
    }

    /// <summary>Injects a synthetic stick value into the local player through the same P1 path
    /// used for the clone, so tests get a real walk cycle (the `walk` command only writes velocity
    /// and the game's animation is input-driven, so `walk` alone does not animate).</summary>
    private static (bool, string) Level(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0] : "list";
        switch (verb)
        {
            case "list":
                return (true, LevelTravel.Describe(bits.Length > 1 ? string.Join(" ", bits, 1, bits.Length - 1) : ""));
            case "goto":
                if (bits.Length < 2) return (false, "usage: level goto <name substring>");
                return LevelTravel.Go(string.Join(" ", bits, 1, bits.Length - 1));
            default:
                return (false, "usage: level list [filter] | level goto <name substring>");
        }
    }

    private static (bool, string) CloneDebug(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0] : "abilities";
        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer or auto on first");
        var component = clone.GetComponent(Il2CppType.Of<PlayerComponent>());
        if (component == null) return (false, "clone has no PlayerComponent");
        var pc = component.Cast<PlayerComponent>();
        try
        {
            CloneDrive.CacheClone(clone, pc);
            try
            {
                var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
                foreach (var p in players)
                {
                    var local = p.Cast<PlayerComponent>();
                    var go = ((UnityEngine.MonoBehaviour)local).gameObject;
                    if (go.name.StartsWith("PopCoop Player")) continue;
                    CloneDrive.CacheLocal(local);
                    break;
                }
            }
            catch (Exception) { }
            switch (verb)
            {
                case "abilities":
                {
                    var abilities = pc.PlayerAbilities;
                    if (abilities == null) return (false, "no PlayerAbilities");
                    var sb = new StringBuilder("ability map:");
                    foreach (var action in new[] { 0, 1, 2, 51 })
                    {
                        try
                        {
                            var ability = abilities.GetAbilityFromAction((EPlayerAction)action);
                            sb.Append(' ').Append((EPlayerAction)action).Append("->").Append(CloneDrive.RuntimeClassName(ability));
                        }
                        catch (Exception ex) { sb.Append(' ').Append(action).Append("->").Append(ex.GetType().Name); }
                    }
                    sb.Append(" || ").Append(NetSession.AnimStatus());
                    return (true, sb.ToString());
                }
                case "force":
                {
                    if (bits.Length < 2 || !int.TryParse(bits[1], out var action)) return (false, "usage: clonedebug force <EPlayerAction>");
                    var abilities = pc.PlayerAbilities;
                    abilities.ForceSetAbility((EPlayerAction)action);
                    return (true, "ForceSetAbility(" + (EPlayerAction)action + ") || " + NetSession.AnimStatus());
                }
                case "setidle":
                {
                    var loco = pc.PlayerLocomotion;
                    var result = loco.SetIdle(InterruptType.All);
                    return (true, "SetIdle(All) -> " + result + " || " + NetSession.AnimStatus());
                }
                case "play":
                {
                    if (bits.Length < 2 || !int.TryParse(bits[1], out var anim)) return (false, "usage: clonedebug play <EPlayerAnims>");
                    var animation = pc.PlayerAnimation;
                    animation.Play((Alkawa.GameSystems.EPlayerAnims)anim, null, 0f, -1f);
                    return (true, "Play(" + (Alkawa.GameSystems.EPlayerAnims)anim + ") || " + NetSession.AnimStatus());
                }
                case "mirror":
                {
                    if (bits.Length < 2) return (false, "usage: clonedebug mirror <0|1>");
                    var flag = bits[1] == "1";
                    var loco = pc.PlayerLocomotion;
                    var mirror = loco.StateInfo.m_MirrorSystem;
                    if (mirror == null) return (false, "no MirrorAnimationV2 on clone LocomotionStateInfo");
                    mirror.Mirror = flag;
                    return (true, "set_Mirror(" + flag + ")");
                }
                default:
                    return (false, "usage: clonedebug abilities|force <action>|setidle|play <anim>|mirror <0|1>");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static (bool, string) Interact(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0] : "scan";
        switch (verb)
        {
            case "scan":
                return (true, Interactables.Describe());
            case "trigger":
            {
                if (bits.Length < 2 || !int.TryParse(bits[1], out var index)) return (false, "usage: ie trigger <index> [logic]");
                var logic = bits.Length > 2 && int.TryParse(bits[2], out var li) ? li : 0;
                return Interactables.TriggerAt(index, logic);
            }
            case "triggerlogic":
            {
                if (bits.Length < 2) return (false, "usage: ie triggerlogic <key>");
                var key = ulong.Parse(bits[1].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber);
                return Interactables.TriggerLogicByKey(key);
            }
            case "triggerclone":
            {
                if (bits.Length < 2) return (false, "usage: ie triggerclone <key>");
                var key = ulong.Parse(bits[1].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber);
                return Interactables.TriggerCloneByKey(key);
            }
            case "settle":
            {
                var secs = bits.Length > 1 && double.TryParse(bits[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0.0;
                return Interactables.SettleWindow(secs);
            }
            case "complete":
            {
                if (bits.Length < 2) return (false, "usage: ie complete <key>");
                var key = ulong.Parse(bits[1].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber);
                return Interactables.CompleteByKey(key);
            }
            case "triggerkey":
            {
                if (bits.Length < 2) return (false, "usage: ie triggerkey <key>");
                var key = ulong.Parse(bits[1].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber);
                return Interactables.TriggerByKey(key);
            }
            case "gpe":
                return (true, Interactables.DescribeGpe());
            case "applied":
                return (true, Interactables.AppliedSummary);
            case "gpeapply":
            {
                if (bits.Length < 2) return (false, "usage: ie gpeapply <key> [0|1]");
                var key = ulong.Parse(bits[1].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber);
                var active = bits.Length > 2 && bits[2] == "1";
                return Interactables.ApplyGpe(key, active);
            }
            case "applykey":
            {
                if (bits.Length < 2) return (false, "usage: ie applykey <key> [action] [value]");
                var key = ulong.Parse(bits[1], System.Globalization.NumberStyles.HexNumber);
                var action = (byte)(bits.Length > 2 && byte.TryParse(bits[2], out var a) ? a : 1);
                var value = bits.Length > 3 && int.TryParse(bits[3], out var v) ? v : 0;
                var ok = Interactables.ApplyRemote(new PopCoop.Net.InteractionState(key, action, value));
                return (ok, "applykey 0x" + key.ToString("X16") + " action=" + action + " value=" + value + " -> " + ok);
            }
            default:
                return (false, "usage: ie scan|trigger <index> [logic]|applykey <key> [action] [value]|gpe|gpeapply <key> [0|1]|applied");
        }
    }

    private static (bool, string) TestWalk(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var x = bits.Length > 0
            ? float.Parse(bits[0], System.Globalization.CultureInfo.InvariantCulture)
            : 1f;
        var seconds = bits.Length > 1
            ? float.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture)
            : 3f;
        x = Mathf.Clamp(x, -1f, 1f);
        Diag.Log($"testwalk start x={x} seconds={seconds}");
        NetSession.TestMoveX = x;
        CloneDrive.LocalActive = true;
        CloneDrive.LocalX = x;
        var until = DateTime.UtcNow.AddSeconds(seconds);
        MainThreadPump.PerFrame = () =>
        {
            if (DateTime.UtcNow < until) return;
            Diag.Log("testwalk end");
            NetSession.TestMoveX = 0f;
            CloneDrive.LocalActive = false;
            CloneDrive.LocalX = 0f;
            MainThreadPump.PerFrame = null;
        };
        return (true, $"injecting stick x={x} for {seconds}s into the local player");
    }

    private static (bool, string) Conversation(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = bits.Length > 0 ? bits[0].ToLowerInvariant() : "status";
        try
        {
            var cm = Singleton<ConversationManager>.Instance;
            if (cm == null) return (false, "no ConversationManager");

            if (verb == "choice") return (true, ConversationChoiceSync.Status());
            if (verb == "testchoice")
            {
                var testConvId = bits.Length > 1 && int.TryParse(bits[1], out var parsedConvId) ? parsedConvId : 8;
                return ConversationChoiceSync.OpenTestChoice(testConvId);
            }
            if (verb == "pick")
            {
                if (bits.Length < 2 || !int.TryParse(bits[1], out var index))
                    return (false, "usage: conv pick <index>");
                return ConversationChoiceSync.Pick(index);
            }

            if (verb == "skip" || verb == "stop")
            {
                var wasActive = cm.IsConversationActive;
                if (wasActive) cm.StopConversation(false);
                return (true, $"conv skip wasActive={wasActive} active={cm.IsConversationActive} blocked={cm.IsPlayerBlockedByConversation}");
            }
            var active = cm.IsConversationActive;
            var scene = active ? cm.GetActiveConversationScene : null;
            var id = scene?.m_id ?? 0;
            var logged = cm.LoggedLines;
            var line = logged != null && logged.Count > 0 ? logged[logged.Count - 1] : -1;
            return (true, $"active={active} id={id} line={line} lines={(logged != null ? logged.Count : 0)} blocked={cm.IsPlayerBlockedByConversation}");
        }
        catch (Exception ex)
        {
            return (false, "conv failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static (bool, string) UiClose()
    {
        try
        {
            var ui = Singleton<UIManager>.Instance;
            if (ui == null) return (false, "no UIManager");
            var closed = ui.TryCloseCurrentMenuAndBackToGameplay(true, false);
            return (true, "uiclose closed=" + closed);
        }
        catch (Exception ex)
        {
            return (false, "uiclose failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static (bool, string) FadeClear()
    {
        try
        {
            var fm = Singleton<Alkawa.Engine.FadeManager>.Instance;
            if (fm == null) return (false, "no FadeManager");
            var state = fm.CurrentState.ToString();
            var alpha = fm.BackgroundCover != null ? fm.BackgroundCover.alpha : -1f;
            var ind = fm.LoadingIndicator != null && fm.LoadingIndicator.activeSelf;
            try { fm.StopAllCoroutines(); } catch (Exception) { }
            if (fm.BackgroundCover != null) fm.BackgroundCover.alpha = 0f;
            if (fm.BackgroundImage != null) fm.BackgroundImage.enabled = false;
            if (fm.LoadingIndicator != null) fm.LoadingIndicator.SetActive(false);
            return (true, $"fadeclear state={state} alpha={alpha:F2}->0 ind={ind}->False");
        }
        catch (Exception ex)
        {
            return (false, "fadeclear failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static (bool, string) WalkLocal(string args)
    {
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var speed = bits.Length > 0 ? float.Parse(bits[0], System.Globalization.CultureInfo.InvariantCulture) : 3f;
        var seconds = bits.Length > 1 ? float.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture) : 2f;

        var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
        PlayerComponent? localComponent = null;
        UnityEngine.Rigidbody? rb = null;
        UnityEngine.GameObject? body = null;
        foreach (var p in players)
        {
            var component = p.Cast<PlayerComponent>();
            var go = component.Cast<UnityEngine.MonoBehaviour>().gameObject;
            if (go.name.StartsWith("PopCoop Player")) continue;
            localComponent = component;
            body = go;
            var found = go.GetComponent(Il2CppType.Of<Rigidbody>());
            if (found != null) rb = found.Cast<Rigidbody>();
            break;
        }
        if (body == null || rb == null) return (false, "no local player with a Rigidbody");

        var moveX = Mathf.Abs(speed) < 0.05f ? 0f : Mathf.Clamp(speed / 4f, -1f, 1f);
        var until = DateTime.UtcNow.AddSeconds(seconds);
        NetSession.TestMoveX = moveX;
        CloneDrive.LocalActive = false;
        CloneDrive.LocalX = 0f;
        var lastStepAt = DateTime.UtcNow;
        var animPlayed = false;
        MainThreadPump.PerFrame = () =>
        {
            var now = DateTime.UtcNow;
            if (now >= until || rb == null || body == null || Mathf.Abs(speed) < 0.05f)
            {
                if (rb != null) rb.velocity = new Vector3(0f, rb.velocity.y, 0f);
                NetSession.TestMoveX = 0f;
                CloneDrive.LocalActive = false;
                CloneDrive.LocalX = 0f;
                try
                {
                    localComponent?.PlayerAnimation?.Play(Alkawa.GameSystems.EPlayerAnims.Idle, null, 0f, -1f);
                }
                catch (Exception) { }
                MainThreadPump.PerFrame = null;
                return;
            }
            var dt = (float)Math.Clamp((now - lastStepAt).TotalSeconds, 0.005, 0.25);
            lastStepAt = now;
            var pos = body.transform.position;
            body.transform.position = new Vector3(pos.x + speed * dt, pos.y, pos.z);
            rb.velocity = new Vector3(0f, rb.velocity.y, 0f);
            try
            {
                var locoState = localComponent?.PlayerLocomotion?.StateInfo;
                if (locoState?.m_MirrorSystem != null)
                    locoState.m_MirrorSystem.Mirror = speed < 0f;
                var anim = Mathf.Abs(moveX) < 0.7f
                    ? Alkawa.GameSystems.EPlayerAnims.Walk
                    : Alkawa.GameSystems.EPlayerAnims.Run;
                var currentAnim = localComponent?.PlayerAnimation?.StateInfo?.m_currentAnim;
                if (!animPlayed || currentAnim == null || !currentAnim.Value.ToString().StartsWith(anim.ToString(), StringComparison.Ordinal))
                {
                    animPlayed = true;
                    localComponent?.PlayerAnimation?.Play(anim, null, 0f, -1f);
                }
            }
            catch (Exception) { }
        };
        return (true, $"walking local player at {speed} m/s for {seconds}s");
    }

    private static (bool, string) WalkClone(string args)
    {
        // walk2 <speedX> <seconds>
        var bits = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var speed = bits.Length > 0 ? float.Parse(bits[0], System.Globalization.CultureInfo.InvariantCulture) : 3f;
        var seconds = bits.Length > 1 ? float.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture) : 2f;

        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var body = clone.GetComponent(Il2CppType.Of<Rigidbody>());
        if (body == null) return (false, "clone has no Rigidbody");
        var rb = body.Cast<Rigidbody>();

        var until = DateTime.UtcNow.AddSeconds(seconds);
        var startX = clone.transform.position.x;
        MainThreadPump.PerFrame = () =>
        {
            if (DateTime.UtcNow >= until || rb == null)
            {
                if (rb != null) rb.velocity = new Vector3(0f, rb.velocity.y, 0f);
                MainThreadPump.PerFrame = null;
                return;
            }
            rb.velocity = new Vector3(speed, rb.velocity.y, 0f);
        };

        return (true, $"driving clone at {speed} m/s for {seconds}s from x={startX:F2}");
    }

    private static (bool, string) DescribeCloneRig()
    {
        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var types = new (string Name, Func<string> Probe)[]
        {
            ("CharacterController", () => Has<UnityEngine.CharacterController>(clone)),
            ("Rigidbody", () => Has<UnityEngine.Rigidbody>(clone)),
            ("Animator", () => Has<UnityEngine.Animator>(clone)),
            ("CapsuleCollider", () => Has<UnityEngine.CapsuleCollider>(clone)),
            ("PlayerInput", () => Has<UnityEngine.InputSystem.PlayerInput>(clone)),
            ("AudioSource", () => Has<UnityEngine.AudioSource>(clone)),
        };

        var sb = new StringBuilder("rig on " + clone.name + ":");
        foreach (var (name, probe) in types) sb.Append("\n  ").Append(name).Append(": ").Append(probe());

        var animator = clone.GetComponent(Il2CppType.Of<UnityEngine.Animator>());
        if (animator != null)
        {
            try
            {
                var a = animator.Cast<UnityEngine.Animator>();
                sb.Append("\n  animator: ").Append(a.runtimeAnimatorController?.name ?? "<none>")
                  .Append(" speed=").Append(a.speed.ToString("F2"));
                var parameters = a.parameters;
                sb.Append(" params=").Append(parameters.Length);
                for (var i = 0; i < parameters.Length && i < 20; i++)
                    sb.Append("\n    ").Append(parameters[i].name).Append(" (").Append(parameters[i].type).Append(')');
            }
            catch (Exception ex)
            {
                sb.Append("\n  animator probe failed: ").Append(ex.GetType().Name);
            }
        }

        return (true, sb.ToString());
    }

    private static string Has<T>(UnityEngine.GameObject go) where T : UnityEngine.Component
    {
        var onSelf = go.GetComponent(Il2CppType.Of<T>());
        var inChildren = go.GetComponentInChildren(Il2CppType.Of<T>());
        if (onSelf != null && inChildren != null) return "yes (self+children)";
        if (onSelf != null) return "yes";
        return inChildren != null ? "children only" : "no";
    }

    private static (bool, string) ListMaterialProperties()
    {
        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var renderers = clone.GetComponentsInChildren(Il2CppType.Of<SkinnedMeshRenderer>());
        var seen = new System.Collections.Generic.HashSet<string>();
        var sb = new StringBuilder();
        foreach (var r in renderers)
        {
            var smr = r.Cast<SkinnedMeshRenderer>();
            if (smr == null) continue;
            foreach (var m in smr.materials)
            {
                if (m == null || m.shader == null) continue;
                var key = m.shader.name + "|" + m.name;
                if (!seen.Add(key)) continue;
                sb.Append("\nshader=").Append(m.shader.name).Append(" material=").Append(m.name);
                var count = m.shader.GetPropertyCount();
                for (var i = 0; i < count; i++)
                    sb.Append("\n  ").Append(m.shader.GetPropertyName(i)).Append(" (")
                      .Append(m.shader.GetPropertyType(i).ToString()).Append(')');
                if (seen.Count >= 3) return (true, sb.ToString());
            }
        }
        return (true, sb.ToString());
    }

    internal static (bool, string) RecolorClone(string tint)
    {
        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");

        var colour = tint.ToLowerInvariant() switch
        {
            "red" => new Color(1f, 0.15f, 0.15f),
            "green" => new Color(0.2f, 1f, 0.3f),
            "gold" => new Color(1f, 0.8f, 0.2f),
            "purple" => new Color(0.7f, 0.3f, 1f),
            _ => new Color(0.15f, 0.75f, 1f),
        };

        var renderers = clone.GetComponentsInChildren(Il2CppType.Of<SkinnedMeshRenderer>());
        var touched = 0;
        var properties = 0;
        foreach (var r in renderers)
        {
            var smr = r.Cast<SkinnedMeshRenderer>();
            if (smr == null) continue;
            var materials = smr.materials;   // instances, not the shared asset
            foreach (var m in materials)
            {
                if (m == null) continue;
                touched++;

                // Alkawa's Ubershader ignores _BaseColor on these materials; the premultiplied
                // tint plus emission is what actually shows up on screen.
                if (m.HasProperty("_BaseColorPremult")) { m.SetColor("_BaseColorPremult", colour); properties++; }
                if (m.HasProperty("_EmissionColor")) { m.SetColor("_EmissionColor", colour); properties++; }
                if (m.HasProperty("_EmissionEnabled")) { m.SetFloat("_EmissionEnabled", 1f); properties++; }
                if (m.HasProperty("_EmissionColorMultiplier")) { m.SetFloat("_EmissionColorMultiplier", 2f); properties++; }
            }
        }

        return (touched == 0
            ? (false, "found no skinned renderers on the clone")
            : (true, $"recoloured {touched} material(s) on {renderers.Length} renderer(s), {properties} property writes"));
    }

    private static (bool, string) MoveClone(string delta)
    {
        var clone = FindClone();
        if (clone == null) return (false, "no clone; run cloneplayer first");
        if (!float.TryParse(delta, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var dx))
            return (false, "delta must be a number");

        var t = clone.transform;
        var before = t.position;
        t.position = new Vector3(before.x + dx, before.y, before.z);
        var after = t.position;
        return (true, $"{before.x:F2}->{after.x:F2} y={after.y:F2}");
    }

    internal static bool TrySpawnClone(out string name, out string error)
    {
        var (ok, output) = ClonePlayer();
        if (ok) { name = output; error = ""; return true; }
        name = "";
        error = output;
        return false;
    }

    internal static (bool Ok, string Output) ApplyPlayerTwoTint() => RecolorClone("cyan");

    private static (bool, string) ClonePlayer()
    {
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
        if (found.Length == 0) return (false, "no player to clone");

        var source = found[0].Cast<PlayerComponent>().Cast<UnityEngine.MonoBehaviour>().gameObject;
        var t = source.transform;
        var clone = UnityEngine.Object.Instantiate(source, t.position + new Vector3(2f, 0f, 0f), t.rotation);
        clone.name = "PopCoop Player 2";
        return (true, "instantiated clone '" + clone.name + "' at " +
                      (t.position.x + 2f).ToString("F2") + "," + t.position.y.ToString("F2"));
    }
}

































