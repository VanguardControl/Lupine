using System;
using System.Collections.Generic;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Wolfgate: evicts long-unseen entities from clients.
//
// A client never drops an entity that left its view; it parks it in nullspace and keeps it until it reconnects.
// A ghost touring the sector ends up holding the whole sector, and frame time collapses under the GC. The server
// now tells a client to delete entities it has not been sent for a while and sends them as new if they come back.
// Nothing changes on the client: a deletion of a detached entity is an ordinary deletion to it.
//
// A deleted entity's children are moved to nullspace by the client without being marked as out of view, so they are
// never restored when they come back: the server sends only what changed since the client last acked them. An entity
// that left view first is already marked and is safe. A range-limited root is the exception, as it is deleted the
// tick after it leaves view, while the client is still working through its children's departures 75 a tick
// (net.pvs_exit_budget). Its descendants are evicted with it (EvictRootDescendants). The sweep likewise evicts an
// entity's whole held subtree at once, so no child is left to be sent while its parent is held back.
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Entities <see cref="EvictRootDescendants"/> looks at by going down from the roots before it changes to going up
    /// from what the client holds. A planet's grid has over 100,000 entities, of which a client holds a few thousand.
    /// </summary>
    internal const int EvictWalkLimit = 2048;

    /// <summary>
    /// Evicts everything a client holds under each range-limited root the leave job evicted from it, so the client
    /// deletes those entities with the root and gets them as new on return. Runs on the session's own thread, before its
    /// state is built, which is the state the eviction rides in.
    /// </summary>
    internal void EvictRootDescendants(PvsSession session)
    {
        if (session.EvictedRoots.Count == 0)
            return;

        var curTick = _gameTiming.CurTick;
        var evicted = 0;
        var limit = EvictWalkLimit;
        var stack = session.EvictStack;
        stack.Clear();

        foreach (var root in session.EvictedRoots)
        {
            // A root deleted on the server lists its descendants in the session's deletion history.
            if (TryGetEntity(root, out var uid) && _xformQuery.TryGetComponent(uid, out var xform))
                stack.Push(xform);
        }

        evicted += EvictDescendants(session, curTick, stack, skipForceHeld: false, ref limit);

        // Too many to go through: what is left of the subtrees is on the stack.
        if (stack.Count > 0)
            evicted += EvictHeldUnder(session, curTick, stack);

        stack.Clear();
        session.EvictedRoots.Clear();

        if (evicted > 0)
            Log.Debug($"Evicted {evicted} entities under range-limited roots from {session.Session}");
    }

    /// <summary>
    /// Evicts everything this client holds under the given entities, as <see cref="EvictDescendants"/> does, but by
    /// going through what the client holds. The cost depends on that and the size of the entity table, not on how many
    /// entities there are under the roots.
    /// </summary>
    private int EvictHeldUnder(PvsSession session, GameTick tick, Stack<TransformComponent> roots)
    {
        var under = new Dictionary<EntityUid, int>(roots.Count);
        foreach (var root in roots)
        {
            under[root.Owner] = 0;
        }

        var found = new List<(int Depth, int Index)>();
        var deepest = 0;
        var data = session.DataMemory.GetSpan();
        var size = Math.Min(data.Length, _metadataMemory.CurrentSize);

        for (var i = 0; i < size; i++)
        {
            // Never sent to this client, already evicted from it, or a free slot, which is zeroed.
            ref var entry = ref data[i];
            if (entry.LastSeen == GameTick.Zero || entry.LastSeen == tick)
                continue;

            ref var meta = ref _metadataMemory.GetRef(i);
            if (meta.LifeStage >= EntityLifeStage.Terminating
                || !TryGetEntity(meta.NetEntity, out var uid)
                || !_xformQuery.TryGetComponent(uid, out var xform))
            {
                continue;
            }

            var depth = GetDepthUnder(xform.ParentUid, under);
            if (depth < 0)
                continue;

            found.Add((depth, i));
            deepest = Math.Max(deepest, depth);
        }

        // Parents before their children, as going down the tree gives them. The state lists evictions from the last to
        // the first, so the client deletes children first and has nothing to detach from a parent it is deleting.
        for (var level = 0; level <= deepest; level++)
        {
            foreach (var (depth, index) in found)
            {
                if (depth != level)
                    continue;

                session.Evicted.Add((_metadataMemory.GetRef(index).NetEntity, tick));
                data[index] = new PvsData { Evicted = tick };
            }
        }

        return found.Count;
    }

    /// <summary>
    /// How many levels an entity is below the nearest of the roots, which are in <paramref name="known"/> with 0, or -1 if
    /// it isn't under any. Results are kept in <paramref name="known"/>.
    /// </summary>
    private int GetDepthUnder(EntityUid uid, Dictionary<EntityUid, int> known)
    {
        if (!uid.IsValid())
            return -1;

        if (known.TryGetValue(uid, out var depth))
            return depth;

        // Deleting an entity takes its descendants along, through the session's deletion history.
        depth = _xformQuery.TryGetComponent(uid, out var xform)
                && _metaQuery.TryGetComponent(uid, out var meta)
                && meta.EntityLifeStage < EntityLifeStage.Terminating
            ? GetDepthUnder(xform.ParentUid, known)
            : -1;

        if (depth >= 0)
            depth++;

        known[uid] = depth;
        return depth;
    }

    /// <summary>
    /// Evicts everything this client holds under <paramref name="root"/>. Reads transforms only and writes only the
    /// session's own data, so a session thread can run it with its own stack.
    /// </summary>
    private int EvictDescendants(PvsSession session, TransformComponent root, GameTick tick,
        Stack<TransformComponent> stack, bool skipForceHeld)
    {
        stack.Clear();
        stack.Push(root);
        var limit = int.MaxValue;
        return EvictDescendants(session, tick, stack, skipForceHeld, ref limit);
    }

    /// <summary>
    /// Evicts everything this client holds under the entities on the stack. Stops at one that has more children than
    /// are left of <paramref name="limit"/>; the stack then has the entities still to be gone through.
    /// </summary>
    private int EvictDescendants(PvsSession session, GameTick tick, Stack<TransformComponent> stack, bool skipForceHeld,
        ref int limit)
    {
        var evicted = 0;

        while (stack.TryPeek(out var xform) && xform.ChildCount <= limit)
        {
            stack.Pop();
            limit -= xform.ChildCount;

            var children = xform.ChildEnumerator;
            while (children.MoveNext(out var child))
            {
                if (!_xformQuery.TryGetComponent(child, out var childXform)
                    || !_metaQuery.TryGetComponent(child, out var meta))
                {
                    continue;
                }

                // Deleting takes its descendants along, through the session's deletion history.
                if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
                    continue;

                if (meta.PvsData == PvsIndex.Invalid)
                {
                    stack.Push(childXform);
                    continue;
                }

                // Force-sent entities stay with the client; see SweepEvictions.
                if (skipForceHeld && (_forceHeld.Contains(meta.PvsData) || IsSessionForceHeld(session, meta.PvsData)))
                    continue;

                stack.Push(childXform);

                // Never sent to this client, or already evicted from it. Or in the state being built: the sweep runs after
                // the send set, so an entity just reparented under a stale parent is in view and stays.
                ref var data = ref session.DataMemory.GetRef(meta.PvsData.Index);
                if (data.LastSeen == GameTick.Zero || data.LastSeen == tick)
                    continue;

                session.Evicted.Add((meta.NetEntity, tick));
                data = new PvsData { Evicted = tick };
                evicted++;
            }
        }

        return evicted;
    }

    private void OnEvictSecondsChanged(float value) => _evictAgeTicks = SecondsToTicks(value);

    private void OnEvictIntervalChanged(float value) => _evictIntervalTicks = Math.Max(1, SecondsToTicks(value));

    private void OnEvictBudgetChanged(int value) => _evictBudget = Math.Max(0, value);

    private void OnEvictScanChanged(int value) => _evictScanSlots = Math.Max(1, value);

    /// <summary>Slots one sweep scans per session; see <see cref="CVars.NetPvsEvictScan"/>.</summary>
    private int _evictScanSlots = 16384;

    private uint SecondsToTicks(float seconds)
    {
        return seconds <= 0 ? 0 : (uint) Math.Ceiling(seconds * _gameTiming.TickRate);
    }

    /// <summary>
    /// Evicts entities this client has held out of view for longer than <see cref="CVars.NetPvsEvictSeconds"/>.
    /// Runs on the session's own thread once the state's send set is built, and only writes the session's own data.
    /// </summary>
    private void SweepEvictions(PvsSession session)
    {
        var curTick = _gameTiming.CurTick;
        if (_evictAgeTicks == 0 || _evictBudget == 0 || curTick.Value <= _evictAgeTicks)
            return;

        if (curTick < session.NextEvictionSweep)
            return;

        session.NextEvictionSweep = new GameTick(curTick.Value + _evictIntervalTicks);

        var cutoff = new GameTick(curTick.Value - _evictAgeTicks);
        var data = session.DataMemory.GetSpan();
        var size = Math.Min(data.Length, _metadataMemory.CurrentSize);
        var cursor = session.EvictionCursor;
        var budget = _evictBudget;
        var evicted = 0;

        // A slice of the table per sweep, carried on from where the last one stopped: a full scan of 600k slots for
        // every session was 24 ms/s on the state-sending threads.
        var scan = Math.Min(size, _evictScanSlots);
        for (var n = 0; n < scan && budget > 0; n++)
        {
            if (cursor >= size)
                cursor = 0;

            var index = cursor++;
            ref var entry = ref data[index];

            // Never sent, in view, or seen recently. Freed slots are zeroed, so they fall out here too.
            if (entry.LastSeen == GameTick.Zero || entry.LastSeen >= cutoff)
                continue;

            // Deleted but not yet returned to the free list: the session's deletion history already covers it.
            ref var meta = ref _metadataMemory.GetRef(index);
            if (meta.LifeStage >= EntityLifeStage.Terminating)
                continue;

            // Force-sent entities are only re-sent when they change, so an old LastSeen is not "out of view".
            if (_forceHeld.Contains(new PvsIndex(index)) || IsSessionForceHeld(session, new PvsIndex(index)))
                continue;

            session.Evicted.Add((meta.NetEntity, curTick));
            entry = new PvsData { Evicted = curTick };
            budget--;
            evicted++;

            // Lupine: what the client holds under it goes too. Its children sit at unrelated slots, so one left behind
            // could come back into view while this entity is still held back after the eviction: the client would
            // attach it to an entity that the same state deletes, leave it in nullspace, and never be sent it again.
            if (TryGetEntity(meta.NetEntity, out var uid) && _xformQuery.TryGetComponent(uid, out var xform))
            {
                var descendants = EvictDescendants(session, xform, curTick, session.EvictStack, skipForceHeld: true);
                budget -= descendants;
                evicted += descendants;
            }
        }

        session.EvictionCursor = cursor;

        if (evicted > 0)
            Log.Debug($"Evicted {evicted} entities from {session.Session}");
    }

    /// <summary>
    /// An evicted entity stays unsent until the client has acked a tick past the eviction. The client applies
    /// deletions after entity states, so a re-send in the same state as the deletion would be deleted too.
    /// </summary>
    private static bool IsHeldBackAfterEviction(ref PvsData data, GameTick fromTick)
    {
        if (data.Evicted == GameTick.Zero)
            return false;

        if (data.Evicted > fromTick)
            return true;

        data.Evicted = GameTick.Zero;
        return false;
    }

    /// <summary>
    /// Adds this client's own evictions to <see cref="PvsSession.Deletions"/>, after <see cref="GetDeletions"/> has
    /// put in the entities deleted on the server. Evictions the client has acked are dropped. An evicted entity has
    /// its PVS data reset, so deleting it on the server later doesn't list it a second time.
    /// </summary>
    private void AddEvictions(PvsSession session)
    {
        var fromTick = session.FromTick;
        var deletions = session.Deletions;

        var evicted = session.Evicted;
        for (var i = evicted.Count - 1; i >= 0; i--)
        {
            var (netEntity, tick) = evicted[i];
            if (tick > fromTick)
                deletions.Add(netEntity);
            else
                evicted.RemoveSwap(i);
        }
    }
}
