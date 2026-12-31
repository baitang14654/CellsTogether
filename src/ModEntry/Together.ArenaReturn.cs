using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly ArenaReturns arenaReturns=new();
    private (long Run,long Arena,bool Down)? pendingArenaReturn;
    private long receivedArenaReturn;

    private string? ArenaActorKey(int id,long lease)=>
        lease>0 && personalPeers.TryGetValue(id,out var peer) && peer.Lease==lease?peer.Key:null;

    private void SendArenaReturn(NetNode n,int id,long lease,string key)
    {
        if(!FreeRoutes || !n.IsHost || lease!=observedTravelLeases[id] || arenaActor!=actorEpoch ||
           arenaReturns.Rejoin(key,lease) is not {} old)return;
        n.SendTogetherTo(id,ArenaReturns.Encode(actorEpoch,old.Arena,old.Down));
    }

    private void ReceiveArenaReturn(NetNode n,int sender,string[] p)
    {
        if(n.IsHost || !LobbySession._inActualRun)return;
        long epoch=actorEpoch>0?actorEpoch:pendingPersonalRestore?.Epoch??0;
        if(receivedArenaReturn==epoch || ArenaReturns.Read(p,sender,epoch) is not {} back)return;
        receivedArenaReturn=epoch;
        pendingArenaReturn=back;
    }

    private void FinishArenaReturn(NetNode n)
    {
        if(n.IsHost || !FreeRoutes || pendingArenaReturn is not {} back ||
           back.Run!=actorEpoch || !personalRestored || IsJoinPlacementPending(n) ||
           me is not {destroyed:false,_level:{destroyed:false} level} || !SameNativeProxy(level,level.game?.curLevel) ||
           !MayMergeNativeWorld(n) || IsRemoteKingTransitionActive || RoomEndingActive ||
           passageFrames>0 || ResumingLevel || _reviveOnArrival || !TravelReady && !_localFakeDead)return;
        if(back.Down)
        {
            // Resume the same arena only after an actual rescue. A slot
            // that has reconnected starts outside the active roster.
            pendingArenaReturn=(back.Run,back.Arena,false);
            if(!_localFakeDead)
            {
                me.life=1;
                EnterLocalFakeDeath(me,n);
                MultiplayerUI.PushSystemMessage("已恢复掉线前的倒地状态，请等待队友救援。",5,1);
            }
            return;
        }
        if(n.LocalSeat is not {Arena:>0} seat || !seat.World.SameGrid(CurrentNativeWorld(level)) ||
            Environment.TickCount64-lastSeatAt>3200)return;
        if(seat.Arena==back.Arena)
        {
            if(arenaView is not {} view || view.Id!=back.Arena || view.Seat!=seat.Epoch ||
                !arenaWorld.SameGrid(seat.World))return;
            if(!view.Done && !view.Includes(n.id) && _localFakeDead)
            {
                long now=Environment.TickCount64;
                if(now<arenaRearm || now-arenaSeen>3200 || view.Busy && !view.Held || view.Health==null)return;
                arenaRearm=now+300;
                if(!PlaceInBoundArena(n,level,view,FindArenaDoor(level,view.Gate),now,true))
                {
                    RequestArenaRepair(n,now);
                    return;
                }
            }
            else if(!view.Done && !view.Includes(n.id) && CanOfferArena())
            {
                arenaWantsJoin=true;
                MultiplayerUI.PushSystemMessage("正在恢复掉线前的首领战。可在 Esc 队伍菜单取消。",4,1);
            }
        }
        pendingArenaReturn=null;
    }

    private void PlaceDownedArenaBody(NetNode n,int x,int y)
    {
        // Keep the original fall, cost and control lock. Replace an existing
        // corpse visual at the spawn so proximity checks use the same anchor.
        StopLocalDeadCine();
        _localDownedAnchorX=_localHeldX=_localDownedX=(x+0.5)*24;
        _localDownedAnchorY=_localHeldY=_localDownedY=(y+1)*24;
        _hasLocalDownedAnchor=_localDownedUsesRecoveryAnchor=true;
        SnapHeroToDownedPosition(me,_localDownedX,_localDownedY);
        SendLocalDownedState(n,true,true);
    }

    // An ordinary arrival has no guard, phase restore or native arena
    // admission. Always finish the world move before requesting the fight.
    private bool RouteArenaArrival(NetNode n,int peer,dc.pr.Level level)
    {
        if(!FreeArena(level))return false;
        var seat=WatchGroup(n);
        if(seat==null || !seat.World.SameGrid(CurrentNativeWorld(level)))return !n.IsHost;
        if(seat.Arena<=0)return false;
        if(arenaView is not {} view || view.Id!=seat.Arena || view.Seat!=seat.Epoch)return true;
        if(view.Done || !view.Includes(peer))return false;
        bool requested=manualTeammateIntent!=null;
        following=0;
        manualTeammateIntent=null;
        loadingMap="";
        travelUntil=graphRequested=0;
        savedMaps=null;
        expectedFollowSeed=null;
        nextBeacon=0;
        if(requested && CanOfferArena(peer) && !arenaWantsJoin)RequestArenaJoin(true);
        return true;
    }
}
