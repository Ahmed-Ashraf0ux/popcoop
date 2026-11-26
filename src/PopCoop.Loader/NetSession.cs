using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Alkawa.Engine;
using Alkawa.Gameplay;
using Alkawa.Gameplay.Player.Components;
using Il2CppInterop.Runtime;
using PopCoop.Core;
using PopCoop.Net;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Two-peer co-op over the NetPeer transport. Each machine owns its own hero and streams its
/// transform plus its locomotion input; the other hero is the cloned body, interpolated toward the
/// last snapshot and driven by injecting the peer's stick value into the clone's own locomotion
/// state machine (see <see cref="CloneDrive"/>), so it walks/runs/faces like a real player.
/// </summary>
internal static class NetSession
{
    private static NetPeer? _peer;
    private static PlayerState _remote;
    private static long _lastRemoteTicks;
    private static uint _seq;

    /// <summary>When on, the remote clone is driven from the peer's movement input.</summary>
    public static bool AnimSync = true;

    /// <summary>When on, additionally force facing on the clone when the peer turns. Off by
    /// default: the P1 input path makes the game's own ability handle facing; this is a fallback.</summary>
    public static bool FacingSync = true;

    /// <summary>When on, local world interactions are forwarded to the peer.</summary>
    public static bool InteractionSync = true;

    /// <summary>Test harness input signal (the `walk`/`testwalk` commands): treated as local stick
    /// input so an automated walk produces a locomotion signal for the other client.</summary>
    public static float TestMoveX;

    public static string Status { get; private set; } = "offline";

    /// <summary>Raised when the peer asks us to apply a world interaction.</summary>
    public static event Action<InteractionState>? InteractionReceived;

    /// <summary>When on, the host streams nearby enemy transforms every few ticks.</summary>
    public static bool StreamEnemies { get; set; }

    /// <summary>Test harness: stream three synthetic enemy positions instead of real AI.</summary>
    public static bool FakeEnemies { get; set; }

    private static int _enemyTick;
    private static int _actorTick;
    private static readonly Dictionary<ulong, ActorState> _remoteActors = new();
    private static int _remoteActorFrames;
    private static int _actorFramesSent;
    private static DateTime _lastActorFrameAt;

    /// <summary>When on, the host streams real nearby AI actors (key, transform, health).</summary>
    public static bool StreamActors { get; set; } = true;

    /// <summary>Flag-gated hit events: report local AI hp drops as <see cref="CombatEvent"/>s and
    /// apply the peer's hits through the position-matched actor path. Off by default; live damage
    /// is not proven on this lane.</summary>
    public static bool HitEventsEnabled { get; set; } =
        Environment.GetEnvironmentVariable("POPCOOP_HIT_EVENTS") == "1";

    private static readonly ConcurrentQueue<CombatEvent> PendingCombat = new();
    private static readonly Dictionary<ulong, float> _lastActorHp = new();
    private static readonly Dictionary<ulong, uint> _combatSeq = new();
    private static readonly CombatAuthority _hitAuthority = new();
    private static readonly CombatTrace _combatTrace = new(CombatTrace.DefaultCapacity);
    private static ulong _peerAttackerKey;
    private static int _combatSent;
    private static int _combatApplied;
    private static int _combatDropped;
    private const int MaxPendingCombat = 256;

