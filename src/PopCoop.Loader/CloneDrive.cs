using System;
using System.Runtime.InteropServices;
using Alkawa.Gameplay;
using Alkawa.Gameplay.Controller;
using Alkawa.Gameplay.Player.Components;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// P1 locomotion drive for the cloned player body: instead of forcing animation clips, inject the
/// peer's movement into the clone's own locomotion state machine just after its input helpers run
/// (Harmony postfix on <c>PlayerLocomotionSubComponent.OnFixedUpdate</c>). The game then picks
/// Idle / Walk / Run transitions, plays the right Animancer clip and flips the skeletal facing
/// itself -- the same chain that drives the local hero.
///
/// The same postfix also injects a synthetic stick value into the local player for the
/// <c>testwalk</c> bridge command, so automated tests can make a hero walk and animate without a
/// real keyboard.
/// </summary>
internal static class CloneDrive
{
    /// <summary>Drive the clone from <see cref="DemandX"/>.</summary>
    public static bool CloneActive;

    /// <summary>Re-assert the Walk/Run ability while moving (the game lets it decay to Idle).
    /// Off by default: repeated ForceSetAbility from the fixed update is a suspected crash source.</summary>
    public static bool ForceAbility;

    /// <summary>Play the matching locomotion clip on the clone's animation component when the
    /// input bucket changes. This is the safe animation driver (direct Animancer Play).</summary>
    public static bool PlayAnimation = true;

    /// <summary>Mirror the clone skeleton and update its serialized facing side.</summary>
    public static bool MirrorFacing = true;

    /// <summary>Stick demand for the clone, -1..1.</summary>
    public static float CloneX;

    /// <summary>Drive the local player from <see cref="LocalX"/> (test harness).</summary>
    public static bool LocalActive;

    /// <summary>Stick demand for the local player, -1..1.</summary>
    public static float LocalX;

    private static IntPtr _cloneLocoPtr;
    private static IntPtr _localLocoPtr;
    private static PlayerLocomotionStateInfo? _cloneLocoState;
    private static PlayerInputStateInfo? _cloneInputState;
    private static PlayerAnimationStateInfo? _cloneAnimState;
    private static PlayerAnimationSubComponent? _cloneAnimation;
    private static int _animationBucket = -2;
    private static PlayerLocomotionStateInfo? _localLocoState;
    private static PlayerInputStateInfo? _localInputState;
    private static PlayerAnimationStateInfo? _localAnimState;
    private static IntPtr _localAbilitiesPtr;
    private static PlayerAbilitiesStateInfo? _localAbilitiesState;
    private static IntPtr _cloneAbilitiesPtr;
    private static PlayerAbilitiesStateInfo? _cloneAbilitiesState;
    private static PlayerAbilitiesSubComponent? _cloneAbilities;
    private static long _cloneAbilityUpdates;
    private static PlayerLocomotionSubComponent? _cloneLoco;
    private static long _forceCalls;
    private static int _fixedUpdatesSinceForce;
    private static int _lastBucket = -1;
    private static int _appliedFacing;
    public static int FaceSide;
    /// <summary>Remote player's current <c>EPlayerAnims</c> value from the snapshot (255 = unknown).</summary>
    public static byte RemoteAnim = 255;
    private static int _lastRemoteAnim = -1;
    private static string _cache = "clone not cached";
    private static int _injections;

    public static string CacheInfo => _cache + " injections=" + _injections;

    /// <summary>True while the clone's locomotion/input handles are cached. The pump re-caches when
    /// this is false, so an invalidation can never leave the remote body permanently unanimated.</summary>
    public static bool HasCache => _cloneLocoPtr != IntPtr.Zero;

    public static void ApplyPatch(Harmony harmony)
    {
        // Harmony detours on PlayerLocomotionSubComponent.OnFixedUpdate / PlayerAbilitiesSubComponent
        // .OnLateUpdate make game-native level transitions (WorldPortal, story cuts) hang the client
        // shortly after the scene changes. Injection is therefore done from the main-thread pump
        // instead (PumpInjection), which is safe across scene unloads. Kept as a no-op so existing
        // callers/log strings remain valid.
        Diag.Log("clone drive: Harmony patches disabled (pump-based injection)");
    }

