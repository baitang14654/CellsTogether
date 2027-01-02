using dc.en.inter.npc;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // When the host has no copy of the floor, only its current combat owner
    // can attest to station locations. An investment never supplies that proof.
    private readonly record struct Station(int Owner,long Lease,long Epoch,string Scope,bool Forge,int X,int Y);
    private readonly Dictionary<Station,long> stationReports=[];
    private long nextStationReport,stationSeat;
    private CollectorPanel? investingPanel;

    private void ReportStations(NetNode n,long now)
    {
        if(n.IsHost || !n.DrivesMap || n.LocalSeat is not {MapDelegated:true} group ||
           group.MapOwner!=n.id || now-lastSeatAt>3200 || now<nextStationReport && group.Epoch==stationSeat ||
           me?._level is not {destroyed:false,entities:{} list} level ||
           !group.World.SameGrid(CurrentNativeWorld(level)))return;
        nextStationReport=now+1100;
        stationSeat=group.Epoch;
        var scope=FingerprintScope(group.World);
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is dc.en.loot.Blueprint plan){ReportPlan(n,group,plan);continue;}
            if(list.getDyn(i) is not dc.Entity {destroyed:false} e || e is not (CollectorPanelNpc or Blacksmith) ||
               !JoinReturnPoint.ValidCell(e.cx,e.cy))continue;
            string kind=e is Blacksmith?"forge":"collector";
            n.SendTogether(FormattableString.Invariant($"station|{scope}|{group.Epoch}|{kind}|{e.cx}|{e.cy}"));
        }
    }

    private void ReceiveStation(NetNode n,int sender,string[] p)
    {
        if(!n.IsHost || sender is <2 or >PartyLimits.MaxPlayers || p.Length!=6 || p[3] is not ("forge" or "collector") ||
           !long.TryParse(p[2],out var epoch) || !int.TryParse(p[4],out int x) || !int.TryParse(p[5],out int y) ||
           !JoinReturnPoint.ValidCell(x,y) || assignments[sender] is not {MapDelegated:true} group ||
           group.MapOwner!=sender || group.Epoch!=epoch || !ConfirmedSeatMember(n,group,sender) ||
           !CoopWorldScope.Matches(FingerprintScope(group.World),p[1]) || IsKnownPeerWorldDivergent(n,sender))return;
        long now=Environment.TickCount64;
        foreach(var old in stationReports.Where(pair=>pair.Value<=now).Select(pair=>pair.Key).ToArray())
            stationReports.Remove(old);
        var site=new Station(sender,n.CombatPlayerLease(sender),epoch,p[1],p[3]=="forge",x,y);
        if(stationReports.Count<32 || stationReports.ContainsKey(site))stationReports[site]=now+3300;
    }

    private bool CanRemoteInvest(NetNode n,int peer,long lease,string scope,bool forge)
    {
        long now=Environment.TickCount64;
        if(me?._level?.game?.user?.itemMeta==null || lease<=0 || n.CombatPlayerLease(peer)!=lease ||
           !forge && !shopUsers.Open(peer,lease,now,scope) || IsKnownPeerWorldDivergent(n,peer) ||
           !TryGetAuthorityPeer(n,peer,out var world,out int x,out int y,false) ||
           !CoopWorldScope.Matches(FingerprintScope(world),scope))return false;
        bool Near(int cx,int cy)=>Math.Abs((long)cx-x)<=12 && Math.Abs((long)cy-y)<=7;
        if(FindAuthoritativeLevel(world,true) is {} resident)
        {
            if(resident.entities is not {} entities)return false;
            for(int i=0;i<entities.length;i++)
                if(entities.getDyn(i) is dc.Entity {destroyed:false} npc &&
                   (forge?npc is Blacksmith:npc is CollectorPanelNpc) && Near(npc.cx,npc.cy))return true;
            return false;
        }
        if(assignments[peer] is not {MapDelegated:true} group || !group.Contains(peer) ||
           !group.World.SameGrid(world) || !ConfirmedSeatMember(n,group,peer) ||
           !ConfirmedSeatMember(n,group,group.MapOwner))return false;
        foreach(var (s,until) in stationReports)
            if(now<until && s.Owner==group.MapOwner && s.Lease==n.CombatPlayerLease(s.Owner) &&
               s.Epoch==group.Epoch && s.Scope==scope && s.Forge==forge && Near(s.X,s.Y))return true;
        return false;
    }

    private void SettleInvestment(NetNode n,int sender,string[] p)
    {
        var pending=pendingShopInvest;
        bool paid=CollectorWire.Settle(p,n.IsHost,sender,n.id,ref pendingShopInvest);
        if(pending==null || pendingShopInvest!=null)return;
        var ui=investingPanel;
        investingPanel=null;
        if(!paid)return;
        if(me is {cells:>0})me.substractCells(1,Ref<bool>.Null);
        personalNextSend=0;
        // v35 #14806 uses only the original NPC and live hero. Its equipment
        // filter, custom item restrictions, roll, throw and skill notification
        // remain native. The UI may have closed during the round trip.
        if(p.Length==6 && ui?.collectorNpc is {destroyed:false} npc &&
           CoopWorldScope.Matches(CurrentWorldScope,p[1]) && SameNativeProxy(npc._level,me?._level))
        {
            var key=p[5].AsHaxeString();
            if(me?._level?.game?.user?.itemMeta is {} meta && meta.hasRevealedItem(key) &&
               meta.getItemProgress(key) is {} project)
            {
                project.unlocked=true;
                project.investedCells=0;
            }
            ui.applyEffect(key);
            Logger.Information("[Together][Collector] Personal unlock peer={Peer} project={Project}",n.id,p[5]);
        }
        RefreshCollector();
    }
}
