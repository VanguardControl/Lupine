using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

/// <summary>
/// Class for storing session specific PVS data.
/// </summary>
internal sealed class PvsSession(ICommonSession session, ResizableMemoryRegion<PvsData> memoryRegion, int sentHistorySize)
{
#if DEBUG
    public HashSet<NetEntity> ToSendSet = new();
#endif

    public readonly ICommonSession Session = session;

    public readonly ResizableMemoryRegion<PvsData> DataMemory = memoryRegion;

    public INetChannel Channel => Session.Channel;

    /// <summary>
    /// All entities that this session saw during the last <see cref="PvsSystem.SentHistorySize"/> ticks.
    /// </summary>
    public OverflowDictionary<GameTick, List<PvsIndex>> PreviouslySent = new(sentHistorySize);

    /// <summary>
    /// <see cref="PreviouslySent"/> overflow in case a player's last ack is more than
    /// <see cref="PvsSystem.SentHistorySize"/> ticks behind the current tick.
    /// </summary>
    public (GameTick Tick, List<PvsIndex> SentEnts)? Overflow;

    /// <summary>
    /// The client's current visibility mask.
    /// </summary>
    public int VisMask;

    /// <summary>
    /// The list that is currently being prepared for sending.
    /// </summary>
    public List<PvsIndex>? ToSend;

    /// <summary>
    /// The <see cref="ToSend"/> list from the previous tick. Also caches the current tick that the PVS leave message
    /// should belong to, in case the processing is ever run asynchronously with normal system/game ticking.
    /// </summary>
    public (GameTick ToTick, List<PvsIndex> PreviouslySent)? LastSent;

    /// <summary>
    /// Lupine: tick of the last list in <see cref="PreviouslySent"/> that entities leaving view were worked out against,
    /// while states for this session are failing. Zero otherwise. See PvsSystem.StateErrors.cs.
    /// </summary>
    public GameTick LeaveFrom;

    /// <summary>
    /// Lupine: first tick at which this session may get another full state because its states keep failing.
    /// </summary>
    public GameTick NextResync;

    /// <summary>Lupine: ticks between the last such full state and <see cref="NextResync"/>.</summary>
    public uint ResyncWait;

    /// <summary>
    /// Lupine: this tick's visible chunks are incomplete, so no state is built from them.
    /// </summary>
    public bool GatherFailed;

    /// <summary>
    /// Visible chunks, sorted by proximity to the client's viewers.
    /// </summary>
    public readonly List<(PvsChunk Chunk, float ChebyshevDistance)> Chunks = new();

    /// <summary>
    /// Unsorted set of visible chunks. Used to construct the <see cref="Chunks"/> list.
    /// </summary>
    public readonly HashSet<PvsChunk> ChunkSet = new();

    /// <summary>
    /// Squared distance ta all of the visible chunks.
    /// </summary>
    public readonly List<float> ChunkDistanceSq = new();

    /// <summary>
    /// The client's current eyes/viewers.
    /// </summary>
    public Entity<TransformComponent, EyeComponent?>[] Viewers
        = Array.Empty<Entity<TransformComponent, EyeComponent?>>();

    /// <summary>
    /// If true, the client has explicitly requested a full state. Unlike the first state, we will send them all data,
    /// not just data that cannot be implicitly inferred from entity prototypes.
    /// </summary>
    public bool RequestedFull = false;

    /// <summary>
    /// The earliest time the client may request another full state.
    /// </summary>
    public TimeSpan FullStateRequestCooldownEnd;

    /// <summary>
    /// Lupine: the tick of this client's last full-state request and how many times in a row it asked for that same
    /// tick. A stock client stuck on a full state it can't apply repeats it every 10 seconds indefinitely.
    /// </summary>
    public GameTick FullStateRequestTick;

    /// <inheritdoc cref="FullStateRequestTick"/>
    public int FullStateRequestRepeats;

    /// <summary>Lupine: real time of the last request counted in <see cref="FullStateRequestRepeats"/>.</summary>
    public TimeSpan FullStateRequestCounted;

    /// <summary>Lupine: full states this client was sent on request since <see cref="FullStateWindowStart"/>.</summary>
    public int FullStates;

    /// <summary>Lupine: real time from which <see cref="FullStates"/> counts.</summary>
    public TimeSpan FullStateWindowStart;

    /// <summary>
    /// List of entity states to send to the client.
    /// </summary>
    public readonly List<EntityState> States = new();

    /// <summary>
    /// Information about the current number of entities that are being sent to the player this tick. Used to enforce
    /// pvs budgets.
    /// </summary>
    public PvsBudget Budget;

