using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using dc.level;
using ModCore.Utilities;
using Rand = dc.libs.Rand;

namespace DeadCellsMultiplayerMod
{
    internal partial class GameDataSync
    {
        private static readonly object _levelGraphLock = new();
        private static readonly Dictionary<string, LevelGraphSync> _remoteLevelGraphs = new(StringComparer.Ordinal);
        // Used only when the host recipe names this exact revision; not a fallback.
        private static readonly Dictionary<(string Map,long Graph),LevelGraphSync> _recipeGraphReplays=new();
        private static long _nextLevelGraphSequence;
        // Graph ordering is per level, not global. A challenge room/sublevel can legitimately
        // arrive after the next biome's graph (or vice versa) during late-join replay. A single
        // global "last sequence" incorrectly discarded valid graphs for other level ids and left
        // the client generating its own world.
        private static long _graphReceiveOrder;
        private static readonly Dictionary<string, (long Seq, string? Digest)> _lastReceivedLevelGraphSequenceByLevelId = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, long> _lastAppliedLevelGraphSequenceByLevelId = new(StringComparer.Ordinal);
        private static readonly JsonSerializerOptions GraphJson=new()
        {
            DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
        private const int MaxRemoteLevelGraphPayloadChars = 1_000_000;
        private const int MaxRemoteLevelGraphNodes = 4096;
        private const int MaxCachedRemoteLevelGraphs = 8;

        private sealed class LevelGraphSync
        {
            public int V { get; set; } = 1;
            public long Seq { get; set; }
            public string LevelId { get; set; } = string.Empty;
            [JsonIgnore]
            public long ReceiveOrder { get; set; }
            [JsonIgnore]
            public string? WireDigest {get;set;}
            public string? RootUid { get; set; }
            public int ZLinkId { get; set; }
            public double? PostGraphRandSeed { get; set; }
            public List<LevelGraphNodeSync> Nodes { get; set; } = new();
        }

        internal sealed class LevelGraphNodeSync
        {
            public string Uid { get; set; } = string.Empty;
            public string? ParentUid { get; set; }
            public string? SubTeleportUid { get; set; }
            public bool IsZRoot { get; set; }
            public string RType { get; set; } = string.Empty;
            public int Group { get; set; }
            public int Id { get; set; }
            public int Flags { get; set; }
            public string? ForcedTemplateId { get; set; }
            public string? ExitLevel { get; set; }
            public string? ExitName { get; set; }
            public int? ExitColor { get; set; }
            public int ChildPriority { get; set; }
            public int X { get; set; }
            public int Y { get; set; }
            public int SpawnDistance { get; set; }
            public double FillerWeight { get; set; }
            public int? ParentLinkConstraint { get; set; }
            public List<string>? ChildrenUids { get; set; }
            public List<string>? ZChildrenUids { get; set; }
            public List<int>? Npcs { get; set; }
            public List<LevelGraphZLinkSync>? ZLinks { get; set; }
            public LevelGraphGenDataSync? GenData { get; set; }
        }

        internal sealed class LevelGraphZLinkSync
        {
            public int Id { get; set; }
            public string DestUid { get; set; } = string.Empty;
            public string? DoorId { get; set; }
            public int? ContentClue { get; set; }
        }

        internal sealed class LevelGraphGenDataSync
        {
            public int? AltarItemGroup { get; set; }
            public bool? BrLegendaryMultiTreasure { get; set; }
            public bool? Broken { get; set; }
            public int? Cells { get; set; }
            public int? DoorCost { get; set; }
            public int? DoorCurse { get; set; }
            public bool? FlaskRefill { get; set; }
            public bool? ForcePauseTimer { get; set; }
            public bool? IsCliffPath { get; set; }
            public int? ItemLevelBonus { get; set; }
            public bool? KillsMultiTreasure { get; set; }
            public bool? Locked { get; set; }
            public int? MaxPerks { get; set; }
            public double? Mins { get; set; }
            public bool? NoHealingShop { get; set; }
            public bool? ShouldBeFlipped { get; set; }
            public int? GenSubTeleportTo { get; set; }
            public bool? TimedMultiTreasure { get; set; }
            public bool? ZDoorLock { get; set; }
            public string? SpecificBiome { get; set; }
            public string? ItemInWall { get; set; }
            public int? Merchant { get; set; }
            public LevelGraphZDoorTypeSync? ZDoorType { get; set; }
        }

        internal sealed class LevelGraphZDoorTypeSync
        {
            public int RawIndex { get; set; }
            public int? IntParam0 { get; set; }
            public double? DoubleParam0 { get; set; }
        }

        // ApplyLevelGraph requires a complete side-door plan before touching
        // native nodes. Reject the same malformed data before it can wake a
        // waiting loader or advance the received sequence for this level.
        private static bool UsableGraph(LevelGraphSync graph)
        {
            if (graph.V != 1 || graph.Seq < 0 || string.IsNullOrWhiteSpace(graph.LevelId) ||
                graph.LevelId.Length > 128 || graph.LevelId.Any(char.IsControl) ||
                graph.PostGraphRandSeed is double seed && !double.IsFinite(seed) ||
                graph.Nodes == null || !SideDoorPlan.TryBuild(graph.Nodes,graph.ZLinkId,out _,out _))
                return false;
            // SideDoorPlan checked the UIDs. Keep an invalid parent chain or
            // incomplete destination from advancing the cached revision either.
            var rooms = graph.Nodes.ToDictionary(n => n.Uid, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(graph.RootUid) && !rooms.ContainsKey(graph.RootUid)) return false;
            var checkedRooms = new HashSet<string>(StringComparer.Ordinal);
            var path = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in graph.Nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.SubTeleportUid) && !rooms.ContainsKey(node.SubTeleportUid) ||
                    !ValidChildren(node.ChildrenUids, node.Uid, false) || !ValidChildren(node.ZChildrenUids, node.Uid, true))
                    return false;
                path.Clear();
                var at = node;
                while (!checkedRooms.Contains(at.Uid))
                {
                    if (!path.Add(at.Uid)) return false;
                    if (string.IsNullOrWhiteSpace(at.ParentUid)) break;
                    if (!rooms.TryGetValue(at.ParentUid, out at)) return false;
                }
                checkedRooms.UnionWith(path);
                if (!double.IsFinite(node.FillerWeight) ||
                    node.GenData?.Mins is double minutes && !double.IsFinite(minutes) ||
                    node.GenData?.ZDoorType?.DoubleParam0 is double value && !double.IsFinite(value))
                    return false;
            }
            return true;

