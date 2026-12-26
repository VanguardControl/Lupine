using System.Collections.Generic;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

// Lupine: net.pvs_force_delta for per-session force-send lists (PvsOverrideSystem.AddForceSend(uid, session)).
//
// Content can force-send grids to single sessions; Wolfgate's map-scoped PVS sends every grid in a solar system to each
// player watching it this way. Stock PVS walks each session's list every tick (the entry and its parents), adds every
// entry to the send set, and the ack and leave jobs walk them again. With net.pvs_session_force_delta, a session whose
// acked state provably covers its whole list only gets the entries (and ancestors) modified, or newly in the list,
// since that state. The rest stay held on the client: the leave job and the eviction sweep skip the session's held
// set, so an entry that isn't re-sent is never detached or evicted. An entry that leaves the list is sent once more so
// the leave job takes it, as AddForceDropped does for the global list.
//
// The cached copy of a session's list (entries plus ancestors) is rebuilt only when PvsOverrideSystem bumps that
// session's version or a grid changes parent. The same gate as the global delta applies: a join, a full-state request,
// a lagging client, or an entry held back after an eviction since its acked state takes the stock walk, which sends
// everything and so recovers by itself.
internal sealed partial class PvsSystem
{
    private bool _sessionForceDelta;

    /// <summary>Bumped when a grid changes parent, which can change a cached entry's ancestors.</summary>
    private int _forceParentsVersion;

    private void OnSessionForceDeltaChanged(bool value) => _sessionForceDelta = value;

    /// <summary>
    /// Adds this session's own force-send entries. Runs on the session's thread during state construction and only
    /// writes the session's own data.
    /// </summary>
    private void AddSessionForced(PvsSession session, GameTick fromTick, int mask)
    {
        var hasList = _pvsOverride.SessionForceSend.TryGetValue(session.Session, out var sessionForce);

        if (!_sessionForceDelta || !_forceDelta)
        {
            // Turned off: what the delta held goes through the dropped path once, then the stock walk as upstream.
            if (session.ForceCache.Count > 0 || session.ForceDropped.Count > 0)
            {
                ClearSessionForceCache(session);
                AddSessionForceDropped(session, fromTick, mask, _gameTiming.CurTick);
            }

            if (!hasList)
                return;

            foreach (var uid in sessionForce!)
            {
                AddSessionForcedEntity(session, uid, fromTick, mask);
            }

            return;
        }

        var cur = _gameTiming.CurTick;
        UpdateSessionForceCache(session, hasList ? sessionForce : null, cur);
        AddSessionForceDropped(session, fromTick, mask, cur);

        if (!hasList)
            return;

        if (CanUseSessionForceDelta(session, fromTick, cur))
        {
            foreach (var uid in session.ForceUncached)
            {
                AddSessionForcedEntity(session, uid, fromTick, mask);
            }

            foreach (var ent in session.ForceCache)
            {
                var changed = _metadataMemory.GetRef(ent.Ptr.Index).LastModifiedTick;
                if (session.ForceJoined.TryGetValue(ent.Uid, out var joined) && joined > changed)
                    changed = joined;

                if (changed <= fromTick)
                    continue;

                AddSessionForcedEntity(session, ent.Uid, fromTick, mask);
                NoteForcedResult(session, ent, cur);
            }

            return;
        }

        // The stock walk: everything goes, so the client holds the whole list once it acks this state.
        foreach (var uid in sessionForce!)
        {
            AddSessionForcedEntity(session, uid, fromTick, mask);
        }

        foreach (var ent in session.ForceCache)
        {
            NoteForcedResult(session, ent, cur);
        }
    }

    private bool CanUseSessionForceDelta(PvsSession session, GameTick fromTick, GameTick cur)
    {
        return !session.RequestedFull
               && fromTick != GameTick.Zero
               && fromTick.Value + DirtyBufferSize >= cur.Value
               && fromTick > session.ForceIncomplete;
    }

