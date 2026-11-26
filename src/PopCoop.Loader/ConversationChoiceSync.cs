using System;
using Alkawa.Gameplay;
using HarmonyLib;

namespace PopCoop.Loader;

/// <summary>
/// Conversation-choice sync. The choice UI is opened by the same interactive element on both
/// peers (the trigger is replayed), so the option list is identical and an index is a stable
/// identity. The host captures the selected option and the client triggers the same index.
/// </summary>
internal static class ConversationChoiceSync
{
    public const byte ChoiceAction = 25;

    private static OptionSelector? _selector;
    private static ulong _contextKey;
    private static int _sent;
    private static int _applied;
    private static int _decidedIndex = -1;
    private static int _pendingIndex = -1;
    private static int _lastAppliedIndex = -1;

    /// <summary>Set while a remote choice is being applied, so the trigger does not echo back.</summary>
    public static bool RemoteApplying { get; private set; }

    public static int Sent => _sent;
    public static int Applied => _applied;

    public static string Status()
    {
        try
        {
            if (_selector == null) return "choice: none";
            var count = _selector.m_options != null ? _selector.m_options.Count : 0;
            return $"choice: open options={count} context=0x{_contextKey:X16} decided={_decidedIndex} sent={_sent} applied={_applied}";
        }
        catch (Exception ex)
        {
            return "choice: error " + ex.GetType().Name + ": " + ex.Message;
        }
    }

    /// <summary>The interactive element that opened the current choice, used to reject a
    /// mismatched remote pick.</summary>
    public static void SetContext(ulong key)
    {
        _contextKey = key;
    }

    public static void OnSelectorOpened(OptionSelector selector)
    {
        _selector = selector;
        _decidedIndex = -1;
        _pendingIndex = -1;
        _lastAppliedIndex = -1;
        Diag.Log("choice sync: selector opened");
    }

    public static void OnSelectorClosed()
    {
        if (_selector == null) return;
        _selector = null;
        _contextKey = 0;
        Diag.Log("choice sync: selector closed");
    }

    /// <summary>
    /// Host-authoritative pick. On a client the local trigger is blocked here and becomes a
    /// request (<c>-(index+1)</c>); the host applies it and broadcasts the authoritative index.
    /// Returns false to stop the local trigger on a connected client.
    /// </summary>
    public static bool BeforeOptionTriggered(SelectableOption option)
    {
        try
        {
            if (RemoteApplying || option == null || _selector == null) return true;
            if (!NetSession.InteractionSync || !NetSession.HasPeer) return true;
            if (NetSession.IsHost) return true;

            var index = IndexOf(_selector, option);
            if (index < 0) return true;
            if (_decidedIndex >= 0)
            {
                Diag.Log("choice sync: client pick ignored, the host already decided option[" + _decidedIndex + "]");
                return false;
            }

            _pendingIndex = index;
            var sent = NetSession.SendInteraction(_contextKey, ChoiceAction, -(index + 1));
            Diag.Log($"choice sync: client requested option[{index}] sent={sent}");
            return false;
        }
        catch (Exception ex)
        {
            Diag.Log("choice sync: request failed: " + ex.GetType().Name + ": " + ex.Message);
            return true;
        }
    }

