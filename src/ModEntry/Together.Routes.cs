using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private (NetNode Session,int Run,string Destination,long Until)? freeExit;
    private long nextSeats,seatSerial,lastSeat,lastSeatAt;
    private int seatMenus;
    private int activeCount;
    private long countChangedAt;
    private readonly CombatSeat?[] assignments=new CombatSeat?[PartyLimits.Slots];

    internal bool BeginFreeExit(NetNode n,string destination)
        =>BeginIndependentTravel(n,destination,false);

    // Guest DEBUG travel must reserve the same run-bound generation as an
    // independent exit, even when the host has never loaded the destination.
    private bool BeginIndependentTravel(NetNode n,string destination,bool debug)
    {
        if (!FreeRoutes || n!=_net || !LobbySession._inActualRun || _localFakeDead ||
            following!=0 || AwaitingScroll || IsRemoteKingTransitionActive || !MayMergeNativeWorld(n) ||
            !NativeWorldRecipe.Name(destination,64) || destination=="Challenge" || !debug && destination=="PrisonStart" ||
            me?._level is not {game.data.gameSeed:>0} level || !debug && level.isSubLevel)return false;
        if(!n.IsHost)
        {
            // A late join can still be waiting for a safe host cell while both
            // maps are already verified. A deliberate exit ends that placement.
            // Never clear convergence for an unverified or provisional world.
            if(pendingJoinLanding is {} pending)
            {
                if(pending.Net!=n || pending.Run!=level.game.data.gameSeed ||
                    n.LocalSeat is not {} seat || !seat.Contains(1) ||
                    !seat.World.SameGrid(CurrentNativeWorld(level)))return false;
                ClearJoinLanding(pending);
            }
            _continueCatchupUntilMs=0;
            freeExit=(n,level.game.data.gameSeed,destination,Environment.TickCount64+45000);
        }
        Logger.Information("[Relay] Independent exit {From} -> {To}",Area,destination);
        return true;
    }

    private bool ConsumeFreeExit(NetNode n,int run,string target)
    {
        if(freeExit is not {} f)return false;
        freeExit=null;
        return FreeRoutes && f.Session==n && f.Run==run && f.Destination==target &&
            f.Until>Environment.TickCount64 && following==0 && !IsRecoveryBarrierBlocking(n);
    }

    private void ClearSeats()
    {
        Array.Clear(assignments);
        ResetArenaInvites();
        ClearArenas();
        nextSeats=seatSerial=lastSeat=lastSeatAt=countChangedAt=0;
        seatMenus=0;
        activeCount=0;
        freeExit=null;
    }

    private void TickSeats(NetNode n,NativeWorldWitness here,long now)
    {
        if(!n.IsHost)
        {
            if(n.LocalSeat is {} old && !here.SameGrid(old.World))
                SetLocalSeat(n,null);
            return;
        }
        if(now<nextSeats && !arenaDirty || !here.IsValid)return;
        UpdateArenas(n,here,now);
        nextSeats=now+(arenaBooks.Count>0?350:700);
        int seen=0, onHost=2, menus=LocalCombatSheltered?2:0, down=0;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
        {
            if(n.CombatPlayerLease(peer)==0 || !worldPeerWitnesses.TryGetValue(peer,out var witness) ||
               now-witness.At>5000 || witness.World.Run!=here.Run)continue;
            seen|=1<<peer;
            if(witness.Activity.HasFlag(PlayerActivity.Menu))menus|=1<<peer;
            if(witness.Activity.HasFlag(PlayerActivity.Downed))down|=1<<peer;
            if(here.SameGrid(witness.World))onHost|=1<<peer;
        }
        // Do not rescale an entire floor on a single late beacon.
        int count=System.Numerics.BitOperations.PopCount((uint)onHost);
        if(count!=activeCount){activeCount=count; countChangedAt=now;}
        if(count>n.ActivePartyCount || now-countChangedAt>=1400)n.ActivePartyCount=count;
        var prior=(CombatSeat?[])assignments.Clone();
        CombatRoster.Assign(assignments,prior,here,worldPeerWitnesses,seen,menus,down,FreeRoutes,ref seatSerial,
            grid => FindAuthoritativeLevel(grid,false)!=null,
            s => Logger.Information("[Relay] Grid {Grid} combat={Owner} members={Mask} epoch={Epoch} motion={Motion}",
                s.World.Summary(),s.Owner,s.Mask,s.Epoch,s.MotionOwner),ArenaDriver);
#if TOGETHER_QA
        QaGridInvariant(n,here,seen);
#endif
        // A departed explorer may still be fully connected to the room.
        // Drop only their old map's MOBDRAW subscription on a confirmed move.
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
            if(prior[peer] is {} oldSeat && oldSeat.World.SameGrid(here) &&
                assignments[peer] is {} newSeat && !newSeat.World.SameGrid(here))
                MobSync.RemoveHostClientInterestForUser(peer);
        long floorActor=FreeRoutes && personalNet==n && pendingFreshPersonalNet!=n &&
            here.Run==personalRoomSeed && MayMergeNativeWorld(n)?actorEpoch:0;
        n.PublishCombatSeats(assignments,observedTravelLeases,floorActor,here,worldPeerWitnesses);
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(assignments[id] is {} grant)n.SendTogetherTo(id,grant.Encode(menus & grant.Mask));
        PublishArenas(n,here,now);
    }

    private void ReceiveSeat(NetNode n,int sender,string[] p)
    {
        if(n.IsHost || sender!=1 || !MayMergeNativeWorld(n) ||
           CombatRoster.Accept(sender,n.id,p,lastSeat,CurrentNativeWorld(me?._level)) is not {} seat)return;
        // A valid Up and the next roster can arrive in a single mailbox
        // drain. Settle under the original seat before replacing it. Never
        // use the new beacon to refresh the previous seat's age.
        if(n.PendingRescue?.BeforeRosterChange(n.LocalSeat,seat)==true)
            TickRescueReceipt(n,Environment.TickCount64);
        int previous=seatMenus;
        lastSeat=seat.Epoch;
        lastSeatAt=Environment.TickCount64;
        seatMenus=int.Parse(p[10]) & ~(1<<n.id);
#if TOGETHER_QA
        QaStagePatrol(n,seat);
#endif
        SetLocalSeat(n,seat);
#if TOGETHER_QA
        QaGridInvariant(n,CurrentNativeWorld(me?._level));
#endif
        RequestFloorProgress(n,seat);
        if((seat.Delegated || seat.MotionOwner>0) && previous!=seatMenus)MobSync.NotifyPlayerCombatStateChanged("group menu");
    }

    private void SetLocalSeat(NetNode n,CombatSeat? seat)
    {
        var prior=n.LocalSeat;
        if(seat==prior)return;
        if(prior==null || seat==null)floorReview.Reset();
        if(localBridge is {} bridge && !bridge.Transfer.Change(prior,seat,Environment.TickCount64))localBridge=null;
        bool takingOver=!n.DrivesCombat && prior is {Arena:>0} &&
            prior.World.SameGrid(CurrentNativeWorld(me?._level)) && arenaView is {Health:not null,Done:false};
        n.LocalSeat=seat;
        if(!n.DrivesCombat)arenaPendingRecovery=false;
        else if(takingOver)arenaPendingRecovery=true;
        if(prior is {MotionOwner:>0} || seat is {MotionOwner:>0})
        {
            MobSync.ChangeResidentMotion(n,prior,seat);
            if(seat!=null && (prior?.Owner??1)==seat.Owner && (prior?.MotionOwner??0)!=seat.MotionOwner)
                SwitchShotAuthority(n,prior,seat);
        }
        if ((prior?.Owner??1)!=(seat?.Owner??1) || prior?.World != seat?.World) ClearAttackCues();
        if(seat is {Delegated:true} && prior?.Owner==seat.Owner && prior.Epoch!=seat.Epoch)
        {
            if(seat.Owner==n.id)
                for(int peer=1;peer<=PartyLimits.MaxPlayers;peer++)
                    if(prior.Contains(peer) && !seat.Contains(peer))
                        MobSync.RemoveHostClientInterestForUser(peer);
            MobSync.RefreshCombatRoster(n,seat.World.Generation);
        }
        if((prior?.Owner??1)!=(seat?.Owner??1))
        {
            Logger.Information("[Relay] Combat owner {From}->{To} in {Grid}",prior?.Owner??1,seat?.Owner??1,seat?.World.Summary()??Area);
            if(seat!=null)SwitchShotAuthority(n,prior,seat);
            MobSync.ChangeCombatOwner(n,me?._level,prior,seat);
        }
    }
}
