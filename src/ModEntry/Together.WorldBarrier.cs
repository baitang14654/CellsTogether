using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class HostWorldBarrier(WorldRecoveryGate gate,string payload,long[] leases)
    {
        internal readonly WorldRecoveryGate Gate=gate;
        internal readonly string[] Pages=ProgressPages.Encode(payload,gate.Ticket.Epoch,"wpage").ToArray();
        internal readonly long[] Leases=leases;
        internal readonly int[] PageIndex=new int[PartyLimits.Slots];
        internal readonly long[] PageAt=new long[PartyLimits.Slots];
        internal long OfferAt;
    }

    private sealed record LocalBarrierActor(PersonalRun Personal,int Hp,int MaxHp,int OwnKills,bool WasDowned,bool OwnProfileReady);

    private sealed class GuestWorldBarrier(WorldRecoveryTicket ticket,long now,Level? before)
    {
        internal readonly WorldRecoveryTicket Ticket=ticket;
        internal readonly long Until=now+WorldRecoveryGate.DeadlineMs+3800;
        internal readonly Level? Before=before;
        internal readonly ProgressPages Pages=new();
        internal string? Payload;
        internal LocalBarrierActor? Actor;
        internal long RequestAt,AckAt,NextTravelAt,NativeMatureAt;
        internal int Attempts;
        internal bool Restore,Applied,IssuedTravel,RebuiltParent,InPlace;
    }

    private NetNode? barrierNet;
    private HostWorldBarrier? hostBarrier;
    private GuestWorldBarrier? guestBarrier;
    private long barrierEpoch,finishedBarrierEpoch,guestBarrierWaitingUntil,barrierNextStart;
    private readonly WorldMismatchWindow[] barrierObservations=
        Enumerable.Range(0,PartyLimits.Slots).Select(_=>new WorldMismatchWindow()).ToArray();
    private readonly long[] barrierObservationLeases=new long[PartyLimits.Slots];
    private readonly (long Start,long First,long Seq)[] stuckAtCommittedDoor=new (long,long,long)[PartyLimits.Slots];
    private (long Until,long SendAt,string Data)? barrierTerminal;
    private (NetNode Net,long After,long Until,NativeWorldWitness Previous)? supersededRecovery;
    [ThreadStatic] private static bool s_applyFrozenCheckpoint;
    [ThreadStatic] private static bool s_authorizedBarrierTravel;
    internal static bool IsRecoveryBarrierBlocking(NetNode? n)=>
        n is {IsAlive:true} && Instance is {} e && e.barrierNet==n &&
        (e.hostBarrier!=null || e.guestBarrier!=null || e.guestBarrierWaitingUntil>0);
    internal static bool RecoveryBlocksManualGameplay =>
        IsRecoveryBarrierBlocking(LobbySession.NetRef) && !s_authorizedBarrierTravel;
    private bool RecoveryIsActivatingNativeLevel(Level level,long now)=>
        guestBarrier is {IssuedTravel:true} g &&
        (IsRemoteKingTransitionActive || passageFrames>0 ||
         level.game?.curCine is {destroyed:false} || !SameNativeProxy(level,g.Before) && (!g.RebuiltParent || now<g.NativeMatureAt));

    private bool ShouldPauseNativeWorld(Level level)=>
        IsRecoveryBarrierBlocking(_net) && !RecoveryIsActivatingNativeLevel(level,Environment.TickCount64);

    private void EnsureWorldBarrierSession(NetNode? n)
    {
        if(barrierNet==n)return;
        hostBarrier=null;guestBarrier=null;
        barrierTerminal=null;supersededRecovery=null;
        barrierEpoch=finishedBarrierEpoch=guestBarrierWaitingUntil=barrierNextStart=0;
        System.Array.Clear(barrierObservationLeases);
        System.Array.Clear(stuckAtCommittedDoor);
        foreach(var w in barrierObservations)w.Clear();
        previousCellGrid=null;
        barrierNet=n;
    }

    private void BeginWaitingForHostBarrier(NetNode n,long now)
    {
        EnsureWorldBarrierSession(n);
        if(n.IsHost || guestBarrier!=null || guestBarrierWaitingUntil!=0)return;
        guestBarrierWaitingUntil=now+7300;
        following=0;
        waitingDoor=null;
        MultiplayerUI.PushSystemMessage("局面和房主不同，正等待房主协调恢复…",5,1);
    }

    private static int CurrentRecoveryPeers(NetNode n,HostWorldBarrier? session=null)
    {
        int peers=0;
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
        {
            var lease=n.CombatPlayerLease(i);
            if(lease!=0 && (session==null || session.Leases[i]==lease))peers|=WorldRecoveryTicket.Bit(i);
        }
        return peers;
    }

    private static Level? RecoveryParent(Level? active)
    {
        for(int depth=0;active!=null && !active.destroyed && depth<16;depth++,active=active.from)
            if(!active.isSubLevel)return active;
        return null;
    }

    private bool TryBeginHostWorldBarrier(NetNode n,NativeWorldWitness local,int repairs,long now,bool committedExit=false,int manualPeers=0)
    {
        if(now<barrierNextStart || n is not {IsAlive:true,IsHost:true} || hostBarrier!=null ||
            me?._level is not {} level || RecoveryParent(level)?.map?.id?.ToString() is not {} parent ||
            NativeRoomFor(n) is not {} room || !local.IsValid || (!TravelReady && !DownedWorldReady) ||
            AwaitingScroll || UsingCollector || ChoosingPerk || !committedExit && crossing!=null ||
            MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsTransitionInProgress==true)return false;
        int peers=CurrentRecoveryPeers(n);
        if(manualPeers!=0)peers&=manualPeers;
        repairs&=peers;
        if(repairs==0)return false;
        if(n.GetNativeWorldRecipe(room,local.Run,parent) is not {} r ||
            local.Branch==0 && local.Map==parent && (r.Seed!=local.Seed || r.Layout!=local.Layout) ||
            !MobSync.TryCapturePausedMobCheckpoint(level,local.Generation,out var payload,out int count))return false;
        var leases=new long[PartyLimits.Slots];
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)leases[i]=n.CombatPlayerLease(i);
        var ticket=new WorldRecoveryTicket(++barrierEpoch,room,local,peers,repairs,parent,r.Serial,
            NativeWorldRecipe.Digest(payload),count,Manual:manualPeers!=0);
        if(!ticket.IsValid)return false;
        hostBarrier=new(new WorldRecoveryGate(ticket,now),payload,leases);
        barrierTerminal=null;
        following=0;
        waitingDoor=null;
        n.ClearMobSyncQueues();
        Logger.Warning("[WorldBarrier] Host paused ticket={Epoch} world={World} members={Peers} recovery={Repairs} mobRows={Rows}",
            ticket.Epoch,ticket.Target.Summary(),ticket.Peers,ticket.Repairs,ticket.SnapshotRows);
        MultiplayerUI.PushSystemMessage(manualPeers!=0?"正在手动恢复本区，暂时暂停联机。":"检测到关卡不同步：联机暂时暂停，正在恢复…",5,1);
        ServeHostWorldBarrier(n,hostBarrier,now);
        return true;
    }

    private (NetNode Net,NativeWorldRecipe Old,long Serial,long Until)? previousCellGrid;

    private void MonitorHostWorldBarriers(NetNode n,long now)
    {
        if(!n.IsHost)return;
        if(barrierTerminal is {} announcement)
        {
            if(now>=announcement.Until)barrierTerminal=null;
            else if(now>=announcement.SendAt)
            {
                n.SendTogether(announcement.Data);
                barrierTerminal=(announcement.Until,now+500,announcement.Data);
            }
        }
        if(hostBarrier is {} active)
        {
            ServeHostWorldBarrier(n,active,now);
            return;
        }
        var native=CurrentNativeWorld(me?._level);
        var stable=(TravelReady || DownedWorldReady) && crossing==null && !AwaitingScroll && native.IsValid;
        int wrong=0,stuck=0;
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
        {
            long lease=n.CombatPlayerLease(i);
            if(lease!=barrierObservationLeases[i])
            {
                barrierObservationLeases[i]=lease;
                barrierObservations[i].Clear();
                stuckAtCommittedDoor[i]=default;
            }
            if(lease==0 || !worldPeerWitnesses.TryGetValue(i,out var p)||now-p.At>3100)
            {barrierObservations[i].Clear();continue;}
            // During a cell switch the host can finish loading before the client
            // even receives its graph. Only exempt that specific previous grid.
            if(previousCellGrid is {} change && change.Net==n && now<change.Until &&
               n.NativeWorldRecipeHighWater==change.Serial && native.SameBranch(p.World) &&
               p.World.Branch==0 && p.World.Run==change.Old.Run && p.World.Map==change.Old.Map &&
               p.World.Layout==change.Old.Layout && p.World.Seed==change.Old.Seed)
            {barrierObservations[i].Clear();continue;}
            if(barrierObservations[i].Observe(native,p.World,p.Seq,now,stable&&p.Ready))
                wrong|=WorldRecoveryTicket.Bit(i);
            // An intentional different branch is not suspect. A player who
            // keeps reporting active in the *main origin* after the host's
            // already committed whole-level exit is a different case.
            if((TravelReady || DownedWorldReady) && native.IsValid && p.Ready && p.World.Branch==0 &&
                crossing is {} move && native.Map==move.To && move.Commit.Source.SameGrid(p.World) &&
               move.Includes(n,i) && DoorConsent.Fresh(now-move.StillReady[i]) && !IsInMenu(i) &&
                now-move.Start>=16500 && p.At>move.Start+9000)
            {
                var prior=stuckAtCommittedDoor[i];
                if(prior.Start!=move.Start)stuckAtCommittedDoor[i]=(move.Start,now,p.Seq);
                else if(p.Seq>prior.Seq && now-prior.First>=600)stuck|=WorldRecoveryTicket.Bit(i);
            }
            else stuckAtCommittedDoor[i]=default;
        }
        if(wrong!=0 || stuck!=0)TryBeginHostWorldBarrier(n,native,wrong|stuck,now,committedExit:stuck!=0);
    }

    private void ServeHostWorldBarrier(NetNode n,HostWorldBarrier live,long now)
    {
        var t=live.Gate.Ticket;
        int connected=CurrentRecoveryPeers(n,live);
        var current=CurrentNativeWorld(me?._level);
        // The host never rewinds. If an authoritative transition replaces the
        // anchor while frozen, fail the targeted repair instead of installing it.
        if(!t.Target.SameGrid(current) || live.Gate.CanFinish(now,connected))
        {
            int unrepaired=!t.Target.SameGrid(current)?t.Repairs&connected:live.Gate.Unrepaired(connected);
            int ready=live.Gate.Ready(connected)&~unrepaired;
            string data=t.End(ready,unrepaired,t.Target.SameGrid(current));
            n.ClearMobSyncQueues();
            n.SendTogether(data);
            barrierTerminal=(now+6000,now+500,data);
            barrierNextStart=now+9000;
            foreach(var w in barrierObservations)w.Clear();
            hostBarrier=null;
            nextRoomDetailBroadcast=nextWorldInterHeartbeatMs=0;
            if(t.Manual && t.Target.SameGrid(current))
            {
                RefreshLocalPartyState(n);
                if(n.DrivesCombat)MobSync.RefreshCombatRoster(n,current.Generation);
            }
            Logger.Information("[WorldBarrier] Host resumed ticket={Epoch} verified={Verified} unrepaired={Unrepaired} absence={Missing}",
                t.Epoch,ready,unrepaired,live.Gate.MissingPause(connected));
            MultiplayerUI.PushSystemMessage(unrepaired==0?"世界核验完成，继续游戏。":
                t.Manual?"手动恢复未完成。仍在同一地图的队友将重新同步。":"恢复超时或关卡已切换，未恢复的客机将返回大厅。",6,1);
            return;
        }
        if(now>=live.OfferAt)
        {
            live.OfferAt=now+440;
            var offer=t.Wire();
            for(int id=2;id<=PartyLimits.MaxPlayers;id++)if((connected&t.Peers&WorldRecoveryTicket.Bit(id))!=0)n.SendTogetherTo(id,offer);
        }
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            int bit=WorldRecoveryTicket.Bit(id);
            if((t.Repairs&connected&live.Gate.Paused&~live.Gate.Verified&bit)==0 || now<live.PageAt[id])continue;
            if(live.PageIndex[id]>=live.Pages.Length)live.PageIndex[id]=0;
            for(int budget=0;budget<10 && live.PageIndex[id]<live.Pages.Length;budget++)
                n.SendTogetherTo(id,live.Pages[live.PageIndex[id]++]);
            live.PageAt[id]=now+(live.PageIndex[id]>=live.Pages.Length?2200:45);
        }
    }

    private bool ReceiveWorldBarrier(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("wbegin" or "wend" or "wback" or "wpage"))return false;
        EnsureWorldBarrierSession(n);
        if(n.IsHost)
        {
            if(hostBarrier is {} active && sender is >=2 and <=PartyLimits.MaxPlayers)
                active.Gate.Accept(p,sender,active.Leases,n.CombatPlayerLease(sender));
            return true;
        }
        if(sender!=1 || NativeRoomFor(n) is not {} room)return true;
        long now=Environment.TickCount64;
        if(p[0]=="wbegin")
        {
            if(!WorldRecoveryTicket.TryRead(p,out var t) || room!=t.Room || !t.Contains(n.id) ||
                t.Epoch<=finishedBarrierEpoch || guestBarrier is {} previous && previous.Ticket.Epoch>=t.Epoch)return true;
            var before=me?._level;
            bool inPlace=t.NeedsRestore(n.id) && t.MayRefreshInPlace(CurrentNativeWorld(before),
                before is {destroyed:false} && SameNativeProxy(before.game?.curLevel,before),
                guestBarrierWaitingUntil>0 || worldSyncHold?.Net==n || following!=0 ||
                IsRemoteKingTransitionActive || MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsTransitionInProgress==true);
            supersededRecovery=null;
#if TOGETHER_QA
            if(inPlace && before!=null)before=RefreshBeforeView(before,t);
#endif
            guestBarrier=new(t,now,before)
            {
                Restore=t.NeedsRestore(n.id),
                InPlace=inPlace,
                Actor=t.NeedsRestore(n.id) && !inPlace?CaptureLocalBarrierActor():null
            };
            guestBarrierWaitingUntil=0;
            following=0;
            waitingDoor=null;
            if(!inPlace)worldRecoveryTarget=t.Target;
            n.ClearMobSyncQueues();
            n.SendTogether(t.Acknowledge(false));
            Logger.Warning("[WorldBarrier] Guest paused ticket={Epoch} target={World} restore={Restore} inPlace={InPlace}",t.Epoch,t.Target.Summary(),guestBarrier.Restore,inPlace);
            MultiplayerUI.PushSystemMessage(guestBarrier.Restore?"房主已暂停，正在恢复一致的游戏世界…":"队友正在恢复，请稍候。",6,1);
            return true;
        }
        if(guestBarrier is not {} g || !long.TryParse(p.Length>=2?p[1]:"",out var seq) || g.Ticket.Epoch!=seq || g.Ticket.Room!=room)
            return true;
        if(p[0]=="wpage")
        {
            if(g.Restore && g.Payload==null)
                g.Payload=g.Pages.Read(p,"wpage",g.Ticket.SnapshotDigest);
            return true;
        }
        if(!g.Ticket.ReadEnd(p,sender,out var ready,out bool current))return true;
        finishedBarrierEpoch=seq;
        if(!current && g.InPlace && CancelSameGridRefresh(n,g))return true;
        if(!current && g.Restore && !g.InPlace)
        {
            // Host changed native world while this checkpoint was in flight.
            // This is not a disconnect or proof of a corrupt local world.
            // Retarget only to a newer verified host witness, never the obsolete
            // target which may still be cached under the same display map name.
            guestBarrier=null;guestBarrierWaitingUntil=0;
            following=0;waitingDoor=null;worldDoorReservation=null;
            worldRecoveryTarget=default;
            supersededRecovery=(n,worldPeerWitnesses.GetValueOrDefault(1)?.Seq??0,now+11500,g.Ticket.Target);
            worldSyncHold=(n,"waiting for the host after a superseded map checkpoint",now+20000);
            n.ClearMobSyncQueues();
            Logger.Information("[WorldBarrier] Host moved during ticket={Ticket}; waiting for newer native witness",seq);
            return true;
        }
        if(g.Restore && (!g.Applied || (ready&WorldRecoveryTicket.Bit(n.id))==0))
        {
            if(!current || !CancelSameGridRefresh(n,g))
                EndFailedGuestWorldBarrier(n,"host ended recovery before a matching native world was installed");
            return true;
        }
        guestBarrier=null;
        worldSyncHold=null;
        worldRecoveryTarget=default;
        worldDoorReservation=null;
        n.ClearMobSyncQueues();
        if(g.Ticket.Manual)RefreshLocalPartyState(n);
        Logger.Information("[WorldBarrier] Guest resumed ticket={Epoch} restored={Restored}",seq,g.Restore);
        MultiplayerUI.PushSystemMessage("世界核验完成，继续游戏。",6,1);
        return true;
    }

    // A manual same-level refresh must never turn into a destructive rejoin.
    // Keep the live actor, drop stale deltas and explicitly request an ordinary
    // authoritative full roster. Never send phase 2 or accept a changed grid.
    private bool CancelSameGridRefresh(NetNode n,GuestWorldBarrier g)
    {
        if(!g.InPlace || g.IssuedTravel || me?._level is not {destroyed:false} level ||
           !g.Ticket.MayRefreshInPlace(CurrentNativeWorld(level),SameNativeProxy(g.Before,level) && SameNativeProxy(level.game?.curLevel,level),
                worldSyncHold?.Net==n || NativeRoomFor(n)!=g.Ticket.Room))return false;
        finishedBarrierEpoch=Math.Max(finishedBarrierEpoch,g.Ticket.Epoch);
        guestBarrier=null;
        guestBarrierWaitingUntil=manualGuestWaitingUntil=0;
        worldRecoveryTarget=default;
        n.ClearMobSyncQueues();
        n.SendTogether($"repair|{g.Ticket.Target.Generation}|2|1");
        pauseUiRebuildRequested=true;
        Logger.Warning("[WorldBarrier] Manual refresh incomplete on unchanged grid ticket={Ticket}; requested full roster without leaving the room",g.Ticket.Epoch);
        MultiplayerUI.PushSystemMessage("手动恢复未完成，已保留当前角色并重新请求房主同步。",6,1);
        return true;
    }

    private void EndFailedGuestWorldBarrier(NetNode n,string message)
    {
        if(guestBarrier is {} once)finishedBarrierEpoch=Math.Max(finishedBarrierEpoch,once.Ticket.Epoch);
        guestBarrier=null;
        guestBarrierWaitingUntil=0;
        following=0;
        waitingDoor=null;
        worldRecoveryTarget=default;
        DenyNativeWorld(n,message,true);
    }

    private void TickWorldBarrier(NetNode n,long now)
    {
        EnsureWorldBarrierSession(n);
        TickManualRecovery(n,now);
        if(n.IsHost){MonitorHostWorldBarriers(n,now);return;}
        if(guestBarrier is not {} g)
        {
            if(guestBarrierWaitingUntil>0 && now>=guestBarrierWaitingUntil)
                EndFailedGuestWorldBarrier(n,"the host could not prepare a room recovery checkpoint");
            return;
        }
        var t=g.Ticket;
        if(now>=g.Until)
        {
            if(!TryGetLiveHostWorld(n,out var fresh) || !t.Target.SameGrid(fresh) || !CancelSameGridRefresh(n,g))
                EndFailedGuestWorldBarrier(n,"the room recovery expired while the guest was paused");
            return;
        }
        if(now>=g.AckAt)
        {
            g.AckAt=now+520;
            n.SendTogether(t.Acknowledge(g.Applied));
        }
        if(!g.Restore || g.Applied || !g.InPlace && g.Actor==null)return;
        if(!g.InPlace && (n.GetNativeWorldRecipe(t.Room,t.Target.Run,t.MapOfRecipe,t.RecipeSerial-1) is not {} recipe ||
            recipe.Serial!=t.RecipeSerial || !GameDataSync.HasNativeRecipeGraphs(recipe)))
        {
            if(now>=g.RequestAt)
            {
                g.RequestAt=now+850;
                n.RequestNativeWorldRecipe(t.MapOfRecipe);
            }
            return;
        }
        if(me?._level is not {} level || level.destroyed || RecoveryIsActivatingNativeLevel(level,now))return;
        var local=CurrentNativeWorld(level);
        // In place there is no transition, no hero restore and no teleport.
        // A changed native level never qualifies for this path.
        if(g.InPlace && !t.MayRefreshInPlace(local,SameNativeProxy(g.Before,level) && SameNativeProxy(level.game?.curLevel,level),worldSyncHold?.Net==n))return;
        if(t.Target.SameGrid(local) && (g.InPlace || g.RebuiltParent) && g.Payload is {} data && (TravelReady || DownedWorldReady))
        {
            if(now<g.NextTravelAt)return;
            g.NextTravelAt=now+550;
#if TOGETHER_QA
            if(Qa6412PreventCheckpoint() || Qa652PreventCheckpoint())return;
#endif
            bool ok=false;
            try
            {
                s_applyFrozenCheckpoint=true;
                ok=MobSync.TryApplyPausedMobCheckpoint(level,local.Generation,data,t.SnapshotRows);
            }
            finally{s_applyFrozenCheckpoint=false;}
            if(!ok || !g.InPlace && !RestoreLocalBarrierActor(n,g.Actor!))return;
            g.Applied=true;
            following=0;
            g.AckAt=0;
            PureRecoveryWorldObserveReady(g,local);
            return;
        }
        if(!g.InPlace && following==0 && now>=g.NextTravelAt && g.Attempts<2 && (!g.IssuedTravel || !t.Target.SameGrid(local)))
        {
            g.NextTravelAt=now+6500;
            g.Attempts++;
            g.IssuedTravel=true;
            worldRecoveryTarget=t.Target;
            Follow(1,automatic:true);
        }
    }

    private LocalBarrierActor? CaptureLocalBarrierActor()
    {
        if(me is not {maxLife:>0} hero || CapturePersonalRun() is not {} own || !ValidPersonalRun(own))return null;
        return new(own,hero.life,hero.maxLife,hero._level.game.data.killCount,_localFakeDead,personalRestored);
    }

    private bool RestoreLocalBarrierActor(NetNode n,LocalBarrierActor actor)
    {
        if(me is not {destroyed:false} hero || !RestorePersonalRun(actor.Personal))return false;
        hero._level.game.data.killCount=actor.OwnKills;
        if(!actor.WasDowned)
        {
            hero.maxLife=actor.MaxHp;
            hero.life=Math.Clamp(actor.Hp,1,actor.MaxHp);
            hero.updateLifeBar();
        }
        // This is a local, same-connection recovery, not a newly joining guest.
        // Preserve a previously admitted personal profile and discard an older
        // pending transmission rather than replaying pre-recovery starter gear.
        if(actor.OwnProfileReady && SyncPersonalRoom(n))
        {
            personalRestored=true;
            lastPersonalSent="";
            pendingPersonalSave=null;
            personalNextSend=0;
        }
        Logger.Information("[WorldBarrier] Restored the guest's own in-memory equipment, gold and live HP; no private checkpoint was exchanged");
        return true;
    }

    private void ObserveRecoveredNativeParent(NetNode n,NativeWorldRecipe r)
    {
        if(barrierNet==n && guestBarrier is {} g && g.Restore && g.Ticket.RecipeSerial==r.Serial &&
            g.Ticket.Target.Run==r.Run && g.Ticket.MapOfRecipe==r.Map)
        {
            g.RebuiltParent=true;
            // Allow original camera/collision initialization and original
            // cinematics on a newly loaded level. Inputs and gameplay merges
            // remain gated while those mandatory native ticks are happening.
            g.NativeMatureAt=Environment.TickCount64+650;
            Logger.Information("[WorldBarrier] Guest natively rebuilt authoritative parent ticket={Epoch}",g.Ticket.Epoch);
        }
    }

    private bool BarrierNeedsParentReload(NetNode n,string map,int localBranch)=>
        barrierNet==n && guestBarrier is {Restore:true,IssuedTravel:true,RebuiltParent:false} g &&
        g.Ticket.MapOfRecipe==map && localBranch==0;

    private void PureRecoveryWorldObserveReady(GuestWorldBarrier g,NativeWorldWitness local)
    {
        Logger.Information("[WorldBarrier] Guest verified actual world and installed the frozen host snapshot ticket={Epoch} {World} rows={Rows}",
            g.Ticket.Epoch,local.Summary(),g.Ticket.SnapshotRows);
    }
}
