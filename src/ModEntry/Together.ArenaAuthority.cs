using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Keep disconnected floors separate even when P1 is in an unrelated fight.
    // No native references in the book. Its lifetime is a single attempt.
    private sealed class ArenaBook(long id,ArenaGate gate)
    {
        internal readonly long Id=id;
        internal ArenaGate Gate=gate;
        internal readonly ArenaRoster Party=new();
        internal ArenaHealth? Health;
        internal long HealthAt,Serial,OutroUntil;
        internal readonly Queue<(ArenaHealth Frame,long At)> Landings=new();
        internal bool Busy=true;
        internal int? Phase;
        internal (int Members,int Down,bool Held) LastNotice;
        internal long NextNotice;
        internal ArenaView View(long run,CombatSeat seat,long now,RoomHealth rules)
        {
            var h=Health?.ForParty(Party.Count,rules);
            if(h is {} old && (Busy || !Party.Held && now-HealthAt>3000))
                h=old with {LandingX=0,LandingY=0};
            return new(run,seat.Epoch,Id,++Serial,Gate,Party.Entered,Party.Active,Party.Paying,
                Party.Protected,Party.Down,Party.Held,Party.Complete,Busy,h);
        }
    }
    private readonly Dictionary<NativeWorldWitness,ArenaBook> arenaBooks=new();
    private readonly (long Lease,long Seq)[] arenaRequests=new (long,long)[PartyLimits.Slots];
    private long arenaActor,arenaSerial,arenaTx;
    private ArenaView? arenaView;
    private NativeWorldWitness arenaWorld;
    private long arenaSeen;
    private bool arenaDirty;
    private void ClearArenas()
    {
        arenaBooks.Clear();
        arenaReturns.Clear();
        arenaNotices.Clear();
        Array.Clear(arenaRequests);
        arenaActor=arenaSerial=0;
        arenaDirty=false;
        ResetLocalArena();
    }

    private void CheckArenaRun()
    {
        if(arenaActor==actorEpoch)return;
        ClearArenas();
        arenaActor=actorEpoch;
    }

    private (long Id,int Driver) ArenaDriver(NativeWorldWitness grid,int mask)
    {
        if(!arenaBooks.TryGetValue(grid,out var book))return default;
        int id=book.Party.Complete && Environment.TickCount64>=book.OutroUntil ? 0:book.Party.Driver;
        return (book.Id,id>0 && (mask&(1<<id))!=0?id:0);
    }

    private void UpdateArenas(NetNode n,NativeWorldWitness here,long now)
    {
        CheckArenaRun();
        if(!FreeRoutes || !n.IsHost || arenaBooks.Count==0)return;
        foreach(var (grid,book) in arenaBooks)
        {
            var party=book.Party;
            for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            {
                long lease=id==1?1:observedTravelLeases[id];
                if(!party.Has(id,lease))continue;
                if(id==1)
                {
                    if(!here.SameGrid(grid))party.Leave(1,1);
                    else party.Observe(1,1,now,_localFakeDead,LocalCombatSheltered);
                }
                else if(worldPeerWitnesses.TryGetValue(id,out var peer))
                {
                    string? key=ArenaActorKey(id,lease);
                    if(!peer.World.SameGrid(grid))
                    {
                        party.Leave(id,lease);
                        if(key!=null)arenaReturns.Leave(key,lease,book.Id);
                    }
                    else
                    {
                        bool down=DownOnPeerGrid(id,grid);
                        party.Observe(id,lease,peer.At,down,peer.Activity.HasFlag(PlayerActivity.Menu));
                        if(key!=null && !party.Complete)arenaReturns.Observe(key,lease,book.Id,down);
                    }
                }
            }
            party.Tick(now);
        }
    }

    private void ArenaDisconnected(int peer,long lease)
    {
        if(lease<=0)return;
        foreach(var b in arenaBooks.Values)b.Party.Leave(peer,lease);
        arenaRequests[peer]=default;
    }

    private void PublishArenas(NetNode n,NativeWorldWitness here,long now)
    {
        CombatSeat? local=null;
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
            if(assignments[i] is {Arena:>0} shared && shared.Contains(1) && shared.World.SameGrid(here))
            {local=shared;break;}
        if(local?.HostedArena==true)lastSeatAt=now;
        if(n.LocalSeat?.HostedArena==true || local?.HostedArena==true)
            SetLocalSeat(n,local is {HostedArena:true}?local:null);
        arenaDirty=false;
        if(!FreeRoutes || arenaBooks.Count==0)return;
        foreach(var (grid,b) in arenaBooks)
        {
            CombatSeat? seat=null;
            for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                if(assignments[peer] is {} found && found.Arena==b.Id && found.World.SameGrid(grid))
                {seat=found;break;}
            if(seat==null)
            {
                if(!grid.SameGrid(here))continue;
                seat=new CombatSeat(grid,0,1,2){Arena=b.Id};
            }
            var view=b.View(actorEpoch,seat,now,n.CombatRules);
            PublishArenaStatus(n,grid,b,view,now);
            string line=view.Encode();
            for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                if(seat.Contains(peer) && ConfirmedSeatMember(n,seat,peer))n.SendTogetherTo(peer,line);
            if(seat.Contains(1) && grid.SameGrid(here))ApplyArenaView(n,grid,view,now);
        }
    }

    private void ReceiveArenaTraffic(NetNode n,int sender,string[] p)
    {
        if(!FreeRoutes || !LobbySession._inActualRun || actorEpoch<=0 || IsRecoveryBarrierBlocking(n))return;
        CheckArenaRun();
        long now=Environment.TickCount64;
        if(p[0]=="pitStatus")
        {
            if(!n.IsHost && ArenaNotice.Read(p,sender,actorEpoch) is {} notice)
                PresentArenaStatus(n,notice,now);
            return;
        }
        if(!n.IsHost)
        {
            if(n.LocalSeat is not {} seat || now-lastSeatAt>3200 ||
                !seat.World.SameGrid(CurrentNativeWorld(me?._level)))return;
            long prior=arenaWorld.SameGrid(seat.World) && arenaView?.Id==seat.Arena ? arenaView.Value.Serial:0;
            if(ArenaView.Read(p,sender,actorEpoch,seat,n.id,prior) is {} state)ApplyArenaView(n,seat.World,state,now);
            return;
        }
        if(sender is <2 or >PartyLimits.MaxPlayers || assignments[sender] is not {} group || !ConfirmedSeatMember(n,group,sender))return;
        long lease=observedTravelLeases[sender];
        var old=arenaRequests[sender];
        if(ArenaRequest.Read(p,actorEpoch,group,sender,old.Lease==lease?old.Seq:0) is not {} req)return;
        bool body=false;
        if(req.Action is "enter" or "ready" && ArenaActorKey(sender,lease) is {} actor && arenaReturns.Waiting(actor))
        {
            // A returning corpse must have been witnessed down on this lease.
            // It has no permission to start a fight or issue a ready claim.
            if(req.Action!="enter" || !arenaReturns.HasBody(actor,lease,group.Arena) ||
                !DownOnPeerGrid(sender,group.World))return;
            body=true;
        }
        if(req.Action=="enter")
        {
            if(!TryGetAuthorityPeer(n,sender,out var grid,out int x,out int y,false,body) ||
                !grid.SameGrid(group.World) || !body && worldPeerWitnesses[sender].Activity.HasFlag(PlayerActivity.Downed) ||
                (body || !req.Gate.Near(x,y)) && !AtRecoveryPoint(group,req.Gate,x,y,now))return;
        }
        if(RecordArena(n,group.World,sender,lease,group.Owner,req,now))
            arenaRequests[sender]=(lease,req.Serial);
    }

    private bool AtRecoveryPoint(CombatSeat seat,ArenaGate gate,int x,int y,long now)
    {
        if(!arenaBooks.TryGetValue(seat.World,out var b) || seat.Arena!=b.Id || gate!=b.Gate ||
            b.Party.Complete || b.Busy && !b.Party.Held || b.Health is not {} h)return false;
        // A moving boss can publish a newer location while the accepted
        // arrival beacon and its entrance request are in transit.
        if(b.Party.Held && h.RecoveryHint(true).NearLanding(x,y))return true;
        return b.Landings.Any(p=>p.Frame.Kind==h.Kind && now-p.At is >=0 and <=3000 &&
            p.Frame.NearLanding(x,y));
    }

    private bool RecordArena(NetNode n,NativeWorldWitness grid,int id,long lease,int owner,ArenaRequest req,long now)
    {
        if(!ArenaGate.Supported(grid) || lease<=0)return false;
        if(!arenaBooks.TryGetValue(grid,out var book))
        {
            if(req.Action!="enter" || !req.Gate.Matches(grid.Map) || arenaBooks.Count>=64)return false;
            arenaBooks.Add(grid,book=new(++arenaSerial,req.Gate));
        }
        var team=book.Party;
        if(team.Complete)
        {
            if(req.Action!="open" || id!=owner || id!=team.Driver || !team.Has(id,lease) ||
                now>=book.OutroUntil || book.Health is not {} final)return false;
            book.Health=final.OpenBarriers();
            arenaDirty=true;
            return true;
        }
        if(req.Action!="enter" && !team.Has(id,lease))return false;
        switch(req.Action)
        {
            case "enter":
                if(!req.Gate.Matches(grid.Map))return false;
                if(book.Gate!=req.Gate)
                {
                    if(grid.Map!="Lighthouse" || ArenaGate.TowerStep(req.Gate.Event)<ArenaGate.TowerStep(book.Gate.Event))return false;
                    if(team.Entered!=0 && id!=team.Driver)return false;
                    book.Gate=req.Gate;
                    book.Landings.Clear();
                    book.Busy=true;
                }
                if(!team.Enter(id,lease,now))return false;
                if(id!=1 && DownOnPeerGrid(id,grid))team.Observe(id,lease,now,true,false);
                break;
            case "ready":
                if(id==1 ? _localFakeDead || LocalCombatSheltered :
                   DownOnPeerGrid(id,grid) || !worldPeerWitnesses.TryGetValue(id,out var frame) ||
                   (frame.Activity & (PlayerActivity.Menu | PlayerActivity.Downed))!=0)return false;
                if(!team.Ready(id,lease,now))return false;
                break;
            case "attack":team.Attack(id,lease);break;
            case "health":
                if(req.Health is not {Valid:true} h || !h.Matches(grid.Map) || owner!=id || team.Driver!=id ||
                    book.Health is {Kind:"DookuBeast"} && h.Kind=="Dooku")return false;
                int? phase=ArenaFrame.Parse(h)?.Phase;
                if(book.Health?.Kind!=h.Kind || book.Phase!=phase)book.Landings.Clear();
                book.Phase=phase;
                if(h.HasLanding)
                {
                    if(book.Landings.Count==8)book.Landings.Dequeue();
                    book.Landings.Enqueue((h,now));
                }
                book.Health=h;
                book.HealthAt=now;
                book.Busy=false;
                break;
            case "busy":
                if(owner!=id || team.Driver!=id)return false;
                book.Busy=true;
                book.Landings.Clear();
                break;
            case "end":
                if(owner!=id || team.Driver!=id)return false;
                team.Finish();
                book.OutroUntil=now+15000;
                break;
            default:return false;
        }
        team.Tick(now);
        if(req.Action!="health")arenaDirty=true;
        return true;
    }

    private bool ReportArena(NetNode n,string action,ArenaGate gate=default,ArenaHealth? health=null)
    {
        if(!FreeRoutes || actorEpoch<=0 || !LobbySession._inActualRun ||
           !ArenaGate.Supported(arenaWorld) || !arenaWorld.SameGrid(CurrentNativeWorld(me?._level)))return false;
        var req=new ArenaRequest(++arenaTx,action,gate,health);
        if(n.IsHost)
            return RecordArena(n,arenaWorld,1,1,n.LocalSeat?.Owner??1,req,Environment.TickCount64);
        if(n.LocalSeat is not {} seat || !seat.World.SameGrid(arenaWorld) ||
            Environment.TickCount64-lastSeatAt>3200 || action!="enter" && seat.Arena<=0)return false;
        n.SendTogether(req.Encode(actorEpoch,seat.Epoch));
        return true;
    }
}
