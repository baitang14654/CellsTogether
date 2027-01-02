namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    internal long PassageRoom => actorEpoch;
    internal bool CanAnswerDoor(NetNode n) => n==_net && !LocalMenuOpen && !UsingCollector &&
        !TradeSealed && !typing && wheel==null && following==0 && !RecoveryBlocksManualGameplay &&
        !IsJoinPlacementPending(n) && (TravelReady || DownedWorldReady);

    internal CombatSeat? DoorGroup(NetNode n)
    {
        if(n!=_net || actorEpoch<=0 ||
           me?._level?.game is {} active && (personalRush!=active.isBossRush() ||
               personalRush && active.data?.gameSeed!=personalRoomSeed) ||
           WatchGroup(n) is not {MapOwner:1} g ||
           !g.Contains(1) || !g.Contains(n.id) || !g.World.SameGrid(CurrentNativeWorld(me?._level)) ||
           !n.IsHost && Environment.TickCount64-lastSeatAt>3200)return null;
        return g;
    }

    internal bool DoorParticipant(NetNode n,CombatSeat group,int id) =>
        group.Contains(id) && (!n.IsHost || id==1 || ConfirmedSeatMember(n,group,id)) &&
        (id==n.id || !IsInMenu(id));

    private sealed class Passage(NetNode net,NetNode.ExitTransitionCommit commit,long start,long[] leases)
    {
        internal readonly NetNode Net=net;
        internal readonly NetNode.ExitTransitionCommit Commit=commit;
        internal readonly long Start=start;
        internal readonly long[] Leases=leases;
        internal readonly long[] StillReady=new long[PartyLimits.Slots];
        internal readonly long[] LastOrder=new long[PartyLimits.Slots];
        internal readonly long[] LastResend=new long[PartyLimits.Slots];
        internal string From=>Commit.FromLevelId;
        internal string To=>Commit.DestinationLevelId;
        internal bool Includes(NetNode n,int id) => n==Net && id is >=2 and <=PartyLimits.MaxPlayers && Leases[id]!=0 &&
            n.CombatPlayerLease(id)==Leases[id] && Commit.Receipt.Token(id)!=0;
    }

    internal bool PublishPassage(NetNode n,NetNode.ExitTransitionCommit commit,bool monitor)
    {
        if(!n.IsHost || actorEpoch!=commit.Receipt.Room || !commit.Receipt.Valid ||
           DoorGroup(n) is not {} group || group.Epoch!=commit.Receipt.Seat ||
           !group.World.SameGrid(commit.Source))return false;
        var leases=new long[PartyLimits.Slots];
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
        {
            if(commit.Receipt.Token(i)==0)continue;
            if(!ConfirmedSeatMember(n,group,i))return false;
            leases[i]=observedTravelLeases[i];
        }
        // Do not broadcast proof of a transition to an unrelated branch or a new connection.
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
            if(leases[i]!=0)n.SendExitTransitionCommit(commit,i,leases[i]);
        crossing=monitor && commit.FromLevelId!=commit.DestinationLevelId && commit.DestinationLevelId!="" ?
            new Passage(n,commit,Environment.TickCount64,leases):null;
        return true;
    }

    internal void ObservePassageWait(NetNode n,NetNode.ExitReadyState state)
    {
        int id=state.UserId;
        if(crossing is not {} c || !c.Includes(n,id))return;
        var commit=c.Commit;
        if(c.From==state.LevelId && commit.Receipt.Room==state.Consent.Room &&
           commit.Receipt.Seat==state.Consent.Seat && state.Consent.Order>c.LastOrder[id])
        {
            c.LastOrder[id]=state.Consent.Order;
            long now=Environment.TickCount64;
            c.StillReady[id]=state.Pressed && state.InsideCircle &&
                state.DoorCx==commit.DoorCx && state.DoorCy==commit.DoorCy &&
                state.Consent.Kind==commit.Receipt.Kind && state.Consent.To==c.To &&
                state.Consent.Token==commit.Receipt.Token(id)?now:0;
            // Respond to a repeated, still-matching press while the host's
            // exit cinematic is running. Loading can outlast the prompt.
            if(c.StillReady[id]!=0 && now-c.Start is >=500 and <=5200 &&
               now-c.LastResend[id]>=1400)
            {
                c.LastResend[id]=now;
                n.SendExitTransitionCommit(commit,id,c.Leases[id]);
            }
        }
    }

    // A resend is the identical decision, with the original personal press tokens.
    // Never convert an old source location into an unrestricted "follow host".
    private void TickPassage(NetNode n,Passage c,long now)
    {
        if(n!=c.Net || c.Commit.Receipt.Room!=actorEpoch || now-c.Start>45000)
        {crossing=null;return;}
        if(Area!=c.To || !(TravelReady || DownedWorldReady))return;
        bool retry=now-c.Start>6000 && now>=nextCheck, pending=false;
        if(retry)nextCheck=now+2500;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(!c.Includes(n,id))continue;
            if(!worldPeerWitnesses.TryGetValue(id,out var frame) || frame.At<=c.Start || now-frame.At>3100)
            {pending=true;continue;}
            if(!frame.World.SameGrid(c.Commit.Source))
            {
                // Once a player leaves this exact source the old invitation can never apply again.
                c.Leases[id]=0;
                continue;
            }
            pending=true;
            if(retry && locations.TryGetValue(id,out var l) && l.Branch==c.Commit.Source.Branch &&
               TogetherRules.MayRecoverPassage(c.From,l.Map,c.Start,l.Seen,now))
                n.SendExitTransitionCommit(c.Commit,id,c.Leases[id]);
        }
        if(!pending)
        {
            Logger.Information("[Travel] Passage {Map} completed for the original roster",c.To);
            crossing=null;
        }
    }
}
