using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly HashSet<SoloUse> soloUsed = new();
    private readonly SoloGrant?[] soloIssued = new SoloGrant?[PartyLimits.Slots];
    private SoloRequest? soloRequest;
    private SoloRescue? soloPrompt;
#if TOGETHER_QA
    private SoloRescue? soloPending=>soloRequest?.Grant.Ticket;
    private long soloSentAt=>soloRequest?.SentAt??0;
#endif
    private long soloCheckAfter, soloHoldAt;
    private bool soloReleased;

    private void ResetSoloRescue()
    {
        CloseSoloMeter();
        soloLimit=default;
        soloUsed.Clear();
        Array.Clear(soloIssued);
        soloRequest=null;
        soloPrompt=null;
        soloCheckAfter=soloHoldAt=0;
        soloReleased=false;
    }

    private bool SoloRoomReady(NetNode n) =>
        FreeRoutes && n==_net && n.IsAlive && n.HasRemote && actorEpoch>0 &&
        personalNet==n && personalRoomSeed>0 && !TradeSealed &&
        !ResumingLevel && !IsRecoveryBarrierBlocking(n) && MayMergeNativeWorld(n) &&
        me?._level?.game?.data?.gameSeed==personalRoomSeed &&
        (!n.IsHost || me._level.game.data.curRunId==personalNativeAttempt &&
            LobbySession.ResolveSaveSlotNumber(null)==personalRoomSlot &&
            MUser.GetCurrentCoopId()==personalRoomWorld);

    private bool HasDistantSurvivor(NetNode n, NativeWorldWitness here, long now)
    {
        bool survivor=false;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
        {
            if(id==n.id)continue;
            if(!locations.TryGetValue(id,out var place) || now-place.Seen>3200)continue;
            if(place.Map==here.Map)return false;
            if(RecentCard(id,now) is {Down:0} card && card.Run==here.Run &&
                !_remoteDowned.ContainsKey(id))survivor=true;
        }
        return survivor;
    }

    private bool MaySelfRescue(NetNode n, long now, out SoloUse use, out SoloRescue ticket)
    {
        use=default;
        ticket=default;
        if(!DownedWorldReady || !SoloRoomReady(n) || LocalMenuOpen || typing ||
            !n.DrivesCombat || n.CombatPartySize!=1 || _localFakeDeadStartedTicks<=0 ||
            me?._level is not {isSubLevel:false,destroyed:false} level ||
            level.boss is {destroyed:false,life:>0} || MobSync.HasLivingTrackedBoss() ||
            LobbySession.GetRoomPersonalKey(personalRoomWorld) is not {} key)return false;
        var here=CurrentNativeWorld(level);
        if(!here.IsValid || here.Run!=personalRoomSeed || here.Branch!=0 ||
           !SoloRescue.AllowsMap(here.Map) || !HasDistantSurvivor(n,here,now))return false;
        if(!n.IsHost && (n.LocalSeat is not {Count:1,Delegated:true} seat || !seat.World.SameGrid(here) ||
            now-lastSeatAt>3000 || !personalRestored))return false;
        use=new(key,here);
        ticket=new(actorEpoch,n.IsHost?1:n.LocalSeat!.Epoch,_localFakeDeadStartedTicks,level.game.data.money);
        return ticket.Valid && !soloUsed.Contains(use);
    }

    private bool HostCanIssueSolo(NetNode n, int peer, SoloUse use, long now, bool retry=false)
    {
        if(!n.IsHost || !SoloRoomReady(n) || !retry && (soloUsed.Count>=256 || soloUsed.Contains(use)) ||
           !use.Floor.IsValid || use.Floor.Run!=personalRoomSeed || use.Floor.Branch!=0 ||
           !SoloRescue.AllowsMap(use.Floor.Map))return false;
        var here=CurrentNativeWorld(me?._level);
        if(!here.IsValid || here.Run!=personalRoomSeed || peer!=1 && here.Map==use.Floor.Map)return false;
        bool living=peer!=1 && !_localFakeDead && !_reviveOnArrival && me is {life:>0};
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(id==peer || n.CombatPlayerLease(id)==0)continue;
            if(assignments[id] is not {} other || !ConfirmedSeatMember(n,other,id) ||
                other.World.Map==use.Floor.Map)return false;
            if(RecentCard(id,now) is {Down:0} card && card.Run==here.Run &&
               !_remoteDowned.ContainsKey(id))living=true;
        }
        if(!living)return false;
        if(retry)return soloUsed.Contains(use); // Revalidated, no second durable write.
        if(!soloUsed.Add(use))return false;
        if(StoreWorldPickups(null))return true;
        soloUsed.Remove(use);
        return false;
    }

    // CombatPlayerLease(1) is the host link on a guest. The guest's own
    // identity is scoped to its NetNode instance, id and delegated seat.
    private bool SameSoloRequest(NetNode n,SoloRequest request)
    {
        if(n.IsHost || !_localFakeDead || !n.DrivesCombat || !SoloRoomReady(n) ||
           n.LocalSeat is not {Count:1,Delegated:true} seat ||
           me?._level is not {destroyed:false,game.data:{} data} level ||
           !seat.World.SameGrid(CurrentNativeWorld(level)) ||
           LobbySession.GetRoomPersonalKey(personalRoomWorld) is not {} key)return false;
        return request.Grant.Matches(n,n.id,n.CombatPlayerLease(1),new(key,seat.World),
            new(actorEpoch,seat.Epoch,_localFakeDeadStartedTicks,data.money));
    }

    private bool ContinueSoloRequest(NetNode n,long now)
    {
        if(soloRequest is not {} request)return false;
        if(!SameSoloRequest(n,request)){soloRequest=null;return false;}
        if(request.Wait(now,LocalMenuOpen))return true;
        soloRequest=null;
        if(!request.Approved)return false; // reply timeout, allow a fresh long press
        if(MaySelfRescue(n,now,out var use,out var ticket) &&
           request.Grant.Matches(n,n.id,n.CombatPlayerLease(1),use,ticket))
            ApplySoloRescue(n,use,ticket);
        return true;
    }

    private void TickSoloRescue(NetNode n, long now)
    {
        if(!_localFakeDead || !FreeRoutes)
        {
            soloLimit=default;
            soloPrompt=null;
            soloRequest=null;
            soloReleased=false;
            soloHoldAt=0;
            return;
        }
        // Eligibility scans are throttled. A real key-up between scans
        // must still break an in-progress hold immediately.
        if(soloHoldAt!=0 && (LocalMenuOpen || typing || !dc.hxd.Key.Class.isDown(LobbySession.ReviveInteractKeyCode)))
        {
            soloHoldAt=0;
            soloReleased=!LocalMenuOpen && !typing;
        }
        if(now<soloCheckAfter)return;
        soloCheckAfter=now+80;
        soloLimit=default;
        if(ContinueSoloRequest(n,now))return;
        if(!MaySelfRescue(n,now,out var use,out var ticket))
        {
            // MaySelfRescue fills the ticket only after the floor, party and
            // local state have been checked. Default tickets remain hidden.
            soloLimit=SoloNotice.Describe(ticket,soloUsed.Contains(use),false,false);
            soloHoldAt=0;
            soloReleased=false;
            soloPrompt=null;
            return;
        }
        bool held=dc.hxd.Key.Class.isDown(LobbySession.ReviveInteractKeyCode);
        if(ticket!=soloPrompt)
        {
            soloReleased=false;
            soloPrompt=ticket;
            soloHoldAt=0;
            if(dc.ui.HUD.Class.ME?.root?.getScene()==null)
                MultiplayerUI.PushSystemMessage($"独自倒地，长按 R 两秒花费 {ticket.Price} 金币自救。本图限一次。",9,1);
        }
        if(!held){soloReleased=true;soloHoldAt=0;return;}
        if(!soloReleased)return;
        if(soloHoldAt==0){soloHoldAt=now;return;}
        if(now-soloHoldAt<SoloRescue.HoldMs)return;
        soloReleased=false;
        soloHoldAt=0;
        if(n.IsHost)
        {
            if(HostCanIssueSolo(n,1,use,now))ApplySoloRescue(n,use,ticket);
            else MultiplayerUI.PushSystemMessage("当前无法自救，未扣金币。",4,1);
        }
        else
        {
            soloRequest=new(new(n,n.id,n.CombatPlayerLease(1),use,ticket),now);
            n.SendTogether(ticket.Encode("ask"));
        }
    }

    private void ReceiveSoloRescue(NetNode n, int sender, string[] p)
    {
        if(SoloRescue.Read(p) is not {} ticket || ticket.ActorEpoch!=actorEpoch || !SoloRoomReady(n))return;
        long now=Environment.TickCount64;
        if(n.IsHost)
        {
            if(sender is <2 or >PartyLimits.MaxPlayers || p[1]!="ask" || assignments[sender] is not {Delegated:true,Count:1} seat ||
               seat.Owner!=sender || seat.Epoch!=ticket.Seat || !ConfirmedSeatMember(n,seat,sender) ||
               !personalPeers.TryGetValue(sender,out var peer) || peer.Lease!=n.CombatPlayerLease(sender))return;
            var use=new SoloUse(peer.Key,seat.World);
            bool spent=soloUsed.Contains(use);
            bool retry=spent && soloIssued[sender]?.Matches(n,sender,peer.Lease,use,ticket)==true;
            string result=spent && !retry?"used":"deny";
            if(result=="deny" && RecentCard(sender,now)?.Down==ticket.Down &&
               worldPeerWitnesses[sender].Activity.HasFlag(PlayerActivity.Downed) &&
               personalProfiles.GetValueOrDefault(peer.Key)?.Gold==ticket.Wallet &&
               HostCanIssueSolo(n,sender,use,now,retry))
            {
                if(!retry)soloIssued[sender]=new(n,sender,peer.Lease,use,ticket);
                result="ok";
            }
            n.SendTogetherTo(sender,ticket.Encode(result));
        }
        else if(sender==1 && p[1]!="ask" && soloRequest is {} request &&
                request.Awaiting(now) && ticket==request.Grant.Ticket && SameSoloRequest(n,request))
        {
            if(p[1]=="ok")
            {
                if(request.Approve(ticket,now))ContinueSoloRequest(n,now);
                return;
            }
            soloRequest=null;
            if(!MaySelfRescue(n,now,out var use,out var current) || ticket!=current)return;
            if(p[1]=="used")soloUsed.Add(use);
            MultiplayerUI.PushSystemMessage(p[1]=="used"?"本图已使用过自救。":"暂时无法自救，未扣金币。",4,1);
        }
    }

    private void ApplySoloRescue(NetNode n, SoloUse use, SoloRescue ticket)
    {
        if(!_localFakeDead || _localFakeDeadStartedTicks!=ticket.Down ||
           me?._level?.game?.data is not {} data || data.money!=ticket.Wallet)return;
        ReviveLocalPlayer(n);
        if(_localFakeDead || me.life<=0)return;
        soloUsed.Add(use);
        data.money=ticket.Wallet-ticket.Price;
        try { me.hudSetMoney(data.money); } catch { }
        if(!n.IsHost)TickRoomPersonal(n,force:true);
        MultiplayerUI.PushSystemMessage($"已自救，花费 {ticket.Price} 金币。",4,1);
        Logger.Information("[Relay] Paid self rescue at {Map} slot={Peer} cost={Price}",use.Floor.Map,n.id,ticket.Price);
    }
}
