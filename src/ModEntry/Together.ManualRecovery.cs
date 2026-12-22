using dc.pr;
using dc.ui.pause;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long manualLocalSerial,manualGuestWaitingUntil;
    private NetNode? manualRecoveryNet;
    private readonly Dictionary<int,(long Lease,long Serial,long Next)> manualRate=[];
    private (NativeWorldWitness World,int Peers,long Until)? manualHostRecovery;

    private void EnsureManualRecoverySession(NetNode n)
    {
        if(manualRecoveryNet==n)return;
        manualRecoveryNet=n;
        manualLocalSerial=manualGuestWaitingUntil=0;
        manualHostRecovery=null;
        manualRate.Clear();
    }

    private bool CanAskManualRecovery(NetNode n) =>
        n.IsAlive && LobbySession._inActualRun && n.HasRemote && !IsRecoveryBarrierBlocking(n) &&
        !IsRemoteKingTransitionActive && !AwaitingScroll && !UsingCollector && !ChoosingPerk &&
        !_localFakeDead && me?._level is {destroyed:false} now &&
        now.game?.curLevel==now && now.game.curCine is not {destroyed:false} &&
        MultiplayerModUI.LevelExit.LevelExitSync.Active?.IsTransitionInProgress!=true;

    private int ManualSameBranchPeers(NetNode n,NativeWorldWitness local,long now)
    {
        int result=0;
        for(int id=2;id<=4;id++)
            if(n.CombatPlayerLease(id)>0 && worldWitnessNet==n && worldPeerWitnesses.TryGetValue(id,out var p) &&
               now-p.At<=3400 && CoopCombatScopeRules.SameBranch(local,p.World) &&
               !IsRemotePlayerDowned(id))result|=WorldRecoveryTicket.Bit(id);
        return result;
    }

    private bool ManualRecoveryInProgress(NetNode? n) =>
        IsRecoveryBarrierBlocking(n) || n!=null && n==manualRecoveryNet &&
        (manualGuestWaitingUntil>Environment.TickCount64 || manualHostRecovery.HasValue);

    private void AskManualWorldRecovery(DefaultPause ui)
    {
        if(travelMenu!=ui || ui.destroyed || ui.shouldClose || _net is not {} n)return;
        EnsureManualRecoverySession(n);
        var now=Environment.TickCount64;
        if(ManualRecoveryInProgress(n))return;
        if(!CanAskManualRecovery(n) || NativeRoomFor(n) is not {} room)
        {
            MultiplayerUI.PushSystemMessage("待联机及当前场景稳定后再恢复。",4,1);return;
        }
        var here=CurrentNativeWorld(me?._level);
        if(!here.IsValid)return;
        if(n.IsHost)
        {
            var peers=ManualSameBranchPeers(n,here,now);
            if(peers==0){MultiplayerUI.PushSystemMessage("没有同区客机需要恢复。不会拉回门内外的队友。",5,1);return;}
            manualHostRecovery=(here,peers,now+4800);
        }
        else
        {
            if(worldWitnessNet!=n || !worldPeerWitnesses.TryGetValue(1,out var h) || now-h.At>3500 ||
               !CoopCombatScopeRules.SameBranch(h.World,here))
            {MultiplayerUI.PushSystemMessage("和房主不在同一区。先会合才可手动恢复。",5,1);return;}
            manualGuestWaitingUntil=now+6300;
            n.SendTogether(FormattableString.Invariant($"wman|{++manualLocalSerial}|{room}|{here.Run}|{here.Map}|{here.Branch}"));
        }
        ui.shouldClose=true;
        pauseUiRebuildRequested=true;
        Logger.Information("[WorldBarrier] Manual Recovery was requested via ESC role={Role} world={World}",n.IsHost?"host":"guest",here.Summary());
        MultiplayerUI.PushSystemMessage("已请求手动恢复当前区域。",4,1);
    }

    private bool ReceiveManualWorldRecovery(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("wman" or "wmanNo"))return false;
        EnsureManualRecoverySession(n);
        if(NativeRoomFor(n) is not {} room || p.Length<3 || p[2]!=room || !long.TryParse(p[1],out var serial) || serial<=0)return true;
        long now=Environment.TickCount64;
        if(!n.IsHost)
        {
            if(sender==1 && p[0]=="wmanNo" && p.Length==3 && serial==manualLocalSerial && manualGuestWaitingUntil>now)
            {
                manualGuestWaitingUntil=0;
                pauseUiRebuildRequested=true;
                MultiplayerUI.PushSystemMessage("房主当前无法恢复本区域，没有更改关卡或存档。",5,1);
            }
            return true;
        }
        if(p[0]!="wman" || sender is <2 or >4 || p.Length!=6 ||
           !int.TryParse(p[3],out var run) || !int.TryParse(p[5],out var branch))return true;
        long lease=n.CombatPlayerLease(sender);
        if(lease<=0)return true;
        if(manualRate.TryGetValue(sender,out var old) && old.Lease==lease &&
           (serial<=old.Serial || now<old.Next))return true;
        manualRate[sender]=(lease,serial,now+10000);
        var here=CurrentNativeWorld(me?._level);
        int bit=WorldRecoveryTicket.Bit(sender);
        if(!CanAskManualRecovery(n) || now<barrierNextStart || !here.IsValid || here.Run!=run ||
           here.Map!=p[4] || here.Branch!=branch || (ManualSameBranchPeers(n,here,now)&bit)==0)
        {n.SendTogetherTo(sender,$"wmanNo|{serial}|{room}");return true;}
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
