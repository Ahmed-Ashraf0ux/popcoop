using System;
using Alkawa.Gameplay;
using HarmonyLib;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Detects local world interactions. <c>InteractiveElementLogicBase.TriggerLogic</c> is the game's
/// single funnel for every interactive-element logic (chest, pickup, gate, lever, checkpoint...),
/// so a postfix on it sees every local interaction and can forward it to the peer.
/// </summary>
internal static class InteractionHook
{
    /// <summary>Test-only mutation twin (QA lane): allow cloned remote bodies to fire
    /// TriggerLogic locally and forward it, instead of skipping <see cref="IsCloneInstigator"/>.
    /// Off by default; the QA chest gate must then fail.</summary>
    public static bool MutantCloneTriggers { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_CLONE_TRIGGERS") == "1";

    public static void ApplyPatch(Harmony harmony)
    {
        try
        {
            var target = AccessTools.Method(typeof(InteractiveElementLogicBase), "TriggerLogic",
                new[] { typeof(GameObject) });
            if (target is null)
            {
                Diag.Log("interaction hook: TriggerLogic not found");
                return;
            }
            var postfix = new HarmonyMethod(typeof(InteractionHook), nameof(TriggerLogicPostfix));
            var prefix = new HarmonyMethod(typeof(InteractionHook), nameof(TriggerLogicPrefix));
            harmony.Patch(target, prefix, postfix);
            Diag.Log("interaction hook: patched InteractiveElementLogicBase.TriggerLogic");
        }
        catch (Exception ex)
        {
            Diag.Log("interaction hook: patch failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Loot authority: on a client, chest/pickup logic is not executed locally (it would
    /// grant a duplicate loot roll). The client asks the host to open it; the host applies the
    /// result state back. Lefers/gates/etc. still run locally and sync through the postfix.</summary>
    private static bool TriggerLogicPrefix(InteractiveElementLogicBase __instance, GameObject __0)
    {
        try
        {
            // The cloned remote body is not a real player. Its collider sits where the local hero
            // spawned, so on a level entry it can overlap a portal/checkpoint volume and fire the
            // logic locally (CIT_LOW_02: the clone triggered the exit WorldPortal ~5 s after
            // connect and dragged both clients to CIT_LOW_11). The remote player's own machine
            // already sends its real interactions over the wire.
            if (!MutantCloneTriggers && IsCloneInstigator(__0)) return false;

            if (!NetSession.InteractionSync || !NetSession.HasPeer) return true;

            // Portal transitions are routed through the host: resolve the destination level,
            // ask the host to load it (client) or load it directly (host), and block the
            // game-native transition which is unstable with the peer connected.
            if (Interactables.TrySyncWorldPortal(__instance)) return false;

            if (NetSession.IsHost) return true;
            if (!Interactables.IsChestLike(CloneDrive.RuntimeClassName(__instance))) return true;
            var requested = Interactables.RequestChestCompletion(__instance);
            Diag.Log("interact: client chest completion requested from host, sent=" + requested);
            return false;
        }
        catch (Exception ex)
        {
            Diag.Log("interaction hook: prefix failed: " + ex.GetType().Name + ": " + ex.Message);
            return true;
        }
    }

    private static void TriggerLogicPostfix(InteractiveElementLogicBase __instance, GameObject __0)
    {
        try
        {
            // A skipped clone trigger still runs postfixes; do not forward it either.
            if (!MutantCloneTriggers && IsCloneInstigator(__0)) return;
            Interactables.OnLocalTrigger(__instance);
        }
        catch (Exception ex)
        {
            Diag.Log("interaction hook: postfix failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool IsCloneInstigator(GameObject instigator)
    {
        if (instigator == null) return false;
        var name = instigator.name;
        return name != null && name.StartsWith("PopCoop Player", StringComparison.Ordinal);
    }
}
