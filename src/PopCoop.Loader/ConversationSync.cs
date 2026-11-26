using System;
using Alkawa.Core;
using Alkawa.Gameplay;

namespace PopCoop.Loader;

/// <summary>
/// Dialogue and cutscene playback sync. The conversation/cutscene <em>trigger</em> is forwarded
/// as an interactive-element replay (<see cref="Interactables.ConversationTriggerAction"/>), so
/// the peer runs the same conversation scene with its own local characters. This class keeps the
/// two conversations on the same line and stops both together.
///
/// Only the host sends line/stop markers; the client advances its own conversation with the
/// game's <c>GoToNextLine</c> until its last logged line matches. A divergence in conversation id
/// (for example a different choice) is left alone rather than force-restarted.
/// </summary>
internal static class ConversationSync
{
    public const byte LineAction = 22;
    public const byte StopAction = 23;

    private static int _lastConvId;
    private static int _lastSentLine = int.MinValue;
    private static int _lastAppliedLine = int.MinValue;
    private static int _applied;

    public static int Applied => _applied;

    /// <summary>Safe to call every tick: a few singleton reads, no game-object writes.</summary>
    public static void Tick()
    {
        try
        {
            if (!NetSession.InteractionSync || !NetSession.HasPeer) return;

            // Scene-load grace: the conversation singletons may still be loading. Line sync can
            // start a few seconds late; touching them during the transition is the risky path.
            if (Interactables.InSceneTransition) return;

            var cm = Singleton<ConversationManager>.Instance;
            if (cm == null) return;

            if (!cm.IsConversationActive)
            {
                if (NetSession.IsHost && _lastConvId != 0)
                {
                    NetSession.SendInteraction((ulong)_lastConvId, StopAction, 0);
                    Diag.Log("conv sync: host conversation " + _lastConvId + " ended");
                }
                _lastConvId = 0;
                _lastSentLine = int.MinValue;
                return;
            }

            var scene = cm.GetActiveConversationScene;
            var convId = scene?.m_id ?? 0;
            if (convId == 0) return;

            if (NetSession.IsHost)
            {
                if (convId != _lastConvId)
                {
                    _lastConvId = convId;
                    _lastSentLine = int.MinValue;
                    Diag.Log("conv sync: host conversation id=" + convId);
                }

                var line = LastLoggedLine(cm);
                if (line != _lastSentLine)
                {
                    _lastSentLine = line;
                    var sent = NetSession.SendInteraction((ulong)convId, LineAction, line);
                    Diag.Log("conv sync: host line id=" + line + " conv=" + convId + " sent=" + sent);
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("conv sync: tick failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>Applies a host line/stop marker on the client.</summary>
    public static bool ApplyRemote(byte action, ulong key, int value)
    {
        try
        {
            var cm = Singleton<ConversationManager>.Instance;
            if (cm == null) return false;

            if (action == StopAction)
            {
                if (cm.IsConversationActive)
                {
                    cm.StopConversation(false);
                    Diag.Log("conv sync: client stopped conversation " + key);
                }
                _lastConvId = 0;
                return true;
            }

            if (action != LineAction) return false;
            if (!cm.IsConversationActive) return false;

            var scene = cm.GetActiveConversationScene;
            var convId = scene?.m_id ?? 0;
            if (convId != (int)key)
            {
                // A different conversation (usually a different choice). Do not force-stop it;
                // the story effects still carry the resulting state.
                return false;
            }

            var line = LastLoggedLine(cm);
            if (line == value || _lastAppliedLine == value) return true;

            // Compare positions in the scene's line list, not the raw ids (ids are not ordered).
            var mineIndex = LineIndex(scene, line);
            var targetIndex = LineIndex(scene, value);
            if (mineIndex >= 0 && targetIndex >= 0 && mineIndex >= targetIndex)
            {
                // Already at or ahead of the host: never advance past it.
                _lastAppliedLine = value;
                return true;
            }

            _lastAppliedLine = value;
            for (var i = 0; i < 16; i++)
            {
                var before = LastLoggedLine(cm);
                if (before == value) break;
                var beforeIndex = LineIndex(scene, before);
                if (targetIndex >= 0 && beforeIndex >= 0 && beforeIndex >= targetIndex) break;
                cm.GoToNextLine();
                var after = LastLoggedLine(cm);
                if (after == before) break;
            }

            _applied++;
            Diag.Log("conv sync: client advanced to line id=" + LastLoggedLine(cm) + " target=" + value + " conv=" + convId);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("conv sync: apply failed: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    private static int LineIndex(ConversationScene? scene, int lineId)
    {
        try
        {
            var lines = scene?.Lines;
            if (lines == null || lineId < 0) return -1;
            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i] != null && lines[i].m_lineID == lineId) return i;
            }
        }
        catch (Exception) { }
        return -1;
    }

    private static int LastLoggedLine(ConversationManager cm)
    {
        try
        {
            var lines = cm.LoggedLines;
            if (lines == null || lines.Count == 0) return -1;
            return lines[lines.Count - 1];
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public static void Reset()
    {
        _lastConvId = 0;
        _lastSentLine = int.MinValue;
        _lastAppliedLine = int.MinValue;
        _applied = 0;
    }
}