    /// <summary>Main-thread injection: write the remote/local stick input into the cached
    /// locomotion/input state once per pump tick. Must not run during scene transitions or outside
    /// the InGame flow (the bodies are being rebuilt there).</summary>
    public static void PumpInjection()
    {
        if (!CloneActive && !LocalActive) return;
        if (Interactables.InSceneTransition) return;
        try
        {
            if (CloneActive)
            {
                Inject(_cloneLocoState, _cloneInputState, CloneX);
                _injections++;
            }
            if (LocalActive)
            {
                Inject(_localLocoState, _localInputState, LocalX);
                _injections++;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("clone drive: pump inject failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void OnFixedUpdatePostfix(PlayerLocomotionSubComponent __instance)
    {
        try
        {
            var pointer = __instance.Pointer;
            if (CloneActive && _cloneLocoPtr != IntPtr.Zero && pointer == _cloneLocoPtr)
            {
                Inject(_cloneLocoState, _cloneInputState, CloneX);
                _injections++;

                // The clone body's active ability is Puppet (it is not a registered player), and a
                // Puppet ignores the locomotion input. Force the matching Walk/Run/Idle ability
                // through the game's own ability system; the locomotion abilities exist on the
                // clone and play the real Animancer clips. They decay back to Idle, so re-assert
                // while the input bucket is non-idle.
                var magnitude = Mathf.Abs(CloneX);
                var bucket = magnitude < 0.15f ? 0 : magnitude < 0.7f ? 1 : 2; // idle / walk / run
                _fixedUpdatesSinceForce++;
                if (ForceAbility && (bucket != _lastBucket || (bucket != 0 && _fixedUpdatesSinceForce >= 15)))
                {
                    var action = bucket == 0
                        ? EPlayerAction.Idle
                        : bucket == 1
                            ? EPlayerAction.Walk
                            : EPlayerAction.Run;
                    if (_cloneAbilities != null)
                    {
                        _cloneAbilities.ForceSetAbility(action);
                        _forceCalls++;
                    }
                    _lastBucket = bucket;
                    _fixedUpdatesSinceForce = 0;
                }
            }
            else if (LocalActive && _localLocoPtr != IntPtr.Zero && pointer == _localLocoPtr)
            {
                Inject(_localLocoState, _localInputState, LocalX);
                _injections++;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("clone drive: inject failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void AbilitiesLateUpdatePostfix(PlayerAbilitiesSubComponent __instance)
    {
        try
        {
            if (_cloneAbilitiesPtr != IntPtr.Zero && __instance.Pointer == _cloneAbilitiesPtr)
                _cloneAbilityUpdates++;
        }
        catch (Exception)
        {
            // diagnostics only
        }
    }

    private static void Inject(PlayerLocomotionStateInfo? locoState, PlayerInputStateInfo? inputState, float x)
    {
        var stick = new Vector2(x, 0f);
        if (locoState != null) locoState.ProcessedInputNotLocked = stick;
        if (inputState != null)
        {
            inputState.m_movementInput = stick;
            inputState.m_isInputLocked = false;
        }
    }

    public static void CacheClone(GameObject clone, PlayerComponent component)
    {
        try
        {
            var loco = component.PlayerLocomotion;
            var input = component.PlayerInput;
            var anim = component.PlayerAnimation;
            if (loco == null || input == null)
            {
                _cache = "clone missing locomotion/input component";
                _cloneLocoPtr = IntPtr.Zero;
                return;
            }
            _cloneLoco = loco;
            _cloneLocoPtr = loco.Pointer;
            _cloneLocoState = loco.StateInfo;
            _cloneInputState = input.StateInfo;
            _cloneAnimation = anim;
            _cloneAnimState = anim?.StateInfo;
            try
            {
                _cloneAbilities = component.PlayerAbilities;
                if (_cloneAbilities != null)
                {
                    _cloneAbilitiesPtr = _cloneAbilities.Pointer;
                    _cloneAbilitiesState = _cloneAbilities.StateInfo;
                }
            }
            catch (Exception ex)
            {
                Diag.Log("clone drive: abilities cache failed: " + ex.GetType().Name);
            }
            _cache = "clone cached (loco+input" + (anim != null ? "+anim" : "") + ")";
            Diag.Log("clone drive: " + _cache);
        }
        catch (Exception ex)
        {
            _cache = "clone cache failed: " + ex.GetType().Name + ": " + ex.Message;
            Diag.Log("clone drive: " + _cache);
        }
    }

    public static void CacheLocal(PlayerComponent component)
    {
        try
        {
            var loco = component.PlayerLocomotion;
            var input = component.PlayerInput;
            if (loco == null || input == null) return;
            _localLocoPtr = loco.Pointer;
            _localLocoState = loco.StateInfo;
            _localInputState = input.StateInfo;
            try { _localAnimState = component.PlayerAnimation?.StateInfo; }
            catch (Exception) { _localAnimState = null; }
            try
            {
                var abilities = component.PlayerAbilities;
                _localAbilitiesPtr = abilities?.Pointer ?? IntPtr.Zero;
                _localAbilitiesState = abilities?.StateInfo;
            }
            catch (Exception) { _localAbilitiesState = null; }
        }
        catch (Exception ex)
        {
            Diag.Log("clone drive: local cache failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Per-frame drive work that touches Unity/Animancer objects; called from the main
    /// thread (NetSession.Tick), not from the physics callback.</summary>
    public static void UpdateFromTick()
    {
        if (!CloneActive) return;
        var magnitudeNow = Mathf.Abs(CloneX);
        var bucketNow = magnitudeNow < 0.15f ? 0 : magnitudeNow < 0.7f ? 1 : 2;
        if (PlayAnimation && _cloneAnimation != null && bucketNow != _animationBucket)
            Diag.Log("drive tick bucket=" + bucketNow + " x=" + CloneX.ToString("F2"));
        if (PlayAnimation && _cloneAnimation != null)
        {
            var magnitude = magnitudeNow;
            var bucket = bucketNow;
            if (bucket != _animationBucket)
            {
                var anim = bucket == 0
                    ? Alkawa.GameSystems.EPlayerAnims.Idle
                    : bucket == 1
                        ? Alkawa.GameSystems.EPlayerAnims.Walk
                        : Alkawa.GameSystems.EPlayerAnims.Run;
                Diag.Log("clone anim play start -> " + anim + " bucket=" + bucket);
                try
                {
                    var started = Environment.TickCount64;
                    _cloneAnimation.Play(anim, null, 0f, -1f);
                    var elapsed = Environment.TickCount64 - started;
                    Diag.Log("clone anim -> " + anim + " (" + elapsed + " ms)");
                }
                catch (Exception ex)
                {
                    Diag.Log("clone anim play failed: " + ex.GetType().Name + ": " + ex.Message);
                }
                _animationBucket = bucket;
            }
        }
        if (MirrorFacing) ApplyFacing();

        // Non-locomotion remote animations (jumps, dodges, attacks) play once on the clone.
        // Locomotion values stay on the moveX bucket above; transitions (18..56) are left alone.
        if (PlayAnimation && _cloneAnimation != null && RemoteAnim != 255)
        {
            var anim = (Alkawa.GameSystems.EPlayerAnims)RemoteAnim;
            var value = (int)anim;
            var oneShot = value <= 17 || value >= 57;
            if (!oneShot)
            {
                _lastRemoteAnim = RemoteAnim;
            }
            else if (RemoteAnim != _lastRemoteAnim)
            {
                _lastRemoteAnim = RemoteAnim;
                try
                {
                    _cloneAnimation.Play(anim, null, 0f, -1f);
                    Diag.Log("clone remote anim -> " + anim);
                }
                catch (Exception ex)
                {
                    Diag.Log("clone remote anim failed: " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }
    }

    /// <summary>Drop cached clone references after a scene change (they are about to be destroyed).</summary>
    public static void InvalidateCache()
    {
        _cloneLoco = null;
        _cloneLocoPtr = IntPtr.Zero;
        _cloneLocoState = null;
        _cloneInputState = null;
        _cloneAnimation = null;
        _cloneAnimState = null;
        _cloneAbilities = null;
        _cloneAbilitiesPtr = IntPtr.Zero;
        _cloneAbilitiesState = null;
        _animationBucket = -2;
        _lastBucket = -1;
        _appliedFacing = 0;
        _lastRemoteAnim = -1;
        _cache = "clone cache invalidated (scene change)";
    }

    public static void Reset()
    {
        CloneActive = false;
        LocalActive = false;
        CloneX = 0f;
        LocalX = 0f;
        _injections = 0;
        _lastBucket = -1;
        _animationBucket = -2;
        _appliedFacing = 0;
        FaceSide = 0;
        _lastRemoteAnim = -1;
        _forceCalls = 0;
    }

    /// <summary>Mirrors the clone's skeleton and updates its serialized facing without calling
    /// ForceFacing (which crashed a receiver probe). Called once per network tick.</summary>
    public static void ApplyFacing()
    {
        if (!MirrorFacing) return;
        if (FaceSide == 0 || _cloneLocoState == null) return;
        if (FaceSide == _appliedFacing) return;
        try
        {
            // Only drive the skeletal mirror here. Writing LocomotionStateInfo.CharacterFacing
            // directly is a suspected crash source (it can fire facing-change delegates).
            var mirror = _cloneLocoState.m_MirrorSystem;
            if (mirror == null)
            {
                _appliedFacing = FaceSide;
                return;
            }
            mirror.Mirror = FaceSide < 0;
            _appliedFacing = FaceSide;
            Diag.Log("clone facing mirror -> " + mirror.Mirror);
        }
        catch (Exception ex)
        {
            Diag.Log("clone facing failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public static string Describe()
    {
        var parts = new System.Text.StringBuilder();
        parts.Append("drive=").Append(CloneActive ? "on" : "off")
             .Append(" cloneX=").Append(CloneX.ToString("F2"))
             .Append(" localDrive=").Append(LocalActive ? "on" : "off")
             .Append(' ').Append(_cache);
        try
        {
            if (_cloneAnimState != null)
                parts.Append(" currentAnim=").Append(_cloneAnimState.m_currentAnim);
            if (_localAnimState != null)
                parts.Append(" localAnim=").Append(_localAnimState.m_currentAnim);
            if (_localAbilitiesState != null)
            {
                parts.Append(" localAbility=").Append(AbilityName(_localAbilitiesState.m_ability));
                parts.Append(" localLocoAbility=").Append(AbilityName(_localAbilitiesState.m_locomotionAbility));
            }
            parts.Append(" abilityUpdates=").Append(_cloneAbilityUpdates).Append(" forceCalls=").Append(_forceCalls);
            if (_cloneAbilitiesState != null)
            {
                parts.Append(" ability=").Append(AbilityName(_cloneAbilitiesState.m_ability));
                parts.Append(" locoAbility=").Append(AbilityName(_cloneAbilitiesState.m_locomotionAbility));
            }
            if (_cloneInputState != null) parts.Append(" inputLocked=").Append(_cloneInputState.m_isInputLocked);
            if (_cloneLocoState != null) parts.Append(" cutscene=").Append(_cloneLocoState.IsInCutSceneLoco);
            if (_cloneLocoState != null)
            {
                parts.Append(" facing=").Append(_cloneLocoState.CharacterFacing);
                parts.Append(" mirror=").Append(_cloneLocoState.m_MirrorSystem != null ? _cloneLocoState.m_MirrorSystem.Mirror : false);
                parts.Append(" processed=").Append(_cloneLocoState.ProcessedInputNotLocked.x.ToString("F2"));
            }
        }
        catch (Exception ex)
        {
            parts.Append(" stateRead=").Append(ex.GetType().Name);
        }
        return parts.ToString();
    }

    public static string RuntimeClassName(object? value)
    {
        if (value == null) return "null";
        try
        {
            var cls = IL2CPP.il2cpp_object_get_class(((Il2CppObjectBase)value).Pointer);
            return Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(cls)) ?? "<unnamed>";
        }
        catch (Exception ex) { return "<" + ex.GetType().Name + ">"; }
    }

    private static string AbilityName(Alkawa.Gameplay.Controller.AbilitySystem.Ability? ability)
    {
        if (ability == null) return "null";
        try
        {
            var cls = IL2CPP.il2cpp_object_get_class(ability.Pointer);
            var name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(cls));
            return name ?? "<unnamed>";
        }
        catch (Exception ex) { return "<" + ex.GetType().Name + ">"; }
    }
}
















