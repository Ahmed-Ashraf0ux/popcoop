using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Alkawa.Gameplay;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Enumerates the game's UI scripts. <c>UIScript</c> is a plain managed class, not a Unity Object,
/// so <c>Object.FindObjectsOfType</c> cannot see it (it throws). The instances live on the
/// <c>UIScreensBehavior</c> MonoBehaviour: its serialized <c>m_UIScriptList</c> plus one
/// <c>m_UIScriptList</c> per <c>UIScreen</c> in <c>m_UIScreenList</c>.
///
/// Interop builds array wrappers from the declared element type, so a derived script comes back as
/// a <c>UIScript</c> wrapper; use <see cref="TryCast{T}"/> or the runtime class name, not
/// <c>is</c>.
/// </summary>
internal static class UiScripts
{
    public static List<UIScript> Active()
    {
        var result = new List<UIScript>();
        var holders = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIScreensBehavior>());
        foreach (var o in holders)
        {
            var holder = o.Cast<UIScreensBehavior>();
            AddRange(result, holder.m_UIScriptList);
            var screens = holder.m_UIScreenList;
            if (screens == null) continue;
            for (var i = 0; i < screens.Length; i++)
            {
                var screen = screens[i];
                if (screen == null) continue;
                AddRange(result, screen.m_UIScriptList);
            }
        }
        return result;
    }

    private static void AddRange(List<UIScript> result, Il2CppReferenceArray<UIScript>? scripts)
    {
        if (scripts == null) return;
        for (var i = 0; i < scripts.Length; i++)
        {
            var script = scripts[i];
            if (script != null) result.Add(script);
        }
    }

    public static T? TryCast<T>(UIScript script) where T : UIScript
    {
        try { return script.TryCast<T>(); }
        catch { return null; }
    }

    public static string RuntimeTypeName(UIScript script)
    {
        try
        {
            var cls = IL2CPP.il2cpp_object_get_class(script.Pointer);
            var name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(cls)) ?? "<unnamed>";
            var ns = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_namespace(cls));
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }
        catch (Exception ex)
        {
            return "<class-read-failed " + ex.GetType().Name + ">";
        }
    }

    public static string Describe()
    {
        var sb = new StringBuilder();
        var scripts = Active();
        sb.Append("scripts=").Append(scripts.Count);
        foreach (var script in scripts)
        {
            sb.Append('\n').Append(RuntimeTypeName(script));
            var press = TryCast<UIScriptPressAnyButton>(script);
            if (press != null) sb.Append(" hasInputTriggered=").Append(press.m_hasInputTriggered);
            if (TryCast<UIScriptMainMenu>(script) != null) sb.Append(" (main menu)");
            if (TryCast<UIScriptSaveSlot>(script) != null) sb.Append(" (save slot)");
        }

        var holders = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<UIScreensBehavior>());
        sb.Append("\nholders=").Append(holders.Length);
        foreach (var o in holders)
        {
            var holder = o.Cast<UIScreensBehavior>();
            var go = ((UnityEngine.MonoBehaviour)holder).gameObject;
            sb.Append("\n  '").Append(go != null ? go.name : "<null>")
              .Append("' active=").Append(go != null && go.activeInHierarchy)
              .Append(" screens=").Append(holder.m_UIScreenList?.Length ?? -1)
              .Append(" scripts=").Append(holder.m_UIScriptList?.Length ?? -1);
        }
        return sb.ToString();
    }
}

