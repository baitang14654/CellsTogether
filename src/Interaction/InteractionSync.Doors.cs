using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    // LockedDoor.hx:123 updates closed/locked directly before dispatching its
    // native animation. A failed attempt must never advertise an unlock.
    private void Hook_KeyButton_activate(dc.en.inter.door.Hook_LockedDoorButton.orig_onActivate orig,
        dc.en.inter.door.LockedDoorButton self, Hero hero, bool flag)
    {
        var door = self.door;
        bool wasLocked = door is { destroyed:false, locked:true };
        var key=wasLocked && !_applyingRemoteDoorEvents && hero==ModEntry.me &&
            LobbySession.NetRef is {IsAlive:true,IsHost:false} ? door?.keyKind : null;
        int before=key==null ? -1 : hero.inventory?.countItemKind(key) ?? -1;
        orig(self, hero, flag);
        if (wasLocked && door is { destroyed:false, locked:false, _closed:false } &&
            hero == ModEntry.me && door._level == hero._level)
        {
            // The original button removes exactly one Inventory item only on success.
            // Announce that native debit before the player can leave the interaction.
            if(key!=null && before>0 && hero.inventory?.countItemKind(key)==before-1)
                ModEntry.Instance?.PublishNativeDoorKeySpend(hero,key.ToString(),before);
            if (_openedDoors.Contains(door)) return;
            _openedDoors.Add(door);
            TrySendDoorEvent(door, "open");
        }
    }

    private void Hook_Door_init(Hook_Door.orig_init orig, Door self)
    {
        orig(self);
        if (self == null)
            return;

        _doorStableAnchors[self] = ComputeDoorStableAnchor(self);
        var net = LobbySession.NetRef;
        if (net != null && net.IsAlive)
        {
            _doorHadAutoClose[self] = SafeRead(() => self.autoClose, false);
            self.autoClose = false;
        }
    }

    private void Hook_Door_open(Hook_Door.orig_open orig, Door self, int openDir, int? durationMs, double? finalRatio)
    {
        orig(self, openDir, durationMs, finalRatio);
        _openedDoors.Add(self);
        TrySendDoorEvent(self, "open");
    }

    private void Hook_Door_openWithAKick(Hook_Door.orig_openWithAKick orig, Door self, Hero by)
    {
        orig(self, by);
        _openedDoors.Add(self);
        TrySendDoorEvent(self, "open");
    }

    private void Hook_Door_openFast(Hook_Door.orig_openFast orig, Door self, int dir, double? finalFactor)
    {
        orig(self, dir, finalFactor);
        _openedDoors.Add(self);
        TrySendDoorEvent(self, "open");
    }

    private void Hook_Door_close(Hook_Door.orig_close orig, Door self, Ref<int> delayMs)
    {
        orig(self, delayMs);
        _openedDoors.Remove(self);
        TrySendDoorEvent(self, "close");
    }

    private void Hook_Door_closeFast(Hook_Door.orig_closeFast orig, Door self, HlAction cb)
    {
        orig(self, cb);
        _openedDoors.Remove(self);
        TrySendDoorEvent(self, "close");
    }

    private void Hook_Hero_curse(
        Hook_Hero.orig_curse orig,
        Hero self,
        int count,
        dc.String reason,
        Ref<bool> hidePopup,
        Ref<bool> useAltSound)
    {
        if (IsRemoteCurseSuppressed)
        {
            _log.Debug("[InteractionSync][CurseIsolation] suppressed remote-replayed curse count={Count} reason={Reason}",
                count, SafeRead(() => reason?.ToString() ?? string.Empty, string.Empty));
            return;
        }
        orig(self, count, reason, hidePopup, useAltSound);
    }

    private void Hook_Hero_displayCursePopup(
        Hook_Hero.orig_displayCursePopup orig,
        Hero self,
        int count,
        dc.String reason,
        Ref<bool> hidePopup)
    {
        if (IsRemoteCurseSuppressed)
            return;
        orig(self, count, reason, hidePopup);
    }

    private int? Hook_MoneyDoor_get_curse(
        dc.en.inter.door.Hook_MoneyDoor.orig_get_curse orig,
        dc.en.inter.door.MoneyDoor self)
    {
        if (IsRemoteCurseSuppressed)
            return null;
        return orig(self);
    }

    private static bool IsRemoteGhostAttack(AttackData? attack)
    {
        if (attack == null)
            return false;
        try
        {
            return attack.source is DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing;
        }
        catch
        {
            return false;
        }
    }

    private void Hook_Door_onDamage(Hook_Door.orig_onDamage orig, Door self, AttackData a)
    {
        if (IsRemoteGhostAttack(a))
        {
            // Bank exit debt-check doors are personal per player's own ATM debt; never let a teammate's ghost smash yours.
            if (self is dc.en.inter.door.BankMoneyCheckDoor)
                return;
            RunWithSuppressedRemoteCurse(() => orig(self, a));
            return;
        }

        orig(self, a);
        TrySendDoorEvent(self, "damage");
    }

    private void Hook_Door_onDie(Hook_Door.orig_onDie orig, Door self)
    {
        orig(self);
        _openedDoors.Remove(self);
        TrySendDoorEvent(self, "die");
    }

    private void TrySendDoorEvent(Door self, string action)
    {
        // Triggered doors are host-scripted; their exact native state is synchronized separately
        // with map scope and marker identity rather than inferred from a local swing/lock flag.
        if (_applyingRemoteDoorEvents)
            return;
        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net))
            return;
        // Keep a host's terminal break event even when the native entity was
        // destroyed before the next host-room door snapshot could enumerate it.
        if(self is dc.en.inter.door.TriggeredDoor &&
           (net?.IsHost!=true || action!="die" && !(action=="damage" && IsDoorBroken(self)))) return;
        try
        {
            var (x, y) = GetDoorStableAnchor(self);
            var broken = action == "die" || SafeRead(() => self.broken, false);
            net!.SendInterDoor(net.id, x, y, action, broken, GetCurrentInteractionLevelId());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Door send failed");
        }
    }

    private (double X, double Y) GetDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        if (_doorStableAnchors.TryGetValue(door, out var anchor))
            return anchor;

        anchor = ComputeDoorStableAnchor(door);
        _doorStableAnchors[door] = anchor;
        return anchor;
    }

    private static bool IsAnyPlayerNearby(Level level, double doorX, double doorY)
    {
        var hero = ModEntry.me;
        if (hero != null && hero._level == level)
        {
            if (IsEntityAliveForProximity(hero))
            {
                var (hx, hy) = GetEntityPixelPos(hero);
                var dx = hx - doorX;
                var dy = hy - doorY;
                if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                    return true;
            }
        }

        for (var i = 0; i < ModEntry.clients.Length; i++)
        {
            var client = ModEntry.clients[i];
            if (client == null)
                continue;
            if (client._level != level)
                continue;
            if (!IsEntityAliveForProximity(client))
                continue;

            var (cx, cy) = GetEntityPixelPos(client);
            var dx = cx - doorX;
            var dy = cy - doorY;
            if (dx * dx + dy * dy <= DoorProximityRadiusSq)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Inline try/catch replacement for SafeRead(lambda) pairs: this runs per door per frame and
    /// each capturing lambda allocated a closure + delegate.
    /// </summary>
    private static bool IsEntityAliveForProximity(Entity entity)
    {
        try
        {
            return !entity.destroyed && entity.life > 0;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyDoorDie(Door door)
    {
        _openedDoors.Remove(door);
        if (!IsDoorBroken(door))
        {
            // Breaking a MoneyDoor or BankMoneyCheckDoor via remote replay must NEVER curse the
            // local player; only the peer who actually broke the door receives the curse.
            RunWithSuppressedRemoteCurse(() =>
            {
                door.life = 0;
                door.onDie();
            });
        }
    }

    /// <summary>Inline replacement for per-frame SafeRead(lambda) closure allocations.</summary>
    private static bool IsDoorBroken(Door door)
    {
        try
        {
            return door.broken;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDoorGone(Door door)
    {
        try
        {
            return door.destroyed || door.broken;
        }
        catch
        {
            return true;
        }
    }

    private void BroadcastAuthoritativeDoorStates(NetNode net)
    {
        var level = ModEntry.me?._level;
        if (level == null || !net.IsHost || !IsNetReadyForSend(net))
            return;

        var now = System.Environment.TickCount64;

        // Polling every door's native state costs several cached-reflection reads + boxed numeric
        // conversions per door per frame. Door transitions are seconds-long animations; a 100ms
        // poll is indistinguishable to the receiving client while cutting this to ~10% of the
        // per-frame cost. The 2s heartbeat below still guarantees convergence after packet loss.
        if (now - _lastDoorPollTickMs < DoorStatePollIntervalMs)
            return;
        _lastDoorPollTickMs = now;

        var cache = GetInteractionCache(level);

        for (var i = 0; i < cache.Doors.Count; i++)
        {
            var door = cache.Doors[i];
            if (door == null || door is dc.en.inter.door.TriggeredDoor && !IsDoorBroken(door))
                continue;

            var state = GetAuthoritativeDoorState(door);
            var changed = !_lastAuthoritativeDoorState.TryGetValue(door, out var previous) ||
                          !string.Equals(previous, state, StringComparison.Ordinal);
            var activeHeartbeat = state != "state_closed" &&
                                  (!_lastDoorStateSentTickMs.TryGetValue(door, out var lastSent) ||
                                   now - lastSent >= DoorStateHeartbeatMs);
            if (!changed && !activeHeartbeat)
                continue;

            _lastAuthoritativeDoorState[door] = state;
            _lastDoorStateSentTickMs[door] = now;
            var (x, y) = GetDoorStableAnchor(door);
            net.SendInterDoor(net.id, x, y, state, state == "state_broken", GetCurrentInteractionLevelId());
        }
    }

    private const int DoorStatePollIntervalMs = 100;
    private long _lastDoorPollTickMs;

    private string GetAuthoritativeDoorState(Door door)
    {
        if (IsDoorBroken(door))
            return "state_broken";

        // A locked door is script-controlled (boss arena seals, locked key doors). Never advertise it as open.
        if (SafeRead(() => door.locked, false))
            return "state_closed";

        // Native dc.en.inter.Door tracks state via _closed and openFactor (not opened/ratio).
        if (!SafeRead(() => door._closed, true))
            return "state_open";

        if (SafeRead(() => door.openFactor, 0.0) > 0.45)
            return "state_open";

        return _openedDoors.Contains(door) ? "state_open" : "state_closed";
    }

    internal static bool ShouldRejectRemoteDoorOpenCore(
        bool isBossDoor,
        bool isBankDebtDoor,
        bool isDoorLocked,
        bool hasLivingTrackedBoss,
        int localBankDebt)
    {
        // Boss arena seals (BossDoor) must stay under local boss-fight script control while locked or while a boss lives.
        if (isBossDoor)
            return isDoorLocked || hasLivingTrackedBoss;

        // Bank exit debt-check doors remain personal if the local player still owes unpaid Bank ATM debt.
        if (isBankDebtDoor && localBankDebt > 0)
            return true;

        // All other world doors (LockedDoor/Key doors, CardLockedDoor, MariaDoor, MoneyDoor, TimedDoor, TriggeredDoor,
        // ATDoor, BasicDoor) MUST unlock and open when a teammate unlocks/opens them.
        return false;
    }

    private bool ShouldRejectRemoteDoorOpen(Door door)
    {
        var isBossDoor = door is dc.en.inter.door.BossDoor;
        var isBankDebtDoor = door is dc.en.inter.door.BankMoneyCheckDoor;
        var isLocked = TryReadBooleanMember(door, LockedMemberNames);
        var hasLivingBoss = isBossDoor && DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization.HasLivingTrackedBoss();
        var localDebt = 0;
        if (isBankDebtDoor)
        {
            try { localDebt = ModEntry.me?._level?.game?.data?.debt ?? 0; } catch { }
        }

        return ShouldRejectRemoteDoorOpenCore(isBossDoor, isBankDebtDoor, isLocked, hasLivingBoss, localDebt);
    }

    private static void PrepareRemoteDoorUnlockForOpen(Level level, Door door)
    {
        if (door is dc.en.inter.door.BossDoor)
            return;

        try { door.locked = false; } catch { }

        if (door is dc.en.inter.door.MoneyDoor || door is dc.en.inter.door.BankMoneyCheckDoor)
        {
            try { door.disableBar(); } catch { }
        }

        if (door is dc.en.inter.door.LockedDoor lockedDoor)
        {
            var minimap = level?.game?.hud?.minimap;
            try { minimap?.stopTracking(lockedDoor); } catch { }
            try
            {
                var entities = level?.entities;
                if (entities != null)
                {
                    for (int i = 0; i < entities.length; i++)
                    {
                        if (entities.getDyn(i) is dc.en.inter.door.LockedDoorButton btn &&
                            !btn.destroyed && btn.door == lockedDoor)
                        {
                            try { btn.set_targetable(false); } catch { }
                            try { minimap?.stopTracking(btn); } catch { }
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    // Per-frame host hot path: BroadcastAuthoritativeDoorStates re-reads every door's native
    // state (broken/locked/opened/ratio) once per frame. Raw Type.GetProperty/GetField would
    // re-run a full metadata scan per door per frame. Member names are fixed literals and the
    // resolved PropertyInfo/FieldInfo are stable for the runtime type, so cache resolution per
    // (Type, name). Not-found names are cached too so missing members are probed only once.
    // Main-thread only (IOnHeroUpdate.OnHeroUpdate).
    private readonly struct DoorMemberResolution
    {
        public readonly PropertyInfo? Property;
        public readonly FieldInfo? Field;

        public DoorMemberResolution(PropertyInfo? property, FieldInfo? field)
        {
            Property = property;
            Field = field;
        }
    }

    private static readonly Dictionary<(System.Type Type, string Name), DoorMemberResolution> s_doorMemberResolutions = new();

    // Fixed literal probe lists for GetAuthoritativeDoorState/ShouldRejectRemoteDoorOpen.
    // Passed to params helpers as pre-built arrays so the per-frame door broadcast does not
    // allocate a fresh params String[] per door per frame.
    private static readonly string[] LockedMemberNames = { "locked", "isLocked" };

    private static DoorMemberResolution ResolveDoorMember(System.Type type, string name)
    {
        var key = (type, name);
        if (s_doorMemberResolutions.TryGetValue(key, out var cached))
            return cached;

        PropertyInfo? property = null;
        FieldInfo? field = null;
        try
        {
            property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property?.CanRead != true)
                property = null;
            field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }
        catch
        {
            // Ignore optional/generated members that cannot be resolved in this game build.
        }

        var resolution = new DoorMemberResolution(property, field);
        s_doorMemberResolutions[key] = resolution;
        return resolution;
    }

    private void ApplyRemoteDoorEvents(List<InterDoorEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteDoorEvents = true;
        try
        {
            RunWithSuppressedRemoteCurse(() =>
            {
                var localId = LobbySession.NetRef?.id ?? 0;
                foreach (var ev in events)
                {
                    if (ev.UserId == localId)
                        continue;
                    if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                        continue;

                    var door = FindDoorByPos(level, ev.X, ev.Y);
                    if (door == null || door is dc.en.inter.door.TriggeredDoor &&
                        (ev.UserId!=1 || ev.Action is not ("die" or "state_broken") && !(ev.Action=="damage" && ev.Broken)))
                        continue;

                    try
                    {
                        switch (ev.Action)
                        {
                            case "open":
                                if (ShouldRejectRemoteDoorOpen(door))
                                    break;
                                PrepareRemoteDoorUnlockForOpen(level, door);
                                door.open(1, 300, null);
                                _openedDoors.Add(door);
                                break;
                            case "close":
                                if (SafeRead(() => door.broken, false))
                                    break;
                                _openedDoors.Remove(door);
                                try
                                {
                                    int delayMs = DoorCloseDelayMs;
                                    door.close(Ref<int>.From(ref delayMs));
                                }
                                catch (Exception ex)
                                {
                                    _log.Warning(ex, "[InteractionSync] close failed (door may be broken)");
                                }
                                break;
                            case "damage":
                                if (ev.Broken && !(door is dc.en.inter.door.BankMoneyCheckDoor && ShouldRejectRemoteDoorOpen(door)))
                                    ApplyDoorDie(door);
                                break;
                            case "die":
                            case "state_broken":
                                if (!(door is dc.en.inter.door.BankMoneyCheckDoor && ShouldRejectRemoteDoorOpen(door)))
                                    ApplyDoorDie(door);
                                break;
                            case "state_open":
                                if (!SafeRead(() => door.broken, false) && !ShouldRejectRemoteDoorOpen(door))
                                {
                                    PrepareRemoteDoorUnlockForOpen(level, door);
                                    door.open(1, 180, null);
                                    _openedDoors.Add(door);
                                }
                                break;
                            case "state_closed":
                                if (door is dc.en.inter.door.BankMoneyCheckDoor)
                                    break;
                                if (!SafeRead(() => door.broken, false))
                                {
                                    _openedDoors.Remove(door);
                                    int stateDelayMs = 0;
                                    door.close(Ref<int>.From(ref stateDelayMs));
                                }
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "[InteractionSync] Apply door event failed x={X} y={Y} action={Action}", ev.X, ev.Y, ev.Action);
                    }
                }
            });
        }
        finally
        {
            _applyingRemoteDoorEvents = false;
        }
    }

    private Door? FindDoorByPos(Level level, double x, double y)
    {
        var byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        // Doors can be attached or proxy-wrapped after the early level cache is created. Refresh
        // once on a miss so elevator cache changes cannot leave button doors permanently invisible
        // to the interaction synchronizer.
        RebuildInteractionCache(level);
        byAnchor = FindDoorByStableAnchor(level, x, y);
        if (byAnchor != null)
            return byAnchor;

        var byPos = FindInteractByPos<Door>(level, x, y, DoorPosTolerance);
        if (byPos != null)
            return byPos;
        return FindNearestDoor(level, x, y);
    }

    private Door? FindDoorByStableAnchor(Level level, double x, double y)
    {
        var candidates = GetInteractionCandidates<Door>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        Door? nearest = null;
        var nearestSq = DoorPosTolerance * DoorPosTolerance * 4.0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var door = candidates[i];
            if (door == null)
                continue;

            try
            {
                if (door._level != level || SafeRead(() => door.destroyed, true))
                    continue;
                var anchor = GetDoorStableAnchor(door);
                var dx = anchor.X - x;
                var dy = anchor.Y - y;
                var distanceSq = dx * dx + dy * dy;
                if (distanceSq < nearestSq)
                {
                    nearestSq = distanceSq;
                    nearest = door;
                }
            }
            catch
            {
                // Keep searching other doors.
            }
        }

        return nearest;
    }

    private static Door? FindNearestDoor(Level level, double x, double y) =>
        FindNearestByPos<Door>(level, x, y, DoorPosTolerance * DoorPosTolerance * 4);




    private void CheckAndCloseDoorsWhenNoOneNearby()
    {
        var level = ModEntry.me?._level;
        if (level == null)
            return;

        _scratchDoorsToRemove.Clear();
        _scratchDoorsToClose.Clear();
        foreach (var door in _openedDoors)
        {
            try
            {
                if (door == null || IsDoorGone(door))
                {
                    _scratchDoorsToRemove.Add(door!);
                    continue;
                }
                if (!_doorHadAutoClose.TryGetValue(door, out var hadAutoClose) || !hadAutoClose)
                    continue;
                if (door._level != level)
                    continue;

                var (doorX, doorY) = GetDoorStableAnchor(door);
                if (IsAnyPlayerNearby(level, doorX, doorY))
                    continue;
                if (IsDoorBroken(door))
                    continue;

                _scratchDoorsToClose.Add(door);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Door auto-close check failed");
            }
        }

        if (_scratchDoorsToClose.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToClose.Count; i++)
            {
                var door = _scratchDoorsToClose[i];
                _openedDoors.Remove(door);
                try
                {
                    int delayMs = DoorCloseDelayMs;
                    door.close(Ref<int>.From(ref delayMs));
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] closeFast failed (door may be broken)");
                }
            }
        }

        if (_scratchDoorsToRemove.Count > 0)
        {
            for (var i = 0; i < _scratchDoorsToRemove.Count; i++)
                _openedDoors.Remove(_scratchDoorsToRemove[i]);
        }
    }

    private static (double X, double Y) ComputeDoorStableAnchor(Door door)
    {
        if (door == null)
            return (0, 0);

        // Door sprites can shift, tween, disappear, or be replaced during opening. The logical
        // entity coordinates remain fixed at the doorway and are therefore safe to use as the
        // cross-machine identity for button-controlled and pressure-plate doors.
        try
        {
            var x = (door.cx + door.xr) * TileSizePx;
            var y = (door.cy + door.yr) * TileSizePx;
            if (IsFinitePosition(x, y))
                return (x, y);
        }
        catch
        {
            // Fall back to the render anchor for unusual scripted door variants.
        }

        return GetEntityPixelPos(door);
    }
    private static bool TryReadBooleanMember(object instance, params string[] names)
    {
        if (instance == null)
            return false;

        var type = instance.GetType();
        foreach (var name in names)
        {
            try
            {
                var member = ResolveDoorMember(type, name);
                if (member.Property?.GetValue(instance) is bool propertyValue)
                    return propertyValue;

                if (member.Field?.GetValue(instance) is bool fieldValue)
                    return fieldValue;
            }
            catch
            {
                // Ignore optional/generated members that cannot be read in this game build.
            }
        }

        return false;
    }
}