    /// <summary>Test-only mutation twin (QA lane): overwrite local HP with the remote value even
    /// when it is higher, breaking lower-HP-wins. Off by default; the QA enemy-damage gate must
    /// then fail. Read from the environment so shipping behaviour is unchanged.</summary>
    public static bool MutantHpOverwrite { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_HP_OVERWRITE") == "1";

    /// <summary>Test-only mutation twin (QA lane): one remote death hides every position-matched
    /// local AI instead of only the died key. Off by default; the QA enemy-damage gate must then
    /// fail.</summary>
    public static bool MutantDeathAll { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_DEATH_ALL") == "1";

    /// <summary>Diagnostic: apply remote HP/death but do not SetActive(false) any local AI.
    /// Used to test whether the hide is what makes the connected pair exit with code 3.</summary>
    public static bool NoActorHide { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_ACTOR_HIDE") == "1";

    /// <summary>Diagnostic control: skip the remote actor apply entirely.</summary>
    public static bool NoActorApply { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_NO_ACTOR_APPLY") == "1";

    /// <summary>Test harness: stream synthetic actor samples when no reachable combat level is
    /// available, to exercise the actor wire end-to-end.</summary>
    public static bool FakeActors { get; set; }

    public static string ActorStatus()
    {
        lock (_remoteActors)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("actors: sentFrames=").Append(_actorFramesSent)
              .Append(" remoteFrames=").Append(_remoteActorFrames)
              .Append(" remoteActors=").Append(_remoteActors.Count)
              .Append(" lastAge=").Append(_lastActorFrameAt == default
                  ? "never"
                  : ((DateTime.UtcNow - _lastActorFrameAt).TotalSeconds).ToString("F1") + "s");
            var n = 0;
            foreach (var pair in _remoteActors)
            {
                if (n >= 5) break;
                var a = pair.Value;
                sb.Append("\n  key=0x").Append(a.Key.ToString("X16"))
                  .Append(" pos=").Append(a.X.ToString("F1")).Append(',').Append(a.Y.ToString("F1"))
                  .Append(" hp=").Append(a.HpRatio.ToString("F2"))
                  .Append(" alive=").Append(a.Alive);
                n++;
            }
            return sb.ToString();
        }
    }

    /// <summary>Hit-event counters for the `net` status line.</summary>
    public static string CombatStatus()
    {
        return $"combat={(HitEventsEnabled ? "on" : "off")}" +
               $" combatSent={Volatile.Read(ref _combatSent)}" +
               $" combatApplied={Volatile.Read(ref _combatApplied)}" +
               $" combatDropped={Volatile.Read(ref _combatDropped)}" +
               $" combatPending={PendingCombat.Count}" +
               $" combatTrace={_combatTrace.Count}/{_combatTrace.Capacity}";
    }

    /// <summary>Recent combat decisions, oldest first: epoch/seq, keys, position, hp before/after
    /// and the reason. An accepted stale or a double apply shows up as a reason on the line.</summary>
    public static string CombatLog()
    {
        var records = _combatTrace.Snapshot();
        var sb = new System.Text.StringBuilder();
        sb.Append("combatlog ").Append(records.Length).Append(" record(s)");
        foreach (var record in records)
        {
            sb.Append("\n  ep=").Append(record.Epoch)
              .Append(" seq=").Append(record.Seq)
              .Append(" actor=0x").Append(record.ActorKey.ToString("X16"))
              .Append(" atk=0x").Append(record.AttackerKey.ToString("X16"))
              .Append(" pos=").Append(record.X.ToString("F1")).Append(',')
              .Append(record.Y.ToString("F1")).Append(',')
              .Append(record.Z.ToString("F1"))
              .Append(" hp=").Append(record.HpBefore.ToString("F2")).Append("->")
              .Append(record.HpAfter.ToString("F2"))
              .Append(' ').Append(record.Outcome);
        }
        return sb.ToString();
    }
    private static readonly DateTime _startedAt = DateTime.UtcNow;
    public static int LastEnemyCount { get; private set; }

    private static GameObject? _cloneGo;
    private static Rigidbody? _cloneBody;
    private static readonly ConcurrentQueue<InteractionState> PendingInteractions = new();

    // Gameplay interactions touch scene objects, so they wait for the same stable window as the
    // rest of Tick's game work (see the deferred drain below). Level actions are network-only and
    // still run immediately.
    private static readonly List<InteractionState> DeferredInteractions = new();
    private const int MaxDeferredInteractions = 64;

    /// <summary>Test-only mutation twin (QA lane): apply queued gameplay interactions in step 5
    /// even before the stable window instead of deferring them. Off by default.</summary>
    public static bool MutantInteractEarly { get; } =
        Environment.GetEnvironmentVariable("POPCOOP_MUTANT_INTERACT_EARLY") == "1";

    private static float _remoteMoveX;
    private static byte _remoteAnim = 255;
    private static bool _localAliveReported = true;
    private static float _lastSentMoveX;
    private static long _rxCount;
    private static float _lastLoggedSent = -2f;
    private static float _lastLoggedRx = -2f;
    private static float _lastLoggedDriveX;
    private static int _lastConnectionEpoch = -1;
    private static string _lastLevelScene = "";
    private static bool _levelSceneInitialized;
    private static string _lastHeartbeatScene = "";
    private static DateTime _lastHeartbeatAt;
    private static DateTime _localLevelChangeUntil;
    private static string? _autoJoinHost;
    private static int _autoJoinPort;
    private static DateTime _nextRejoinAt;
    private static int _rejoinAttempts;
    private static DateTime _connectStartedAt;
    private static int _actorApplyTick;
    // Remote actor keys whose death has already been applied to a local AI (one-shot per session).
    private static readonly HashSet<ulong> _appliedDeathKeys = new();
    // Local AI keys seen at zero HP, so a locally killed enemy still shows its death animation
    // briefly before it is hidden.
    private static readonly Dictionary<ulong, DateTime> _zeroHpSince = new();

    /// <summary>Mark that this client started a local level transition; host level notifications
    /// must not override it while it is in flight (the client sends a request once it lands).</summary>
    public static void NoteLocalLevelLoad(double seconds = 20.0)
    {
        _localLevelChangeUntil = DateTime.UtcNow.AddSeconds(seconds);
    }

    public static bool LocalLevelChangePending => DateTime.UtcNow < _localLevelChangeUntil;
    private static DateTime _suppressLevelNotifyUntil;
    private static string _lastTickScene = "";
    private static PlayerComponent? _cachedLocal;
    private static int _stableTicks;
    internal static readonly float DtCeiling = ReadDtCeiling();

    private static float ReadDtCeiling()
    {
        var raw = Environment.GetEnvironmentVariable("POPCOOP_DT_CEILING");
        if (float.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 0.15f)
        {
            return value;
        }
        return 0.75f;
    }

    private static string _lastKnownLevelScene = "";
    private static bool _stateReplayPending;

    /// <summary>Suppress our own level-change notification while a remote level load is applied
    /// (prevents host/client notification ping-pong).</summary>
    public static void SuppressLevelNotify(double seconds = 30.0)
    {
        _suppressLevelNotifyUntil = DateTime.UtcNow.AddSeconds(seconds);
        Diag.Log($"level sync: notify suppressed for {seconds:F0}s");
    }

    public static bool IsHost => _peer?.IsHost ?? false;
    public static bool HasPeer => _peer != null;

    /// <summary>Connection epoch of the live peer, 0 when offline. Bumped by the transport on
    /// every reconnect; the story log uses it as its world epoch.</summary>
    internal static int ConnectionEpochForStory => _peer?.ConnectionEpoch ?? 0;

    /// <summary>The local hero, for subsystems that need a per-frame field read.</summary>
    internal static PlayerComponent? LocalPlayerForStory() => LocalPlayer();
    private static float _lastFacing;

    private static readonly ConcurrentQueue<StoryEffect[]> PendingStory = new();
    private static readonly ConcurrentQueue<uint> PendingStoryReset = new();
    private static readonly ConcurrentQueue<byte[]> PendingSaveMeta = new();

    public static bool Host(int port)
    {
        Stop();
        try
        {
            _peer = NetPeer.Host(port, Plugin.Fingerprint, OnRemote);
            _peer.InteractionReceived += OnInteraction;
            _peer.ActorsReceived += OnActors;
            _peer.CombatReceived += OnCombat;
            _peer.StoryReceived += OnStory;
            _peer.StoryResetReceived += OnStoryReset;
            _peer.SaveMetaReceived += OnSaveMeta;
            Status = "hosting on " + port;

            // Save-content transfer side channel: the host serves its live slot on port+1 so a
            // peer can pull it with `save pull <host> 27016`. A busy port must not fail hosting.
            if (Environment.GetEnvironmentVariable("POPCOOP_SAVE_SERVE") != "0" && port < 65535)
            {
                var serve = SaveTransferService.Start(port + 1);
                Diag.Log("save transfer on host: " + serve.Detail);
            }
            return true;
        }
        catch (Exception ex)
        {
            Status = "host failed: " + ex.Message;
            return false;
        }
    }

    public static bool Join(string host, int port)
    {
        Stop(keepAutoJoin: true);
        _autoJoinHost = host;
        _autoJoinPort = port;
        _nextRejoinAt = DateTime.UtcNow.AddSeconds(2);
        _rejoinAttempts = 0;
        return Connect(host, port);
    }

    private static bool Connect(string host, int port)
    {
        _connectStartedAt = DateTime.UtcNow;
        try
        {
            _peer = NetPeer.Join(host, port, Plugin.Fingerprint, OnRemote);
            _peer.InteractionReceived += OnInteraction;
            _peer.ActorsReceived += OnActors;
            _peer.CombatReceived += OnCombat;
            _peer.StoryReceived += OnStory;
            _peer.StoryResetReceived += OnStoryReset;
            _peer.SaveMetaReceived += OnSaveMeta;
            Status = "joining " + host + ":" + port;
            return true;
        }
        catch (Exception ex)
        {
            Status = "join failed: " + ex.Message;
            return false;
        }
    }

    public static void Stop() => Stop(keepAutoJoin: false);

    private static void Stop(bool keepAutoJoin)
    {
        _peer?.Dispose();
        _peer = null;
        _lastRemoteTicks = 0;
        _lastConnectionEpoch = -1;
        DeferredInteractions.Clear();
        _appliedDeathKeys.Clear();
        _zeroHpSince.Clear();
        _lastActorHp.Clear();
        _combatSeq.Clear();
        _peerAttackerKey = 0;
        while (PendingCombat.TryDequeue(out _)) { }
        while (PendingStory.TryDequeue(out _)) { }
        while (PendingStoryReset.TryDequeue(out _)) { }
        while (PendingSaveMeta.TryDequeue(out _)) { }
        StorySync.ResetOnStop();
        ConversationSync.Reset();
        ConversationChoiceSync.Reset();
        CloneDrive.Reset();
        RemoteEnemies.Reset();
        SaveTransferService.Stop();
        Status = "offline";
        if (keepAutoJoin) return;
        _autoJoinHost = null;
        _rejoinAttempts = 0;
        _localAliveReported = true;
    }

    /// <summary>
    /// Client-side auto-reconnect. The join target is remembered; a silent or dropped host is
    /// retried with a short backoff so the peers recover from a disconnect (including the
    /// connected-session exit, when only one side survives) without a person typing `net join`.
    /// Pure network work: safe in any scene and before the stability gate.
    /// </summary>
    private static void TickReconnect()
    {
        if (_autoJoinHost == null) return;
        var now = DateTime.UtcNow;
        var peer = _peer;
        if (peer != null)
        {
            if (peer.Rejected)
            {
                // Fingerprint mismatch will not fix itself; stop retrying and keep the message.
                Status = "rejected: build fingerprint mismatch";
                Stop();
                return;
            }
            if (peer.Connected)
            {
                if (_rejoinAttempts != 0)
                {
                    _rejoinAttempts = 0;
                    Diag.Log("reconnect: connection restored");
                }
                var last = Interlocked.Read(ref _lastRemoteTicks);
                var silentFor = last != 0
                    ? (now - new DateTime(last)).TotalSeconds
                    : (now - _connectStartedAt).TotalSeconds;
                if (silentFor <= 10) return;
                Diag.Log($"reconnect: peer silent {silentFor:F0}s, retrying");
                Stop(keepAutoJoin: true);
            }
            else
            {
                if ((now - _connectStartedAt).TotalSeconds < 5) return; // handshake in flight
                Diag.Log("reconnect: handshake timed out, retrying");
                Stop(keepAutoJoin: true);
            }
        }
        if (now < _nextRejoinAt) return;
        _rejoinAttempts++;
        var delay = _rejoinAttempts <= 1 ? 2 : _rejoinAttempts <= 3 ? 5 : 10;
        _nextRejoinAt = now.AddSeconds(delay);
        Diag.Log($"reconnect: attempt {_rejoinAttempts} to {_autoJoinHost}:{_autoJoinPort}");
        Connect(_autoJoinHost, _autoJoinPort);
    }

    /// <summary>
    /// Host-authoritative enemy deaths: for every actor the host reports dead, find the local AI at
    /// the same place (actor keys differ across peers for spawned enemies, so position is the only
    /// shared signal), zero its HP and hide it. Runs in the stable window only.
    /// </summary>
    /// <summary>
    /// Applies the peer's actor states to local AI. Deaths and damage are matched by position
    /// (spawned-enemy keys differ across peers). Both peers run this: the host applies the client's
    /// damage, the client applies the host's, and each takes the lower HP so either player's hit
    /// sticks and HP never heals across the wire. Runs in the stable window only.
    /// </summary>
    private static void ApplyRemoteActorStates()
    {
        List<ActorState>? remoteStates = null;
        lock (_remoteActors)
        {
            foreach (var actor in _remoteActors.Values)
            {
                if (!actor.Alive && _appliedDeathKeys.Contains(actor.Key)) continue;
                (remoteStates ??= new List<ActorState>()).Add(actor);
            }
        }
        if (remoteStates == null) return;

        ScanLocalActors(out var local, out var byKey);
        if (local.Count == 0) return;

        var remoteByKey = new Dictionary<ulong, ActorState>(remoteStates.Count);
        var remote = new List<ActorPoint>(remoteStates.Count);
        var anyRemoteDeath = false;
        foreach (var actor in remoteStates)
        {
            remoteByKey[actor.Key] = actor;
            remote.Add(new ActorPoint(actor.Key, actor.X, actor.Y, actor.Z));
            if (!actor.Alive) anyRemoteDeath = true;
        }

        // Test-only twin: one remote death hits every position-matched local AI instead of only
        // the died key. Default off.
        var mutantDeathAll = MutantDeathAll && anyRemoteDeath;

        foreach (var match in ActorMatcher.Match(remote, local, 4f))
        {
            if (!byKey.TryGetValue(match.LocalKey, out var ai)) continue;
            if (!remoteByKey.TryGetValue(match.RemoteKey, out var state)) continue;
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null) continue;
            try
            {
                var info = ai.AIHealthStateInfo;
                if (info == null) continue;
                if (mutantDeathAll || !state.Alive)
                {
                    if (!MutantDeathAll && !_appliedDeathKeys.Add(state.Key)) continue;
                    info.m_CurrentHP = 0;
                    if (!NoActorHide && go.activeInHierarchy) go.SetActive(false);
                    Diag.Log($"actor death applied local=0x{match.LocalKey:X16} remote=0x{match.RemoteKey:X16} d={match.Distance:F1} hide={(NoActorHide ? "off" : "on")}");
                    continue;
                }
                // Damage only: take the lower HP, never heal from the peer's higher value.
                var max = info.m_MaxHP;
                if (max <= 0) continue;
                var target = HpMerge.Pick(
                    info.m_CurrentHP,
                    (int)System.Math.Round(state.HpRatio * max),
                    MutantHpOverwrite);
                if (target < info.m_CurrentHP || MutantHpOverwrite)
                {
                    var before = info.m_CurrentHP;
                    info.m_CurrentHP = target;
                    Diag.Log($"actor hp applied local=0x{match.LocalKey:X16} {before}->{target}/{max} " +
                             $"remote=0x{match.RemoteKey:X16} hp={state.HpRatio:F2}");
                }
                // Host-authoritative position: the client pulls its local AI toward the host's
                // sample so both screens show the same enemy. The host ignores client positions.
                if (!(_peer?.IsHost ?? false))
                {
                    var targetPos = new UnityEngine.Vector3(state.X, state.Y, state.Z);
                    var current = go.transform.position;
                    if (UnityEngine.Vector3.Distance(current, targetPos) > 0.25f)
                        go.transform.position = UnityEngine.Vector3.Lerp(current, targetPos, 0.35f);
                    var euler = go.transform.eulerAngles;
                    go.transform.eulerAngles = new UnityEngine.Vector3(
                        euler.x, UnityEngine.Mathf.LerpAngle(euler.y, state.Yaw, 0.35f), euler.z);
                }
            }
            catch (Exception) { /* a dying AI can lose its state mid-frame; next tick retries */ }
        }

        // Local hp-zero sweep: after the game's death animation has had a moment, hide an enemy
        // this peer killed itself (the other peer learns about it through the actor wire, but a
        // hidden actor is no longer streamed, so the killer's side must hide its own copy).
        var now = DateTime.UtcNow;
        var present = new HashSet<ulong>();
        foreach (var pair in byKey)
        {
            try
            {
                var info = pair.Value.AIHealthStateInfo;
                if (info == null || info.m_CurrentHP > 0)
                {
                    _zeroHpSince.Remove(pair.Key);
                    continue;
                }
                present.Add(pair.Key);
                if (!_zeroHpSince.TryGetValue(pair.Key, out var since))
                {
                    _zeroHpSince[pair.Key] = now;
                    continue;
                }
                if ((now - since).TotalSeconds < 2.0) continue;
                var go = ((UnityEngine.MonoBehaviour)pair.Value).gameObject;
                if (!NoActorHide && go != null && go.activeInHierarchy)
                {
                    go.SetActive(false);
                    Diag.Log($"actor local death hidden key=0x{pair.Key:X16}");
                }
            }
            catch (Exception) { }
        }
        if (_zeroHpSince.Count > 0)
        {
            foreach (var key in new List<ulong>(_zeroHpSince.Keys))
                if (!present.Contains(key)) _zeroHpSince.Remove(key);
        }
    }

    /// <summary>
    /// One scan of the local AI actors, keyed the same way for the actor stream, the remote apply
    /// path and the hit-event path. Position match keys must be identical on all three paths or a
    /// hit can match a body the actor wire named differently.
    /// </summary>
    private static void ScanLocalActors(
        out List<ActorPoint> points,
        out Dictionary<ulong, Alkawa.Gameplay.AIComponent> byKey)
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        points = new List<ActorPoint>(found.Length);
        byKey = new Dictionary<ulong, Alkawa.Gameplay.AIComponent>(found.Length);
        foreach (var o in found)
        {
            var ai = o.Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null || !go.activeInHierarchy) continue;
            var p = go.transform.position;
            var key = EntityKey.StaticFor(scene, Interactables.ScenePath(go) + "#" + go.GetInstanceID());
            points.Add(new ActorPoint(key, p.x, p.y, p.z));
            byKey[key] = ai;
        }
    }

