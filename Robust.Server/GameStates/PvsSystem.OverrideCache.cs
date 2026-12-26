using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Lupine: the lists of global overrides and force-sent entities, with their parents and children, were put together again
// every tick from thousands of entities. They are now kept until the sets they come from change, or an entity in them, or
// a child of one, gets another parent, appears or is deleted.
internal sealed partial class PvsSystem
{
    private bool _overridesStale = true;
    private int _overridesVersion;

    /// <summary>
    /// The global overrides and everything under them, whose children are all in the list. What an override is attached to
    /// is in the list as well, but not its other children: a map gets new ones all the time.
    /// </summary>
    private readonly HashSet<EntityUid> _globalOverrideParents = new();

    private bool AreOverridesStale() => _overridesStale || _overridesVersion != _pvsOverride.GlobalVersion;

    private void OnOverridesCached()
    {
        _overridesStale = false;
        _overridesVersion = _pvsOverride.GlobalVersion;
        CacheForcedGrids();
    }

    /// <summary>
    /// Has the lists put together again if this entity is in them, or a parent it leaves or joins is, whose children are.
    /// </summary>
    private void CheckOverrideParent(EntityUid uid, EntityUid oldParent, EntityUid newParent)
    {
        if (_overridesStale)
            return;

        _overridesStale = _forceOverrideSet.Contains(uid)
                          || _globalOverrideSet.Contains(uid)
                          || _globalOverrideParents.Contains(oldParent)
                          || _globalOverrideParents.Contains(newParent);
    }

    /// <summary>Checks that putting the lists together again would give the same ones.</summary>
    [Conditional("DEBUG")]
    private void VerifyOverrideCache()
    {
        var force = new List<PvsChunk.ChunkEntity>();
        var global = new List<PvsChunk.ChunkEntity>();
        var set = new HashSet<EntityUid>();
        foreach (var uid in _pvsOverride.ForceSend)
        {
            CacheOverrideParents(uid, force, set, out _);
        }

        set.Clear();
        foreach (var uid in _pvsOverride.GlobalOverride)
        {
            CacheOverrideParents(uid, global, set, out var xform);
            CacheOverrideChildren(xform, global, set);
        }

        DebugTools.Assert(force.Select(x => (x.Uid, x.Ptr)).SequenceEqual(_cachedForceOverride.Select(x => (x.Uid, x.Ptr))),
            "The cached force-send list is out of date.");
        DebugTools.Assert(global.Select(x => (x.Uid, x.Ptr)).SequenceEqual(_cachedGlobalOverride.Select(x => (x.Uid, x.Ptr))),
            "The cached global override list is out of date.");
    }
}