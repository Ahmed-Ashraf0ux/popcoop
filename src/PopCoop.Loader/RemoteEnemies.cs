using System;
using System.Collections.Generic;
using Alkawa.Gameplay;
using Il2CppInterop.Runtime;
using PopCoop.Core;
using PopCoop.Net;
using UnityEngine;

namespace PopCoop.Loader;

/// <summary>
/// Remote-enemy proxy rendering. Pure slot/interpolation/filter bookkeeping lives in
/// <see cref="RemoteEnemyModel"/> and <see cref="RemoteEnemyFilter"/>; this class maps wire
/// samples onto them, filters out enemies already matched to local AI actors (unless
/// <see cref="ShowAll"/> is enabled), and drives pooled visual-only GameObjects on the Unity
/// main thread without calling <c>Camera.main</c>.
/// </summary>
internal static class RemoteEnemies
{
    private const int MaxProxies = RemoteEnemyModel.DefaultMaxSlots;
    private const double DespawnSeconds = RemoteEnemyModel.DefaultDespawnSeconds;
    private const float TeleportSnapDistanceSq = 400f; // > 20m snaps instead of lerping
    private const float SmoothingRate = 14f;

    private static readonly Color ProxyTintColor = new(1f, 0.35f, 0.15f, 0.9f);
    private static readonly Color HpBarColor = new(0.2f, 0.95f, 0.3f, 1f);

    private static readonly RemoteEnemyModel Model = new(MaxProxies, DespawnSeconds);
    private static readonly GameObject?[] Visuals = new GameObject?[MaxProxies];
    private static readonly ulong[] VisualKeys = new ulong[MaxProxies];
    private static readonly Transform?[] HpBars = new Transform?[MaxProxies];

    private static readonly Il2CppSystem.Type? AlkawaBehaviourType = ResolveAlkawaBehaviourType();
    private static readonly Il2CppSystem.Type? Collider2DType =
        ResolveOptionalIl2CppType("UnityEngine.Collider2D", "UnityEngine.Physics2DModule");
    private static readonly Il2CppSystem.Type? Rigidbody2DType =
        ResolveOptionalIl2CppType("UnityEngine.Rigidbody2D", "UnityEngine.Physics2DModule");

    private static GameObject? _template;
    private static bool _ownsTemplate;
    private static string _templateKind = "none";
    private static bool _templateLogged;
    private static bool _enabled;
    private static bool _showAll;

    /// <summary>Own clock, advanced by the pump's delta. Never reads the system clock.</summary>
    private static double _now;

