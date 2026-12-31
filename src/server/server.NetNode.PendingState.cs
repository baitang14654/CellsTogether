using System;
using System.Collections.Generic;
using DeadCellsMultiplayerMod.AdvancedCoop;
using DeadCellsMultiplayerMod.Interaction;

public sealed partial class NetNode
{
    internal sealed class PendingQueue<T>
    {
        private readonly int _maxCount;
        private List<T> _items = new();
        internal long DroppedCount { get; private set; }

        internal PendingQueue(int maxCount)
        {
            _maxCount = Math.Max(1, maxCount);
        }

        internal void Clear() => _items.Clear();
#if TOGETHER_QA
        internal IReadOnlyList<T> QaContents => _items;
#endif

        internal int RemoveAll(Predicate<T> match) => _items.RemoveAll(match);

        private int MakeRoom(int incoming)
        {
            int skip = Math.Max(0, incoming - _maxCount);
            int evict = Math.Max(0, _items.Count - (_maxCount - (incoming - skip)));
            if (evict > 0) _items.RemoveRange(0, evict);
            DroppedCount += (long)skip + evict;
            return skip;
        }

        internal void AddBounded(T item)
        {
            MakeRoom(1);
            _items.Add(item);
        }

        internal void AppendBounded(IReadOnlyList<T> items)
        {
            if (items == null || items.Count == 0) return;
            for (var i = MakeRoom(items.Count); i < items.Count; i++)
                _items.Add(items[i]);
        }

        internal bool TryConsume(out List<T> snapshot)
        {
            if (_items.Count == 0)
            {
                snapshot = EmptyListCache<T>.Instance;
                return false;
            }

            snapshot = _items;
            _items = RentConsumedList<T>(snapshot.Count);
            return true;
        }
    }

    private sealed class LatestValueQueue<TKey, TValue> where TKey : notnull
    {
        private readonly int _maxCount;
        private List<TValue> _items = new();
        private readonly Dictionary<TKey, int> _slots = new();
        internal long DroppedCount { get; private set; }

        internal LatestValueQueue(int maxCount)
        {
            _maxCount = Math.Max(1, maxCount);
        }

        internal void Clear()
        {
            _items.Clear();
            _slots.Clear();
        }

        internal void RemoveAll(Predicate<TValue> match, Func<TValue, TKey> key)
        {
            if (_items.RemoveAll(match) == 0) return;
            _slots.Clear();
            for (int i = 0; i < _items.Count; i++) _slots[key(_items[i])] = i;
        }

        internal void Upsert(TKey key, TValue value, Func<TValue, TValue, TValue>? merge = null)
        {
            if (_slots.TryGetValue(key, out var slot))
            {
                _items[slot] = merge == null ? value : merge(_items[slot], value);
                return;
            }

            if (_items.Count >= _maxCount)
            {
                DroppedCount += _items.Count;
                _items.Clear();
                _slots.Clear();
            }

            _slots[key] = _items.Count;
            _items.Add(value);
        }

        internal bool TryConsume(out List<TValue> snapshot)
        {
            if (_items.Count == 0)
            {
                snapshot = EmptyListCache<TValue>.Instance;
                return false;
            }

            snapshot = _items;
            _items = RentConsumedList<TValue>(snapshot.Count);
            _slots.Clear();
            return true;
        }
    }

    private readonly PendingQueue<RemoteAttack> _pendingAttacks = new(PendingAttackLimit);
    private readonly PendingQueue<MobStateSnapshot> _pendingMobStates = new(PendingMobStateLimit);
    private readonly LatestValueQueue<(int Generation, int SyncId), MobMoveSnapshot> _pendingMobMoves = new(PendingMobMoveLimit);
    private readonly PendingQueue<MobHit> _pendingMobHits = new(PendingMobHitLimit);
    private readonly PendingQueue<MobDie> _pendingMobDies = new(PendingMobDieLimit);
    private readonly PendingQueue<MobAttack> _pendingMobAttacks = new(PendingMobAttackLimit);
    private readonly LatestValueQueue<(int Generation,int User,int Mob),MobDraw> _pendingMobDraws = new(PendingMobDrawLimit);
    private readonly PendingQueue<MobRegistryEntry> _pendingMobRegistry = new(PendingMobStateLimit);
    private readonly PendingQueue<ExitReadyState> _pendingExitReadyStates = new(PendingControlStateLimit);
    private readonly PendingQueue<ExitTransitionCommit> _pendingExitTransitionCommits = new(PendingControlStateLimit);
    private HostSpawnAnchor? _latestHostSpawnAnchor;
    private readonly PendingQueue<PlayerDownState> _pendingPlayerDownStates = new(PendingControlStateLimit);
    private readonly PendingQueue<PlayerReviveRequest> _pendingPlayerReviveRequests = new(PendingControlStateLimit);
    private readonly PendingQueue<InterDoorEvent> _pendingInterDoorEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterElevatorEvent> _pendingInterElevatorEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterElevatorStateEvent> _pendingInterElevatorStateEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterPressurePlateEvent> _pendingInterPressurePlateEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterTreasureChestEvent> _pendingInterTreasureChestEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterVineLadderEvent> _pendingInterVineLadderEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterTeleportEvent> _pendingInterTeleportEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterBreakableGroundEvent> _pendingInterBreakableGroundEvents = new(PendingInteractionLimit);
    private readonly PendingQueue<InterBossRuneUpdateCellsEvent> _pendingBossRuneUpdateCells = new(PendingInteractionLimit);
    private readonly PendingQueue<InterPortalEvent> _pendingInterPortalEvents = new(PendingInteractionLimit);
    private int _primaryRemoteId;
}
