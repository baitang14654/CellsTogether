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
    private bool Hook_SwitchBossRune_canBeActivated(Hook_SwitchBossRune.orig_canBeActivated orig, SwitchBossRune self, Hero by)
    {
        var net = LobbySession.NetRef;
        if(net != null && !net.IsHost)
            return false;
        return orig(self, by);
    }

    private void Hook_SwitchBossRune_close(Hook_SwitchBossRune.orig_close orig, SwitchBossRune self)
    {
        var net = LobbySession.NetRef;
        var isHost = IsNetReadyForSend(net) && net!.IsHost;
        if (isHost)
        {
            // SwitchBossRune.close() is what actually triggers LevelTransition.reloadAfterBossRuneModif.
            // Dispose remote GhostKing render shells right before native teardown AND publish the final
            // authoritative Boss Cell count so the client performs one clean synchronized reload.
            ModEntry.PrepareAndDisposeRemoteKingsForBossCellReload("boss-rune-close");
            try
            {
                var userBefore = self?._level?.game?.user ?? dc.Main.Class.ME?.user;
                if (userBefore != null)
                    GameDataSync.SendBossRune(userBefore, net);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] Failed to pre-send boss rune before SwitchBossRune.close");
            }
        }

        orig(self);

        if (!isHost)
            return;

        try
        {
            var user = self?._level?.game?.user ?? dc.Main.Class.ME?.user;
            if (user != null)
                GameDataSync.SendBossRune(user, net);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Failed to send boss rune after SwitchBossRune.close");
        }
    }

    private void Hook_SwitchBossRune_updateCells(Hook_SwitchBossRune.orig_updateCells orig, SwitchBossRune self, bool add)
    {
        orig(self, add);

        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net) || !net!.IsHost)
            return;

        try
        {
            // updateCells only animates the tube UI while the host is still selecting a difficulty;
            // send only the visual +/- pulse here and defer the authoritative BOSSRUNE reload until close().
            var (x, y) = GetEntityPixelPos(self);
            net.SendInterBossRuneUpdateCells(x, y, add, GetCurrentInteractionLevelId());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Failed to send boss rune updateCells");
        }
    }

    private void Hook_TreasureChest_open(Hook_TreasureChest.orig_open orig, TreasureChest self, Hero by)
    {
        var net = LobbySession.NetRef;
        // On a connected client, trapped chests must not spawn un-synced local mobs in addition to
        // the host's authoritative mob sync. Clear mobContent on client while preserving local loot drops.
        if (net != null && net.IsAlive && !net.IsHost && self != null)
        {
            try
            {
                if (self.mobContent != null && self.mobContent.length > 0)
                    self.mobContent.splice(0, self.mobContent.length);
                self.isTrapped = false;
            }
            catch
            {
            }
        }

        orig(self, by);
        if (!_applyingRemoteChestEvents)
            TrySendTreasureChestEvent(self!);
    }

    private void TrySendTreasureChestEvent(TreasureChest self)
    {
        TrySendInteractEvent(self, (x, y) => LobbySession.NetRef!.SendInterTreasureChest(x, y, GetCurrentInteractionLevelId()), "TreasureChest");
    }

    private void Hook_VineLadder_activate(Hook_VineLadder.orig_activate orig, VineLadder self)
    {
        orig(self);
        // Latched: remember it so the host keeps re-asserting it for peers that missed the event.
        RememberHostLatchedVineLadder(self);
        TrySendVineLadderEvent(self);
    }

    private void TrySendVineLadderEvent(VineLadder self)
    {
        if (_applyingRemoteVineLadderEvents)
            return;
        TrySendInteractEvent(self, (x, y) => LobbySession.NetRef!.SendInterVineLadder(x, y, GetCurrentInteractionLevelId()), "VineLadder");
    }

    private void Hook_Teleport_open(Hook_Teleport.orig_open orig, Teleport self)
    {
        orig(self);
        if(self.destroyed || !self.opened || self.broken)return;
        RememberHostLatchedTeleport(self);
        TrySendTeleportEvent(self);
    }

    private static List<BreakableGround> FindBreakableGroundsAt(Level? level, NativeGroundCell contact)
    {
        var matches = new List<BreakableGround>();
        if (level == null)
            return matches;

        try
        {
            var byClass = level.entitiesByClass;
            var raw = byClass?.get(BreakableGround.Class.__clid) as ArrayObj;
            if (raw != null)
            {
                for (int i = 0; i < raw.length; i++)
                {
                    if (raw.getDyn(i) is not BreakableGround bg || bg.destroyed)
                        continue;
                    if (bg.life>0 && contact.Matches(bg.cx,bg.cy,bg.cwid))
                    {
                        matches.Add(bg);
                    }
                }
            }

            if (matches.Count == 0 && level.entities != null)
            {
                var ents = level.entities;
                for (int i = 0; i < ents.length; i++)
                {
                    if (ents.getDyn(i) is not BreakableGround bg || bg.destroyed)
                        continue;
                    if (bg.life>0 && contact.Matches(bg.cx,bg.cy,bg.cwid))
                    {
                        matches.Add(bg);
                    }
                }
            }
        }
        catch
        {
        }

        return matches;
    }

    private static bool BreakMatchingBreakableGroundsDirectly(Level? level,NativeGroundCell contact)
    {
        if (level == null)
            return false;

        var targets=FindBreakableGroundsAt(level,contact);
        if (targets.Count == 0)
            return false;

        var brokeAny = false;
        for (int i = 0; i < targets.Count; i++)
        {
            var bg = targets[i];
            try
            {
                if (!bg.destroyed)
                {
                    bg.kill(); // Native f846 invokes original death & clears life.
                    if(bg.destroyed || bg.life<=0)brokeAny=true;
                }
            }
            catch
            {
            }
        }

        return brokeAny;
    }

    private void Hook_Hero_breakBreakableGround(Hook_Hero.orig_breakBreakableGround orig, Hero self, int x, int y)
    {
        var localHero = ModEntry.me;
        var isLocalHero = localHero != null && self != null &&
            (ReferenceEquals(self, localHero) ||
             (((HaxeProxy.Runtime.HaxeProxyBase)self).HashlinkPointer != 0 &&
              ((HaxeProxy.Runtime.HaxeProxyBase)self).HashlinkPointer == ((HaxeProxy.Runtime.HaxeProxyBase)localHero).HashlinkPointer));
        var level = self?._level;
        var candidatesBefore = isLocalHero && !_applyingRemoteBreakableGroundEvents
            ? FindBreakableGroundsAt(level,new NativeGroundCell(x,y))
            : null;

        orig(self, x, y);

        if (_applyingRemoteBreakableGroundEvents || !isLocalHero)
            return;

        var net = LobbySession.NetRef;
        if (!IsNetReadyForSend(net))
            return;

        // Replicate an actual break, not the other player's permanent rune entitlement.
        var brokeAny = false;
        if (candidatesBefore != null && candidatesBefore.Count > 0)
        {
            for (int i = 0; i < candidatesBefore.Count; i++)
            {
                var bg = candidatesBefore[i];
                var broken = false;
                try { broken = bg.destroyed || bg.life <= 0; } catch { }
                if (broken)
                    brokeAny = true;
            }
        }

        if (!brokeAny)
            return;

        try
        {
            var scopedLevelId = GetCurrentInteractionLevelId();
            if(string.IsNullOrEmpty(scopedLevelId))return;
            _settledGroundCells.Add((scopedLevelId,new(x,y)));
            RememberHostLatchedBreakableGround(x, y, scopedLevelId);
            net!.SendInterBreakableGround(x, y, scopedLevelId);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] BreakableGround send failed");
        }
    }

    private void TrySendTeleportEvent(Teleport self)
    {
        if (_applyingRemoteTeleportEvents)
            return;
        TrySendInteractEvent(self, (x, y) => LobbySession.NetRef!.SendInterTeleport(x, y, GetCurrentInteractionLevelId()), "Teleport");
    }

    private void Hook_Portal_show(Hook_Portal.orig_show orig, Portal self)
    {
        orig(self);
        TrySendPortalEvent(self, "show");
    }

    private void Hook_Portal_close(Hook_Portal.orig_close orig, Portal self)
    {
        orig(self);
        TrySendPortalEvent(self, "close");
    }

    private void TrySendPortalEvent(Portal self, string action)
    {
        if (_applyingRemotePortalEvents)
            return;
        if (!IsNetReadyForSend(LobbySession.NetRef))
            return;
        try
        {
            var (x, y) = GetEntityPixelPos(self);
            LobbySession.NetRef!.SendInterPortal(x, y, action, GetCurrentInteractionLevelId());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[InteractionSync] Portal send failed action={Action}", action);
        }
    }

    private void ApplyRemoteBossRuneUpdateCells(List<InterBossRuneUpdateCellsEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        foreach (var ev in events)
        {
            if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                continue;

            var altar = FindSwitchBossRuneByPos(level, ev.X, ev.Y);
            if (altar == null)
            {
                _log.Warning("[InteractionSync] No SwitchBossRune found at x={X} y={Y}", ev.X, ev.Y);
                continue;
            }
            try
            {
                altar.updateCells(ev.Add);
                GameDataSync.RequestBossRuneHudRefreshFromRemoteState();
                GameDataSync.PumpBossRuneHudRefresh();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[InteractionSync] updateCells(add={Add}) failed", ev.Add);
            }
        }
    }

    private static SwitchBossRune? FindSwitchBossRuneByPos(Level level, double x, double y)
    {
        var found = FindInteractByPos<SwitchBossRune>(level, x, y, SwitchBossRunePosTolerance);
        if (found != null)
            return found;

        RebuildInteractionCache(level);
        found = FindInteractByPos<SwitchBossRune>(level, x, y, SwitchBossRunePosTolerance * 2.0);
        if (found != null)
            return found;

        return FindNearestByPos<SwitchBossRune>(level, x, y, 96.0 * 96.0);
    }

    private void ApplyRemoteVineLadderEvents(List<InterVineLadderEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteVineLadderEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                    continue;

                var vineLadder = FindVineLadderByPos(level, ev.X, ev.Y);
                if (vineLadder == null || vineLadder.used || vineLadder.destroyed)
                    continue;

                // The host re-asserts latched vine ladders on a heartbeat; activate() is not
                // idempotent natively, so apply each one exactly once per level.
                if (!TryClaimPersistentInteractionApply(vineLadder))
                    continue;

                try
                {
                    vineLadder.activate();
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply vine ladder event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemoteVineLadderEvents = false;
        }
    }

    private void ApplyRemotePortalEvents(List<InterPortalEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level == null || events == null || events.Count == 0)
            return;

        _applyingRemotePortalEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                    continue;

                var portal = FindPortalByPos(level, ev.X, ev.Y);
                if (portal == null)
                    continue;

                try
                {
                    if (ev.Action == "show")
                        portal.show();
                    else if (ev.Action == "close")
                        portal.close();
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply portal event failed x={X} y={Y} action={Action}", ev.X, ev.Y, ev.Action);
                }
            }
        }
        finally
        {
            _applyingRemotePortalEvents = false;
        }
    }

    private void ApplyRemoteTeleportEvents(List<InterTeleportEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        _applyingRemoteTeleportEvents = true;
        try
        {
            foreach (var ev in events)
            {
                if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                    continue;

                var teleport = FindTeleportByPos(level, ev.X, ev.Y);
                if (teleport==null || teleport.destroyed || teleport.opened || teleport.broken)
                    continue;

                // See the vine ladder path: open() is re-asserted by the host heartbeat.
                if (!TryClaimPersistentInteractionApply(teleport))
                    continue;

                try
                {
                    teleport.open();
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, "[InteractionSync] Apply teleport event failed x={X} y={Y}", ev.X, ev.Y);
                }
            }
        }
        finally
        {
            _applyingRemoteTeleportEvents = false;
        }
    }

    private void ApplyRemoteBreakableGroundEvents(List<InterBreakableGroundEvent> events)
    {
        var hero = ModEntry.me;
        if (hero == null || events == null || events.Count == 0)
            return;

#if TOGETHER_QA
        ModEntry.Qa660ObserveGroundBatch(events);
#endif
        _applyingRemoteBreakableGroundEvents = true;
        try
        {
            RunWithSuppressedRemoteCurse(() =>
            {
                _scratchAppliedBreakableGround.Clear();
                foreach (var ev in events)
                {
                    if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                        continue;

                    if(!NativeGroundCell.TryRead(ev.X,ev.Y,out var cell) || !_scratchAppliedBreakableGround.Add(cell))continue;
                    try
                    {
                        var level=hero._level;
                        if(level==null || cell.X>level.map.wid || cell.Y>=level.map.hei)continue;
                        var key=(ev.LevelId,cell);
                        if(_settledGroundCells.Contains(key))continue;
                        if(ApplyConfirmedGround(level,ev.LevelId,cell))continue;
                        // A room may still be registering fixtures. Retry only this exact
                        // original contact for a bounded interval; never kill a near neighbor
                        // and never advertise a hole we did not see disappear.
                        if(_pendingGroundCells.Count<64 && !_pendingGroundCells.ContainsKey(key))
                        {
                            var now=Environment.TickCount64;
                            _pendingGroundCells[key]=now+3500;
                            if(_nextGroundRetry==0)_nextGroundRetry=now+200;
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "[InteractionSync] Apply breakable ground failed x={X} y={Y}", cell.X, cell.Y);
                    }
                }
            });
        }
        finally
        {
            _applyingRemoteBreakableGroundEvents = false;
        }
    }

    private bool ApplyConfirmedGround(Level level,string scope,NativeGroundCell contact)
    {
        if(!BreakMatchingBreakableGroundsDirectly(level,contact))return false;
        _settledGroundCells.Add((scope,contact));_pendingGroundCells.Remove((scope,contact));
        RememberHostLatchedBreakableGround(contact.X,contact.Y,scope);
        return true;
    }

    private void RetryPendingGroundCells()
    {
        if(_pendingGroundCells.Count==0 || ModEntry.me?._level is not {} level)return;
        var now=Environment.TickCount64;
        if(now<_nextGroundRetry)return;
        _nextGroundRetry=now+250;var scope=GetCurrentInteractionLevelId();
        _applyingRemoteBreakableGroundEvents=true;
        try
        {
            RunWithSuppressedRemoteCurse(()=>
            {
                foreach(var (key,deadline) in _pendingGroundCells.ToArray())
                {
                    if(now>=deadline || !string.Equals(scope,key.Scope,StringComparison.Ordinal) || _settledGroundCells.Contains(key))
                    {_pendingGroundCells.Remove(key);continue;}
                    ApplyConfirmedGround(level,scope,key.Cell);
                }
            });
        }
        finally{_applyingRemoteBreakableGroundEvents=false;}
    }

    private Teleport? FindTeleportByPos(Level level, double x, double y)
    {
        var byPos = FindInteractByPos<Teleport>(level, x, y, TeleportPosTolerance);
        if (byPos != null)
            return byPos;
        var nearest = FindNearestByPos<Teleport>(level, x, y, TeleportPosTolerance * TeleportPosTolerance * 4);
        if (nearest != null)
            return nearest;
        return FindTeleportInTriggers(level, x, y);
    }

    private static Portal? FindPortalByPos(Level level, double x, double y)
    {
        var byPos = FindInteractByPos<Portal>(level, x, y, PortalPosTolerance);
        if (byPos != null)
            return byPos;
        var nearest = FindNearestByPos<Portal>(level, x, y, PortalPosTolerance * PortalPosTolerance * 4);
        if (nearest != null)
            return nearest;
        return FindPortalInTriggers(level, x, y);
    }

    private static Portal? FindPortalInTriggers(Level level, double x, double y) =>
        FindNearestTriggerByPos<Portal>(level, x, y, PortalPosTolerance * PortalPosTolerance * 4);

    private static Teleport? FindTeleportInTriggers(Level level, double x, double y) =>
        FindNearestTriggerByPos<Teleport>(level, x, y, TeleportPosTolerance * TeleportPosTolerance * 4);

    private void ApplyRemoteTreasureChestEvents(List<InterTreasureChestEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        var localHero = ModEntry.me;
        if (localHero == null)
            return;

        _applyingRemoteChestEvents = true;
        try
        {
            RunWithSuppressedRemoteCurse(() =>
            {
                foreach (var ev in events)
                {
                    if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                        continue;

                    var chest = FindTreasureChestByPos(level, ev.X, ev.Y);
                    if (chest == null || SafeRead(() => chest.isOpen || chest.destroyed, false))
                        continue;

                    try
                    {
                        chest.open(localHero);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "[InteractionSync] Apply treasure chest event failed x={X} y={Y}", ev.X, ev.Y);
                    }
                }
            });
        }
        finally
        {
            _applyingRemoteChestEvents = false;
        }
    }

    private static TreasureChest? FindTreasureChestByPos(Level level, double x, double y)
    {
        var byPos = FindInteractByPos<TreasureChest>(level, x, y, ChestPosTolerance);
        if (byPos != null)
            return byPos;
        return FindNearestTreasureChest(level, x, y);
    }

    private static TreasureChest? FindNearestTreasureChest(Level level, double x, double y) =>
        FindNearestByPos<TreasureChest>(level, x, y, ChestPosTolerance * ChestPosTolerance * 4);

    private static T? FindInteractByPos<T>(Level level, double x, double y, double tolerance = PosTolerance) where T : Entity
    {
        var candidates = GetInteractionCandidates<T>(level);
        if (candidates == null || candidates.Count == 0)
            return null;

        for (var i = 0; i < candidates.Count; i++)
        {
            var e = candidates[i];
            if (e == null)
                continue;
            try
            {
                var (ex,ey)=GetEntityPixelPos(e);
                if (!e.destroyed && e._level==level &&
                    System.Math.Abs(ex-x)<tolerance &&
                    System.Math.Abs(ey-y)<tolerance)
                {
                    return e;
                }
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

}
