using System;
using System.Collections.Concurrent;
using System.Threading;
using BepInEx.Logging;

namespace PopCoop.Loader;

/// <summary>
/// Runs queued work on Unity's main thread. Custom MonoBehaviours cannot be injected into this
/// game (ClassInjector throws in Il2CppInterop on this build), so the tick comes from a Harmony
/// postfix on a method the engine already calls every frame. See <see cref="Hooks"/>.
/// </summary>
internal static class MainThreadPump
{
    private static readonly ConcurrentQueue<Action> Work = new();
    private static long _ticks;

    public static long Ticks => Interlocked.Read(ref _ticks);

    /// <summary>Runs once per tick on the main thread; set by commands that need a short-lived driver.</summary>
    public static Action? PerFrame;

    /// <summary>Last main camera seen by the Camera.get_main hook. Never call Camera.main from a
    /// pump tick: the pump itself is a postfix on Camera.get_main and would recurse forever.</summary>
    public static UnityEngine.Camera? MainCamera;
    public static void Tick()
    {
        Interlocked.Increment(ref _ticks);
        Plugin.Bridge?.Pump();
        try { PerFrame?.Invoke(); } catch (Exception ex) { Plugin.LogRef?.LogError(ex); PerFrame = null; }
        try { CoopSession.Tick(); } catch (Exception ex) { Plugin.LogRef?.LogError(ex); }
        if (!Interactables.InSceneTransition &&
            (!Alkawa.Engine.GameFlow.HasActiveState ||
             Alkawa.Engine.GameFlow.ActiveGameFlowState == Alkawa.Engine.EGameFlowStateType.InGame))
        {
            try { CloneDrive.PumpInjection(); } catch (Exception ex) { Plugin.LogRef?.LogError(ex); }
        }
        try { NetSession.Tick(); } catch (Exception ex) { Plugin.LogRef?.LogError(ex); }
        while (Work.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { Plugin.LogRef?.LogError(ex); }
        }
    }

    public static void Enqueue(Action action) => Work.Enqueue(action);

    /// <summary>Runs <paramref name="work"/> on the main thread and waits for it.</summary>
    public static T Run<T>(Func<T> work, int timeoutMs = 15000)
    {
        if (!Plugin.PumpReady) return work();

        T result = default!;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        Enqueue(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        });

        if (!done.Wait(timeoutMs)) throw new TimeoutException("main thread did not run the command in time");
        if (error is not null) throw error;
        return result;
    }
}






