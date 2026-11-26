using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using PopCoop.Bridge;
using PopCoop.Core;

namespace PopCoop.Loader;

/// <summary>
/// Thin entry point: BepInEx loads this, it starts the loopback bridge, attaches a frame pump
/// so bridge commands run on Unity's main thread, and writes the endpoint file a test runner
/// reads. Nothing here touches game state on its own.
/// </summary>
[BepInPlugin(PluginGuid, "PopCoop", "0.1.0-m0")]
public sealed class Plugin : BasePlugin
{
    public const string PluginGuid = "popcoop.lostcrown";

    internal static BridgeServer? Bridge;
    internal static ManualLogSource? LogRef;
    internal static bool PumpReady;
    internal static string Fingerprint = "v1-unknown";

    /// <summary>QA/diagnostic mode: keep the frame pump + bridge but disable gameplay hooks and
    /// per-tick co-op logic, to isolate mod effects on game transitions.</summary>
    public static bool SafeMode { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_SAFE_MODE") == "1";

    public static bool NoHooks { get; } = SafeMode ||
        Environment.GetEnvironmentVariable("POPCOOP_NO_HOOKS") == "1";

    public static bool NoTick { get; } = SafeMode ||
        Environment.GetEnvironmentVariable("POPCOOP_NO_TICK") == "1";

    public static bool NoCoop { get; } = SafeMode ||
        Environment.GetEnvironmentVariable("POPCOOP_NO_COOP") == "1";

    public static bool NoInteract { get; } = SafeMode ||
        Environment.GetEnvironmentVariable("POPCOOP_NO_INTERACT") == "1";

    public static bool NoCloneDrive { get; } = SafeMode ||
        Environment.GetEnvironmentVariable("POPCOOP_NO_CLONEDRIVE") == "1";

    /// <summary>Diagnostic: let the game run its native WorldPortal transition (the pre-action-16
    /// behaviour) and rely on the action-14 client scene-change request for the host follow.</summary>
    public static bool NativePortal { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NATIVE_PORTAL") == "1";

    // Per-section Tick gates for bisecting connected-transition hangs.
    public static bool NoSnapshot { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_SNAPSHOT") == "1";
    public static bool NoGpePoll { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_GPE_POLL") == "1";
    public static bool NoLevelSync { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_LEVELSYNC") == "1";
    public static bool NoActorSend { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_ACTORS") == "1";
    public static bool NoEnemySend { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_ENEMIES") == "1";

    /// <summary>QA mutation twin: stop publishing unlockable abilities and inventory, so the
    /// `character` gate must fail.</summary>
    public static bool MutantNoCharacter { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_NO_CHARACTER") == "1";

    /// <summary>Share inventory counts between the players. Off by default: the host owns the
    /// story/world progression, each machine keeps its own character sheet. Turn on with
    /// <c>POPCOOP_SHARED_INVENTORY=1</c> or <c>story sharedinv on</c>.</summary>
    public static bool SharedInventory { get; set; } =
        Environment.GetEnvironmentVariable("POPCOOP_SHARED_INVENTORY") == "1";

    /// <summary>QA mutation twin: refuse the save-content transfer, so the `save-transfer` gate
    /// must fail.</summary>
    public static bool MutantNoSaveTransfer { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_NO_SAVE_TRANSFER") == "1";

    /// <summary>QA mutation twin: drop conversation-choice picks, so the `character` gate's
    /// choice step must fail.</summary>
    public static bool MutantNoChoice { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_NO_CHOICE") == "1";

    /// <summary>Opt-in effect-based story sync (host publishes ability flags &amp; quest stages,
    /// client applies them). Enabled by <c>POPCOOP_STORY_SYNC=1</c> or <c>story sync on</c>.</summary>
    public static bool StorySyncEnabled { get; set; } =
        Environment.GetEnvironmentVariable("POPCOOP_STORY_SYNC") == "1";

    public override void Load()
    {
        Diag.Init();
        Diag.Log("plugin Load() start");
        LogRef = Log;
        if (Environment.GetEnvironmentVariable("POPCOOP_KEEP_OBJECT_POOL") != "1")
        {
            ApplyFinalizerSafetyWorkaround();
        }
        try
        {
            // Before the game reads its save: apply a save dropped into the staging directory.
            TryApplyStagedSave();
            MultiInstance.TryApply();
            // QA/VM hooks: a fixed port and an optional non-loopback bind let a two-machine or
            // QEMU host-forwarded test reach the bridge. Defaults stay loopback and ephemeral.
            var bridgePort = int.TryParse(Environment.GetEnvironmentVariable("POPCOOP_BRIDGE_PORT"), out var port)
                ? port : 0;
            var bridgeBind = Environment.GetEnvironmentVariable("POPCOOP_BRIDGE_BIND");
            var bridgeAddress = string.IsNullOrWhiteSpace(bridgeBind)
                ? IPAddress.Loopback
                : IPAddress.Parse(bridgeBind);
            Bridge = BridgeServer.Start(
                bridgeAddress, bridgePort, new GameBridgeHost(Log),
                allowNonLoopback: !string.IsNullOrWhiteSpace(bridgeBind));
            WriteEndpointFile(Bridge);
            Diag.Log("bridge listening on " + Bridge.TcpEndpoint);

            var harmony = new Harmony(PluginGuid);
            harmony.PatchAll(typeof(LoadSaveUpdateHook).Assembly);
            GuardProbe.Apply(harmony);
            if (!NoHooks)
            {
                if (!NoCloneDrive) CloneDrive.ApplyPatch(harmony);
                if (!NoInteract)
                {
                    InteractionHook.ApplyPatch(harmony);
                    ConversationChoiceSync.ApplyPatch(harmony);
                }
            }
            else
            {
                Diag.Log("safe mode: clone drive and interaction hooks disabled");
            }
            PumpReady = true;
            Log.LogInfo("patched " + System.Linq.Enumerable.Count(Harmony.GetAllPatchedMethods()) + " method(s)");
            Diag.Log("pump ready after PatchAll");

            Log.LogInfo($"PopCoop bridge listening on {Bridge.TcpEndpoint}");
            Log.LogInfo($"main thread pump: {(PumpReady ? "ready" : "unavailable, commands run inline")}");
            Log.LogInfo($"game version: {GameBuild.ExeVersion()}");
            Fingerprint = GameBuild.Fingerprint();
            Log.LogInfo($"content fingerprint: {Fingerprint}");
            Diag.Log("fingerprint " + Fingerprint + ", multi-instance: " + MultiInstance.Status);
        }
        catch (Exception ex)
        {
            // Never take the game down with us.
            Diag.Log("plugin Load() failed: " + ex);
            Log.LogError("PopCoop failed to start; the game keeps running without co-op.");
            Log.LogError(ex);
        }
    }

    private void WriteEndpointFile(BridgeServer bridge)
    {
        var dir = Path.Combine(Paths.ConfigPath, "popcoop");
        Directory.CreateDirectory(dir);
        var payload = "{\"protocol\":1,\"game\":\"popcoop\",\"pid\":" + Environment.ProcessId +
                      ",\"endpoints\":[\"" + bridge.TcpEndpoint + "\"]}";
        File.WriteAllText(Path.Combine(dir, "bridge.json"), payload);
    }

    /// <summary>
    /// Applies a staged save (BepInEx config popcoop/save-import) before the game reads the slot.
    /// A bad staging file only logs: the game keeps running with the live save.
    /// </summary>
    private void TryApplyStagedSave()
    {
        try
        {
            var importer = CreateSaveImporter();
            var result = importer.Apply();
            switch (result.Status)
            {
                case SaveImportStatus.NoStaging:
                    Log.LogInfo("save import: no staged save at " + importer.StagingPath);
                    break;
                case SaveImportStatus.Applied:
                    Log.LogInfo("save import: " + result.Detail);
                    break;
                default:
                    Log.LogWarning("save import rejected (" + result.Status + "): " + result.Detail);
                    break;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("save import failed: " + ex);
            Log.LogWarning("save import failed; the game keeps using the live save: " + ex.Message);
        }
    }

    /// <summary>Paths for the staged save import. The environment overrides are for QA and tests.</summary>
    internal static SaveImporter CreateSaveImporter()
    {
        var liveRoot = SaveImporter.SaveRootOverride() ?? SaveImporter.DefaultSaveRoot();
        var staging = SaveImporter.StagingDirectoryOverride()
            ?? Path.Combine(Paths.ConfigPath, "popcoop", "save-import");
        return new SaveImporter(liveRoot, staging);
    }

    /// <summary>
    /// Il2CppInterop only runs InjectorHelpers.Setup() inside ClassInjector.RegisterTypeInIl2Cpp,
    /// leaving GarbageCollector::RunFinalizer unhooked while Il2CppObjectPool.DisableCaching stays false.
    /// Until Setup() runs, Il2CppObjectPool.Get&lt;T&gt; calls Il2CppSystem.GC.ReRegisterForFinalize on
    /// non-finalizable IL2CPP objects (arrays, GameObject, Transform, List), so when Boehm GC runs
    /// run_finalize (0x320fb0) without HasFinalize it calls Runtime::Invoke(NULL) -> AV -> Bloomberg 0x3.
    /// </summary>
    private static void ApplyFinalizerSafetyWorkaround()
    {
        try
        {
            var poolType = typeof(Il2CppInterop.Runtime.Runtime.Il2CppObjectPool);
            var disableProp = poolType.GetProperty("DisableCaching", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            disableProp?.SetValue(null, true);
            var cacheField = poolType.GetField("s_cache", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var cacheCount = (cacheField?.GetValue(null) as System.Collections.ICollection)?.Count ?? -1;

            bool hookApplied = false;
            if (Environment.GetEnvironmentVariable("POPCOOP_NO_FINALIZER_PATCH") != "1")
            {
                var helpersType = poolType.Assembly.GetType("Il2CppInterop.Runtime.Injection.InjectorHelpers");
                var patchField = helpersType?.GetField("RunFinalizerPatch", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var patchObj = patchField?.GetValue(null);
                if (patchObj is not null)
                {
                    patchObj.GetType().GetMethod("ApplyHook", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        ?.Invoke(patchObj, null);
                    var appliedField = patchObj.GetType().BaseType?.GetField("_isApplied", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    hookApplied = appliedField?.GetValue(patchObj) is bool b && b;
                }
            }

            Diag.Log($"finalizer workaround: DisableCaching={disableProp != null} preCache={cacheCount} runFinalizerHook={hookApplied}");
        }
        catch (Exception ex)
        {
            Diag.Log("finalizer workaround failed: " + ex);
        }
    }

    public override bool Unload()
    {
        Bridge?.Dispose();
        Bridge = null;
        return true;
    }
}

internal sealed class GameBridgeHost : ICommandHost
{
    private readonly ManualLogSource _log;

    public GameBridgeHost(ManualLogSource log) => _log = log;

    public string Game => "popcoop";

    public string Version => "0.1.0-m0";

    public IReadOnlyCollection<string> Methods { get; } = new[] { "findplayer", "scene", "echo" };

    public BridgeReply Execute(string command)
    {
        try
        {
            var (ok, output) = MainThreadPump.Run(() => CommandRouter.Run(command));
            _log.LogInfo($"[bridge] {command} -> {output}");
            Diag.Log($"[bridge] {command} -> {(ok ? "ok" : "fail")}: {Truncate(output)}");
            return new BridgeReply(ok, output);
        }
        catch (Exception ex)
        {
            _log.LogError(ex);
            Diag.Log($"[bridge] {command} threw {ex.GetType().Name}: {ex.Message}");
            return new BridgeReply(false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string Truncate(string value)
    {
        value = value.Replace('\n', ' ');
        return value.Length <= 300 ? value : value.Substring(0, 300) + "...";
    }
}














