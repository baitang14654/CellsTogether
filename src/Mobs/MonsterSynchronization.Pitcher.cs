using dc.en;
using dc.en.gr;
using dc.en.mob;
using dc.tool.skill;
using System.Runtime.CompilerServices;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // The throw is a second skill, prepared directly by #15089 when two
    // specific monsters touch. A bare @oldcc is insufficient: #28486
    // constructs the grenade *before* dereferencing tHardy at PC42.
    private sealed class HeldHardy(NetNode n,CombatSeat seat,Pitcher actor,ThrowableMushroom body,int id,long seq)
    {
        internal readonly int Id=id;
        internal readonly int Uid=body.__uid;
        internal readonly long Begin=seq;
        internal readonly long At=Environment.TickCount64;
        internal readonly ReplicaMeleeAction Charge=new();
        internal readonly ThrowableMushroom Body=body;
        private readonly OldMobSkill slot=actor.throwHardyAtk;
        internal bool OwnsSlot(Pitcher p)=>SameOriginalSkill(p.throwHardyAtk,slot) &&
            MatchesLocalSkill(p,slot,"throwHardy");
        internal bool Launched;
        internal long LocalArrival;
        internal int LocalX,LocalY;
        private readonly int issuer=actor.__uid;
        private readonly long lease=n.MobLease(seat.Owner);
        internal bool Same(Pitcher pitcher,NetNode net)=>issuer==pitcher.__uid && !pitcher.destroyed &&
            n==net && net.IsAlive && net.LocalSeat==seat && lease>0 && n.MobLease(seat.Owner)==lease &&
            !Body.destroyed && Body.__uid==Uid && Body.life>0 &&
            SameNativeMobLevel(Body._level,pitcher._level) && SameNativeMobLevel(pitcher._level,currentLevel) &&
            IsSameNativeEntity(Body,ApiTryGetMobBySyncId(Id));
    }

    private static readonly ConditionalWeakTable<Pitcher,HeldHardy> hardyHands=new();
    private sealed record HardyCast(Pitcher Pitcher,ThrowableMushroom Body,int X,int Y);
    [ThreadStatic] private static HardyCast? flyingHardy;
    [ThreadStatic] private static Pitcher? holdingHardy;

    private static Pitcher HardyOwner(Pitcher p)=>
        ApiTryGetMobBySyncId(ApiTryGetSyncId(p)) is Pitcher actor && IsSameNativeEntity(actor,p)?actor:p;

    private static bool ReplicaPitcher(Pitcher p)=>LobbySession.NetRef is {IsAlive:true,LeadsEnemyActions:false}
        && !HasResidentBranchPresentation(p) && IsSyncMob(p);

    private static void SendHardy(Pitcher p,ThrowableMushroom m,string name,int x,int y)
    {
        if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true,HasRemote:true} n ||
           !MayPublishAttack(n,p) || p.destroyed || m.destroyed || !SameNativeMobLevel(p._level,m._level) ||
           !SameNativeMobLevel(p._level,currentLevel) || p._level?.map is not {} map ||
           x<0 || y<0 || x>=map.wid || y>=map.hei ||
           !TryGetMobSyncId(p,out int id) || id<0 || !TryGetMobSyncId(m,out int mid) || mid<0 || mid==int.MaxValue ||
           !TryGetCurrentLevelIdentityToken(out int token))return;
        int peer=ResolveHostTargetUserId(p.aTarget,n.id);
        PublishHostMobAttack(n,p,name,false,PitcherCue.BodyWord(name,mid,m.fromBoss),id,token,peer,(x+.5)*24,(y+.5)*24,NormalizeDir(p.dir));
#if TOGETHER_QA
        HardyEvidence(name,p,m,x,y,mid);
