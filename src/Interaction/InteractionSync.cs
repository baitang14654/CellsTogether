using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.PortableCore;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync :
    IEventReceiver,
    IOnAdvancedModuleInitializing,
    IOnHeroUpdate
{
    private const double PlatePosTolerance = 8.0;

    private const double ChestPosTolerance = 16.0;

    private const double DoorPosTolerance = 16.0;

    private const double TeleportPosTolerance = 48.0;


    private const double SwitchBossRunePosTolerance = 32.0;



    private const double PortalPosTolerance = 48.0;

    private const double TileSizePx = 24.0;

    private const double DoorProximityRadiusPx = 100.0;

    private static readonly double DoorProximityRadiusSq = DoorProximityRadiusPx * DoorProximityRadiusPx;

    private const int DoorCloseDelayMs = 250;

    private const int DoorStateHeartbeatMs = 2000;

    private readonly ILogger _log;

    private readonly HashSet<Door> _openedDoors = new();

    private readonly Dictionary<Door, bool> _doorHadAutoClose = new();

    private readonly Dictionary<Door, (double X, double Y)> _doorStableAnchors = new();

    private readonly List<Door> _scratchDoorsToRemove = new();

    private readonly List<Door> _scratchDoorsToClose = new();



    private readonly HashSet<NativeGroundCell> _scratchAppliedBreakableGround = new();
    private readonly HashSet<(string Scope,NativeGroundCell Cell)> _settledGroundCells=new();
    private readonly Dictionary<(string Scope,NativeGroundCell Cell),long> _pendingGroundCells=new();
    private long _nextGroundRetry;

    private static readonly PropertyInfo? LevelTriggersProperty = typeof(Level).GetProperty("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? LevelTriggersField = typeof(Level).GetField("triggers", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly LevelInteractionCache CachedInteractionLevelData = new();

    private static Level? _cachedInteractionLevel;

    private static int _cachedInteractionEntityCount = -1;

    private static int _cachedInteractionTriggerCount = -1;

    private bool _applyingRemoteDoorEvents;

    private bool _applyingRemoteChestEvents;

    private bool _applyingRemotePressurePlateEvents;

    /// <summary>
    /// Generated GameProxy builds do not expose Hook_Button/Hook_ATSwitch consistently. Track each
    /// button's activation edge from the hero update instead, which keeps this compatible with the
    /// proxy shipped by the current DCCM/game build.
    /// </summary>
    private readonly Dictionary<dc.en.inter.button.Button, bool> _buttonActivationState = new();

    private bool _applyingRemoteVineLadderEvents;

    private bool _applyingRemoteTeleportEvents;

    private bool _applyingRemoteBreakableGroundEvents;

    private bool _applyingRemotePortalEvents;

    private readonly Dictionary<Elevator,(double Target,long Sent,bool Moving)> elevatorTracks=new();
    private readonly Dictionary<(Elevator Elevator, int UserId), InteractionSequence> _elevatorLastAppliedSequence = new();

    /// <summary>
    /// Keyed on Entity rather than PressurePlate: the same INTERPLATE pulse now also carries button
    /// activations, and a button is a different Interactive subclass.
    /// </summary>
    private readonly Dictionary<(Entity Activator, int UserId), InteractionSequence> _pressurePlateLastAppliedSequence = new();

    private readonly Dictionary<Door, string> _lastAuthoritativeDoorState = new();

    private readonly Dictionary<Door, long> _lastDoorStateSentTickMs = new();

    private Level? _interactionRuntimeLevel;

    private long _nextElevatorSequence;

    private long _nextPressurePlateSequence;

    private static int s_suppressRemoteCurseDepth;

    internal static bool IsRemoteCurseSuppressed => s_suppressRemoteCurseDepth > 0;

    internal static void RunWithSuppressedRemoteCurse(Action action)
    {
        if (action == null)
            return;

        s_suppressRemoteCurseDepth++;
        try
        {
            action();
        }
        finally
        {
            s_suppressRemoteCurseDepth--;
        }
    }

    public InteractionSync(ModEntry entry)
    {
        _log = entry.Logger;
        EventSystem.AddReceiver(this);
    }

    void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
    {
        entry.Logger.Information("\x1b[32m[[InteractionSync] Initializing InteractionSync...]\x1b[0m ");

        Hook_Hero.curse += Hook_Hero_curse;
        Hook_Hero.displayCursePopup += Hook_Hero_displayCursePopup;
        dc.en.inter.door.Hook_MoneyDoor.get_curse += Hook_MoneyDoor_get_curse;

        dc.en.inter.door.Hook_LockedDoorButton.onActivate += Hook_KeyButton_activate;
        Hook_Door.init += Hook_Door_init;
        Hook_Door.open += Hook_Door_open;
        Hook_Door.openWithAKick += Hook_Door_openWithAKick;
        Hook_Door.openFast += Hook_Door_openFast;
        Hook_Door.close += Hook_Door_close;
        Hook_Door.closeFast += Hook_Door_closeFast;
        Hook_Door.onDamage += Hook_Door_onDamage;
        Hook_Door.onDie += Hook_Door_onDie;

        Hook_PressurePlate.trigger += Hook_PressurePlate_trigger;
        // f22419 identifies the actual chosen tier. f22389 also latches both siblings,
        // so the generic rising-edge observer must never infer a choice from their bits.
        dc.en.inter.button.Hook_BossRushTierButton.onActivationSuccess += Hook_RushTier_success;
        // Don't hook executeOn - it fires every frame when standing, causing infinite event flood
        Hook_TreasureChest.open += Hook_TreasureChest_open;
        Hook_ShopBooth.onActivate += (orig,booth,hero,longPress) =>
        {
            var mod=ModEntry.Instance;
            if(mod?.RestorePurchasedOffer(booth)==true)return;
            mod?.ObserveShopPurchase(booth,hero);
            orig(booth,hero,longPress);
            mod?.CheckShopPurchase(booth);
        };
        Hook_ShopBooth.buy += (orig,booth,hero,showFx) =>
        {
            // Hero.pickItem invokes buy only on success, including the
            // confirmation after swapping a full equipment slot.
            var mod=ModEntry.Instance;
            mod?.BeginShopPayment(booth,hero);
            orig(booth,hero,showFx);
            mod?.CheckShopPurchase(booth);
        };
        Hook_VineLadder.activate += Hook_VineLadder_activate;
        Hook_Teleport.open += Hook_Teleport_open;
        Hook_Portal.show += Hook_Portal_show;
        Hook_Portal.close += Hook_Portal_close;
        Hook_Hero.breakBreakableGround += Hook_Hero_breakBreakableGround;
        Hook_SwitchBossRune.canBeActivated += Hook_SwitchBossRune_canBeActivated;
        Hook_SwitchBossRune.close += Hook_SwitchBossRune_close;
        Hook_SwitchBossRune.updateCells += Hook_SwitchBossRune_updateCells;
    }

    private static (double x,double y) GetEntityPixelPos(Entity e)
    {
        // Rendering can be culled or not yet created. Shared world interaction
        // addresses are based on the native simulation position on both peers.
        if (e==null) return (double.NaN,double.NaN);
        try { return ((e.cx+e.xr)*TileSizePx,(e.cy+e.yr)*TileSizePx); }
        catch { return (double.NaN,double.NaN); }
    }

    private static bool IsFinitePosition(double x, double y)
    {
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static string GetCurrentInteractionLevelId()
    {
        try
        {
            return ModEntry.MayMergeNativeWorld(LobbySession.NetRef)?ModEntry.Instance?.CurrentWorldScope??string.Empty:string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsInteractionEventForCurrentLevel(string? eventLevelId)
    {
        var scope=GetCurrentInteractionLevelId();
        return CoopWorldScope.Matches(scope,eventLevelId);
    }

    private static T SafeRead<T>(Func<T> fn, T fallback)
    {
        return NativeCall.Read(fn, fallback);
    }

    private static void ApplyAndRelease<T>(List<T> events, Action<List<T>> apply)
    {
        try
        {
            apply(events);
        }
        finally
        {
            NetNode.ReleaseConsumedList(events);
        }
    }

    private static bool IsNetReadyForSend(NetNode? net) =>
        net != null && net.IsAlive && net.id > 0;

    private bool TrySendInteractEvent(Entity entity, Action<double, double> send, string logContext)
    {
        if (!IsNetReadyForSend(LobbySession.NetRef))
            return false;
        try
        {
            if (entity==null || !ModEntry.SameNativeProxy(entity._level,ModEntry.me?._level) ||
                string.IsNullOrEmpty(GetCurrentInteractionLevelId())) return false;
            var (x, y) = GetEntityPixelPos(entity);
            if (!IsFinitePosition(x,y)) return false;
            send(x, y);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] {LogContext} send failed", logContext);
            return false;
        }
    }

    private long lastInteractionEpoch;
    private NetNode? interactionSession;

    void IOnHeroUpdate.OnHeroUpdate(double dt)
    {
        var net = LobbySession.NetRef;
        if (net == null || !net.IsAlive)
            return;

        GameDataSync.PumpBossRuneHudRefresh();

        EnsureInteractionRuntimeLevel(ModEntry.me?._level);
        long epoch=net.LocalSeat?.Epoch??0;
        if(lastInteractionEpoch!=epoch || !ReferenceEquals(net,interactionSession))
        {
            // The owner may change without a Level change. A new peer
            // can also reuse a slot and restart its elevator sequence.
            if(!ReferenceEquals(net,interactionSession))_pressurePlateLastAppliedSequence.Clear();
            _waitingPulleys.Clear();
            interactionSession=net;
            lastInteractionEpoch=epoch;
            elevatorTracks.Clear();
            _elevatorLastAppliedSequence.Clear();
            _lastAuthoritativeDoorState.Clear();
            _lastDoorStateSentTickMs.Clear();
            _lastPersistentInteractionHeartbeatMs=0;
        }
        FlushPulleys(ModEntry.me?._level);
        PollLocalButtonActivations(ModEntry.me?._level);

        if (net.TryConsumeInterDoorEvents(out var doorEvents))
            ApplyAndRelease(doorEvents, ApplyRemoteDoorEvents);

        if (net.TryConsumeInterElevatorEvents(out var elevEvents))
            NetNode.ReleaseConsumedList(elevEvents); // Obsolete step pulses never toggle a moving car.
        PollElevators(net);

        if (net.TryConsumeInterElevatorStateEvents(out var elevatorStateEvents))
            ApplyAndRelease(elevatorStateEvents, ApplyRemoteElevatorStateEvents);

        if (net.TryConsumeInterPressurePlateEvents(out var plateEvents))
            ApplyAndRelease(plateEvents, ApplyRemotePressurePlateEvents);

        if (net.TryConsumeInterTreasureChestEvents(out var chestEvents))
            ApplyAndRelease(chestEvents, ApplyRemoteTreasureChestEvents);

        if (net.TryConsumeInterVineLadderEvents(out var vineLadderEvents))
            ApplyAndRelease(vineLadderEvents, ApplyRemoteVineLadderEvents);

        if (net.TryConsumeInterTeleportEvents(out var teleportEvents))
            ApplyAndRelease(teleportEvents, ApplyRemoteTeleportEvents);

        if (net.TryConsumeInterPortalEvents(out var portalEvents))
            ApplyAndRelease(portalEvents, ApplyRemotePortalEvents);

        if (net.DrivesCombat)
        {
            CheckAndCloseDoorsWhenNoOneNearby();
            BroadcastAuthoritativeDoorStates(net);
            // Same cadence, same reasoning as the door broadcast: keep re-asserting the mechanisms
            // that DRIVE those doors so a missed activation packet, a peer that was still loading,
            // or a late joiner all converge instead of staying permanently out of sync.
            BroadcastAuthoritativePersistentInteractions(net);
        }
        if (
#if TOGETHER_QA
            ModEntry.Qa660MayDrainGround() &&
#endif
            net.TryConsumeInterBreakableGroundEvents(out var breakableGroundEvents))
            ApplyAndRelease(breakableGroundEvents, ApplyRemoteBreakableGroundEvents);
        RetryPendingGroundCells();

        if (net.TryConsumeBossRuneUpdateCells(out var updateCellsEvents))
            ApplyAndRelease(updateCellsEvents, ApplyRemoteBossRuneUpdateCells);
    }

    private void EnsureInteractionRuntimeLevel(Level? level)
    {
        if (ModEntry.SameNativeProxy(_interactionRuntimeLevel,level))
            return;

        _interactionRuntimeLevel = level;

        // Door.init runs before the first hero update in a new biome. Preserve entries that already
        // belong to the new level, otherwise we would erase the original autoClose value immediately
        // after the hook captured it. Only stale doors from the disposed level are removed.
        _scratchDoorsToRemove.Clear();
        foreach (var door in _openedDoors)
        {
            if (door == null || level == null || !SafeRead(() => ModEntry.SameNativeProxy(door._level,level), false))
                _scratchDoorsToRemove.Add(door!);
        }
        for (var i = 0; i < _scratchDoorsToRemove.Count; i++)
            _openedDoors.Remove(_scratchDoorsToRemove[i]);

        var staleAutoCloseDoors = new List<Door>();
        foreach (var door in _doorHadAutoClose.Keys)
        {
            if (door == null || level == null || !SafeRead(() => ModEntry.SameNativeProxy(door._level,level), false))
                staleAutoCloseDoors.Add(door!);
        }
        for (var i = 0; i < staleAutoCloseDoors.Count; i++)
            _doorHadAutoClose.Remove(staleAutoCloseDoors[i]);

        var staleDoorAnchors = new List<Door>();
        foreach (var door in _doorStableAnchors.Keys)
        {
            if (door == null || level == null || !SafeRead(() => ModEntry.SameNativeProxy(door._level,level), false))
                staleDoorAnchors.Add(door!);
        }
        for (var i = 0; i < staleDoorAnchors.Count; i++)
            _doorStableAnchors.Remove(staleDoorAnchors[i]);

        ClearRuntimeStateForLevel();
    }

    private void ClearRuntimeStateForLevel()
    {
        _lastAuthoritativeDoorState.Clear();
        _lastDoorStateSentTickMs.Clear();
        elevatorTracks.Clear();
        _elevatorLastAppliedSequence.Clear();
        _pressurePlateLastAppliedSequence.Clear();
        _waitingPulleys.Clear();
        _buttonActivationState.Clear();
        _rushTierSelections.Clear();
        _settledGroundCells.Clear(); _pendingGroundCells.Clear(); _nextGroundRetry=0;
        CachedInteractionLevelData.Clear();
        _cachedInteractionLevel = null;
        _cachedInteractionEntityCount = -1;
        _cachedInteractionTriggerCount = -1;
        ClearPersistentInteractionStateForLevel();
    }

}
