using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

// Lupine: force-sent entities ignore the PVS budgets, and every grid is one. Someone who joined, asked for a full state or
// entered another solar system got thousands of grids, with all their tiles, in a single state. That state took longer
// than the rest of the tick, and the tick waits for the last session.
//
// A force-sent grid that a client isn't known to have goes in the session's ForceWaiting set and stays there until the
// client has acked it. Each state takes the ones sent already but not acked, the ones that can't wait, and then the
// nearest others for as long as net.pvs_forced_budget lasts. The rest of the force-send lists is not affected by what
// waits: PvsSystem.ForceDelta.cs counts a list as complete without it.
//
// These can't wait: a grid near a viewer, one that something force-sent or overridden is attached to, and one that is
// joined to an entity the client has, such as a docked ship, as a joint needs both its ends. What a viewer is attached to
// is added on its own.
internal sealed partial class PvsSystem
{
    [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
    [Dependency] private EntityQuery<JointComponent> _jointQuery = default!;

    private int _forcedBudget;
    private int _clientBudgetMax;

    /// <summary>What force-sent entities other than grids, and global overrides, are attached to.</summary>
    private readonly HashSet<EntityUid> _forcedParents = new();

    private void CacheForcedGrids()
    {
        _forcedParents.Clear();
        _forcedParents.UnionWith(_globalOverrideSet);

        foreach (var uid in _pvsOverride.ForceSend)
        {
            if (_gridQuery.HasComp(uid))
                continue;

            var parent = uid;
            while (parent.IsValid() && _forcedParents.Add(parent))
            {
                parent = _xformQuery.GetComponent(parent).ParentUid;
            }
        }
    }

    /// <summary>
    /// Whether a force-sent entity is a grid that the client may not have, and so is left to <see cref="AddWaitingGrids"/>.
    /// </summary>
    private bool TryLeaveWaiting(PvsSession session, EntityUid uid, PvsIndex index)
    {
        if (_forcedBudget <= 0
            || session.DataMemory.GetRef(index.Index).EntityLastAcked != GameTick.Zero
            || !_gridQuery.HasComp(uid)
            || _forcedParents.Contains(uid)
            || !_xformQuery.GetComponent(uid).ParentUid.IsValid()) // A map's own grid
        {
            return false;
        }

        session.ForceWaiting.Add(uid);
        return true;
    }

    /// <summary>Adds an entity of the force-send list, or leaves it to <see cref="AddWaitingGrids"/>.</summary>
    private void AddForcedEntity(PvsSession session, ref PvsChunk.ChunkEntity ent, GameTick fromTick)
    {
        if (TryLeaveWaiting(session, ent.Uid, ent.Ptr))
            return;

        ref var meta = ref _metadataMemory.GetRef(ent.Ptr.Index);
        meta.Validate(ent.Meta);
        AddEntity(session, ref ent, ref meta, fromTick);
    }

    /// <summary>
    /// Adds an entity of the session's own force-send list and what it is attached to, or leaves it to
    /// <see cref="AddWaitingGrids"/>.
    /// </summary>
    private void AddSessionForcedEntity(PvsSession session, EntityUid uid, GameTick fromTick, int mask)
    {
        if (_metaQuery.TryGetComponent(uid, out var meta)
            && meta.PvsData != PvsIndex.Invalid
            && TryLeaveWaiting(session, uid, meta.PvsData))
        {
            return;
        }

        RecursivelyAddOverride(session, uid, fromTick, addChildren: false, mask);
    }

    /// <summary>
    /// Adds the grids in <see cref="PvsSession.ForceWaiting"/> that go in this state. Runs after the force-send lists and the
    /// viewers.
    /// </summary>
    private void AddWaitingGrids(PvsSession session, GameTick fromTick)
    {
        var waiting = session.ForceWaiting;
        if (waiting.Count == 0)
            return;

        var cur = _gameTiming.CurTick;
        var queue = session.ForceQueue;
        queue.Clear();
        _pvsOverride.SessionForceSend.TryGetValue(session.Session, out var sessionForce);

        var weight = 0;
        foreach (var uid in waiting)
        {
            if (!_metaQuery.TryGetComponent(uid, out var meta)
                || meta.EntityLifeStage >= EntityLifeStage.Terminating
                || meta.PvsData == PvsIndex.Invalid
                || !_forceOverrideSet.Contains(uid) && sessionForce?.Contains(uid) != true)
            {
                waiting.Remove(uid);
                continue;
            }

            ref var data = ref session.DataMemory.GetRef(meta.PvsData.Index);
            if (data.EntityLastAcked != GameTick.Zero)
            {
                waiting.Remove(uid);
                continue;
            }

            // The client may never get the state that had it, so it goes in every one until it is acked.
            if (data.LastSeen != GameTick.Zero
                || _forcedBudget <= 0
                || _forcedParents.Contains(uid)
                || session.ViewGrids.Contains(uid))
            {
                AddWaitingGrid(session, uid, fromTick);
                continue;
            }

            queue.Add((0f, uid));
            weight += GetForcedWeight(uid);
        }

        AddJoinedGrids(session, fromTick);

        if (queue.Count == 0 || session.ForcedBudget <= 0)
            return;

        if (weight > session.ForcedBudget)
            SortByDistance(session, queue);

        foreach (var (_, uid) in queue)
        {
            if (session.ForcedBudget <= 0)
                break;

            if (IsSentThisTick(session, uid, cur))
                continue;

            GetJoined(session, uid);

            // One of them is still being deleted on the client, so all of them wait for that.
            var heldBack = false;
            foreach (var joined in session.JoinedSet)
            {
                heldBack |= waiting.Contains(joined)
                            && _metaQuery.TryGetComponent(joined, out var meta)
                            && meta.PvsData != PvsIndex.Invalid
                            && session.DataMemory.GetRef(meta.PvsData.Index).Evicted > fromTick;
            }

            if (!heldBack)
                AddWaitingJoined(session, fromTick);
        }

        queue.Clear();
    }

    /// <summary>
    /// Adds the waiting grids that are joined, directly or through others, to something the client has or gets in this
    /// state. Also runs at the end of a state, for what came in by other ways than the force-send lists.
    /// </summary>
    private void AddJoinedGrids(PvsSession session, GameTick fromTick)
    {
        if (session.ForceWaiting.Count == 0)
            return;

        var cur = _gameTiming.CurTick;
        foreach (var uid in session.ForceWaiting)
        {
            if (!_jointQuery.HasComp(uid) || IsSentThisTick(session, uid, cur))
                continue;

            GetJoined(session, uid);

            var held = false;
            foreach (var joined in session.JoinedSet)
            {
                if (!_metaQuery.TryGetComponent(joined, out var meta) || meta.PvsData == PvsIndex.Invalid)
                    continue;

                // A grid stays with the client once it was sent. Anything else may have left its view.
                var seen = session.DataMemory.GetRef(meta.PvsData.Index).LastSeen;
                held |= seen != GameTick.Zero && (_gridQuery.HasComp(joined) || seen + 1 >= cur);
            }

            if (held)
                AddWaitingJoined(session, fromTick);
        }
    }

    /// <summary>Fills <see cref="PvsSession.JoinedSet"/> with an entity and all it is joined to.</summary>
    private void GetJoined(PvsSession session, EntityUid uid)
    {
        var set = session.JoinedSet;
        var stack = session.JoinedStack;
        set.Clear();
        set.Add(uid);
        stack.Push(uid);

        while (stack.TryPop(out var next))
        {
            if (!_jointQuery.TryGetComponent(next, out var joints))
                continue;

            foreach (var joint in joints.Joints.Values)
            {
                if (set.Add(joint.BodyAUid))
                    stack.Push(joint.BodyAUid);
                if (set.Add(joint.BodyBUid))
                    stack.Push(joint.BodyBUid);
            }
        }
    }

    private void AddWaitingJoined(PvsSession session, GameTick fromTick)
    {
        foreach (var uid in session.JoinedSet)
        {
            if (session.ForceWaiting.Contains(uid))
                AddWaitingGrid(session, uid, fromTick);
        }
    }

    /// <summary>Adds a waiting grid, whatever is left of the budget, and takes it off that if it is new.</summary>
    private void AddWaitingGrid(PvsSession session, EntityUid uid, GameTick fromTick)
    {
        var cur = _gameTiming.CurTick;
        if (!_metaQuery.TryGetComponent(uid, out var meta) || meta.PvsData == PvsIndex.Invalid)
            return;

        ref var data = ref session.DataMemory.GetRef(meta.PvsData.Index);
        if (data.LastSeen == cur)
            return;

        // None of the other budgets apply, and it doesn't count against them either, or there would be nothing left for what
        // the client can see.
        var isNew = data.LastSeen == GameTick.Zero;
        var budget = session.Budget;
        session.Budget.NewLimit = int.MaxValue;
        session.Budget.EnterLimit = int.MaxValue;
        session.Budget.UnackedEnterLimit = int.MaxValue;

        if (HoldsParent(session, _xformQuery.GetComponent(uid).ParentUid, cur))
            AddEntity(session, (uid, meta), fromTick);
        else
            RecursivelyAddOverride(session, uid, fromTick, addChildren: false, mask: -1);

        session.Budget = budget;

        // Not if it was refused, as one that is still being deleted on the client is.
        if (isNew && data.LastSeen == cur)
            session.ForcedBudget -= GetForcedWeight(uid);
    }

    /// <summary>Whether the client has a grid's map or gets it in this state.</summary>
    private bool HoldsParent(PvsSession session, EntityUid uid, GameTick cur)
    {
        if (!_metaQuery.TryGetComponent(uid, out var meta) || meta.PvsData == PvsIndex.Invalid)
            return false;

        ref var data = ref session.DataMemory.GetRef(meta.PvsData.Index);
        return data.LastSeen == cur
               || data.EntityLastAcked != GameTick.Zero
               && (_forceHeld.Contains(meta.PvsData) || IsSessionForceHeld(session, meta.PvsData));
    }

    private bool IsSentThisTick(PvsSession session, EntityUid uid, GameTick cur)
    {
        return _metaQuery.TryGetComponent(uid, out var meta)
               && meta.PvsData != PvsIndex.Invalid
               && session.DataMemory.GetRef(meta.PvsData.Index).LastSeen == cur;
    }

    private int GetForcedWeight(EntityUid uid)
    {
        return _gridQuery.TryGetComponent(uid, out var grid) ? 1 + grid.Chunks.Count : 1;
    }

    /// <summary>Puts the grids nearest to one of the session's viewers first, and those on other maps last.</summary>
    private void SortByDistance(PvsSession session, List<(float Distance, EntityUid Uid)> queue)
    {
        for (var i = 0; i < queue.Count; i++)
        {
            var uid = queue[i].Uid;
            var xform = _xformQuery.GetComponent(uid);
            var distance = float.MaxValue;
            foreach (var viewer in session.Viewers)
            {
                if (viewer.Comp1.MapUid == xform.ParentUid)
                    distance = Math.Min(distance, Vector2.DistanceSquared(_transform.GetWorldPosition(viewer.Comp1), xform.LocalPosition));
            }

            queue[i] = (distance, uid);
        }

        queue.Sort(static (a, b) =>
        {
            var order = a.Distance.CompareTo(b.Distance);
            return order != 0 ? order : a.Uid.Id.CompareTo(b.Uid.Id);
        });
    }
}