    /// <summary>
    /// <see cref="PvsBudget.EnteringSent"/> from the last state sent to this player.
    /// </summary>
    public int LastEnteringSent;

    /// <summary>
    /// The tick of the last acknowledged game state.
    /// </summary>
    public GameTick LastReceivedAck;

    /// <summary>
    /// Lupine: the newest tick the client itself has acked. <see cref="LastReceivedAck"/> also moves when a state is
    /// sent reliably, so it can't tell how far the client trails. Zero until its first ack. Game thread only.
    /// </summary>
    public GameTick LastClientAck;

    /// <summary>
    /// Lupine: the tick on which the last new client ack arrived, or on which states began to be sent; see
    /// PvsSystem.AckGuard.cs.
    /// </summary>
    public uint AckWaitStart;

    /// <summary>Lupine: the last tick on which that wait was checked.</summary>
    public uint AckWaitChecked;

    /// <summary>
    /// Lupine: a client ack raised <see cref="LastReceivedAck"/> since acks were last processed. Game thread only.
    /// </summary>
    public bool AckPending;

    /// <summary>
    /// Lupine: the tick of a state the send job delivered reliably, which counts as acked. Written only by the send job;
    /// the game thread reads and clears it after waiting for that job, so acks need no lock against it.
    /// </summary>
    public GameTick ReliableAck;

    /// <summary>
    /// Start tick for the time window of data that has to be sent to this player.
    /// </summary>
    public GameTick FromTick;

    // TODO PVS support this properly. I.e., add a command, and remove from _seenAllEnts
    public bool DisableCulling;

    /// <summary>
    /// List of entities that have left the player's view this tick.
    /// </summary>
    public readonly List<NetEntity> LeftView = new();

    /// <summary>
    /// List of chunk entities that have left the player's view this tick.
    /// </summary>
    public readonly List<NetEntity> LeftViewChunkEntities = new();

    public readonly List<SessionState> PlayerStates = new();

    /// <summary>
    /// Entities deleted since <see cref="FromTick"/> sent with the current game state.
    /// </summary>
    public readonly List<NetEntity> Deletions = new();

    /// <summary>
    /// Deleted entities that this session was sent, with the tick they were deleted on. Entries are removed once the
    /// session acks a later tick.
    /// </summary>
    public readonly List<(GameTick Tick, NetEntity Entity)> DeletionHistory = new();

    /// <summary>
    /// Whether this session was sent states with culling disabled since its PVS data was last cleared.
    /// </summary>
    /// <remarks>
    /// Those states don't record which entities were sent so every deletion has to be treated as one the session saw.
    /// </remarks>
    public bool SentUnculled;
    public uint LastMessage;
    public uint LastInput;

    /// <summary>
    /// The serialized game state object.
    /// </summary>
    public MemoryStream? StateStream;

    /// <summary>
    /// Whether we should force reliable sending of the <see cref="MsgState"/>.
    /// </summary>
    public bool ForceSendReliably { get; set; }

    /// <summary>
    /// Entities evicted from this client with the tick they were evicted on. An entry stays until the client acks a
    /// tick at or past it, since the deletion rides along in every state until then.
    /// </summary>
    public readonly List<(NetEntity Entity, GameTick Tick)> Evicted = new();

    /// <summary>
    /// Range-limited roots evicted from this client for the state being built. Everything the client holds under them is evicted on
    /// the session's thread before its next state is built; see <see cref="PvsSystem.EvictRootDescendants"/>.
    /// </summary>
    public readonly List<NetEntity> EvictedRoots = new();

    /// <summary>
    /// Lupine: range-limited roots that left this client's view, with the first tick without them, oldest first. The client
    /// has them until net.pvs_root_linger is over; see PvsSystem.LeftRoots.cs.
    /// </summary>
    public readonly Queue<(NetEntity Root, GameTick Left)> LeftRoots = new();

    /// <summary>Lupine: scratch set for what this client still needs of <see cref="LeftRoots"/>.</summary>
    public readonly HashSet<EntityUid> NeededRoots = new();

    /// <summary>Lupine: the state being built tells the client to delete entities that still exist.</summary>
    public bool HasNewEvictions;

    /// <summary>
    /// First tick at which this client's held entities are swept for eviction again.
    /// </summary>
    public GameTick NextEvictionSweep;

    /// <summary>
    /// Where the last eviction sweep stopped, so a budget-limited sweep walks the whole data memory over time.
    /// </summary>
    public int EvictionCursor;

    /// <summary>
    /// Scratch stack for evicting a swept entity's descendants with it. The sweep runs on this session's thread.
    /// </summary>
    public readonly Stack<TransformComponent> EvictStack = new();