#endif
    }

    // The network drains deaths before attacks. #15062 sends a normal
    // MOBDIE in the same tick as the Pitcher's @hd:land. Retiring the
    // mushroom first turns #15061 into a no-op. Keep all other deaths
    // in their original order, including ordinary ThrowableMushrooms.
    private sealed record FlyingDeath(NetNode.MobDie Packet,HeldHardy Flight,long Until);
    private sealed record FlyingZero(int Generation,HeldHardy Flight,int Max,long Until);
    private static readonly ConditionalWeakTable<NetNode,List<FlyingZero>> flyingZeros=new();

    // Both spawn ids are dependencies of these five packets. An entire
    // call/hold/fly can arrive before #9404 returns, including when the
    // caster itself is already bound. Reuse the generation-scoped retry
    // queue so no later cue advances the cursor past the delayed one.
    private static bool AwaitHardyPair(Mob actor,NetNode.MobAttack a,bool retry=false)
    {
        if(actor is not Pitcher p || a.AttackSeq<=0 ||
           !PitcherCue.Body(a.SkillId,a.Data,out int id,out _))return false;
        lock(Sync)
        {
            if(IsFinalDeath(a.Generation,id))return false;
            if(!retry && clientPendingBossAttacks.Exists(b=>b.Attack.Generation==a.Generation &&
               b.Attack.Index==a.Index && b.Attack.AttackSeq<a.AttackSeq &&
               PitcherCue.Known(b.Attack.SkillId)))return true;
            return !p.initDone || p.throwHardyAtk==null || p.cd==null || p.spr==null ||
                   ResolveTrackedMobBySyncIdLocked(id) is not ThrowableMushroom
                       {destroyed:false,initDone:true,cd:{},spr:{}} m ||
                   a.SkillId==PitcherCue.Hold && m.lifeBar==null;
        }
    }

    // MOBSTATE with zero health can beat the matching MOBDIE. #15061
    // returns before any native effect for a zero-life body. Delay only
    // the outstanding throw, for the same bounded time as its MOBDIE.
    private static bool HoldFlyingHardyZero(ThrowableMushroom m,int id,int max)
    {
        if(!m.launching || m.laurelCalling is not {} p ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n ||
           !hardyHands.TryGetValue(HardyOwner(p),out var flight) || !flight.Launched ||
           flight.Id!=id || !IsSameNativeEntity(m,flight.Body) || !flight.Same(p,n))return false;
        var pending=flyingZeros.GetOrCreateValue(n);
        if(!pending.Exists(x=>x.Flight==flight))
            pending.Add(new(s_levelIdentityToken,flight,max,Environment.TickCount64+240));
        return true;
    }

    private static void FlushFlyingHardyZeros(NetNode n)
    {
        if(!flyingZeros.TryGetValue(n,out var pending) || pending.Count==0)return;
        long now=Environment.TickCount64;
        for(int i=pending.Count-1;i>=0;i--)
        {
            var row=pending[i];
            var flight=row.Flight;
            var m=flight.Body;
            bool valid=row.Generation==s_levelIdentityToken && m is {destroyed:false,life:>0} &&
                m.__uid==flight.Uid && SameNativeMobLevel(m._level,currentLevel) &&
                IsSameNativeEntity(m,ApiTryGetMobBySyncId(flight.Id)) &&
                clientLastReportedMobLife.TryGetValue(m,out int hp) && hp<=0;
            if(valid && now<row.Until && m.launching && m.laurelCalling is {} p &&
               hardyHands.TryGetValue(HardyOwner(p),out var current) && current==flight && flight.Same(p,n))continue;
            pending.RemoveAt(i);
            if(valid)ApplyAuthoritativeLifeState(m,0,row.Max);
        }
    }
    private static readonly ConditionalWeakTable<NetNode,List<FlyingDeath>> flyingDeaths=new();

    private static void HoldFlyingHardyDeaths(NetNode n,List<NetNode.MobDie> deaths)
    {
        for(int i=deaths.Count-1;i>=0;i--)
        {
            var die=deaths[i];
            if(ApiTryGetMobBySyncId(die.MobIndex) is not ThrowableMushroom
                {launching:true,laurelCalling:{} p} m ||
               !hardyHands.TryGetValue(HardyOwner(p),out var flight) || !flight.Launched ||
               flight.Id!=die.MobIndex || !IsSameNativeEntity(m,flight.Body) || !flight.Same(p,n))continue;
            var pending=flyingDeaths.GetOrCreateValue(n);
            if(!pending.Exists(x=>x.Flight==flight && x.Packet.Generation==die.Generation))
                pending.Add(new(die,flight,Environment.TickCount64+240));
            deaths.RemoveAt(i);
        }
    }

    private static void FlushFlyingHardyDeaths(NetNode n)
    {
        if(!flyingDeaths.TryGetValue(n,out var pending) || pending.Count==0)return;
        List<NetNode.MobDie>? ready=null;
        long now=Environment.TickCount64;
        for(int i=pending.Count-1;i>=0;i--)
        {
            var row=pending[i];
            if(now<row.Until && row.Flight.Body is {destroyed:false,launching:true,laurelCalling:{} p} &&
               hardyHands.TryGetValue(HardyOwner(p),out var flight) && flight==row.Flight &&
               flight.Same(p,n))continue;
            pending.RemoveAt(i);
            (ready??=new()).Add(row.Packet);
        }
        // Always re-enter generation and authoritative death checks, even
        // when the projectile was cancelled or no landing arrived.
        if(ready!=null)ApplyIncomingMobDies(ready);
    }

    // #15059 hides the body before the windup can be refused. Roll back
    // the exact pair only. A reused slot or a new occupant belongs to a
    // different action even when the actor and coordinates still match.
    private static void DetachHardy(Pitcher p,HeldHardy hand)
    {
        hardyHands.Remove(p);
        if(!IsSameNativeEntity(p.tHardy,hand.Body))return;
        if(hand.OwnsSlot(p))p.throwHardyAtk.chargeF=0;
        p.tHardy=null;
    }

    private static void DropHeldHardy(Pitcher p,HeldHardy hand)
    {
        if(!hardyHands.TryGetValue(p,out var current) || current!=hand)return;
        DetachHardy(p,hand);
        if(hand.Body is {destroyed:false,life:>0,inHand:true,launching:false} m &&
           m.__uid==hand.Uid && IsSameNativeEntity(m.laurelCalling,p) &&
           p._level is {destroyed:false} l && SameNativeMobLevel(l,m._level))
            m.finishedLaunchAt(m.cx,m.cy,false,null);
    }

    private static void InstallPitcher()
    {
        Hook_ThrowableMushroom.laurelCalled+=(orig,m,p)=>
        {
            // #28477 looks only at other Pitchers' tHardy. #28486
            // clears it at takeoff, before #22897 delivers the body.
            // Don't let a second #28476 steal the landing by rewriting
            // laurelCalling. Keep its tHardy intact until #28478 cancels
            // the losing grab (#28476 still reads it after this hook).
            if(p!=null && (m.inHand || m.launching) &&
               m.laurelCalling is {destroyed:false} issuer && !IsSameNativeEntity(issuer,p) &&
               SameNativeMobLevel(issuer._level,m._level) && SameNativeMobLevel(p._level,m._level) &&
               LobbySession.NetRef is {IsAlive:true,HasRemote:true} && IsSyncMob(m) && IsSyncMob(p))
            {
#if TOGETHER_QA
                Log.Information("[HardyBusyQA] id={Id} issuer={Old} caller={New} launched={Launched}",
                    ApiTryGetSyncId(m),ApiTryGetSyncId(issuer),ApiTryGetSyncId(p),m.launching);
#endif
                return;
            }
            orig(m,p);
            if(p!=null && IsSameNativeEntity(m,p.tHardy) && IsSameNativeEntity(p,m.laurelCalling))
                SendHardy(p,m,PitcherCue.Call,p.cx,p.cy);
        };
        Hook_OldMobSkill.prepare+=(orig,s,data)=>
        {
            if(s.owner is not Pitcher p || !PitcherCue.Vanilla(s.id?.ToString()??""))return orig(s,data);
            if(ReplicaPitcher(p) && !IsSameNativeEntity(holdingHardy,p))return false;
            bool result=orig(s,data);
            if(result && s.chargeF>0 && SameOriginalSkill(s,p.throwHardyAtk) &&
               p.tHardy is {inHand:true,launching:false} m)SendHardy(p,m,PitcherCue.Hold,p.cx,p.cy);
            return result;
        };
        Hook_Pitcher.postUpdate+=(orig,p)=>
        {
            orig(p);
            if(!p.destroyed && hardyHands.TryGetValue(HardyOwner(p),out var flight) &&
               flight is {Launched:true,LocalArrival:>0} && Environment.TickCount64-flight.LocalArrival>=600)
            {
                // An orphaned local callback must not keep a hidden body
                // alive. Only drop the bound old body, never invent damage.
                hardyHands.Remove(HardyOwner(p));
                if(flight.Body is {destroyed:false,life:>0,launching:true} prev &&
                   prev.__uid==flight.Uid && IsSameNativeEntity(prev.laurelCalling,p) &&
                   SameNativeMobLevel(p._level,prev._level) && SameNativeMobLevel(currentLevel,p._level) &&
                   !p._level.destroyed && !HasResidentBranchPresentation(p))
                    prev.finishedLaunchAt(flight.LocalX,flight.LocalY,false,null);
                return;
            }
            if(p.destroyed || p.tHardy is not {inHand:true,launching:false,destroyed:false} body ||
               !hardyHands.TryGetValue(HardyOwner(p),out var hand) || hand.Launched ||
               !IsSameNativeEntity(hand.Body,body) || LobbySession.NetRef is {} n && hand.Same(p,n) &&
               Environment.TickCount64-hand.At<6500)return;
            // Lost owner, floor change or no matching finish: drop only
            // this held body. Never explode it or use the new occupant.
            DropHeldHardy(HardyOwner(p),hand);
        };
        Hook_OldSkill.interrupt+=(orig,s)=>
        {
            // #28487 assumes a live hand, even on stun or teardown. Only
            // the authority decides whether the mushroom drops or flies.
            if(s.owner is Pitcher p && s.chargeF>0 && SameOriginalSkill(s,p.throwHardyAtk) &&
               (ReplicaPitcher(p) || p.tHardy is not {destroyed:false}))
            {
                s.chargeF=0;
                return;
            }
            orig(s);
        };
        Hook_EnemyGrenadeHardy.throwUsingFakePhysics+=(orig,g,x,y)=>
        {
            var replay=flyingHardy;
            if(g.parent is Pitcher source && g.tHardy is {} body && replay!=null &&
               IsSameNativeEntity(source,replay.Pitcher) && IsSameNativeEntity(body,replay.Body))
            {x=replay.X;y=replay.Y;}
            orig(g,x,y);
            if(g.parent is not Pitcher p || g.tHardy is not {} m || !IsSameNativeEntity(p.tHardy,m) ||
               !double.IsInteger(x) || !double.IsInteger(y))return;
            SendHardy(p,m,PitcherCue.Fly,(int)x,(int)y);
#if TOGETHER_QA
            if(replay!=null)HardyEvidence("flight",p,m,(int)x,(int)y,ApiTryGetSyncId(m));
#endif
        };
#if TOGETHER_QA
        Hook_ThrowableMushroom.startLaunch+=(orig,m)=>
        {
            orig(m);
            if(m.laurelCalling is {} p)HardyEvidence("launched",p,m,m.cx,m.cy,ApiTryGetSyncId(m));
        };
        Hook_ThrowableMushroom.landExplosion+=(orig,m)=>
        {
            int id=ApiTryGetSyncId(m);
            int uid=m.__uid,x=m.cx,y=m.cy;
            orig(m);
            var row=new {action="impact",at=Environment.TickCount64,id,uid,x,y,m.destroyed,m.life,m.fromBoss};
            Log.Information("[HardyQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(row));
        };
#endif
        Hook_ThrowableMushroom.finishedLaunchAt+=(orig,m,cx,cy,success,target)=>
        {
            var p=m.laurelCalling;
            bool held=(m.launching || m.inHand) && !m.destroyed && m.life>0;
            // A local #22897 may be one tick ahead of the host. That
            // callback does not own the impact point or a death grant.
            // ReceiveHardy consumes the flight BEFORE calling #15061.
            if(held && p!=null && m.launching && ReplicaPitcher(p) &&
               hardyHands.TryGetValue(HardyOwner(p),out var live) && live.Launched &&
               IsSameNativeEntity(m,live.Body) && LobbySession.NetRef is {} n && live.Same(p,n))
            {
                if(live.LocalArrival==0)
                {
                    live.LocalX=cx;live.LocalY=cy;
                    live.LocalArrival=Environment.TickCount64;
                }
                return;
            }
            // #15062 kills the body. Publish before its ordinary mob death
            // retires the sync id, even if the Pitcher is no longer targeting.
            if(held && p!=null)SendHardy(p,m,success?PitcherCue.Land:PitcherCue.Stop,cx,cy);
#if TOGETHER_QA
            if(held && p!=null)HardyEvidence(success?"landed":"dropped",p,m,cx,cy,ApiTryGetSyncId(m));
#endif
            orig(m,cx,cy,success,target);
        };
    }

    private static bool TickHardy(Pitcher p,OldMobSkill s,Hook_OldMobSkill.orig_update orig)
    {
        if(!ReplicaPitcher(p) || !PitcherCue.Vanilla(s.id?.ToString()??""))return false;
        if(!SameOriginalSkill(p.throwHardyAtk,s) || !hardyHands.TryGetValue(HardyOwner(p),out var hand) ||
           hand.Launched || LobbySession.NetRef is not {} n || !hand.Same(p,n) ||
           !IsSameNativeEntity(hand.Body,p.tHardy) || p.aTarget is not {destroyed:false} ||
           Environment.TickCount64-hand.At>=6500)
        {
            s.chargeF=0;
            return true;
        }
        UpdateReplicaCharge(s,orig,hand.Charge);
        return true;
    }

    private static void ReceiveHardy(Pitcher actor,string wire,int? word,bool area,int peer,int dir,long seq,double x,double y)
    {
        if(area || seq<=0 || !PitcherCue.Body(wire,word,out int id,out bool bossOrigin) || peer is <0 or >PartyLimits.MaxPlayers || dir is not (-1 or 1) ||
           LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:false,LocalSeat:{} seat} n ||
           !seat.Contains(seat.Owner) || !seat.Contains(n.id) || n.MobLease(seat.Owner)<=0 ||
           peer!=0 && !seat.Contains(peer) || !ReplicaPitcher(actor) || ModEntry.IsRecoveryBarrierBlocking(n) ||
           actor is not {destroyed:false,initDone:true,_level:{destroyed:false,map:{} map} l} ||
           !SameNativeMobLevel(l,currentLevel) || !PitcherCue.Cell(x,y,map.wid,map.hei,out int cx,out int cy))return;
        var p=HardyOwner(actor);
#if TOGETHER_QA
        Log.Information("[HardyWireQA] {Wire} seq={Seq} actor={Owner} id={Id} frame={Time}",
            wire,seq,ApiTryGetSyncId(p),id,Environment.TickCount64);
#endif
        if(ApiTryGetMobBySyncId(id) is not ThrowableMushroom {destroyed:false,initDone:true,life:>0} m ||
           !SameNativeMobLevel(l,m._level))return;
        hardyHands.TryGetValue(p,out var hand);
        if(wire is PitcherCue.Land or PitcherCue.Stop)
        {
            if(hand==null || hand.Id!=id || seq<=hand.Begin || !hand.Same(p,n) ||
               !IsSameNativeEntity(m,hand.Body) || wire==PitcherCue.Land && !hand.Launched)return;
            DetachHardy(p,hand);
            // The in-flight body is intentionally hidden. Eligibility is
            // the same initialized, live pair that ran prepareForLaunch.
            if((m.launching || m.inHand) && m.cd!=null && m.spr is {destroyed:false} && l.fx!=null &&
               IsSameNativeEntity(m.laurelCalling,p))
            {
                void Finish()=>WithClientNetworkAttackReplayContext(m,()=>
                    m.finishedLaunchAt(cx,cy,wire==PitcherCue.Land,
                        p.aTarget is {destroyed:false} aim && SameNativeMobLevel(l,aim._level)?aim:null));
                if(wire==PitcherCue.Land)
                {
                    // Preserve the original branch. Only #15062's owner
                    // decides whether this mushroom dies or keeps fighting.
                    m.fromBoss=bossOrigin;
                    if(bossOrigin)RunWithAuthoritativeClientMobDie(m,()=>RunWithSuppressedMobDieSend(Finish));
                    else Finish();
                }
                else Finish();
            }
            return;
        }
        if(p.life<=0 || IsMobCulledLocally(p) || IsMobCulledLocally(m) || m.launching ||
           p.cd==null || p.spr==null || m.cd==null || m.spr==null || l.fx==null ||
           m.laurelCalling is {destroyed:false,life:>0} other && !IsSameNativeEntity(p,other))return;
        if(wire==PitcherCue.Call)
        {
            if(m.inHand || m.hidingSkill==null || m.chargingSkill==null || m.gotoLaurelSkill==null ||
               IsSameNativeEntity(p,m.laurelCalling))return;
            p.tHardy=m;
            WithClientNetworkAttackReplayContext(m,()=>m.laurelCalled(p));
            l.fx.wakeUp(p,HaxeProxy.Runtime.Ref<int>.Null);
        }
        else
        {
            if(p.throwHardyAtk is not {} s || !MatchesLocalSkill(p,s,"throwHardy") ||
               !TryResolveClientExecuteTargetEntity(p,peer,out var victim))return;
            if(wire==PitcherCue.Hold)
            {
                if(m.inHand || m.lifeBar==null || hand is {Launched:false} && hand.Same(p,n) &&
                   hand.Body.inHand || Math.Abs(p.cx-m.cx)>10 || Math.Abs(p.cy-m.cy)>6)return;
                hand=new HeldHardy(n,seat,p,m,id,seq);
                hardyHands.AddOrUpdate(p,hand);
                p.tHardy=m;
                p.aTarget=victim;
                p.dir=dir;
                m.laurelCalling=p;
                WithClientNetworkAttackReplayContext(p,()=>
                {
                    bool accepted=false;
                    var prior=holdingHardy;
                    try
                    {
                        m.prepareForLaunch();
                        holdingHardy=p;
                        accepted=hand.OwnsSlot(p) && BeginServantCharge(s,null,false) &&
                            hand.OwnsSlot(p) && hand.Same(p,n) && IsSameNativeEntity(p.tHardy,m) &&
                            IsSameNativeEntity(m.laurelCalling,p) && m.inHand;
                    }
                    finally
                    {
                        holdingHardy=prior;
                        if(!accepted)DropHeldHardy(p,hand);
                    }
                });
            }
            else if(wire==PitcherCue.Fly)
            {
                if(hand==null || hand.Launched || !hand.Same(p,n) || !m.inHand || s.dynOnChargeComplete==null ||
                   !PitcherCue.MayStart(hand.Begin,hand.Id,id,seq,Environment.TickCount64-hand.At) ||
                   !IsSameNativeEntity(m,hand.Body) || Math.Abs(cx-p.cx)>60 || Math.Abs(cy-p.cy)>40)return;
                if(!hand.OwnsSlot(p) || !IsSameNativeEntity(p.tHardy,m) || !IsSameNativeEntity(m.laurelCalling,p))return;
                hand.Launched=true;
                p.aTarget=victim;
                p.dir=dir;
                WithClientNetworkAttackReplayContext(p,()=>
                {
                    var prior=flyingHardy;
                    flyingHardy=new(p,m,cx,cy);
                    try
                    {
                        s.chargeF=0;
                        // #28486 launches and clears the hand before execute.
                        // Never repeat the launch, or retarget its follow-up.
                        InvokeOldSkillChargeComplete(s);
                        if(!hand.Same(p,n) || !hand.OwnsSlot(p) || !IsSameNativeEntity(p.aTarget,victim) ||
                           victim.destroyed || !SameNativeMobLevel(l,victim._level))
                        {
                            if(!m.launching)DropHeldHardy(p,hand);
                            return;
                        }
                        ReplayHostCommittedFinish(s,()=>s.execute(null));
                    }
                    finally{flyingHardy=prior;}
                });
            }
        }
#if TOGETHER_QA
        HardyEvidence(wire,p,m,cx,cy,id);
#endif
    }

#if TOGETHER_QA
    private static void HardyEvidence(string action,Pitcher p,ThrowableMushroom m,int x,int y,int id)
    {
        var row=new {action,at=Environment.TickCount64,actor=ApiTryGetSyncId(p),id,uid=m.__uid,
            m.inHand,m.launching,m.destroyed,m.fromBoss,x,y,px=p.cx,py=p.cy,attached=IsSameNativeEntity(p.tHardy,m)};
        Log.Information("[HardyQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(row));
    }
#endif
}
