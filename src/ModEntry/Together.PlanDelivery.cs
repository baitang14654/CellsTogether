using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Only the live simulation of a delegated grid can witness its physical loot.
    // Keep just enough history for the pickup and position messages to cross.
    private readonly record struct SeenPlan(int Owner,long Lease,long Epoch,string Scope,string Project,int X,int Y);
    private readonly Dictionary<SeenPlan,long> seenPlans=[];
    private readonly Dictionary<(int Peer,long Lease,string Scope,string Project),(int X,int Y,long Until)> pendingPlans=[];
    private readonly HashSet<(int Peer,long Lease,string Scope)> submittedPlans=[];
    private long nextPlanRetry;

    private void ReportPlan(NetNode n,CombatSeat group,dc.en.loot.Blueprint plan)
    {
        if(plan.destroyed || plan.itemId?.ToString() is not {} key || !cellPrices.ContainsKey(key) ||
           !JoinReturnPoint.ValidCell(plan.cx,plan.cy) || !SameNativeProxy(plan._level,me?._level))return;
        n.SendTogether(FormattableString.Invariant($"planSeen|{FingerprintScope(group.World)}|{group.Epoch}|{key}|{plan.cx}|{plan.cy}"));
    }

    private void ObservePlan(NetNode n,int owner,string[] p)
    {
        if(!n.IsHost || owner is <2 or >PartyLimits.MaxPlayers || p.Length!=6 || !long.TryParse(p[2],out var epoch) ||
           !cellPrices.ContainsKey(p[3]) || !int.TryParse(p[4],out var x) || !int.TryParse(p[5],out var y) ||
           !JoinReturnPoint.ValidCell(x,y) || assignments[owner] is not {MapDelegated:true} group ||
           group.MapOwner!=owner || group.Epoch!=epoch || !ConfirmedSeatMember(n,group,owner) ||
           IsKnownPeerWorldDivergent(n,owner) || !CoopWorldScope.Matches(FingerprintScope(group.World),p[1]))return;
        long now=Environment.TickCount64;
        if(seenPlans.Count>=64)
            foreach(var pair in seenPlans.Where(s=>s.Value<=now).ToArray())seenPlans.Remove(pair.Key);
        var key=new SeenPlan(owner,n.CombatPlayerLease(owner),epoch,p[1],p[3],x,y);
        if(seenPlans.Count<128 || seenPlans.ContainsKey(key))seenPlans[key]=now+3300;
    }

    private void ClaimPlan(NetNode n,int peer,string[] p)
    {
        if(!CollectorWire.ReadPlan(p,n.IsHost,peer,cellPrices,out int x,out int y) ||
           !JoinReturnPoint.ValidCell(x,y) || n.CombatPlayerLease(peer) is not >0 ||
           IsKnownPeerWorldDivergent(n,peer))return;
        if(TryClaimPlan(n,peer,p[1],p[2],x,y))return;
        if(pendingPlans.Count<32 && assignments[peer] is {MapDelegated:true} seat &&
           CoopWorldScope.Matches(FingerprintScope(seat.World),p[1]) && ConfirmedSeatMember(n,seat,peer))
            pendingPlans[(peer,n.CombatPlayerLease(peer),p[1],p[2])]=(x,y,Environment.TickCount64+2300);
    }

    private void RetryPlans(NetNode n,long now)
    {
        if(pendingPlans.Count==0 || now<nextPlanRetry)return;
        nextPlanRetry=now+180;
        foreach(var (key,point) in pendingPlans.ToArray())
            if(now>=point.Until || n.CombatPlayerLease(key.Peer)!=key.Lease ||
               IsKnownPeerWorldDivergent(n,key.Peer) ||
               TryClaimPlan(n,key.Peer,key.Scope,key.Project,point.X,point.Y))pendingPlans.Remove(key);
    }

    private bool TryClaimPlan(NetNode n,int peer,string scope,string id,int x,int y)
    {
        if(!TryGetAuthorityPeer(n,peer,out var world,out int px,out int py,false) ||
           !CollectorWire.Near(FingerprintScope(world),scope,px,py,x,y))return false;
        if(FindAuthoritativeLevel(world,true) is {} level)
        {
            if(level.entities is not {} list)return false;
            for(int i=0;i<list.length;i++)
                if(list.getDyn(i) is dc.en.loot.Blueprint loot && !loot.destroyed && loot.itemId?.ToString()==id &&
                   DynamicDrop.InRange(loot.cx,loot.cy,x,y))
                {
                    if(me.pickBlueprint(loot.itemId)){loot.destroy();MarkSharedResourcesChanged();}
                    return true;
                }
            return false;
        }
        if(assignments[peer] is not {MapDelegated:true} seat || !seat.World.SameGrid(world) ||
           !ConfirmedSeatMember(n,seat,peer) || !ConfirmedSeatMember(n,seat,seat.MapOwner))return false;
        long now=Environment.TickCount64;
        foreach(var (r,until) in seenPlans)
        {
            if(now>=until || r.Scope!=scope || r.Project!=id || r.Epoch!=seat.Epoch ||
               r.Owner!=seat.MapOwner || r.Lease!=n.CombatPlayerLease(seat.MapOwner) ||
               !DynamicDrop.InRange(r.X,r.Y,x,y))continue;
            seenPlans.Remove(r);
            if(me.pickBlueprint(id.AsHaxeString()))MarkSharedResourcesChanged();
            return true;
        }
        return false;
    }

    // #14847 reveals carried blueprints in the opening player's native panel.
    // Commit that same transition on the shared bag while the host stays on its own map.
    private void DeliverSharedPlans(NetNode n,int peer,string scope,bool open)
    {
        long lease=n.CombatPlayerLease(peer);
        if(!open)
            submittedPlans.RemoveWhere(p=>p.Peer==peer);
        if(!open || me?.blueprints is not {length:>0} || submittedPlans.Contains((peer,lease,scope)) ||
           !CanRemoteInvest(n,peer,lease,scope,false))return;
        submittedPlans.Add((peer,lease,scope));
        me.revealBlueprints();
        me.removeRevealedBlueprints();
        MarkSharedResourcesChanged();
        RefreshCollector();
    }
}