    /// <summary>The local side's stable attacker id, stamped on our hits so the peer can reject our
    /// echo. Instance ids differ per process (a local player key collided across peers on the first
    /// live run), so this is the role, not an entity key: 1 = host, 2 = client.</summary>
    private static ulong LocalAttackerKey()
    {
        if (LocalPlayer() == null) return 0;
        return IsHost ? 1UL : 2UL;
    }

    /// <summary>Queue combat events from the receive thread; the stable-window drain applies them
    /// and every decision leaves one record in the trace.</summary>
    private static void OnCombat(CombatEvent[] events)
    {
        foreach (var combatEvent in events)
        {
            // Queue overflow during a long load: drop the oldest; the trace still sees the rest.
            if (PendingCombat.Count >= MaxPendingCombat) PendingCombat.TryDequeue(out _);
            PendingCombat.Enqueue(combatEvent);
        }
    }

    /// <summary>
    /// Drains queued hit events in the stable window only. Ownership rules (actor-ownership.md):
    /// the host owns AI and applies the client's reported hits; the hitter owns its own hit and
    /// stamps the attacker key; our own echo, an unstamped/third-party attacker, a stale epoch and
    /// a duplicate seq are dropped. Position matching is the cross-peer actor identity.
    /// </summary>
    private static void DrainCombat()
    {
        if (PendingCombat.IsEmpty) return;

        List<ActorPoint>? local = null;
        Dictionary<ulong, Alkawa.Gameplay.AIComponent>? byKey = null;
        Dictionary<ulong, float>? hpByKey = null;
        var localAttacker = 0UL;

        while (PendingCombat.TryDequeue(out var combatEvent))
        {
            if (!HitEventsEnabled)
            {
                Interlocked.Increment(ref _combatDropped);
                continue;
            }
            try
            {
                if (local == null)
                {
                    ScanLocalActors(out var points, out var actors);
                    local = points;
                    byKey = actors;
                    localAttacker = LocalAttackerKey();
                    hpByKey = new Dictionary<ulong, float>(actors.Count);
                    foreach (var pair in actors)
                    {
                        try
                        {
                            var info = pair.Value.AIHealthStateInfo;
                            if (info != null) hpByKey[pair.Key] = info.m_hpRatio;
                        }
                        catch (Exception) { }
                    }
                }

                // Learn the peer's attacker key from its first hit; the transport is one peer.
                if (_peerAttackerKey == 0 && combatEvent.AttackerKey != 0 &&
                    combatEvent.AttackerKey != localAttacker)
                    _peerAttackerKey = combatEvent.AttackerKey;

                var result = HitEventAuthority.Apply(
                    _hitAuthority,
                    new ReportedHit(
                        combatEvent.AttackerKey, combatEvent.X, combatEvent.Y, combatEvent.Z,
                        combatEvent.Damage, combatEvent.HpRatio, combatEvent.Alive,
                        combatEvent.Epoch, combatEvent.Seq),
                    local,
                    hpByKey!,
                    localAttacker,
                    _peerAttackerKey);

                var before = result.LocalKey != 0 && hpByKey!.TryGetValue(result.LocalKey, out var beforeHp)
                    ? beforeHp
                    : 0f;

                if (result.Outcome == ReportedHitOutcome.Applied ||
                    result.Outcome == ReportedHitOutcome.Corrected)
                {
                    var wrote = false;
                    var writtenHp = result.HpRatio;
                    if (byKey != null && byKey.TryGetValue(result.LocalKey, out var ai))
                    {
                        var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
                        var info = ai.AIHealthStateInfo;
                        var max = info?.m_MaxHP ?? 0;
                        if (go != null && info != null && max > 0)
                        {
                            info.m_CurrentHP = (int)System.Math.Round(result.HpRatio * max);
                            writtenHp = info.m_hpRatio;
                            // Remember the value we wrote: our next scan must not report it as a new
                            // local hp drop and echo it back to the peer.
                            _lastActorHp[result.LocalKey] = writtenHp;
                            if (!result.Alive && !NoActorHide && go.activeInHierarchy) go.SetActive(false);
                            wrote = true;
                        }
                    }
                    if (wrote)
                    {
                        hpByKey![result.LocalKey] = writtenHp;
                        Interlocked.Increment(ref _combatApplied);
                    }
                    else
                    {
                        Interlocked.Increment(ref _combatDropped);
                    }
                }
                else
                {
                    Interlocked.Increment(ref _combatDropped);
                }

                _combatTrace.Record(new CombatTraceRecord(
                    result.LocalKey != 0 ? result.LocalKey : combatEvent.Key,
                    combatEvent.AttackerKey, combatEvent.Epoch, combatEvent.Seq,
                    combatEvent.X, combatEvent.Y, combatEvent.Z,
                    before, result.HpRatio, result.Outcome));
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _combatDropped);
                Diag.Log("combat apply failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Sends a death/respawn visibility action when the local player's HP crosses zero. Display
    /// only: the peer hides or shows the cloned body; no shared health pool.
    /// </summary>
    private static void PollLocalAlive(NetPeer peer)
    {
        var local = _cachedLocal;
        if (local == null) return;
        bool alive;
        try
        {
            var info = local.PlayerHealth?.StateInfo;
            if (info == null) return;
            alive = info.m_CurrentHP > 0;
        }
        catch (Exception) { return; }
        if (alive == _localAliveReported) return;
        _localAliveReported = alive;
        peer.SendInteraction(0, (byte)(alive ? 19 : 18), 0);
        Diag.Log("player state: local " + (alive ? "alive" : "dead") + " sent");
    }

    /// <summary>Hide or show the cloned body. Uses the cached reference because FindClone()
    /// only sees active objects and therefore cannot find a hidden clone.</summary>
    public static bool SetCloneVisible(bool visible)
    {
        var clone = _cloneGo;
        if (clone == null) clone = CommandRouter.FindClone();
        if (clone == null) return false;
        _cloneGo = clone;
        clone.SetActive(visible);
        return true;
    }

    /// <summary>Send a door/lever/pickup interaction to the peer. False when not connected.
    /// Player-action and chest-request packets are sent three times: the receiver's 10 s key
    /// dedupe drops duplicates, so a single lost datagram no longer loses the action. Level,
    /// portal and state-replay packets stay single.</summary>
    public static bool SendInteraction(ulong key, byte action, int value)
    {
        var peer = _peer;
        if (peer is null || !peer.Connected) return false;
        var copies = action is 1 or 2 or 15 or 18 or 19 or 20 or 21 or 22 or 23 or 24 or 25 ? 3 : 1;
        peer.SendInteraction(key, action, value, copies);
        return true;
    }

    public static bool SendStoryEffects(StoryEffect[] effects)
    {
        var peer = _peer;
        if (peer is null || !peer.Connected || effects is null || effects.Length == 0) return false;
        peer.SendStoryEffects(effects, copies: 2);
        return true;
    }

    public static bool SendStoryReset(uint resumeSeq)
    {
        var peer = _peer;
        if (peer is null || !peer.Connected) return false;
        peer.SendStoryReset(resumeSeq, copies: 2);
        return true;
    }

    private static void OnStory(StoryEffect[] effects)
    {
        if (PendingStory.Count >= 64) PendingStory.TryDequeue(out _);
        PendingStory.Enqueue(effects);
    }

    private static void OnStoryReset(uint resumeSeq)
    {
        if (PendingStoryReset.Count >= 16) PendingStoryReset.TryDequeue(out _);
        PendingStoryReset.Enqueue(resumeSeq);
    }

    private static void OnSaveMeta(byte[] payload)
    {
        if (PendingSaveMeta.Count >= 16) PendingSaveMeta.TryDequeue(out _);
        PendingSaveMeta.Enqueue(payload);
    }

    private static void DrainStoryAndSaveMeta()
    {
        while (PendingStoryReset.TryDequeue(out var resumeSeq))
            StorySync.ApplyRemoteReset(resumeSeq);
        while (PendingStory.TryDequeue(out var batch))
            StorySync.ApplyRemoteBatch(batch);
        while (PendingSaveMeta.TryDequeue(out var metaPayload))
            SaveAuthoritySync.OnRemoteMetaPayload(metaPayload);
    }

    public static string AnimStatus()
    {
        var fresh = IsRemoteFresh(0.75f);
        return $"animsync={(AnimSync ? "on" : "off")} rx={Interlocked.Read(ref _rxCount)} " +
               $"remoteMoveX={_remoteMoveX:F2} lastSent={_lastSentMoveX:F2} localX={LocalMoveXNow():F2} " +
               $"remoteAnim={(_remoteAnim == 255 ? "?" : ((Alkawa.GameSystems.EPlayerAnims)_remoteAnim).ToString())} " +
               $"testMoveX={TestMoveX:F2} fresh={fresh} | {CloneDrive.Describe()}";
    }

    private static float LocalMoveXNow()
    {
        var local = LocalPlayer();
        return local != null ? LocalMoveX(local) : 0f;
    }

    private static bool IsNetworkOnlyAction(byte action) =>
        action == 12 || action == 14 || action == 16 || action == 18 || action == 19 ||
        action == ConversationSync.LineAction || action == ConversationSync.StopAction ||
        action == Interactables.ConversationTriggerAction || action == ConversationChoiceSync.ChoiceAction;
    private static void ApplyInteraction(InteractionState interaction)
    {
        try
        {
            // Story effects (20) and the story rewind marker (21) are not interactive-element
            // interactions: route them to the effect applier and never to the IE path.
            if (interaction.Action == StorySync.EffectAction || interaction.Action == StorySync.ResetAction)
            {
                StorySync.ApplyRemote(interaction.Action, interaction.Key, interaction.Value);
                return;
            }

            // Dialogue lines and the stop marker run while the game is in a conversation flow.
            if (interaction.Action == ConversationSync.LineAction ||
                interaction.Action == ConversationSync.StopAction)
            {
                ConversationSync.ApplyRemote(interaction.Action, interaction.Key, interaction.Value);
                return;
            }

            // Shared conversation/cutscene playback: replay the same IE logic on this peer.
            if (interaction.Action == Interactables.ConversationTriggerAction)
            {
                Interactables.ApplyConversationTrigger(interaction.Key, interaction.Value);
                return;
            }

            // The host's picked conversation option, applied to this peer's selector.
            if (interaction.Action == ConversationChoiceSync.ChoiceAction)
            {
                ConversationChoiceSync.ApplyRemote(interaction.Key, interaction.Value);
                return;
            }

            InteractionReceived?.Invoke(interaction);
            Interactables.ApplyRemote(interaction);
        }
        catch (Exception ex)
        {
            Diag.Log("interaction apply on main thread failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void OnInteraction(InteractionState state)
    {
        // Called on the NetPeer receive thread: queue it, the game objects are touched on the
        // Unity main thread from Tick().
        PendingInteractions.Enqueue(state);
        Plugin.LogRef?.LogInfo($"interaction key=0x{state.Key:X16} action={state.Action} value={state.Value}");
    }

    private static void OnRemote(PlayerState state)
    {
        // Older packets can overtake newer ones on UDP; keep the newest. A peer that reconnects
        // restarts its sequence at 1, so a snapshot that has been silent for two seconds resets
        // the comparison instead of being treated as stale forever.
        var last = Interlocked.Read(ref _lastRemoteTicks);
        var silent = last == 0 || (DateTime.UtcNow - new DateTime(last)).TotalSeconds > 2;
        if (!silent && state.Seq != 0 && state.Seq <= _remote.Seq) return;
        _remote = state;
        _remoteMoveX = state.MoveX;
        CloneDrive.RemoteAnim = state.Anim;
        _remoteAnim = state.Anim;
        var n = Interlocked.Increment(ref _rxCount);
        if (n <= 3 || Mathf.Abs(state.MoveX - _lastLoggedRx) > 0.05f)
        {
            _lastLoggedRx = state.MoveX;
            Diag.Log($"rx#{n} seq={state.Seq} moveX={state.MoveX:F2} x={state.X:F1}");
        }
        Interlocked.Exchange(ref _lastRemoteTicks, DateTime.UtcNow.Ticks);
    }

    public static void Tick()
    {
        if (Plugin.NoTick) return;

        TickReconnect();

        // 1) Cheap scene read. Everything below this line that touches game objects is gated on a
        //    later stability check.
        var sceneName = SafeSceneName();
        if (sceneName == null) return;

        // 2) Scene-change watchdog. World streaming can activate streamed sub-scenes whose name is
        //    not a real level; only real level changes are transitions (a sub-scene toggle must not
        //    invalidate the clone cache). While an unknown sub-scene is active, skip game-object work.
        if (!LevelTravel.IsKnownLevelScene(sceneName))
        {
            _lastTickScene = sceneName;
            _cachedLocal = null;
            _stableTicks = 0;
            return;
        }
        if (sceneName != _lastKnownLevelScene)
        {
            _lastKnownLevelScene = sceneName;
            _lastTickScene = sceneName;
            _cachedLocal = null;
            _stableTicks = 0;
            Interactables.BeginSceneTransition(12.0);
            Interactables.NoteLevelChanged(sceneName);
            // Drop the stale GameObjects too, not just the cached state handles: a new scene can
            // hand out a recycled native pointer, and then `_cloneGo.Pointer == clone.Pointer`
            // would skip the CacheClone that the new body needs.
            _cloneGo = null;
            _cloneBody = null;
            // Deferred gameplay interactions belong to the scene being unloaded; applying them in
            // the new level would hit the wrong keys (or nothing).
            if (DeferredInteractions.Count > 0)
            {
                Diag.Log("interaction: dropped " + DeferredInteractions.Count +
                         " deferred action(s) on level change");
                DeferredInteractions.Clear();
            }
            if (CloneDrive.CloneActive) CloneDrive.InvalidateCache();
            CloneDrive.CloneActive = false;
            RemoteEnemies.Reset();
            _appliedDeathKeys.Clear();
        _zeroHpSince.Clear();
            _lastActorHp.Clear();
            _combatSeq.Clear();
            _peerAttackerKey = 0;
        }

        // 3) Peer state (pure network; safe during transitions).
        var peer = _peer;
        if (peer == null) return;
        if (peer.Rejected) { Status = "rejected: build fingerprint mismatch"; Stop(); return; }
        if (!peer.Connected) { Status = _peer != null ? "connecting" : "offline"; return; }
        Status = "connected, port " + peer.Port;

        // 4) Level notifications must happen even while the world is busy: this is how a
        //    client-initiated transition is routed to the host and back.
        if (!Plugin.NoLevelSync) MaybeSyncLevel(sceneName, peer);

        // 5) Drain interaction packets. Level actions (12/14/16) are pure loading requests and must
        //    run even while the world is busy. Everything else touches scene objects, so it is
        //    deferred until the stable window below: applying it mid-stream is the documented
        //    silent-hang trap.
        while (PendingInteractions.TryDequeue(out var interaction))
        {
            if (IsNetworkOnlyAction(interaction.Action) || MutantInteractEarly)
            {
                ApplyInteraction(interaction);
                continue;
            }
            if (DeferredInteractions.Count >= MaxDeferredInteractions)
            {
                DeferredInteractions.RemoveAt(0);
                Diag.Log("interaction: deferred queue full, dropped oldest");
            }
            DeferredInteractions.Add(interaction);
        }

        // Dialogue/cutscene playback sync: only singleton reads, and it must run while the game
        // is in a conversation flow (the busy gate below returns early for non-InGame flows).
        ConversationSync.Tick();

        // Player death/respawn visibility: the health read must happen while a death flow is
        // active, so it runs before the busy gate. The receiving side only hides/shows the clone.
        if (!Interactables.InSceneTransition) PollLocalAlive(peer);

        // 6) Busy gate: never touch hero/clone/scene objects while loading, cutting or streaming.
        if (GameFlow.HasActiveState && GameFlow.ActiveGameFlowState != EGameFlowStateType.InGame)
        {
            // Cutscene/respawn flow: pause clone driving but keep the cache (the bodies usually
            // survive a flow change); the scene-change watchdog is what invalidates caches.
            CloneDrive.CloneActive = false;
            _stableTicks = 0;
            return;
        }
        if (Interactables.InSceneTransition || UnityEngine.Time.unscaledDeltaTime > DtCeiling)
        {
            // Pause only. A long frame (two clients share one CPU) or a transition grace window
            // says nothing about the bodies being destroyed, so invalidating here used to drop the
            // clone/AI cache permanently (a recycled `_cloneGo` blocked re-caching) and the remote
            // body silently stopped animating. Only the scene-change watchdog invalidates.
            _stableTicks = 0;
            CloneDrive.CloneActive = false;
            return;
        }

        // 7) Require a run of stable frames before touching any game object again.
        _stableTicks++;
        if (_stableTicks < 15) return;

        if (DeferredInteractions.Count > 0)
        {
            var deferred = DeferredInteractions.ToArray();
            DeferredInteractions.Clear();
            foreach (var interaction in deferred) ApplyInteraction(interaction);
        }

        DrainStoryAndSaveMeta();

        // Story effects: host samples and publishes, client applies (from the deferred drain
        // above). Never before the stable window, never while a flow state other than InGame holds.
        StorySync.Tick();

        if (!NoActorApply && ++_actorApplyTick % 6 == 0) ApplyRemoteActorStates();
        DrainCombat();

        if (!Plugin.NoGpePoll) Interactables.PollGpeStates();

        var epoch = peer.ConnectionEpoch;
        if (epoch != _lastConnectionEpoch)
        {
            _lastConnectionEpoch = epoch;
            _stateReplayPending = true;
            Diag.Log($"connection epoch {epoch}: world state replay deferred to stable world");
        }
        if (_stateReplayPending)
        {
            _stateReplayPending = false;
            var sent = peer.IsHost ? Interactables.SendWorldState() : 0;
            var meta = SaveAuthoritySync.BuildLocalMetaPayload();
            if (meta != null && meta.Length > 0) peer.SendSaveMeta(meta);
            Diag.Log($"world state replay {(peer.IsHost ? "sent " + sent + " entries" : "deferred to host")}");
        }

        if (!Plugin.NoEnemySend && StreamEnemies && peer.IsHost && ++_enemyTick % 10 == 0) SendEnemies(peer);
        // Host streams when asked. A client always reports its local AI health so its damage
        // reaches the host; the host takes the lower HP and deaths propagate back on the same wire.
        if (!Plugin.NoActorSend && ++_actorTick % 6 == 0 && (peer.IsHost ? StreamActors : true))
            SendActors(peer);

        // Remote enemy proxies: stable window only, main thread, no camera calls.
        if (RemoteEnemies.Enabled) RemoteEnemies.Feed(RemoteActorSnapshot(), UnityEngine.Time.unscaledDeltaTime);

        if (Plugin.NoSnapshot) return;
        PlayerComponent? local;
        try { local = LocalPlayer(); }
        catch (Exception) { local = null; }
        if (local == null) return;
        try
        {
            CloneDrive.CacheLocal(local);
            var t = ((UnityEngine.MonoBehaviour)local).gameObject.transform;
            var p = t.position;
            _lastSentMoveX = LocalMoveX(local);
            if (Mathf.Abs(_lastSentMoveX - _lastLoggedSent) > 0.05f)
            {
                _lastLoggedSent = _lastSentMoveX;
                Diag.Log($"tx moveX -> {_lastSentMoveX:F2}");
            }
            var anim = (byte)255;
            try
            {
                var animState = local.PlayerAnimation?.StateInfo;
                if (animState != null) anim = (byte)animState.m_currentAnim;
            }
            catch (Exception) { }
            peer.Send(new PlayerState(++_seq, p.x, p.y, p.z, t.eulerAngles.y, _lastSentMoveX, anim));
        }
        catch (Exception ex)
        {
            // The hero can be destroyed/rebuilt across a transition; drop the stale reference and
            // let the next tick re-resolve it instead of touching invalid native objects.
            _cachedLocal = null;
            CloneDrive.CloneActive = false;
            Diag.Log("tick: player state read failed: " + ex.GetType().Name + ": " + ex.Message);
            return;
        }

        if (Interlocked.Read(ref _lastRemoteTicks) == 0) return;
        if (!IsRemoteFresh(5f))
        {
            CloneDrive.CloneActive = false;
            ReturnCloneToIdle();
            return;
        }

        var clone = CommandRouter.FindClone();
        if (clone == null) return;

        if (_cloneGo == null || _cloneGo.Pointer != clone.Pointer || !CloneDrive.HasCache)
        {
            var component = clone.GetComponent(Il2CppType.Of<PlayerComponent>());
            if (component == null) return;
            _cloneGo = clone;
            var pc = component.Cast<PlayerComponent>();
            try
            {
                var rb = clone.GetComponent(Il2CppType.Of<Rigidbody>());
                _cloneBody = rb?.Cast<Rigidbody>();
            }
            catch (Exception) { _cloneBody = null; }
            CloneDrive.CacheClone(clone, pc);
        }

        var current = clone.transform.position;
        var target = new Vector3(_remote.X, _remote.Y, _remote.Z);
        clone.transform.position = Vector3.Lerp(current, target, 0.35f);
        var euler = clone.transform.eulerAngles;
        clone.transform.eulerAngles = new Vector3(euler.x, Mathf.LerpAngle(euler.y, _remote.Yaw, 0.35f), euler.z);

        if (AnimSync)
        {
            CloneDrive.CloneActive = true;
            CloneDrive.CloneX = IsRemoteFresh(0.75f) ? Mathf.Clamp(_remoteMoveX, -1f, 1f) : 0f;
            if (Mathf.Abs(CloneDrive.CloneX - _lastLoggedDriveX) > 0.2f)
            {
                _lastLoggedDriveX = CloneDrive.CloneX;
                Diag.Log("net drive x=" + CloneDrive.CloneX.ToString("F2"));
            }

            // Facing is a discrete side + skeletal mirror in this game, not a root yaw. Derive the
            // side from the world direction of travel relative to this client's camera.
            CloneDrive.FaceSide = 0;
            if (Mathf.Abs(CloneDrive.CloneX) >= 0.15f)
            {
                var camera = MainThreadPump.MainCamera;
                var delta = target - clone.transform.position;
                delta.y = 0f;
                if (camera != null && delta.sqrMagnitude > 0.0004f)
                    CloneDrive.FaceSide = Vector3.Dot(camera.transform.right, delta.normalized) >= 0f ? 1 : -1;
                else
                    CloneDrive.FaceSide = CloneDrive.CloneX > 0f ? 1 : -1; // sender stick direction fallback
            }
            CloneDrive.UpdateFromTick();
        }
        else
        {
            CloneDrive.CloneActive = false;
        }

        // The clone follows the network transform; stop its own physics from drifting it.
        if (_cloneBody != null)
        {
            var v = _cloneBody.velocity;
            _cloneBody.velocity = new Vector3(0f, v.y, 0f);
        }
    }

    private static void ReturnCloneToIdle()
    {
        // The clone's own ability falls back to idle when the injected stick holds at zero for a
        // frame or two; nothing else is needed.
    }

    private static bool IsRemoteFresh(float seconds) =>
        Interlocked.Read(ref _lastRemoteTicks) != 0 &&
        (DateTime.UtcNow - new DateTime(Interlocked.Read(ref _lastRemoteTicks))).TotalSeconds <= seconds;

    /// <summary>Reads the local player's movement input, with rigidbody motion as a fallback so a
    /// peer driven by the `walk` test command still produces a locomotion signal.</summary>
    private static float LocalMoveX(PlayerComponent local)
    {
        if (Mathf.Abs(TestMoveX) > 0.01f) return Mathf.Clamp(TestMoveX, -1f, 1f);

        try
        {
            var input = local.PlayerInput;
            if (input != null)
            {
                var state = input.StateInfo;
                if (state != null)
                {
                    var x = state.m_movementInput.x;
                    if (Mathf.Abs(x) > 0.01f) return Mathf.Clamp(x, -1f, 1f);
                }
            }
        }
        catch (Exception)
        {
            // fall through to velocity
        }

        try
        {
            var go = ((UnityEngine.MonoBehaviour)local).gameObject;
            var rb = go.GetComponent(Il2CppType.Of<Rigidbody>());
            if (rb != null)
            {
                var v = rb.Cast<Rigidbody>().velocity;
                if (Mathf.Abs(v.x) > 0.2f) return Mathf.Clamp(v.x / 4f, -1f, 1f);
            }
        }
        catch (Exception)
        {
            // no velocity signal
        }
        return 0f;
    }

    /// <summary>Optional direct facing call; noted as crash-prone on the clone in the receiver
    /// probe, so it stays behind <see cref="FacingSync"/>.</summary>
    private static void TryForceFacing(GameObject clone, Vector3 remoteTarget)
    {
        try
        {
            var locomotion = clone.GetComponent(Il2CppType.Of<PlayerLocomotionSubComponent>());
            if (locomotion == null) return;
            var camera = MainThreadPump.MainCamera;
            if (camera == null) return;
            var delta = remoteTarget - clone.transform.position;
            delta.y = 0f;
            if (delta.sqrMagnitude < 0.0004f) return;
            var facing = Vector3.Dot(camera.transform.right, delta.normalized) >= 0f ? 1f : -1f;
            if (Mathf.Approximately(facing, _lastFacing)) return;
            locomotion.Cast<PlayerLocomotionSubComponent>().ForceFacing(facing > 0f
                ? Alkawa.Gameplay.Controller.Side.Right
                : Alkawa.Gameplay.Controller.Side.Left);
            _lastFacing = facing;
        }
        catch (Exception ex)
        {
            Diag.Log("clone facing failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void OnActors(uint seq, ActorState[] actors)
    {
        lock (_remoteActors)
        {
            foreach (var actor in actors) _remoteActors[actor.Key] = actor;
            _remoteActorFrames++;
            _lastActorFrameAt = DateTime.UtcNow;
        }
    }

    /// <summary>Copy of the last received actor set, for the proxy renderer's main-thread pump.</summary>
    private static ActorState[] RemoteActorSnapshot()
    {
        lock (_remoteActors)
        {
            var snapshot = new ActorState[_remoteActors.Count];
            _remoteActors.Values.CopyTo(snapshot, 0);
            return snapshot;
        }
    }

    private static void SendActors(NetPeer peer)
    {
        if (FakeActors)
        {
            var t = (float)(DateTime.UtcNow - _startedAt).TotalSeconds;
            var fake = new[]
            {
                new ActorState(0xAAAAAAAAAAAAAAA1, 20f + Mathf.Sin(t), 6.5f, 0f, 0f, 0.9f, 1),
                new ActorState(0xAAAAAAAAAAAAAAA2, 25f + Mathf.Cos(t), 6.5f, 0f, 90f, 0.5f, 1),
                new ActorState(0xAAAAAAAAAAAAAAA3, 30f, 6.5f, 0f, 180f, 0f, 0),
            };
            peer.SendActorFrame(++_seq, fake);
            _actorFramesSent++;
            return;
        }
        try
        {
            var local = LocalPlayer();
            var origin = local != null
                ? ((UnityEngine.MonoBehaviour)local).gameObject.transform.position
                : UnityEngine.Vector3.zero;
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
            var list = new List<ActorState>();
            for (var i = 0; i < found.Length && list.Count < 12; i++)
            {
                var ai = found[i].Cast<Alkawa.Gameplay.AIComponent>();
                var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                var p = go.transform.position;
                var distance = UnityEngine.Vector3.Distance(p, origin);
                if (distance > 250f) continue; // co-op visibility range (tune per level later)
                var hp = 1f;
                try
                {
                    var info = ai.AIHealthStateInfo;
                    if (info != null) hp = info.m_hpRatio;
                }
                catch (Exception) { }
                // Spawned clones can share a hierarchy path; add the instance id so each actor has a
                // stable unique key within the session (the peer only needs a unique tracking key).
                var key = EntityKey.StaticFor(scene, Interactables.ScenePath(go) + "#" + go.GetInstanceID());
                var yaw = go.transform.eulerAngles.y;
                list.Add(new ActorState(key, p.x, p.y, p.z, yaw, hp, (byte)(hp > 0.001f ? 1 : 0)));
            }
            if (list.Count == 0) return;
            if (HitEventsEnabled) SendHitEvents(peer, list);
            peer.SendActorFrame(++_seq, list.ToArray());
            _actorFramesSent++;
        }
        catch (Exception ex)
        {
            Diag.Log("actor stream failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// Reports one hit event per local AI whose hp dropped since the previous scan. The actor key,
    /// position and hp come from the same scan as <see cref="SendActors"/>; damage is the observed
    /// hp-ratio delta. The attacker key is the local player, so the peer can reject our echo.
    /// Only the stable window calls this.
    /// </summary>
    private static void SendHitEvents(NetPeer peer, List<ActorState> actors)
    {
        var epoch = (uint)peer.ConnectionEpoch;
        var attacker = LocalAttackerKey();
        if (attacker == 0) return;

        foreach (var actor in actors)
        {
            if (!_lastActorHp.TryGetValue(actor.Key, out var previous))
            {
                _lastActorHp[actor.Key] = actor.HpRatio; // first sighting: no drop to report
                continue;
            }
            if (actor.HpRatio >= previous) continue;

            _lastActorHp[actor.Key] = actor.HpRatio;
            var seq = _combatSeq.TryGetValue(actor.Key, out var lastSeq) ? lastSeq + 1 : 1;
            _combatSeq[actor.Key] = seq;
            peer.SendCombatEvent(new CombatEvent(
                actor.Key, attacker, actor.X, actor.Y, actor.Z,
                previous - actor.HpRatio, actor.HpRatio, actor.Alive, epoch, seq));
            Interlocked.Increment(ref _combatSent);
        }
    }

    private static void SendEnemies(NetPeer peer)
    {
        if (FakeEnemies)
        {
            var t = (float)(DateTime.UtcNow - _startedAt).TotalSeconds;
            var fake = new[]
            {
                20f + Mathf.Sin(t), 6.5f, 0f,
                25f + Mathf.Cos(t), 6.5f, 0f,
                30f, 6.5f + Mathf.Abs(Mathf.Sin(t)), 0f,
            };
            LastEnemyCount = 3;
            peer.SendEnemyFrame(++_seq, fake);
            return;
        }

        var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<Alkawa.Gameplay.AIComponent>());
        var positions = new float[Math.Min(found.Length, 32) * 3];
        var used = 0;
        for (var i = 0; i < found.Length && used < positions.Length / 3; i++)
        {
            var ai = found[i].Cast<Alkawa.Gameplay.AIComponent>();
            var go = ((UnityEngine.MonoBehaviour)ai).gameObject;
            if (go == null || !go.activeInHierarchy) continue;
            var p = go.transform.position;
            positions[used * 3] = p.x;
            positions[used * 3 + 1] = p.y;
            positions[used * 3 + 2] = p.z;
            used++;
        }

        if (used == 0) return;
        var trimmed = new float[used * 3];
        Array.Copy(positions, trimmed, trimmed.Length);
        LastEnemyCount = used;
        peer.SendEnemyFrame(++_seq, trimmed);
    }

    private static string? SafeSceneName()
    {
        try
        {
            var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!active.IsValid() || !active.isLoaded) return null;
            return active.name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Pure-network level change notifications (safe during transitions): host
    /// broadcast/heartbeat, or client request for the host to follow.</summary>
    private static void MaybeSyncLevel(string scene, NetPeer peer)
    {
        var now = DateTime.UtcNow;
        if (peer.IsHost && !string.IsNullOrEmpty(scene) && scene != "Bootstrap" &&
            now - _lastHeartbeatAt > TimeSpan.FromSeconds(10))
        {
            _lastHeartbeatAt = now;
            _lastHeartbeatScene = scene;
            var hbHash = LevelTravel.SceneHash(scene);
            var hbSent = SendInteraction(hbHash, 12, 0);
            Diag.Log($"level sync: heartbeat {scene}, sent={hbSent}");
        }

        if (!_levelSceneInitialized)
        {
            _lastLevelScene = scene;
            _levelSceneInitialized = true;
            return;
        }
        if (string.IsNullOrEmpty(scene) || scene == _lastLevelScene) return;
        _lastLevelScene = scene;
        if (scene == "Bootstrap") return;
        if (now < _suppressLevelNotifyUntil)
        {
            Diag.Log($"level sync: own change to {scene} suppressed (remote load in progress)");
            return;
        }
        var hash = LevelTravel.SceneHash(scene);
        if (peer.IsHost)
        {
            var sent = SendInteraction(hash, 12, 0);
            Diag.Log($"level sync: host changed to {scene}, notify sent={sent} hash=0x{hash:X16}");
        }
        else
        {
            var sent = SendInteraction(hash, 14, 0);
            Diag.Log($"level sync: client changed to {scene}, request sent={sent} hash=0x{hash:X16}");
        }
    }
    private static PlayerComponent? LocalPlayer()
    {
        try
        {
            if (_cachedLocal != null)
            {
                var cachedGo = ((UnityEngine.MonoBehaviour)_cachedLocal).gameObject;
                if (cachedGo != null) return _cachedLocal;
            }
            _cachedLocal = null;
            var players = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<PlayerComponent>());
            foreach (var p in players)
            {
                var component = p.Cast<PlayerComponent>();
                var go = ((UnityEngine.MonoBehaviour)component).gameObject;
                if (go == null) continue;
                if (go.name.StartsWith("PopCoop Player")) continue;
                _cachedLocal = component;
                return component;
            }
        }
        catch (Exception)
        {
            _cachedLocal = null;
        }
        return null;
    }
}










































