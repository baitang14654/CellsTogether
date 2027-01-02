using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly FloorProgress floorProgress=new();
    private readonly long[] floorSentTo=new long[PartyLimits.Slots];
    private readonly long[] floorResendAfter=new long[PartyLimits.Slots];
    private readonly FloorReconciliation floorReview=new();
    private readonly FloorTransfer?[] floorUploads=new FloorTransfer?[PartyLimits.Slots];
    private long floorSaveAt;

    private void FlushFloorProgress(NetNode n,long now)
    {
        if(!n.IsHost)
        {
            if(n.LocalSeat==null)floorReview.Reset();
            else if(floorReview.Replaying && now-lastSeatAt<=3200 &&
                BindFloorReview(n,CurrentNativeWorld(me?._level)))
                floorReview.Pump(now,n.SendTogether);
            return;
        }
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(floorUploads[id] is not {} snapshot)continue;
            if(assignments[id] is {Delegated:true} seat && seat.Epoch==snapshot.Epoch && seat.Owner==id &&
               n.CombatPlayerLease(id)!=0 && n.CombatPlayerLease(id)==observedTravelLeases[id])
                snapshot.Pump(now,packet=>n.SendTogetherTo(id,packet));
            else floorUploads[id]=null;
            if(snapshot.Finished)floorUploads[id]=null;
        }
        if(floorSaveAt==0 || now<floorSaveAt || actorEpoch<=0 ||
            personalNet!=n || TradeSealed || me?._level?.game?.user?.mainGameData is not {} data ||
            personalRoomSeed!=data.gameSeed || personalNativeAttempt!=data.curRunId ||
            personalRoomWorld!=MUser.GetCurrentCoopId() || personalRoomSlot!=LobbySession.ResolveSaveSlotNumber(null))return;
        floorSaveAt=StoreWorldPickups(null)?0:now+10000;
    }

    private void ResetFloorProgress()
    {
        floorProgress.Reset();
        Array.Clear(floorSentTo);
        Array.Clear(floorResendAfter);
        floorReview.Reset();
        Array.Clear(floorUploads);
        floorSaveAt=0;
        floorItems.Clear();
    }

    internal int PreviousFloorHealth(NetNode n,NativeWorldWitness world,FloorSpawn key)
    {
        if(!FreeRoutes || personalNet!=n || actorEpoch<=0 || world.Run!=personalRoomSeed ||
           n.IsHost && me?._level?.game?.data is {} data && data.curRunId!=personalNativeAttempt)
            return FloorProgress.Full;
        return floorProgress.Get(world,key);
    }

    internal void RecordFloorHealth(NetNode n,NativeWorldWitness grid,FloorSpawn key,int hp)
    {
        if(n!=_net || !FreeRoutes || !n.DrivesCombat || personalNet!=n || actorEpoch<=0 ||
           grid.Run!=personalRoomSeed || grid.Branch!=0 ||
           !n.IsHost && (n.LocalSeat is not {} active || !grid.SameGrid(active.World)))return;
        int previous=floorProgress.Get(grid,key);
        // Coalesce tiny DoT steps. A death or any first hit always wins.
        if(hp>0 && previous!=FloorProgress.Full && previous-hp<100)return;
        if(!floorProgress.Put(grid,key,hp))return;
        if(!n.IsHost)
        {
            if(BindFloorReview(n,grid))floorReview.Record(key,hp,Environment.TickCount64);
#if TOGETHER_QA
            if(QaHoldFloorClear(n,grid,key,hp))return;
#endif
            n.SendTogether(key.Encode(actorEpoch,n.LocalSeat!.Epoch,hp));
        }
        else if(floorSaveAt==0)floorSaveAt=Environment.TickCount64+3000;
        if(hp==0)Logger.Information("[Relay] Cleared {Key} in {Map} by simulator {Id}",key,grid.Map,n.id);
    }

    private bool BindFloorReview(NetNode n,NativeWorldWitness grid)
    {
        if(n!=_net || n.IsHost || !n.IsAlive || !FreeRoutes || personalNet!=n || grid.Run!=personalRoomSeed)
        {
            floorReview.Reset();
            return false;
        }
        return floorReview.Bind(n,actorEpoch,n.id,n.LocalSeat,grid);
    }

    private void RequestFloorProgress(NetNode n,CombatSeat seat)
    {
        // ReceiveSeat has already matched this grant to the live native world.
        if(BindFloorReview(n,seat.World) && floorReview.Request(Environment.TickCount64) is {} request)
            n.SendTogether(request);
    }

    private void ReceiveFloorProgress(NetNode n,int sender,string[] p)
    {
        if(!FreeRoutes || actorEpoch<=0 || sender is <1 or >PartyLimits.MaxPlayers || !MayMergeNativeWorld(n))return;
        var seat=n.IsHost?assignments[sender]:n.LocalSeat;
        if(seat is not {Delegated:true,World.Branch:0} || seat.World.Run!=personalRoomSeed)return;
        if(n.IsHost)
        {
            if(sender!=seat.Owner || n.CombatPlayerLease(sender)==0 ||
               n.CombatPlayerLease(sender)!=observedTravelLeases[sender] ||
               !worldPeerWitnesses.TryGetValue(sender,out var peer) || !peer.World.SameGrid(seat.World) ||
               Environment.TickCount64-peer.At>4000)return;
            if(p[0]=="floorRequest")
            {
                if(p.Length!=4 || !long.TryParse(p[1],out var run) || run!=actorEpoch ||
                   !long.TryParse(p[3],out long request) || request<=0 ||
                   !long.TryParse(p[2],out var epoch) || epoch!=seat.Epoch ||
                   floorSentTo[sender]==seat.Epoch && Environment.TickCount64<floorResendAfter[sender])return;
                floorSentTo[sender]=seat.Epoch;
                floorResendAfter[sender]=Environment.TickCount64+4000;
                floorUploads[sender]=new(floorProgress,seat,actorEpoch,request);
                return;
            }
        }
        else
        {
            if(sender!=1 || !BindFloorReview(n,CurrentNativeWorld(me?._level)))return;
            bool apply=!floorReview.HasBaseline;
            if(floorReview.Accept(p,Environment.TickCount64) is not {} changes)return;
            // A pure confirmation must not cause another native recovery pass.
            foreach(var (key,hp) in changes)apply|=floorProgress.Put(seat.World,key,hp);
            if(apply && changes.Count>0)
                MobSync.ApplyRetainedSpawns(n,seat.World,floorProgress,changes);
            return;
        }
#if TOGETHER_QA
        QaObserveFloorPacket(sender,p,seat);
#endif
        if(FloorSpawn.Read(p,seat,actorEpoch,sender,out var origin,out int health))
            CommitFloorHealth(seat,sender,origin,health);
    }

    private void ApplyClosingDeaths(NetNode n,int id)
    {
        if(n!=_net || personalNet!=n || worldWitnessNet!=n || pendingFreshPersonalNet==n ||
           !FreeRoutes || actorEpoch<=0 || !MayMergeNativeWorld(n) || IsRecoveryBarrierBlocking(n) ||
           s_applyFrozenCheckpoint || ResumingLevel || TradeSealed ||
           assignments[id] is not {Delegated:true,World.Branch:0} seat || seat.Owner!=id ||
           seat.World.Run!=personalRoomSeed || !worldPeerWitnesses.TryGetValue(id,out var peer) ||
           me?._level is not {destroyed:false,game:{user.mainGameData:{} data} game} level ||
           !SameNativeProxy(game.curLevel,level) || data.gameSeed!=personalRoomSeed ||
           data.curRunId!=personalNativeAttempt || personalRoomWorld!=MUser.GetCurrentCoopId() ||
           personalRoomSlot!=LobbySession.ResolveSaveSlotNumber(null))return;
        foreach(var key in n.TakeClosingDeaths(id,observedTravelLeases[id],seat,actorEpoch,CurrentNativeWorld(level),peer))
            if(n.CombatPlayerLease(id)==0)CommitFloorHealth(seat,id,key,0);
    }

    private void CommitFloorHealth(CombatSeat seat,int sender,FloorSpawn origin,int health)
    {
        if(!floorProgress.Put(seat.World,origin,health))return;
        if(floorSaveAt==0)floorSaveAt=Environment.TickCount64+2500;
        if(health==0)Logger.Information("[Relay] Recorded clear {Key} in {Map} from {Id}",origin,seat.World.Map,sender);
    }
}