            bool ValidChildren(List<string>? order, string parent, bool side)
            {
                if (order == null) return true;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var id in order)
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id) || !rooms.TryGetValue(id, out var child) ||
                        child.ParentUid != parent || child.IsZRoot != side) return false;
                return true;
            }
        }

        public static void ReceiveLevelGraph(string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                return;
            if (payload.Length > MaxRemoteLevelGraphPayloadChars)
            {
                _log?.Warning("[NetMod] Rejected oversized level graph payload ({Length} chars)", payload.Length);
                return;
            }

            try
            {
                var graph = JsonSerializer.Deserialize<LevelGraphSync>(payload);
                if (graph == null || string.IsNullOrWhiteSpace(graph.LevelId))
                    return;
                if (!UsableGraph(graph))
                {
                    _log?.Warning(
                        "[NetMod] Rejected invalid level graph level={LevelId} nodes={Count}",
                        graph.LevelId,
                        graph.Nodes?.Count ?? -1);
                    return;
                }

                graph.WireDigest=NativeWorldRecipe.Digest(payload);
                lock (_levelGraphLock)
                {
                    // Multiple levels commonly arrive in a single clock tick on rejoin.
                    graph.ReceiveOrder = ++_graphReceiveOrder;
                    if (graph.Seq > 0)
                    {
                        bool received = _lastReceivedLevelGraphSequenceByLevelId.TryGetValue(graph.LevelId, out var last);
                        if (received && last.Seq == graph.Seq && last.Digest != graph.WireDigest) return;
                        var recipeKey=(graph.LevelId,graph.Seq);
                        // Old distinct graphs may still be required by a pinned
                        // sublevel. The same key cannot change its contents.
                        if (_recipeGraphReplays.TryGetValue(recipeKey,out var known) &&
                            !string.Equals(known.WireDigest,graph.WireDigest,StringComparison.Ordinal))
                            return;
                        if(!_recipeGraphReplays.ContainsKey(recipeKey) && _recipeGraphReplays.Count>=30)
                            _recipeGraphReplays.Remove(_recipeGraphReplays.MinBy(x=>x.Value.ReceiveOrder).Key);
                        _recipeGraphReplays[recipeKey]=graph;
                        Monitor.PulseAll(_levelGraphLock);
                        if (_lastAppliedLevelGraphSequenceByLevelId.TryGetValue(graph.LevelId, out var appliedSeq) &&
                            graph.Seq <= appliedSeq)
                        {
                            _log?.Debug(
                                "[NetMod] Ignored already-applied level graph seq={Seq} applied={Applied} level={LevelId}",
                                graph.Seq,
                                appliedSeq,
                                graph.LevelId);
                            return;
                        }

                        // An unconsumed level can fall out of the bounded cache.
                        // Accept an exact retransmission in response to LGRAPHREQ.
                        if (received && (graph.Seq < last.Seq ||
                            graph.Seq == last.Seq && _remoteLevelGraphs.ContainsKey(graph.LevelId)))
                        {
                            _log?.Debug(
                                "[NetMod] Ignored stale level graph seq={Seq} last={Last} level={LevelId}",
                                graph.Seq,
                                last.Seq,
                                graph.LevelId);
                            return;
                        }

                        _lastReceivedLevelGraphSequenceByLevelId[graph.LevelId] = (graph.Seq, graph.WireDigest);
                    }

                    else if (_lastReceivedLevelGraphSequenceByLevelId.ContainsKey(graph.LevelId) ||
                             _lastAppliedLevelGraphSequenceByLevelId.ContainsKey(graph.LevelId))
                        return;

                    _remoteLevelGraphs[graph.LevelId] = graph;
                    TrimRemoteLevelGraphCacheLocked();
                    Monitor.PulseAll(_levelGraphLock);
                }

                _log?.Information(
                    "[NetMod] Received level graph for {LevelId} ({Count} nodes, seq={Seq})",
                    graph.LevelId,
                    graph.Nodes.Count,
                    graph.Seq);

                // Lobby auto-start waits on HasPendingRemoteLevelGraph; re-arm if seed/exec
                // already arrived before this LGRAPH.
                LobbySession.NotifyClientLaunchPrerequisiteProgress();

                if(graph.LevelId=="PrisonStart" && LobbySession.NetRef is {IsHost:false} client)
                    NotifyCellMaterial(client);
                // LGRAPH is world data, not permission to reload. The verified
                // cell transition or world barrier owns the one native reload.
                // A raw graph-triggered reload raced 2 -> 5 BC and disposed the
                // level used by an already running transition (.xMin in Haxe).
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to parse level graph sync: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// The received graph is the ONLY way a client can reproduce the host's procedural layout;
        /// the run seed alone does not determine it. Expiring it on a wall-clock TTL (it used to be
        /// 60s, and the expiry also ran from inside the wait loop) silently converted "the client
        /// took a while to reach LevelGen" into "the client generated an unrelated map with
        /// different rooms, passages and exits" - the mid-run-join and slow-client desync.
        ///
        /// Cache pressure is therefore bounded by count (LRU) only, never by age: entries are
        /// consumed on apply, replaced per level generation, and cleared wholesale by
        /// <see cref="ResetTransientNetworkState"/>, so a stale entry cannot outlive its session.
        /// </summary>
        private static void TrimRemoteLevelGraphCacheLocked()
        {
            while (_remoteLevelGraphs.Count > MaxCachedRemoteLevelGraphs)
                _remoteLevelGraphs.Remove(_remoteLevelGraphs.MinBy(pair => pair.Value.ReceiveOrder).Key);
        }

        internal static bool HasPendingRemoteLevelGraph(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            lock (_levelGraphLock)
            {
                return _remoteLevelGraphs.ContainsKey(levelId);
            }
        }

        public static void SendLevelGraph(string levelId, RoomNode? root, LevelStruct? graph, Rand? rng, NetNode? net)
        {
            if (net == null || !net.IsAlive)
            {
                _log?.Information("[NetMod] Skip level graph send for {LevelId}: net unavailable", levelId);
                return;
            }

            if (graph == null || string.IsNullOrWhiteSpace(levelId))
            {
                _log?.Warning("[NetMod] Skip level graph send: invalid graph/levelId (level={LevelId})", levelId);
                return;
            }

            try
            {
                var sync = CaptureLevelGraph(levelId, graph);
                if (sync == null)
                {
                    _log?.Warning("[NetMod] CaptureLevelGraph returned null for {LevelId} (allLen={AllLen})", levelId, graph.all?.length ?? -1);
                    return;
                }

                if (sync.Nodes.Count == 0)
                {
                    _log?.Warning("[NetMod] Captured empty level graph for {LevelId} (allLen={AllLen})", levelId, graph.all?.length ?? -1);
                    return;
                }

                try
                {
                    sync.RootUid = root?.uid?.ToString();
                }
                catch
                {
                }

                try
                {
                    if (rng != null)
                        sync.PostGraphRandSeed = rng.seed;
                }
                catch
                {
                }

                sync.Seq = Interlocked.Increment(ref _nextLevelGraphSequence);
                var json = JsonSerializer.Serialize(sync, GraphJson);
                net.SendLevelGraph(levelId, json);
                _log?.Information("[NetNode] Sent level graph for {LevelId} ({Count} nodes, seq={Seq}, postRand={PostRand})",
                    levelId,
                    sync.Nodes.Count,
                    sync.Seq,
                    sync.PostGraphRandSeed.HasValue ? sync.PostGraphRandSeed.Value.ToString(CultureInfo.InvariantCulture) : "n/a");
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to send level graph for {LevelId}: {Message}", levelId, ex.Message);
            }
        }

        internal static string? RestoreHostGraphSequence(string levelId,string raw)
        {
            try
            {
                var saved=JsonSerializer.Deserialize<LevelGraphSync>(raw);
                if (saved==null || !string.Equals(saved.LevelId,levelId,StringComparison.Ordinal) ||
                    !UsableGraph(saved) || !saved.PostGraphRandSeed.HasValue) return null;
                saved.Seq=Interlocked.Increment(ref _nextLevelGraphSequence);
                return JsonSerializer.Serialize(saved, GraphJson);
            }
            catch(JsonException) {return null;}
        }

        public static bool TryApplyRemoteLevelGraph(string levelId, LevelStruct? graph, Rand? rng, int timeoutMs, out RoomNode? appliedRoot, out string reason)
        {
            reason = string.Empty;
            appliedRoot = null;
            if (graph == null || string.IsNullOrWhiteSpace(levelId))
            {
                reason = "invalid arguments";
                return false;
            }

            var requested=ModEntry.ActiveGuestWorldGraph(levelId);
            if (!TryWaitGetRemoteLevelGraph(levelId,timeoutMs,requested,out var remoteGraph))
            {
                reason = requested!=null ? $"authoritative graph revision {requested.Graph} or content hash not received" : "remote graph not received";
                return false;
            }

            if (remoteGraph == null || remoteGraph.Nodes == null || remoteGraph.Nodes.Count == 0)
            {
                reason = "remote graph payload empty";
                return false;
            }

            // RoomNode registers itself on the supplied structure. Keep the
            // original containers until both reconstruction and RNG have succeeded.
            try
            {
                var oldList = graph.all;
                var oldIndex = graph.nodes;
                var oldNextId = graph.zLinkId;
                var oldSeed = rng != null && remoteGraph.PostGraphRandSeed.HasValue ? rng.seed : (double?)null;
                bool applied = ApplyLevelGraph(graph, remoteGraph, out appliedRoot, out reason);
                bool restoreSeed = false;
                if (applied && rng != null && remoteGraph.PostGraphRandSeed is double seed)
                {
                    try { rng.seed = seed; }
                    catch (Exception ex)
                    {
                        applied = false;
                        restoreSeed = true;
                        reason = "failed to apply post-graph rand seed: " + ex.Message;
                    }
                }
                if (!applied)
                {
                    appliedRoot = null;
                    graph.all = oldList;
                    graph.nodes = oldIndex;
                    graph.zLinkId = oldNextId;
                    if (restoreSeed && oldSeed.HasValue) rng!.seed = oldSeed.Value;
                    return false;
                }
            }
            catch (Exception ex)
            {
                appliedRoot = null;
                reason = (reason.Length > 0 ? reason + " / " : "") + "level graph checkpoint: " + ex.Message;
                return false;
            }

            if (remoteGraph.Seq > 0)
            {
                lock (_levelGraphLock)
                {
                    if(!_lastAppliedLevelGraphSequenceByLevelId.TryGetValue(levelId,out var previous) || remoteGraph.Seq>previous)
                        _lastAppliedLevelGraphSequenceByLevelId[levelId] = remoteGraph.Seq;
                }
            }

            // Only consume a graph after it was successfully bound. If application failed
            // because the local LevelStruct was still being replaced, keep the authoritative
            // payload cached: the already-scheduled in-level reload can retry it and a repeated
            // host cache response with the same sequence does not have to be accepted again.
            ConsumeRemoteLevelGraph(levelId,remoteGraph.Seq);

            // FTL / HL cast correlation: pair with host "Sent level graph" and client combat/restart logs.
            // Repro surface: client PrisonStart (or any level) with remote graph, host_restart, then dive/combat.
            try
            {
                var rootUid = remoteGraph.RootUid ?? "?";
                try
                {
                    if (appliedRoot != null)
                        rootUid = appliedRoot.uid?.ToString() ?? rootUid;
                }
                catch
                {
                }

                _log?.Information(
                    "[NetMod] Remote level graph applied (FTL correlation) levelId={LevelId} nodes={Count} rootUid={RootUid} postRandSeed={PostRand} postRandApplied={PostRandApplied}",
                    levelId,
                    remoteGraph.Nodes.Count,
                    rootUid,
                    remoteGraph.PostGraphRandSeed.HasValue
                        ? remoteGraph.PostGraphRandSeed.Value.ToString(CultureInfo.InvariantCulture)
                        : "n/a",
                    rng != null && remoteGraph.PostGraphRandSeed.HasValue);
            }
            catch
            {
            }

            return true;
        }

        internal static bool HasNativeRecipeGraphs(NativeWorldRecipe recipe)
        {
            lock(_levelGraphLock)
            {
                if(!TryMatchRecipeGraph(recipe.Map,recipe.GraphFor(recipe.Map),out _))return false;
                return recipe.Sides==null || recipe.Sides.All(side=>TryMatchRecipeGraph(side.Map,side,out _));
            }
        }

        private static bool TryMatchRecipeGraph(string level,NativeWorldGraph? wanted,out LevelGraphSync? graph)
        {
            if(wanted==null)return _remoteLevelGraphs.TryGetValue(level,out graph);
            return _recipeGraphReplays.TryGetValue((level,wanted.Graph),out graph) && wanted.Matches(graph.Seq,graph.WireDigest);
        }

        private static bool TryWaitGetRemoteLevelGraph(string levelId,int timeoutMs,NativeWorldGraph? wanted,out LevelGraphSync? graph)
        {
            graph = null;
            if (string.IsNullOrWhiteSpace(levelId))
                return false;

            var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            var nextRequestAt = 0L;

            while (true)
            {
                if (SteamP2PInProcessBridge.HasActiveBridge)
                {
                    ModEntry.PumpInProcessSteamIoOnMainThread();
                    ModEntry.TryRunSteamCallbacksSerialized();
                }

                var now = Environment.TickCount64;
                lock (_levelGraphLock)
                {
                    if (TryMatchRecipeGraph(levelId,wanted,out var found))
                    {
                        graph = found;
                        return true;
                    }
                }

                var remaining = deadline - now;
                if (timeoutMs <= 0 || remaining <= 0)
                    return false;

                // Reliable delivery can still be interrupted by a reconnect, a transition race or
                // a host send that happened just before this client finished switching levels.
                // Request the cached authoritative graph periodically instead of ever silently
                // committing a locally generated layout.
                if (now >= nextRequestAt)
                {
                    try { LobbySession.NetRef?.RequestLevelGraph(levelId); } catch { }
                    nextRequestAt = now + 1000;
                }

                var waitSliceMs = SteamP2PInProcessBridge.HasActiveBridge ? 15L : 250L;
                lock (_levelGraphLock)
                {
                    if (TryMatchRecipeGraph(levelId,wanted,out var found))
                    {
                        graph = found;
                        return true;
                    }

                    Monitor.Wait(_levelGraphLock, (int)Math.Min(Math.Max(1, remaining), waitSliceMs));
                }
            }
        }

        private static void ConsumeRemoteLevelGraph(string levelId,long graphSequence)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return;

            lock (_levelGraphLock)
            {
                if(_remoteLevelGraphs.TryGetValue(levelId,out var active) && active.Seq==graphSequence)
                    _remoteLevelGraphs.Remove(levelId);
            }
        }

        internal static void ResetGeneratedLevelSyncForRestart()
        {
            ResetRestartPackets();
            ResetLevelReloadState();
            ClearPendingBossRuneReloadState();
        }

        internal static void ResetRestartPackets(NetNode? owner=null)
        {
            if((owner??LobbySession.NetRef) is {IsHost:false} guest)guest.ClearNativeWorldRecipeCache();
            // A same-run restart revisits the same level ids. Never let the client's old cached
            // seed/graph satisfy the new generation before the host has produced the replacement.
            lock (_levelSeedLock)
            {
                if(owner!=null && !ReferenceEquals(owner,LobbySession.NetRef))return;
                _remoteLevelSeedsByLevelId.Clear();
                _lastReceivedLevelSeedSequenceByLevelId.Clear();
                _lastAppliedLevelSeedSequenceByLevelId.Clear();
                Monitor.PulseAll(_levelSeedLock);
            }

            lock (_levelGraphLock)
            {
                if(owner!=null && !ReferenceEquals(owner,LobbySession.NetRef))return;
                _remoteLevelGraphs.Clear();
                _recipeGraphReplays.Clear();
                // The sequence watermarks MUST be cleared together with the cached graphs. The
                // host re-broadcasts its cached level graphs after a same-run restart with the
                // SAME sequence numbers; keeping the watermarks made every re-broadcast look
                // "stale" (seq <= last), so the client never received the graph again, generated
                // its own layout and aborted the session with WORLD DESYNC (observed live:
                // "Ignored stale level graph seq=6 last=6" -> "WORLD DESYNC ... aborted").
                _lastReceivedLevelGraphSequenceByLevelId.Clear();
                _lastAppliedLevelGraphSequenceByLevelId.Clear();
                Monitor.PulseAll(_levelGraphLock);
            }

        }

        internal static void ResetTransientNetworkState()
        {
            lock (_levelSeedLock)
            {
                _remoteLevelSeedsByLevelId.Clear();
                _lastReceivedLevelSeedSequenceByLevelId.Clear();
                _lastAppliedLevelSeedSequenceByLevelId.Clear();
                Monitor.PulseAll(_levelSeedLock);
            }

            lock (_levelGraphLock)
            {
                _remoteLevelGraphs.Clear();
                _recipeGraphReplays.Clear();
                _lastReceivedLevelGraphSequenceByLevelId.Clear();
                _lastAppliedLevelGraphSequenceByLevelId.Clear();
                Monitor.PulseAll(_levelGraphLock);
            }
            Interlocked.Exchange(ref _nextLevelGraphSequence, 0);

            ResetLevelReloadState();
            ClearPendingBossRuneReloadState();
            ClearRemoteSerializerState(restoreLocal: true, "transient_network_reset");
        }
    }
}