    /// <summary>Runs after a host option trigger; broadcasts the authoritative index.</summary>
    public static void OnOptionTriggered(SelectableOption option)
    {
        try
        {
            if (RemoteApplying || option == null || _selector == null) return;
            if (!NetSession.IsHost) return;
            if (Plugin.MutantNoChoice) return;
            if (!NetSession.InteractionSync || !NetSession.HasPeer) return;

            var index = IndexOf(_selector, option);
            if (index < 0) return;
            _decidedIndex = index;

            var sent = NetSession.SendInteraction(_contextKey, ChoiceAction, index);
            _sent++;
            Diag.Log($"choice sync: host picked option[{index}] sent={sent}");
        }
        catch (Exception ex)
        {
            Diag.Log("choice sync: send failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Applies a remote pick. A negative value is a client request (host applies it and the host
    /// postfix broadcasts the authoritative index); a non-negative value is the host's broadcast
    /// (client applies it).
    /// </summary>
    public static bool ApplyRemote(ulong key, int value)
    {
        try
        {
            if (value < 0)
            {
                if (!NetSession.IsHost) return false;
                if (_decidedIndex >= 0)
                {
                    Diag.Log("choice sync: request ignored, already decided option[" + _decidedIndex + "]");
                    return false;
                }
                return TriggerOption(key, -value - 1, broadcast: true);
            }

            if (NetSession.IsHost) return false;
            return TriggerOption(key, value, broadcast: false);
        }
        catch (Exception ex)
        {
            Diag.Log("choice sync: apply failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    private static bool TriggerOption(ulong key, int index, bool broadcast)
    {
        if (Plugin.MutantNoChoice)
        {
            Diag.Log("choice sync: mutant, remote pick ignored");
            return false;
        }
        if (_lastAppliedIndex == index)
        {
            // The interaction packet is sent three times; apply the pick once.
            return true;
        }
        if (_selector == null)
        {
            Diag.Log("choice sync: remote pick ignored, no selector is open");
            return false;
        }
        if (_contextKey != 0 && key != _contextKey)
        {
            Diag.Log($"choice sync: remote pick for a different choice (0x{key:X16} != 0x{_contextKey:X16})");
            return false;
        }

        var options = _selector.m_options;
        if (options == null || index < 0 || index >= options.Count)
        {
            Diag.Log("choice sync: remote pick index out of range: " + index);
            return false;
        }

        var option = options[index];
        if (option == null) return false;
        if (option.HasBeenSelected)
        {
            _decidedIndex = index;
            Diag.Log("choice sync: remote pick already selected");
            return true;
        }

        _decidedIndex = index;
        if (broadcast)
        {
            // Host applying a client's request: leave RemoteApplying false so the host postfix
            // broadcasts the authoritative index back to the client.
            option.Trigger();
        }
        else
        {
            RemoteApplying = true;
            try
            {
                option.Trigger();
            }
            finally
            {
                RemoteApplying = false;
            }
        }

        _lastAppliedIndex = index;
        _applied++;
        Diag.Log("choice sync: applied option[" + index + "] broadcast=" + broadcast);
        return true;
    }

    /// <summary>
    /// QA hook: builds a real <see cref="OptionSelector"/> with one conversation option and opens
    /// it through the same sync path. Used where a scene choice is not reachable; the option
    /// starts a known conversation id on both peers.
    /// </summary>
    public static (bool Ok, string Detail) OpenTestChoice(int conversationId)
    {
        try
        {
            var selector = new OptionSelector();
            var list = new Il2CppSystem.Collections.Generic.List<SelectableOption>();
            var option = new SelectableOption_Conversation();

            var conversation = new ConversationSelector(conversationId);
            var field = AccessTools.Field(typeof(SelectableOption_Conversation), "m_conversation");
            if (field != null)
            {
                field.SetValue(option, conversation);
            }
            else
            {
                // Il2CppInterop exposes private serialized fields as properties in some builds.
                var property = AccessTools.Property(typeof(SelectableOption_Conversation), "m_conversation");
                if (property == null) return (false, "m_conversation field/property not found");
                property.SetValue(option, conversation);
            }

            option.Init(selector);
            list.Add(option);
            selector.m_options = list;

            OnSelectorOpened(selector);
            _contextKey = 0xFEEDFACECAFEBEEFUL;
            Diag.Log("choice sync: test selector opened conv=" + conversationId);
            return (true, $"test choice open options={list.Count} conv={conversationId}");
        }
        catch (Exception ex)
        {
            return (false, "test choice failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>QA hook: triggers an option locally as if the player had picked it.</summary>
    public static (bool Ok, string Detail) Pick(int index)
    {
        try
        {
            if (_selector == null) return (false, "no conversation choice is open");
            var options = _selector.m_options;
            if (options == null || index < 0 || index >= options.Count)
                return (false, $"option index {index} out of range (count={(options != null ? options.Count : 0)})");
            var option = options[index];
            if (option == null) return (false, "option is null");
            option.Trigger();
            return (true, $"triggered option[{index}] context=0x{_contextKey:X16}");
        }
        catch (Exception ex)
        {
            return (false, "pick failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static int IndexOf(OptionSelector selector, SelectableOption option)
    {
        var options = selector.m_options;
        if (options == null) return -1;
        for (var i = 0; i < options.Count; i++)
        {
            var candidate = options[i];
            if (candidate != null && candidate.Pointer == option.Pointer) return i;
        }
        return -1;
    }

    public static void Reset()
    {
        _selector = null;
        _contextKey = 0;
        _sent = 0;
        _applied = 0;
        _decidedIndex = -1;
        _pendingIndex = -1;
        _lastAppliedIndex = -1;
        RemoteApplying = false;
    }

    /// <summary>Patches are optional: a missing method must not disable co-op.</summary>
    public static void ApplyPatch(Harmony harmony)
    {
        try
        {
            var open = AccessTools.Method(typeof(ConversationChoiceController), "Open", new[] { typeof(OptionSelector) });
            var close = AccessTools.Method(typeof(ConversationChoiceController), "Close", Type.EmptyTypes);
            var trigger = AccessTools.Method(typeof(SelectableOption), "Trigger", Type.EmptyTypes);

            var openPostfix = new HarmonyMethod(typeof(ConversationChoiceSync), nameof(OpenPostfix));
            var closePostfix = new HarmonyMethod(typeof(ConversationChoiceSync), nameof(ClosePostfix));
            var triggerPrefix = new HarmonyMethod(typeof(ConversationChoiceSync), nameof(TriggerPrefix));
            var triggerPostfix = new HarmonyMethod(typeof(ConversationChoiceSync), nameof(TriggerPostfix));

            var patched = 0;
            if (open != null) { harmony.Patch(open, postfix: openPostfix); patched++; }
            if (close != null) { harmony.Patch(close, postfix: closePostfix); patched++; }
            if (trigger != null) { harmony.Patch(trigger, prefix: triggerPrefix, postfix: triggerPostfix); patched++; }
            Diag.Log($"choice sync: patched {patched}/3 method(s)");
        }
        catch (Exception ex)
        {
            Diag.Log("choice sync: patch failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void OpenPostfix(OptionSelector _selector) => OnSelectorOpened(_selector);
    private static void ClosePostfix() => OnSelectorClosed();
    private static bool TriggerPrefix(SelectableOption __instance) => BeforeOptionTriggered(__instance);
    private static void TriggerPostfix(SelectableOption __instance) => OnOptionTriggered(__instance);
}
