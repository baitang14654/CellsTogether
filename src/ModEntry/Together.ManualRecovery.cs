using dc.pr;
using dc.ui.pause;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long manualLocalSerial,manualGuestWaitingUntil;
    private NetNode? manualRecoveryNet;
    private readonly Dictionary<int,(long Lease,long Serial,long Next)> manualRate=[];
    private (NativeWorldWitness World,int Peers,long Until)? manualHostRecovery;
    private long nextBranchRepair;

    private void EnsureManualRecoverySession(NetNode n)
    {
        if(manualRecoveryNet==n)return;
        manualRecoveryNet=n;
        manualLocalSerial=manualGuestWaitingUntil=0;
        nextBranchRepair=0;
        manualHostRecovery=null;
        manualRate.Clear();
    }

    private bool CanAskManualRecovery(NetNode n) =>
        n.IsAlive && LobbySession._inActualRun && n.HasRemote && !IsRecoveryBarrierBlocking(n) &&
        !IsRemoteKingTransitionActive && !AwaitingScroll && !UsingCollector && !ChoosingPerk &&
        !_localFakeDead && me?._level is {destroyed:false} now &&
        now.game is {} game && SameNativeProxy(game.curLevel,now) && game.curCine is not {destroyed:false} &&
        MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsTransitionInProgress!=true;

    private int ManualSameBranchPeers(NetNode n,NativeWorldWitness local,long now)
    {
        int result=0;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(n.CombatPlayerLease(id)>0 && worldWitnessNet==n && worldPeerWitnesses.TryGetValue(id,out var p) &&
               now-p.At<=3400 && CoopCombatScopeRules.SameBranch(local,p.World) &&
               !IsRemotePlayerDowned(id))result|=WorldRecoveryTicket.Bit(id);
        return result;
    }

    private bool ManualRecoveryInProgress(NetNode? n) =>
        IsRecoveryBarrierBlocking(n) || n!=null && n==manualRecoveryNet &&
        (manualGuestWaitingUntil>Environment.TickCount64 || manualHostRecovery.HasValue);

    private void RefreshLocalPartyState(NetNode n)
    {
        // Keep leases, receipts and any in-flight grant. Republish current facts
        // rather than replaying a previous visit's pose, permissions or grants.
        nextWorldWitnessAt=nextBeacon=nextSeats=nextTeamUpdate=nextTeamSend=0;
        nextVisualFrame=body.Sent=nextScrollStatus=nextDebugGrantPulse=0;
        personalTierFailures=0;
        retryPersonalTierAt=0;
        pauseUiRebuildRequested=true;
        MobSync.NotifyPlayerCombatStateChanged("manual recovery");
        if(n.IsHost)MobSync.NotifyPeerChangedCombatBranch();
    }

    private bool CanRefreshSeparateGrid(NetNode n,NativeWorldWitness here,long now)
    {
        if(worldWitnessNet!=n || now<nextBranchRepair)return false;
        if(n.IsHost)
        {
            for(int id=2;id<=PartyLimits.MaxPlayers;id++)
                if(n.CombatPlayerLease(id)>0 && worldPeerWitnesses.TryGetValue(id,out var peer) &&
                   now-peer.At is >=0 and <=3400 && peer.World.Run==here.Run &&
                   !CoopCombatScopeRules.SameBranch(here,peer.World))return true;
            return false;
        }
        return worldPeerWitnesses.TryGetValue(1,out var host) && now-host.At is >=0 and <=3500 &&
            host.World.Run==here.Run && !CoopCombatScopeRules.SameBranch(host.World,here) &&
            n.LocalSeat is {} seat && seat.Contains(n.id) && !seat.Contains(1) &&
            now-lastSeatAt is >=0 and <=3200 && seat.World.SameGrid(here) &&
            // A sole guest in a resident room has no motion delegate.
            // Keep the HP ledger on P1 and refresh personal state in place.
            (seat.Delegated || seat.MotionOwner>0 ||
             seat.Count==1 && IsClientAwayFromHostInResidentBranch(n,here));
    }

    private void AskManualWorldRecovery(DefaultPause ui)
    {
        if(!SameNativeProxy(travelMenu,ui) || ui.destroyed || ui.shouldClose || _net is not {} n)return;
        EnsureManualRecoverySession(n);
        var now=Environment.TickCount64;
        if(ManualRecoveryInProgress(n))return;
        if(!CanAskManualRecovery(n) || NativeRoomFor(n) is not {} room)
        {
            MultiplayerUI.PushSystemMessage("待联机及当前场景稳定后再恢复。",4,1);return;
        }
        var here=CurrentNativeWorld(me?._level);
        if(!here.IsValid)
        {
            MultiplayerUI.PushSystemMessage("地图还在载入，请等场景稳定后重试。",4,1);return;
        }
        int peers=n.IsHost?ManualSameBranchPeers(n,here,now):0;
        bool separate=n.IsHost?peers==0:worldWitnessNet!=n || !worldPeerWitnesses.TryGetValue(1,out var host) ||
            now-host.At>3500 || !CoopCombatScopeRules.SameBranch(host.World,here);
        if(separate)
        {
            if(!CanRefreshSeparateGrid(n,here,now))
            {MultiplayerUI.PushSystemMessage("尚未确认当前区域的同步状态，请稍后重试。",4,1);return;}
            nextBranchRepair=now+3500;
            // A parked sublevel keeps its host HP ledger and streams it
            // independently. Sending its generation to the foreground is wrong.
            if(n.IsHost || n.LocalSeat is {Delegated:true})
                MobSync.RefreshCombatRoster(n,here.Generation);
            nextBranchCombatLocAt=0;
        }
        else if(n.IsHost)
        {
            manualHostRecovery=(here,peers,now+4800);
        }
        else
        {
            manualGuestWaitingUntil=now+6300;
            n.SendTogether(ManualRecoveryRequest.Wire(++manualLocalSerial,room,here));
        }
        AskForPersonalRetry(n,here,now);
        RefreshLocalPartyState(n);
        // v35 #2165 redraws the HUD from the live bag. Do not re-equip a
        // good loadout or recompute combat stats just to refresh its icons.
        if((n.IsHost || personalRestored) && !TradeSealed && me?._level?.game?.hud!=null)
        {
            try { me.hudInitItems(); }
            catch(Exception ex)
            {
                Logger.Warning(ex,"[WorldBarrier] Could not refresh live item icons");
                MultiplayerUI.PushSystemMessage("物品栏暂时无法刷新，已保留当前装备。",4,1);
            }
        }
        ui.shouldClose=true;
        Logger.Information("[WorldBarrier] Manual Recovery was requested via ESC role={Role} world={World}",n.IsHost?"host":"guest",here.Summary());
        MultiplayerUI.PushSystemMessage(separate?"正在同步所在区域和个人状态，队友留在原处。":"已请求手动恢复当前区域。",4,1);
    }

    private bool ReceiveManualWorldRecovery(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("wman" or "wmanNo"))return false;
        EnsureManualRecoverySession(n);
        if(NativeRoomFor(n) is not {} room)return true;
        long now=Environment.TickCount64;
        if(!n.IsHost)
        {
            if(ManualRecoveryRequest.Refused(p,sender,room,manualLocalSerial,manualGuestWaitingUntil,now))
            {
                manualGuestWaitingUntil=0;
                pauseUiRebuildRequested=true;
                MultiplayerUI.PushSystemMessage("房主暂时无法刷新本区怪物，个人状态会单独核对。",5,1);
            }
            return true;
        }
        if(sender is <2 or >PartyLimits.MaxPlayers || !ManualRecoveryRequest.TryAccept(p,sender,room,n.CombatPlayerLease(sender),
            now,manualRate,out var request))return true;
        var here=CurrentNativeWorld(me?._level);
        int bit=WorldRecoveryTicket.Bit(sender);
        if(!CanAskManualRecovery(n) || now<barrierNextStart || !request.Matches(here) ||
           (ManualSameBranchPeers(n,here,now)&bit)==0)
        {n.SendTogetherTo(sender,request.Refuse());return true;}
        if(manualHostRecovery is {} pending && pending.World.SameGrid(here))
            manualHostRecovery=(pending.World,pending.Peers|bit,pending.Until);
        else manualHostRecovery=(here,bit,now+4800);
        return true;
    }

    private void TickManualRecovery(NetNode n,long now)
    {
        EnsureManualRecoverySession(n);
        if(!n.IsHost)
        {
            if(guestBarrier!=null)manualGuestWaitingUntil=0;
            else if(manualGuestWaitingUntil>0 && now>=manualGuestWaitingUntil)
            {
                manualGuestWaitingUntil=0;
                pauseUiRebuildRequested=true;
                MultiplayerUI.PushSystemMessage("手动恢复请求已超时，游戏没有回档。",5,1);
            }
            return;
        }
        if(manualHostRecovery is not {} request)return;
        var here=CurrentNativeWorld(me?._level);
        if(!request.World.SameGrid(here) || now>=request.Until)
        {
            manualHostRecovery=null;
            pauseUiRebuildRequested=true;
            MultiplayerUI.PushSystemMessage("当前区域暂不能恢复，联机存档未更改。",5,1);
            return;
        }
        if(!CanAskManualRecovery(n) || !TravelReady)return;
        int same=ManualSameBranchPeers(n,here,now);
        if((request.Peers&same)==0)return;
        if(TryBeginHostWorldBarrier(n,here,request.Peers&same,now,manualPeers:same))
            manualHostRecovery=null;
    }
}