    /// <summary>
    /// Last tick whose state left out a force-sent entity that isn't in <see cref="ForceWaiting"/>. Until the client acks a later state it may not hold the
    /// whole force-send list, so it takes the full walk; see PvsSystem.ForceDelta.cs.
    /// </summary>
    public GameTick ForceIncomplete;

    /// <summary>
    /// Lupine: stopwatch ticks this session's state took to build and serialise last tick, so the next tick starts the
    /// most expensive sessions first; see PvsSystem.MainThread.cs. The highest value before a full state.
    /// </summary>
    public long SerializeCost = long.MaxValue;

    /// <summary>Lupine: what this session's last state held; see PvsSystem.ViewMetrics.cs.</summary>
    public PvsBuiltState Built;

    /// <summary>
    /// Lupine: the chunks in view on <see cref="SampledTick"/> and how many entities of each were sent, until the next
    /// tick is set against them; see PvsSystem.ViewMetrics.cs.
    /// </summary>
    public readonly Dictionary<PvsChunk, int> SampledChunks = new();

    /// <inheritdoc cref="SampledChunks"/>
    public GameTick SampledTick;

    /// <summary>
    /// Lupine: what is left of <see cref="CVars.NetPvsForcedBudget"/> for the state being built; see
    /// PvsSystem.ForcedBudget.cs.
    /// </summary>
    public int ForcedBudget;

    /// <summary>
    /// Lupine: force-sent grids that the client isn't known to have yet, those already sent but not acked included.
    /// </summary>
    public readonly HashSet<EntityUid> ForceWaiting = new();

    /// <summary>Lupine: grids near any of this session's viewers this tick, whether or not they have PVS chunks.</summary>
    public readonly HashSet<EntityUid> ViewGrids = new();

    /// <summary>Lupine: scratch collections for <see cref="ForceWaiting"/>.</summary>
    public readonly List<(float Distance, EntityUid Uid)> ForceQueue = new();

    /// <inheritdoc cref="ForceQueue"/>
    public readonly HashSet<EntityUid> JoinedSet = new();

    /// <inheritdoc cref="ForceQueue"/>
    public readonly Queue<EntityUid> JoinedQueue = new();

    /// <summary>
    /// Lupine: joints that were left out of what this client was sent, as grid and other end. See
    /// PvsSystem.WithheldJoints.cs.
    /// </summary>
    public readonly HashSet<(NetEntity Grid, NetEntity Other)> WithheldJoints = new();

    /// <summary>Lupine: what is left of net.pvs_joined_max for the state being built.</summary>
    public int JoinedLeft;

    /// <summary>
    /// Lupine: scratch list for the grids near one of this session's viewers, so sessions can gather chunks in
    /// parallel.
    /// </summary>
    public List<Entity<Robust.Shared.Map.Components.MapGridComponent>> GridScratch = new();

    /// <summary>
    /// Lupine: this session's own force-send entries and their ancestors, cached while
    /// <see cref="ForceListVersion"/> and <see cref="ForceParentsVersion"/> match; see
    /// PvsSystem.SessionForceDelta.cs.
    /// </summary>
    public readonly List<PvsChunk.ChunkEntity> ForceCache = new();

    /// <summary>Lupine: uids in <see cref="ForceCache"/>.</summary>
    public readonly HashSet<EntityUid> ForceCacheSet = new();

    /// <summary>
    /// Lupine: PVS indices of <see cref="ForceCache"/> while the session force delta is on. The leave job and the
    /// eviction sweep skip them: the client keeps holding them though they aren't re-sent every tick.
    /// </summary>
    public readonly HashSet<PvsIndex> ForceHeld = new();

    /// <summary>Lupine: tick each cached entry joined this session's list, kept for DirtyBufferSize ticks.</summary>
    public readonly Dictionary<EntityUid, GameTick> ForceJoined = new();

    /// <summary>
    /// Lupine: entries of this session's list that aren't grids or maps. Their parents can change without
    /// GridParentChanged, so they keep the stock walk every tick.
    /// </summary>
    public readonly List<EntityUid> ForceUncached = new();

    /// <summary>Lupine: entries that left this session's list, sent once more so the leave job takes them.</summary>
    public readonly List<EntityUid> ForceDropped = new();

    /// <summary>Lupine: versions <see cref="ForceCache"/> was built from; -1 when never built.</summary>
    public int ForceListVersion = -1;

    /// <inheritdoc cref="ForceListVersion"/>
    public int ForceParentsVersion = -1;

    /// <summary>
    /// Clears all stored game state data. This should only be used after the game state has been serialized.
    /// </summary>
    public void ClearState()
    {
        PlayerStates.Clear();
        Deletions.Clear();
        Chunks.Clear();
        ChunkSet.Clear();
        States.Clear();
    }
}

