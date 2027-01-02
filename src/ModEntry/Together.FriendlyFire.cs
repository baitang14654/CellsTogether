using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private FireRule fireRule;
    private long fireSeen,fireSerial,fireNotifyAt;
    private readonly FireWindow?[] fireRequests=new FireWindow?[PartyLimits.Slots * PartyLimits.Slots],fireReceipts=new FireWindow?[PartyLimits.Slots];
    private readonly (long Seat,long At,double X,double Y)[] fireTrail=new (long,long,double,double)[18];
    private int fireTrailIndex;
    private long fireTrailNext;
    private bool fireInCombat;

    private void ResetFriendlyFire()
    {
        fireRule=default;
        fireSeen=fireSerial=fireNotifyAt=0;
        ClearFireSession();
        // #1759 retires a projectile's contacts. A menu, heartbeat gap or
        // rule change can end while a previously counted shot is still live.
        ClearPartyShots();
    }

    private void ClearFireSession()
    {
        Array.Clear(fireRequests);
        Array.Clear(fireReceipts);
        ClearFireTrail();
        fireInCombat=false;
    }

    private void ClearFireTrail()
    {
        Array.Clear(fireTrail);
        fireTrailIndex=0;
        fireTrailNext=0;
    }

    private bool FriendlyEnabled(NetNode? n,long now)=>n!=null && n==personalNet && n==_net &&
        n.IsAlive && fireRule.Live(actorEpoch,fireSeen,now);

    private void StartRoomFireRule(NetNode n,long now)
    {
        if(!n.IsHost || n!=personalNet || actorEpoch<=0 || fireRule.Run==actorEpoch)return;
        int pct=n.CombatRules.FirePercent;
        SetFireRule(new(actorEpoch,1,pct>0,now,pct==0?25:pct),now);
        if(n.HasRemote)n.SendTogether(fireRule.Encode());
    }

    private void SetFireRule(FireRule next,long now)
    {
        bool changed=next.Run!=fireRule.Run || next.Revision!=fireRule.Revision;
        bool announce=next.Enabled || fireRule.Enabled;
        fireRule=next;
        fireSeen=now;
        if(!changed)return;
        ClearFireSession();
        pauseUiRebuildRequested=true;
        if(announce)MultiplayerUI.PushSystemMessage(next.Enabled?
            $"本局友伤 · {next.Percent}% 伤害，可倒地":"房主已关闭友伤",5,1);
    }

    private void TickFriendlyFire(NetNode n,long now)
    {
        if(n!=personalNet || actorEpoch<=0)return;
        if(n.IsHost && fireRule.Run!=actorEpoch)StartRoomFireRule(n,now);
        if(n.IsHost && fireRule.Enabled && fireRule.Run==actorEpoch && now-fireSeen>=FireRule.Period)
        {
            fireRule=fireRule with {Issued=now};
            fireSeen=now;
            if(n.HasRemote)n.SendTogether(fireRule.Encode());
        }
        if(!fireRule.Enabled)return;
        if(!FriendlyEnabled(n,now) || LocalFireSeat(n,now) is not {} seat)
        {
            if(fireInCombat)
            {
                ClearFireTrail();
                fireInCombat=false;
                if(_localFakeDead || _reviveOnArrival)
                    foreach(var receipt in fireReceipts)receipt?.ResetFraction();
            }
            return;
        }
        fireInCombat=true;
        if(now<fireTrailNext)return;
        fireTrailNext=now+40;
        if(TryGetHeroLogicalPixelPosition(me!,out double x,out double y))
        {
            fireTrail[fireTrailIndex]=(seat.Epoch,now,x,y);
            fireTrailIndex=(fireTrailIndex+1)%fireTrail.Length;
        }
    }

    private bool LocalFireBlocked(NetNode n) =>
        _localFakeDead || _reviveOnArrival || _recoverControls!=null || _postReviveLockUntilTicks!=0 ||
        _localDeathConversionInProgress || LocalCombatSheltered || IsRemoteKingTransitionActive ||
        me is not {destroyed:false,life:>0,_level.game:{paused:false,curCine:null}} ||
        IsRecoveryBarrierBlocking(n) || !MayMergeNativeWorld(n);

    private CombatSeat? LocalFireSeat(NetNode n,long now) =>
        LocalFireBlocked(n) ? null : ListeningGroup(n,now);

    private bool ActiveFirePeer(NetNode n,CombatSeat group,int id,long now)
    {
        if(!group.Contains(id))return false;
        if(id==n.id)return LocalFireSeat(n,now)?.Epoch==group.Epoch;
        return (!n.IsHost || ConfirmedSeatMember(n,group,id)) &&
            RecentCard(id,now) is {Down:0} card && card.Run==group.World.Run &&
            (card.Activity&(PlayerActivity.Menu|PlayerActivity.Downed))==0 &&
            !IsInMenu(id) && !IsRemotePlayerDowned(id);
    }

    private void ReceiveFriendly(NetNode n,int sender,string[] p)
    {
        if(n!=personalNet || n!=_net || actorEpoch<=0 || !n.IsAlive || !LobbySession._inActualRun)return;
        long now=Environment.TickCount64;
        if(p[0]=="ffrule")
        {
            if(!n.IsHost && FireRule.Read(p,sender,actorEpoch,fireRule) is {} rule)SetFireRule(rule,now);
            return;
        }
#if TOGETHER_QA
        ObserveSplitFire(n,sender,p);
#endif
        if(!FriendlyEnabled(n,now) || PartyHit.Read(p,n.IsHost,sender,n.id,fireRule) is not {} hit)return;
        if(n.IsHost)RouteFriendly(n,hit,now);
        else ApplyFriendly(n,hit,now);
    }

    private void SendFriendly(NetNode n,CombatSeat seat,int target,FireKind kind,int damage,double x,double y)
    {
        long now=Environment.TickCount64;
        if(damage is <=0 or >100000000 || !FriendlyEnabled(n,now) || !seat.Contains(target) ||
           !ActiveFirePeer(n,seat,target,now) || !double.IsFinite(x+y) || x<0 || y<0)return;
        var hit=new PartyHit(actorEpoch,fireRule.Revision,seat.Epoch,fireRule.Issued,
            n.id,target,++fireSerial,kind,damage,(int)Math.Round(x),(int)Math.Round(y));
#if TOGETHER_QA
        QaFireEvent("send",hit);
#endif
        if(n.IsHost)RouteFriendly(n,hit,now);
        else n.SendTogether(hit.Encode(false));
    }

    // P2 and P3 may be on a branch without P1. The room host still validates
    // both current player leases and the same native world, then unicasts.
    private void RouteFriendly(NetNode n,PartyHit hit,long now)
    {
        if(!n.IsHost || !FriendlyEnabled(n,now) || assignments[hit.From==1?hit.To:hit.From] is not {} group ||
           group.World.Run!=personalRoomSeed || !hit.Current(fireRule,group.Epoch,group.Mask,now))return;
        // An authenticated attempt against this seat is final, even when a menu,
        // distance or invulnerability vetoes it. A retry must not wait out the veto.
        if(!(fireRequests[hit.From*PartyLimits.Slots+hit.To]??=new()).Take(hit,now) ||
           !ActiveFirePeer(n,group,hit.From,now) || !ActiveFirePeer(n,group,hit.To,now))return;
        if(hit.To!=1 && (!locations.TryGetValue(hit.To,out var loc) || now-loc.Seen>3200 ||
            loc.Map!=group.World.Map || loc.Branch!=group.World.Branch ||
            !hit.Near(loc.X*24.0,loc.Y*24.0,Math.Min(648,216+(int)Math.Max(0,now-loc.Seen)/2))))return;
#if TOGETHER_QA
        QaFireEvent("route",hit);
#endif
        if(hit.To==1)ApplyFriendly(n,hit,now);
        else n.SendTogetherTo(hit.To,hit.Encode(true));
    }

    private void ApplyFriendly(NetNode n,PartyHit hit,long now)
    {
        if(hit.To!=n.id || hit.From==n.id || !FriendlyEnabled(n,now) || hit.Run!=actorEpoch ||
           hit.Revision!=fireRule.Revision || ListeningGroup(n,now) is not {} group ||
           hit.Seat!=group.Epoch || !group.Contains(hit.From))return;
        // Only compare timestamps from the same clock. A newer heartbeat can
        // overtake a delivery but cannot revive a hit outside the host echo window.
        if(fireRule.Issued-hit.Issued>=FireRule.EchoLimit)return;
        var window=fireReceipts[hit.From]??=new();
        if(!window.Take(hit,now) || LocalFireBlocked(n) || !ActiveFirePeer(n,group,hit.From,now) ||
           me is not {_targetable:true,life:>0} hero || !hero.canBeHitBy(hero) ||
           !TryGetHeroLogicalPixelPosition(hero,out double x,out double y))return;
        bool near=hit.Near(x,y,64);
        if(!near)foreach(var sample in fireTrail)
            if(sample.Seat==hit.Seat && now-sample.At<=600 && hit.Near(sample.X,sample.Y,48)){near=true;break;}
        if(!near)return;
        int before=hero.life,loss=window.Scaled(hit.Damage,fireRule.Percent);
        bool down=loss>=before;
        if(loss>0)
        {
            double priorRally=hero.curRally;
            double rally=FireWindow.Rally(before,priorRally,hero.maxLife,loss);
            hero.setLifeAndRally(Math.Max(1,before-loss),(int)rally);
            // The engine setter takes an integer. Preserve a decaying fraction too.
            hero.curRally=rally;
#if TOGETHER_QA
            QaDamageInvariant(n,hit,group,before,hero.life,loss,down);
            if(ffStart!=0 && splitStrikeSeat!=null)FireLog(new {tag="rally",p=n.id,before,loss,priorRally,after=hero.curRally});
#endif
            if(down)EnterLocalFakeDeath(hero,n);
            hero.updateLifeBar();
        }
#if TOGETHER_QA
        if(loss==0)QaDamageInvariant(n,hit,group,before,hero.life,loss,down);
        QaFireEvent("apply",hit,before,hero.life,loss,_localFakeDead);
#endif
        if(loss>0 && (down || now>=fireNotifyAt))
        {
            fireNotifyAt=now+1300;
            string name=TogetherRules.Clean(ResolveRemotePlayerDisplayName(n,hit.From),14);
            if(name.Length==0)name=$"P{hit.From}";
            MultiplayerUI.PushSystemMessage(down?$"受到 {name} 的友伤，已倒地":$"友伤 · {name}  −{loss}",2,0.5);
        }
    }
}