    /// <summary>
    /// Rebuilds the session's cached list when its force-send set or any grid's parent changed, recording which
    /// entries joined and which left.
    /// </summary>
    private void UpdateSessionForceCache(PvsSession session, HashSet<EntityUid>? list, GameTick cur)
    {
        var version = _pvsOverride.SessionForceSendVersion.GetValueOrDefault(session.Session);
        var windowStart = cur.Value > DirtyBufferSize ? new GameTick(cur.Value - DirtyBufferSize) : GameTick.Zero;

        // Forget joins older than the window: a session acked within it already holds them.
        if (session.ForceJoined.Count > 0)
        {
            foreach (var (uid, tick) in session.ForceJoined)
            {
                if (tick <= windowStart)
                    session.ForceJoined.Remove(uid);
            }
        }

        if (version == session.ForceListVersion && _forceParentsVersion == session.ForceParentsVersion)
            return;

        // Entries that leave the cache are sent once more so the leave job detaches or evicts them.
        var old = new HashSet<EntityUid>(session.ForceCacheSet);

        session.ForceCache.Clear();
        session.ForceCacheSet.Clear();
        session.ForceHeld.Clear();
        session.ForceUncached.Clear();

        if (list != null)
        {
            foreach (var uid in list)
            {
                // Only grids and maps: GridParentChanged tells us when their ancestors change.
                if (HasComp<MapGridComponent>(uid) || HasComp<MapComponent>(uid))
                    CacheSessionForceEntry(session, uid);
                else
                    session.ForceUncached.Add(uid);
            }
        }

        foreach (var uid in session.ForceCacheSet)
        {
            if (!old.Remove(uid))
                session.ForceJoined[uid] = cur;
        }

        foreach (var uid in old)
        {
            session.ForceJoined.Remove(uid);
            session.ForceDropped.Add(uid);
        }

        session.ForceListVersion = version;
        session.ForceParentsVersion = _forceParentsVersion;
    }

    /// <summary>Adds an entry and its ancestors to the session's cached list.</summary>
    private void CacheSessionForceEntry(PvsSession session, EntityUid uid)
    {
        while (uid.IsValid())
        {
            if (!session.ForceCacheSet.Add(uid))
                return;

            if (!_xformQuery.TryGetComponent(uid, out var xform)
                || !_metaQuery.TryGetComponent(uid, out var meta)
                || meta.EntityLifeStage >= EntityLifeStage.Terminating
                || meta.PvsData == PvsIndex.Invalid)
            {
                session.ForceCacheSet.Remove(uid);
                return;
            }

            var ent = new PvsChunk.ChunkEntity(uid, meta);
            session.ForceCache.Add(ent);
            session.ForceHeld.Add(ent.Ptr);
            uid = xform.ParentUid;
        }
    }

    /// <summary>
    /// Sends entries that left the session's list once more, so the next leave job sees them and detaches or evicts
    /// them like any other entity that left view.
    /// </summary>
    private void AddSessionForceDropped(PvsSession session, GameTick fromTick, int mask, GameTick cur)
    {
        if (session.ForceDropped.Count == 0)
            return;

        foreach (var uid in session.ForceDropped)
        {
            if (!_metaQuery.TryGetComponent(uid, out var meta)
                || meta.EntityLifeStage >= EntityLifeStage.Terminating
                || meta.PvsData == PvsIndex.Invalid)
            {
                continue;
            }

            ref var data = ref session.DataMemory.GetRef(meta.PvsData.Index);
            if (data.LastSeen == GameTick.Zero || data.LastSeen == cur || data.Evicted != GameTick.Zero)
                continue;

            AddEntity(session, (uid, meta), fromTick);
        }

        // Cleared in SerializeSessionState: if this state fails, they are sent in the next one.
    }

    /// <summary>
    /// Drops the session's cached list when the delta is off. Entries it held go through the dropped path so a
    /// client that holds them without fresh sends still has them detached normally.
    /// </summary>
    private void ClearSessionForceCache(PvsSession session)
    {
        foreach (var ent in session.ForceCache)
        {
            session.ForceDropped.Add(ent.Uid);
        }

        session.ForceCache.Clear();
        session.ForceCacheSet.Clear();
        session.ForceHeld.Clear();
        session.ForceUncached.Clear();
        session.ForceJoined.Clear();
        session.ForceListVersion = -1;
        session.ForceParentsVersion = -1;
    }

    /// <summary>Whether the session's own force-send delta holds this entity on the client.</summary>
    private static bool IsSessionForceHeld(PvsSession session, PvsIndex index)
    {
        return session.ForceHeld.Count > 0 && session.ForceHeld.Contains(index);
    }
}
