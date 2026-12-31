using dc.en;
using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private ArenaGate? localArenaGate;
    private long arenaRetry,arenaSampleAt,arenaProtectionEnd,arenaRearm,arenaAskUntil,arenaPromptAt;
    private bool arenaWantsJoin,arenaJoined,arenaAttackSent,arenaPendingRecovery,arenaEnding;
    private int arenaCount=1;
    private long arenaRecoveredId,arenaRequestRepairAt,arenaDeathWitness;
    private NativeWorldWitness arenaOfferWorld;

    private void ResetLocalArena()
    {
        arenaWorld=arenaOfferWorld=default;
        arenaView=null;
        arenaSeen=arenaSampleAt=arenaProtectionEnd=arenaRetry=arenaRearm=arenaAskUntil=arenaPromptAt=arenaRecoveredId=arenaRequestRepairAt=arenaDeathWitness=0;
        arenaCount=1;
        arenaWantsJoin=arenaJoined=arenaAttackSent=arenaPendingRecovery=arenaEnding=false;
        arenaNeedsCleanup=false;
        arenaRetireAfter=arenaFinishCheck=0;
        localArenaGate=null;
    }

    private bool FreeArena(Level? level)=>FreeRoutes && !personalRush && level is {destroyed:false,isSubLevel:false} &&
        ArenaGate.Entrance(level.map?.id?.ToString())!=null && level.game is {} game &&
        !game.isTraining() && !game.isBossRush();

    internal int BossParty(Level? level,int normal)
    {
        if(!FreeArena(level) || !SameNativeProxy(level,me?._level))return normal;
        return arenaWorld.SameGrid(CurrentNativeWorld(level)) ? arenaCount : 1;
    }

    private void SelectArenaWorld(NativeWorldWitness grid)
    {
        if(arenaWorld.SameGrid(grid))return;
        ResetLocalArena();
        arenaWorld=grid;
    }

    private void ApplyArenaView(NetNode n,NativeWorldWitness grid,ArenaView state,long now)
    {
        SelectArenaWorld(grid);
        var previous=arenaView;
        if(previous is {} prior && prior.Id==state.Id && (prior.Serial>=state.Serial || prior.Done && !state.Done))return;
        if(pendingEntry is {} pending && entryRequested && pending.Run==state.Run && !state.Done &&
           pending.X==state.Gate.X && pending.Y==state.Gate.Y)arenaWantsJoin=true;
        pendingEntry=null;
        entryRequested=false;
        if(state.Done)ObserveFinishedArena(now);
        arenaView=state;
        arenaSeen=now;
        if(me?._level is not {destroyed:false} level)return;
        bool changed=previous?.Seat!=state.Seat;
        if(changed)
        {
            arenaRetry=0;
            if(!n.DrivesCombat || !state.Includes(n.id) || state.Health==null)arenaPendingRecovery=false;
        }
        int priorCount=arenaCount;
        if(state.Players>0)arenaCount=state.Players;
        if(state.Done)return;
        if(previous is {} lost && lost.Id==state.Id && lost.Includes(n.id) && !state.Includes(n.id) &&
            localArenaGate!=null)
        {
            // Our witness expired while the room survived. Do not keep
            // reporting an old entrance from deep inside the fight.
            localArenaGate=null;
            arenaRecoveredId=arenaProtectionEnd=arenaRearm=arenaRequestRepairAt=0;
            arenaJoined=arenaAttackSent=arenaPendingRecovery=false;
            if(!_localFakeDead)arenaWantsJoin=true;
            else pendingArenaReturn=(state.Run,state.Id,false);
        }
        if(state.Held && previous is not {Held:true})
            MultiplayerUI.PushSystemMessage("首领战暂停，等待队友入场救援。",5,1);
        if(!state.Includes(n.id) && !_localFakeDead && localArenaGate==null &&
           (previous==null || previous.Value.Id!=state.Id || state.Held && previous is not {Held:true}))
        {
            arenaOfferWorld=grid;
            arenaAskUntil=now+ArenaInvite.LifetimeMs;
            int who=state.Entered==0 ? 0:System.Numerics.BitOperations.TrailingZeroCount((uint)state.Entered);
            string reason=state.Held?"首领战需要救援":who==0?"首领战尚未结束":$"P{who} 已进入首领房";
            string status=state.Health is {} info?$" · 剩余 {info.Percent}%":"";
            MultiplayerUI.PushSystemMessage($"{reason} · {ArenaName(grid.Map)} · {state.Players} 人{status}。按 F5 加入，稍后可在 Esc 队伍菜单加入。",15,1);
        }
        if(state.Fighting(n.id) && localArenaGate!=null)
        {
            if(!arenaJoined && state.Shielded(n.id) && !arenaAttackSent && arenaProtectionEnd==0)
                arenaProtectionEnd=now+ArenaRoster.ProtectionMs;
            arenaJoined=true;
            arenaWantsJoin=false;
        }
        if(state.Fighting(n.id) && !state.Shielded(n.id) || _localFakeDead)arenaProtectionEnd=0;
        if(!n.DrivesCombat && state.Players>0 && state.Health is {} bar && state.Includes(n.id) &&
            (changed || priorCount!=arenaCount || previous?.Health?.Max!=bar.Max || previous?.Includes(n.id)!=true))
            ReconcileArenaBar(n,level,bar);
        if(n.DrivesCombat && (changed || priorCount!=arenaCount) && !arenaPendingRecovery)
            MobSync.RefreshArenaHealth(n,level);
        if(previous is {} old && !old.Done && old.Players!=state.Players && state.Players>0 && state.Includes(n.id))
        {
            ArenaCountMessage(n,old,state);
        }
        if(previous?.Active!=state.Active || previous?.Protected!=state.Protected)
            MobSync.NotifyPlayerCombatStateChanged("arena roster");
    }

    // Local entry never originates from an invitation or another player's ghost.
    private void BeginLocalArena(NetNode n,HiddenTrigger gate,string kind)
    {
        BeginLocalArena(n,gate._level,new ArenaGate(kind,gate.cx,gate.cy));
    }

    private void BeginLocalArena(NetNode n,Level level,ArenaGate key)
    {
        if(!FreeArena(level) || !key.Matches(Area) || !LobbySession._inActualRun || _localFakeDead)return;
        CheckArenaRun();
        var grid=CurrentNativeWorld(level);
        if(!ArenaGate.Supported(grid))return;
        SelectArenaWorld(grid);
        if(arenaView is {Done:true})return;
        AnnounceLocalArena(n,key);
    }

    private void AnnounceLocalArena(NetNode n,ArenaGate key)
    {
        // Crossing the edge of a closed arena invalidates the approach
        // history even when the map and its native level did not change.
        if(localArenaGate!=key)ResetSafeReviveAnchorHistory(Area);
        localArenaGate=key;
        arenaRetry=0;
        arenaWantsJoin=false;
        SendCurrentTravelLocation(n,Area,0);
        if(ReportArena(n,"enter",key))arenaRetry=Environment.TickCount64+400;
    }

    private void TickArena(NetNode n,long now)
    {
        CheckArenaRun();
        if(!FreeRoutes || personalRush || actorEpoch<=0 || me?._level is not {destroyed:false} level ||
           !FreeArena(level))
        {
            if(arenaWorld.IsValid)ResetLocalArena();
            return;
        }
        if(!MayMergeNativeWorld(n) || IsRemoteKingTransitionActive || IsRecoveryBarrierBlocking(n) ||
           !SameNativeProxy(level,level.game?.curLevel) || RoomEndingActive)return;
        var grid=CurrentNativeWorld(level);
        if(!ArenaGate.Supported(grid))return;
        SelectArenaWorld(grid);
        if(arenaView is {Done:true} finished){TickFinishedArena(n,level,finished,now);return;}
        if(arenaView==null && localArenaGate==null)OfferNearbyArena(n,level,now);
        if(arenaWantsJoin)TryJoinArena(n,level,now);
        if(localArenaGate is not {} key)return;
        if(arenaView is not {} state || !state.Includes(n.id) ||
            grid.Map=="Lighthouse" && ArenaGate.TowerStep(key.Event)>ArenaGate.TowerStep(state.Gate.Event))
        {
            if(now>=arenaRetry)
            {
                arenaRetry=now+450;
                SendCurrentTravelLocation(n,Area,0);
                ReportArena(n,"enter",key);
            }
            return;
        }
        if(!n.IsHost && (n.LocalSeat is not {} seat || seat.Epoch!=state.Seat || seat.Arena!=state.Id ||
           now-lastSeatAt>3200 || now-arenaSeen>3500))return;
        // MOBDIE can reach the successor just before the driver disconnects.
        // Re-acknowledge the result under the new seat. Never replay the kill.
        if(arenaDeathWitness==state.Id && n.DrivesCombat && ArenaBody(level)==null)
        {
            arenaEnding=true;
            arenaPendingRecovery=false;
        }
        if(arenaEnding)
        {
            if(n.DrivesCombat && now>=arenaRetry){ReportArena(n,"end");arenaRetry=now+500;}
            return;
        }
        if(level.game?.curCine is {destroyed:false} cine && !IsModFakeDeathCine(cine))
        {
            if(n.DrivesCombat && now>=arenaSampleAt){ReportArena(n,"busy");arenaSampleAt=now+600;}
            return;
        }
        if(_localFakeDead){arenaProtectionEnd=0;arenaJoined=false;}
        if(arenaPendingRecovery && n.DrivesCombat && state.Health is {} handoff)
        {
            bool successor=handoff.Kind=="Dooku" && ArenaBody(level) is dc.en.mob.boss.DookuBeast {initDone:true};
            if(!successor && !RestoreArenaBoss(n,level,handoff,true))return;
            arenaPendingRecovery=false;
            MobSync.RefreshArenaHealth(n,level);
        }
        if(!state.Fighting(n.id) && !_localFakeDead && CanAnswerGathering() &&
           !me.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null) && now>=arenaRetry)
        {
            if(!n.DrivesCombat && state.Busy && !state.Held)return;
            if(!n.DrivesCombat && state.Health is {} health && arenaRecoveredId!=state.Id)
            {
                if(ArenaBody(level,health.Kind) is not {} bound || !MobSync.ArenaBound(n,bound) ||
                    !RestoreArenaBoss(n,level,health,false))
                {
                    arenaRetry=now+450;
                    RequestArenaRepair(n,now);
                    return;
                }
                arenaRecoveredId=state.Id;
            }
            if(n.DrivesCombat || state.Health!=null || grid.Map=="Lighthouse" || state.Held)
            {
                if(!arenaJoined && arenaProtectionEnd==0 && !arenaAttackSent && (state.Active!=0 || state.Held))
                    arenaProtectionEnd=now+ArenaRoster.ProtectionMs;
                ReportArena(n,"ready");
                if(arenaAttackSent)ReportArena(n,"attack");
                arenaRetry=now+450;
            }
        }
        if(now>=arenaSampleAt && n.DrivesCombat && (state.Fighting(n.id) ||
            state.Held && _localFakeDead && (state.Busy || state.Health is not {HasLanding:true})))
        {
            arenaSampleAt=now+450;
            if(CaptureArenaBoss(level) is {} health)ReportArena(n,"health",health:health);
            else if(!state.Busy)ReportArena(n,"busy");
        }
    }

    private bool CanDisplayArena(long now)=>FreeRoutes && arenaView is {Done:false} &&
        now-arenaSeen<=3500 && arenaWorld.SameGrid(CurrentNativeWorld(me?._level));

    internal bool ArenaRunning=>FreeRoutes && arenaView is {Done:false};
    internal bool ArenaHazardsHeld(dc.Entity projectile)=>FreeRoutes && arenaView is {Done:false,Held:true} state &&
        SameNativeProxy(projectile._level,me?._level) && (Area!="DookuCastleHard" ||
        state.Health is {} h && projectile._level.map?.getRoomAt(h.X,h.Y) is {} room &&
        room.id==projectile._level.map.getRoomAt(projectile.cx,projectile.cy)?.id);

    internal bool HoldArenaMob(Mob? mob)=>FreeRoutes && arenaView is {Held:true,Done:false} state &&
        mob is {destroyed:false,life:>0} && SameNativeProxy(mob._level,me?._level) &&
        (BossSyncHelpers.IsBossMob(mob) || Area!="DookuCastleHard" ||
         state.Health is {} health && mob._level.map?.getRoomAt(mob.cx,mob.cy)?.id==
         mob._level.map?.getRoomAt(health.X,health.Y)?.id);

    internal bool ArenaProtected(int peer)
    {
        if(!FreeRoutes || arenaView is not {Done:false} v || _net is not {} n)return false;
        if(peer==n.id)return arenaProtectionEnd>Environment.TickCount64 && !arenaAttackSent;
        return v.Shielded(peer) && Environment.TickCount64-arenaSeen<=ArenaRoster.ProtectionMs;
    }

    internal void ReleaseArenaGuard()
    {
        if(arenaAttackSent || MobSync.IsReplayingRemotePlayerHit || _net is not {} n || !ArenaProtected(n.id))return;
        arenaAttackSent=true;
        arenaProtectionEnd=0;
        ReportArena(n,"attack");
    }

    internal bool ArenaCanDamage(Mob mob,int player)=>!FreeRoutes || arenaView is not {Done:false} v ||
        !SameNativeProxy(mob._level,me?._level) ||
        !BossSyncHelpers.IsBossMob(mob) && !MobSync.IsBossOwnedTransientPart(mob) ||
        v.Fighting(player);

    internal bool CanArenaTarget(Mob mob,int player)=>!ArenaRunning ||
        !SameNativeProxy(mob._level,me?._level) ||
        !BossSyncHelpers.IsBossMob(mob) && !MobSync.IsBossOwnedTransientPart(mob) ||
        arenaView!.Value.Fighting(player) && !ArenaProtected(player);

    private void ArenaDefeated(Mob? boss,Level? source,bool follower)
    {
        if(!FreeRoutes || _net is not {IsAlive:true} n || boss==null || !boss.destroyed && boss.life>0 ||
            (source??boss._level) is not {destroyed:false} level || !SameNativeProxy(level,me?._level) ||
            !FreeArena(level) || !arenaWorld.SameGrid(CurrentNativeWorld(level)) ||
            ArenaFrame.Biome(boss.GetType().Name)!=Area || boss.GetType().Name=="Dooku")return;
        if(Area=="Lighthouse" && level.entities is {} all)
            for(int i=0;i<all.length;i++)
                if(all.getDyn(i) is AmazonManager {destroyed:false} manager && !manager.get_allAmazonsDefeated())return;
        if(level.boss is {destroyed:false,life:>0} successor && !SameNativeProxy(boss,successor))return;
        if(follower)
        {
            if(arenaView is {Done:false} view && view.Includes(n.id) &&
                n.LocalSeat is {} grant && grant.Epoch==view.Seat && grant.Arena==view.Id &&
                grant.World.SameGrid(arenaWorld))arenaDeathWitness=view.Id;
            return;
        }
        if(!n.DrivesCombat || arenaView is {Done:true} ||
            localArenaGate==null && arenaView?.Includes(n.id)!=true)return;
        arenaEnding=true;
        ReportArena(n,"end");
    }
}