/// <summary>
/// Class for storing session-specific information about when an entity was last sent to a player.
/// </summary>
/// <remarks>
/// Size is padded to 16 bytes so
/// </remarks>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsData
{
    /// <summary>
    /// Tick at which this entity was last sent to a player.
    /// </summary>
    public GameTick LastSeen;

    /// <summary>
    /// Tick at which an entity last left a player's PVS view.
    /// </summary>
    public GameTick LastLeftView;

    /// <summary>
    /// Stores the last tick at which a given entity was acked by a player. Used to avoid re-sending the whole entity
    /// state when an item re-enters PVS. This is only the same as the player's last acked tick if the entity was
    /// present in that state.
    /// </summary>
    public GameTick EntityLastAcked;

    /// <summary>
    /// Tick at which the server told this player to delete the entity because it had been out of view for too long.
    /// The entity is held back until the player acks a later tick, then sent as new if it re-enters view.
    /// </summary>
    public GameTick Evicted;
}

/// <summary>
/// Specialized struct with the same size as <see cref="PvsData"/> that is used to store metadata in the pinned PVsData array
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsMetadata
{
    /// <summary>
    /// Tick at which this entity was last sent to a player.
    /// </summary>
    public NetEntity NetEntity;

    public GameTick LastModifiedTick;

    // TODO PVS maybe store as int?
    // Theres extra space anyways, and the mask checks always need to convert to an int first, so it'd probably be faster too.
    public ushort VisMask;
    private byte _flags;

    /// <summary>
    /// Flag for whether this entity is a chunk entity and should we special-case its detachment.
    /// </summary>
    public bool IsChunkEntity
    {
        get => (_flags & 0x80) != 0;
        set => _flags = value ? (byte) (_flags | 0x80) : (byte) (_flags & ~0x80);
    }

    public EntityLifeStage LifeStage
    {
        get => (EntityLifeStage) (_flags & 0x7F);
        set => _flags = (byte) (((byte) value & 0x7F) | (_flags & 0x80));
    }

#if DEBUG
    // This struct is padded to a size of 16 so it's aligned to cache boundaries nicely.
    // We have this extra space that isn't being used,
    // so I'm opting to use them to make debugging the free list easier.
    // "Marker" overlaps with the field used by the free list (which occupies the unused memory of PvsMetadata).
    // So we set it to a bogus value and BAM! Errors are obvious!
    private byte Pad0;
    public uint Marker;
#endif

    [Conditional("DEBUG")]
    public void Validate(MetaDataComponent comp)
    {
        DebugTools.AssertEqual(NetEntity, comp.NetEntity);
        DebugTools.AssertEqual(VisMask, comp.VisibilityMask);
        DebugTools.Assert(LifeStage == comp.EntityLifeStage);
        DebugTools.Assert(LastModifiedTick == comp.EntityLastModifiedTick || LastModifiedTick.Value == 0);
    }
}

[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsMetadataFreeLink
{
#if DEBUG
    static unsafe PvsMetadataFreeLink()
    {
        DebugTools.Assert(sizeof(PvsMetadataFreeLink) == sizeof(PvsMetadata));
    }
#endif

    public int Pad0;
    public int Pad1;
    public int Pad2;
    // We offset the NextFree to be at the end of the struct.
    // This is so that it overlaps with the debug Marker field of PvsMetadata instead of real data.
    public PvsIndex NextFree;
}

/// <summary>
/// Lupine: what a state held and the stopwatch ticks it took; see PvsSystem.ViewMetrics.cs.
/// </summary>
internal struct PvsBuiltState
{
    public GameTick Tick;
    public bool Full;
    public int InView;
    public int States;
    public int Entering;
    public int New;
    public long BuildTime;
    public long SerializeTime;
}

/// <summary>
/// Struct for storing information about the current number of entities that are being sent to the player this tick.
/// Used to enforce pvs budgets.
/// </summary>
internal struct PvsBudget
{
    public int NewLimit;
    public int EnterLimit;
    public int DirtyCount;
    public int EnterCount;
    public int NewCount;

    /// <summary>
    /// Most entering entities the client can have unacknowledged at once. Entering entities are resent in every state
    /// until the client acks one containing them, so without this a burst of them grows states with the client's ping.
    /// </summary>
    public int UnackedEnterLimit;

    /// <summary>
    /// Entering entities sent in the previous state. Those that are still unacknowledged get resent this tick.
    /// </summary>
    public int UnackedEnterCarried;

    /// <summary>
    /// Entering entities sent so far this tick, including resends.
    /// </summary>
    public int EnteringSent;
}