    public static bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (!value) Reset();
            Diag.Log("proxies: " + (value ? "on" : "off"));
        }
    }

    public static bool ShowAll
    {
        get => _showAll;
        set
        {
            if (_showAll == value) return;
            _showAll = value;
            Diag.Log("proxies: filter=" + (value ? "all" : "unmatched"));
        }
    }

    public static float MatchRadius { get; set; } = RemoteEnemyFilter.DefaultMatchRadius;

    /// <summary>Bind an explicit proxy prefab template (caller owns its lifetime).</summary>
    public static void RegisterTemplate(GameObject? prefab)
    {
        if (_ownsTemplate && _template != null)
        {
            try { UnityEngine.Object.Destroy(_template); }
            catch (Exception) { }
        }
        _template = prefab;
        _ownsTemplate = false;
        _templateKind = prefab != null ? "external" : "none";
        _templateLogged = false;
    }

    /// <summary>
    /// Mode helper for command routing (<c>on</c>, <c>off</c>, <c>all</c>, <c>unmatched</c>, <c>status</c>).
    /// </summary>
    public static (bool Ok, string Message) SetMode(string? mode)
    {
        var normalized = (mode ?? "").Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "on":
                Enabled = true;
                return (true, "proxies: on mode=" + (_showAll ? "all" : "unmatched"));
            case "off":
                Enabled = false;
                return (true, "proxies: off");
            case "all":
                ShowAll = true;
                return (true, "proxies: mode=all enabled=" + (_enabled ? "on" : "off"));
            case "unmatched":
                ShowAll = false;
                return (true, "proxies: mode=unmatched enabled=" + (_enabled ? "on" : "off"));
            case "":
            case "status":
                return (true, Describe());
            default:
                return (false, "usage: net proxies on|off|all|unmatched|status");
        }
    }

    /// <summary>
    /// Main-thread pump, called from <see cref="NetSession.Tick"/> inside the stable window.
    /// Scans local active <see cref="AIComponent"/> positions when <see cref="ShowAll"/> is false
    /// so only unmatched remote-only enemies spawn proxies.
    /// </summary>
    public static void Feed(ActorState[] actors, float deltaSeconds)
    {
        if (!_enabled) return;
        IReadOnlyList<ActorPoint>? localActors = null;
        if (!_showAll && actors != null && actors.Length > 0)
        {
            localActors = TryScanLocalActorPoints();
        }
        Feed(actors ?? Array.Empty<ActorState>(), deltaSeconds, localActors);
    }

    /// <summary>
    /// Main-thread pump with caller-supplied local actor positions for matching.
    /// </summary>
    public static void Feed(ActorState[] actors, float deltaSeconds, IReadOnlyList<ActorPoint>? localActors)
    {
        if (!_enabled) return;

        var dt = Mathf.Clamp(deltaSeconds, 0f, 0.5f);
        _now += dt;
        Model.Expire(_now);

        if (actors != null && actors.Length > 0)
        {
            var samples = new RemoteEnemySample[actors.Length];
            for (var i = 0; i < actors.Length; i++)
            {
                var actor = actors[i];
                samples[i] = new RemoteEnemySample(
                    actor.Key, actor.X, actor.Y, actor.Z, actor.Yaw, actor.HpRatio, actor.Alive);
            }

            var filtered = RemoteEnemyFilter.FilterUnmatched(samples, localActors, _showAll, MatchRadius);
            for (var i = 0; i < filtered.Length; i++)
            {
                Model.Apply(filtered[i], _now);
            }
        }

        if (_template == null && Model.TrackCount > 0) TryResolveTemplate();
        SyncVisuals(dt);
    }

    public static string Describe()
    {
        var live = 0;
        for (var i = 0; i < Visuals.Length; i++)
        {
            var go = Visuals[i];
            if (go != null && go.activeSelf) live++;
        }

        return $"proxies: enabled={(_enabled ? "on" : "off")} mode={(_showAll ? "all" : "unmatched")} " +
               $"tracks={Model.TrackCount} live={live} slots={Model.SlotCount} " +
               $"spawns={Model.Spawns} despawns={Model.Despawns} dropped={Model.DroppedUpdates} " +
               $"template={_templateKind} prefab={(_template != null ? _template.name : "none")}";
    }

    /// <summary>Drop every proxy, template, and track. Called on level change and when turned off.</summary>
    public static void Reset()
    {
        for (var i = 0; i < Visuals.Length; i++)
        {
            var go = Visuals[i];
            if (go != null)
            {
                try { UnityEngine.Object.Destroy(go); }
                catch (Exception) { }
            }
            Visuals[i] = null;
            VisualKeys[i] = 0;
            HpBars[i] = null;
        }
        if (_ownsTemplate && _template != null)
        {
            try { UnityEngine.Object.Destroy(_template); }
            catch (Exception) { }
        }
        _template = null;
        _ownsTemplate = false;
        _templateKind = "none";
        _templateLogged = false;
        _now = 0;
        Model.Clear();
    }

    private static void SyncVisuals(float dt)
    {
        if (_template == null)
        {
            HideAll();
            return;
        }

        var alpha = dt > 0f ? 1f - Mathf.Exp(-SmoothingRate * dt) : 1f;

        for (var slot = 0; slot < Model.SlotCount; slot++)
        {
            if (!Model.TryGetVisual(slot, _now, out var visual))
            {
                Hide(slot);
                continue;
            }

            if (!visual.Alive)
            {
                HideDead(slot);
                continue;
            }

            var targetPos = new Vector3(visual.X, visual.Y, visual.Z);
            var go = Visuals[slot];
            var spawnedOrRebound = false;
            if (go == null || VisualKeys[slot] != visual.Key)
            {
                if (go != null)
                {
                    try { UnityEngine.Object.Destroy(go); }
                    catch (Exception) { }
                }

                try
                {
                    go = UnityEngine.Object.Instantiate(_template);
                }
                catch (Exception ex)
                {
                    Diag.Log("proxies: instantiate failed: " + ex.GetType().Name + ": " + ex.Message);
                    Visuals[slot] = null;
                    VisualKeys[slot] = 0;
                    HpBars[slot] = null;
                    continue;
                }

                if (go == null) continue;
                go.name = "PopCoop Proxy " + slot.ToString("X2");
                Visuals[slot] = go;
                VisualKeys[slot] = visual.Key;
                HpBars[slot] = go.transform.Find("HpBar");
                spawnedOrRebound = true;
            }

            var transform = go.transform;
            if (spawnedOrRebound || !go.activeSelf)
            {
                transform.position = targetPos;
                transform.eulerAngles = new Vector3(0f, visual.Yaw, 0f);
                if (!go.activeSelf) go.SetActive(true);
            }
            else
            {
                var currentPos = transform.position;
                if ((targetPos - currentPos).sqrMagnitude > TeleportSnapDistanceSq)
                {
                    transform.position = targetPos;
                    transform.eulerAngles = new Vector3(0f, visual.Yaw, 0f);
                }
                else
                {
                    transform.position = Vector3.Lerp(currentPos, targetPos, alpha);
                    var euler = transform.eulerAngles;
                    transform.eulerAngles = new Vector3(
                        euler.x, Mathf.LerpAngle(euler.y, visual.Yaw, alpha), euler.z);
                }
            }

            var hpBar = HpBars[slot];
            if (hpBar != null)
            {
                hpBar.localScale = new Vector3(Mathf.Clamp01(visual.HpRatio), 0.12f, 0.12f);
            }
        }
    }

    private static void HideAll()
    {
        for (var i = 0; i < Visuals.Length; i++) Hide(i);
    }

    private static void Hide(int slot)
    {
        var go = Visuals[slot];
        if (go != null && go.activeSelf) go.SetActive(false);
        VisualKeys[slot] = 0;
    }

    private static void HideDead(int slot)
    {
        var go = Visuals[slot];
        if (go != null && go.activeSelf) go.SetActive(false);
    }

    private static List<ActorPoint>? TryScanLocalActorPoints()
    {
        try
        {
            var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<AIComponent>());
            if (found == null || found.Length == 0) return null;

            var points = new List<ActorPoint>(found.Length);
            for (var i = 0; i < found.Length; i++)
            {
                var ai = found[i].Cast<AIComponent>();
                if (ai == null) continue;
                var go = ((MonoBehaviour)ai).gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                if (go.name.StartsWith("PopCoop Proxy", StringComparison.Ordinal)) continue;
                var p = go.transform.position;
                points.Add(new ActorPoint((ulong)(uint)go.GetInstanceID(), p.x, p.y, p.z));
            }
            return points;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void TryResolveTemplate()
    {
        if (_template != null) return;

        var sceneTemplate = TryBuildSceneTemplate();
        if (sceneTemplate != null)
        {
            _template = sceneTemplate;
            _ownsTemplate = true;
            _templateKind = "scene-clone";
            if (!_templateLogged)
            {
                _templateLogged = true;
                Diag.Log("proxies: resolved visual-only scene template " + sceneTemplate.name);
            }
            return;
        }

        var capsuleTemplate = BuildCapsuleTemplate();
        if (capsuleTemplate != null)
        {
            _template = capsuleTemplate;
            _ownsTemplate = true;
            _templateKind = "capsule";
            if (!_templateLogged)
            {
                _templateLogged = true;
                Diag.Log("proxies: no safe AI scene template; using procedural capsule fallback");
            }
            return;
        }

        if (!_templateLogged)
        {
            _templateLogged = true;
            Diag.Log("proxies: failed to resolve any proxy template; tracking only");
        }
    }

    private static GameObject? TryBuildSceneTemplate()
    {
        try
        {
            var found = UnityEngine.Object.FindObjectsOfType(Il2CppType.Of<AIComponent>(), true);
            if (found == null || found.Length == 0) return null;

            var inactiveCandidates = new List<GameObject>();
            var activeCandidates = new List<GameObject>();

            for (var i = 0; i < found.Length; i++)
            {
                try
                {
                    var ai = found[i]?.Cast<AIComponent>();
                    if (ai == null) continue;
                    var go = ((MonoBehaviour)ai).gameObject;
                    if (go == null) continue;
                    if (go.name.StartsWith("PopCoop", StringComparison.Ordinal)) continue;

                    var renderers = go.GetComponentsInChildren(Il2CppType.Of<Renderer>(), true);
                    if (renderers == null || renderers.Length == 0) continue;

                    if (!go.activeInHierarchy) inactiveCandidates.Add(go);
                    else activeCandidates.Add(go);
                }
                catch (Exception)
                {
                    // Skip broken or unloading scene actors.
                }
            }

            for (var i = 0; i < inactiveCandidates.Count; i++)
            {
                var built = TryCloneVisualOnly(inactiveCandidates[i]);
                if (built != null) return built;
            }

            for (var i = 0; i < activeCandidates.Count; i++)
            {
                var built = TryCloneVisualOnly(activeCandidates[i]);
                if (built != null) return built;
            }

            return null;
        }
        catch (Exception ex)
        {
            Diag.Log("proxies: scene template scan failed: " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    private static GameObject? TryCloneVisualOnly(GameObject source)
    {
        GameObject? clone = null;
        try
        {
            clone = UnityEngine.Object.Instantiate(source);
            if (clone == null) return null;

            // Immediately deactivate before stripping so no AI/physics/audio hooks run.
            clone.SetActive(false);
            clone.name = "PopCoop Proxy Template (Scene)";

            StripNonVisualComponents(clone);

            var renderers = clone.GetComponentsInChildren(Il2CppType.Of<Renderer>(), true);
            if (renderers == null || renderers.Length == 0)
            {
                UnityEngine.Object.Destroy(clone);
                return null;
            }

            var anyVisibleRenderer = false;
            for (var i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i]?.Cast<Renderer>();
                if (r == null) continue;
                r.enabled = true;
                anyVisibleRenderer = true;
            }

            if (!anyVisibleRenderer)
            {
                UnityEngine.Object.Destroy(clone);
                return null;
            }

            TintObject(clone, ProxyTintColor);

            // Verify activation cycle works safely after stripping, then leave template dormant
            // until instantiated per slot.
            clone.SetActive(true);
            clone.SetActive(false);
            return clone;
        }
        catch (Exception ex)
        {
            Diag.Log("proxies: scene clone failed for " + source.name + ": " + ex.GetType().Name + ": " + ex.Message);
            if (clone != null)
            {
                try { UnityEngine.Object.Destroy(clone); }
                catch (Exception) { }
            }
            return null;
        }
    }

    private static void StripNonVisualComponents(GameObject root)
    {
        // Multi-pass stripping: remove behaviours first so [RequireComponent] does not block
        // subsequent Collider/Rigidbody destruction.
        for (var pass = 0; pass < 2; pass++)
        {
            DestroyComponentsOfType(root, Il2CppType.Of<AIComponent>());
            if (AlkawaBehaviourType != null) DestroyComponentsOfType(root, AlkawaBehaviourType);
            DestroyComponentsOfType(root, Il2CppType.Of<MonoBehaviour>());
            DestroyComponentsOfType(root, Il2CppType.Of<AudioSource>());
            DestroyComponentsOfType(root, Il2CppType.Of<Collider>());
            if (Collider2DType != null) DestroyComponentsOfType(root, Collider2DType);
            DestroyComponentsOfType(root, Il2CppType.Of<Rigidbody>());
            if (Rigidbody2DType != null) DestroyComponentsOfType(root, Rigidbody2DType);
        }
    }

    private static GameObject? BuildCapsuleTemplate()
    {
        GameObject? root = null;
        try
        {
            root = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            if (root == null) return null;
            root.SetActive(false);
            root.name = "PopCoop Proxy Template (Capsule)";

            StripColliders(root);
            TintObject(root, ProxyTintColor);

            var hpBar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            if (hpBar != null)
            {
                hpBar.name = "HpBar";
                StripColliders(hpBar);
                hpBar.transform.SetParent(root.transform, false);
                hpBar.transform.localPosition = new Vector3(0f, 1.35f, 0f);
                hpBar.transform.localScale = new Vector3(1f, 0.12f, 0.12f);
                TintObject(hpBar, HpBarColor);
            }

            return root;
        }
        catch (Exception ex)
        {
            Diag.Log("proxies: capsule fallback failed: " + ex.GetType().Name + ": " + ex.Message);
            if (root != null)
            {
                try { UnityEngine.Object.Destroy(root); }
                catch (Exception) { }
            }
            return null;
        }
    }

    private static void StripColliders(GameObject root)
    {
        DestroyComponentsOfType(root, Il2CppType.Of<Collider>());
        if (Collider2DType != null) DestroyComponentsOfType(root, Collider2DType);
    }

    private static void DestroyComponentsOfType(GameObject root, Il2CppSystem.Type il2cppType)
    {
        try
        {
            var comps = root.GetComponentsInChildren(il2cppType, true);
            if (comps == null) return;
            for (var i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                try { UnityEngine.Object.DestroyImmediate(c); }
                catch (Exception)
                {
                    try { UnityEngine.Object.Destroy(c); }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception)
        {
            // Ignore missing/unloaded type queries.
        }
    }

    private static void TintObject(GameObject root, Color colour)
    {
        try
        {
            var renderers = root.GetComponentsInChildren(Il2CppType.Of<Renderer>(), true);
            if (renderers == null) return;
            for (var i = 0; i < renderers.Length; i++)
            {
                var r = renderers[i]?.Cast<Renderer>();
                if (r == null) continue;
                var materials = r.materials;
                if (materials == null) continue;
                for (var mIdx = 0; mIdx < materials.Length; mIdx++)
                {
                    var m = materials[mIdx];
                    if (m == null) continue;
                    if (m.HasProperty("_BaseColorPremult")) m.SetColor("_BaseColorPremult", colour);
                    if (m.HasProperty("_Color")) m.SetColor("_Color", colour);
                    if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", colour);
                    if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", colour);
                    if (m.HasProperty("_EmissionEnabled")) m.SetFloat("_EmissionEnabled", 1f);
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("proxies: tint failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static Il2CppSystem.Type? ResolveAlkawaBehaviourType()
    {
        try
        {
            for (var t = typeof(AIComponent).BaseType; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            {
                if (string.Equals(t.Name, "AlkawaBehaviour", StringComparison.Ordinal))
                    return Il2CppType.From(t);
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var found = asm.GetType("Alkawa.Engine.AlkawaBehaviour", throwOnError: false)
                            ?? asm.GetType("Alkawa.Core.AlkawaBehaviour", throwOnError: false)
                            ?? asm.GetType("Alkawa.Gameplay.AlkawaBehaviour", throwOnError: false)
                            ?? asm.GetType("Alkawa.GameSystems.AlkawaBehaviour", throwOnError: false)
                            ?? asm.GetType("AlkawaBehaviour", throwOnError: false);
                if (found != null) return Il2CppType.From(found);
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    private static Il2CppSystem.Type? ResolveOptionalIl2CppType(string fullName, string assemblyName)
    {
        try
        {
            var managed = Type.GetType(fullName + ", " + assemblyName, throwOnError: false);
            if (managed == null)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    managed = asm.GetType(fullName, throwOnError: false);
                    if (managed != null) break;
                }
            }
            return managed != null ? Il2CppType.From(managed) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
