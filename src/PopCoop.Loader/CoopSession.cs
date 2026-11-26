using System;
using Alkawa.Gameplay.Player.Components;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Keeps player 2 alive across level loads. The game destroys scene objects on transition, so the
/// body has to be re-created and re-tinted once the new level has settled.
/// </summary>
internal static class CoopSession
{
    public static bool Auto;

    private static int _framesUntilSpawn;
    private static int _tintFramesLeft;

    public static void OnSceneLoaded()
    {
        Interactables.BeginSceneTransition(2.0);
        if (Auto) { _framesUntilSpawn = 120; _tintFramesLeft = 0; }
    }

    public static void Tick()
    {
        if (Plugin.NoCoop) return;
        if (Interactables.InSceneTransition) return;
        if (Environment.GetEnvironmentVariable("POPCOOP_NO_FLOWFREEZE") != "1" &&
            Alkawa.Engine.GameFlow.HasActiveState &&
            Alkawa.Engine.GameFlow.ActiveGameFlowState != Alkawa.Engine.EGameFlowStateType.InGame)
        {
            return;
        }

        if (!Auto) return;

        if (_tintFramesLeft > 0)
        {
            // The skin system swaps materials when a shot starts, so the tint is re-applied for a
            // few seconds after spawn instead of once.
            if (_tintFramesLeft % 30 == 0) CommandRouter.ApplyPlayerTwoTint();
            _tintFramesLeft--;
        }

        if (_framesUntilSpawn > 0) { _framesUntilSpawn--; return; }
        if (_framesUntilSpawn < 0) return;

        var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
        if (players.Length == 0) return;

        var clone = CommandRouter.FindClone();
        if (clone == null)
        {
            if (!CommandRouter.TrySpawnClone(out var spawned, out var error))
            {
                Plugin.LogRef?.LogWarning("player 2 spawn deferred: " + error);
                return;
            }
            CommandRouter.ApplyPlayerTwoTint();
            _tintFramesLeft = 300;
            Plugin.LogRef?.LogInfo("player 2 spawned after level load: " + spawned);
        }
        else
        {
            CommandRouter.ApplyPlayerTwoTint();
            _tintFramesLeft = 300;
        }

        _framesUntilSpawn = -1;   // wait for the next scene load
    }
}






