using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.en.mob.boss._TimeKeeper;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
#if TOGETHER_QA
using Serilog;
using System.Text.Json;
#endif

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int KeeperDamageField=1761607680,KeeperStopLevel=1763704832;

    private sealed class KeeperRing(TimeKeeper b,NetNode net,OldSkill skill,long opened,int phase,bool rise)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat? Seat=net.LocalSeat;
        internal readonly bool Authority=net.DrivesCombat;
        internal readonly dc.pr.Level Floor=b._level;
        internal readonly TimeKeeper Boss=b;
        internal readonly OldSkill Skill=skill;
        private readonly RadiusSword? blade=!rise && b.radiusSwords is {length:12} blades?
            blades.getDyn(0) as RadiusSword:null;
        internal readonly long Open=opened,At=Environment.TickCount64;
        internal readonly double Frame=GetCurrentFrame(b);
        internal readonly bool Rise=rise,Rush=b.bossRushModifiers?.enabled==true;
        internal int Phase=phase;
        internal bool Closed,Started;
        internal long Enabled;
        internal dc.tool._Cooldown.CdInst? Held;

        internal bool Bound(TimeKeeper owner) =>
            Net==LobbySession.NetRef && Net.LocalSeat==Seat && Authority==Net.DrivesCombat &&
            EarlyBossLive(owner,Net) && IsSameNativeEntity(owner,Boss) &&
            SameNativeMobLevel(owner._level,Floor) && Rush==(owner.bossRushModifiers?.enabled==true);

        private bool SameRing(TimeKeeper owner)
        {
            var current=Rise?owner.levelUpRadiusAttk:owner.smokeBombAttk;
            if(current==null || !IsSameNativeEntity(current.owner,owner))return false;
            if(ModEntry.SameNativeProxy(Skill,current))return true;
            // #4448 calls #7441 before #7464. When smoke is still up,
            // phase three replaces its OldSkill and Area but not the
            // twelve original blades. #7460 -> #7444 still releases them.
            return KeeperRingCue.SmokeHandoff(Rise,Phase,owner.bossLevel) &&
                   blade!=null && owner.radiusSwords is {length:12} blades &&
                   ModEntry.SameNativeProxy(blade,blades.getDyn(0) as RadiusSword) &&
                   owner.levelUpRadiusArea is {widPx:>0} && owner.circleShurikenAreVisible();
        }

        internal bool Live(TimeKeeper owner) =>
            !Closed && Bound(owner) && SameRing(owner) &&
            KeeperRingCue.InTime(Rise,GetCurrentFrame(owner)-Frame,Environment.TickCount64-At);
    }

    // The same native boss can enter a cinematic through another managed
    // wrapper. Key the table by the registry's retained level and verify
    // the native actor (including UID) at every use.
    private static readonly ConditionalWeakTable<dc.pr.Level,Dictionary<int,KeeperRing>> keeperRings=new();
    private static KeeperRing? KeeperRingOf(TimeKeeper b) =>
        b is {destroyed:false,_level:{destroyed:false}} && currentLevel is {} level &&
        keeperRings.TryGetValue(level,out var room) && room.TryGetValue(b.__uid,out var ring) &&
        IsSameNativeEntity(ring.Boss,b) ? ring : null;

    // #30049 shows each of the twelve native blades. A follower can
    // arrive at #30052 after #30056 interrupted the local prepare. #7444
    // otherwise exits immediately at #7443 despite a live damage field.
    private static void ShowKeeperRing(TimeKeeper b)
    {
        if(b.radiusSwords is not {length:12} blades || b.levelUpRadiusArea is not {widPx:>0} area)return;
        for(int i=0;i<blades.length;i++)
            if(blades.getDyn(i) is RadiusSword {isHidden:true} blade)blade.show(area.widPx*.5);
    }

    private static int KeeperReleasePhase(TimeKeeper b) =>
        KeeperRingOf(b) is {} r && r.Bound(b) ? Math.Max(b.bossLevel,r.Phase) : b.bossLevel;

    // An effect receipt alone cannot permanently advance the stage.
    // Only the explicit phase cue invokes #4448 on the replica.
    private static void AtKeeperPhase(TimeKeeper b,int phase,Action play)
    {
        int actual=b.bossLevel;
        try{b.bossLevel=phase;play();}
        finally{if(!b.destroyed)b.bossLevel=actual;}
    }

    private static int OpenKeeperRing(TimeKeeper b,NetNode n,int phase,bool rise,long seq)
    {
        int key=KeeperRingCue.Key(rise,b.bossRushModifiers?.enabled==true,phase,seq);
        if(key<=0 || !EarlyBossLive(b,n) || b.radiusSwords is not {length:>0} ||
           (rise?b.levelUpRadiusAttk:b.smokeBombAttk) is not {} skill ||
           !IsSameNativeEntity(skill.owner,b) || !HasMobCooldownKey(b,rise?KeeperDamageField:SmokeClock))return 0;
        if(currentLevel is not {} level || KeeperRingOf(b) is {} prior && prior.Bound(b) && seq<=prior.Open)return 0;
        var ring=new KeeperRing(b,n,skill,seq,phase,rise);
        keeperRings.GetOrCreateValue(level)[b.__uid]=ring;
        if(!ring.Authority && rise)ShowKeeperRing(b);
        // #7468 PC5..9 returns during the host's level-three cinematic.
        // The other player has no such cinematic. Park only this exact
        // native cooldown until the first eligible host fixed update.
        if(!ring.Authority && ring.Rise && phase==3 &&
           b.cd.fastCheck.get(KeeperDamageField) is dc.tool._Cooldown.CdInst {k:KeeperDamageField} field)
        {
            ring.Held=field;
            RemoveMobCooldownKey(b,KeeperDamageField);
        }
#if TOGETHER_QA
        QaRingEdge("open",ring,phase,key);
#endif
        return key;
    }

    private static int PublishKeeperRing(TimeKeeper b,NetNode n,string wire,int original,long seq)
    {
        bool rise=wire==KeeperRingCue.Rise;
        if(rise && original!=0 || !rise && original<=0)return original;
        int key=OpenKeeperRing(b,n,b.bossLevel,rise,seq);
        return rise && key>0 ? key : original;
    }

    private static void ReplayKeeperRise(TimeKeeper b,int? data,long seq,double x,double y,
        bool area,int peer,int dir,Action run)
    {
        if(area || peer is <1 or >PartyLimits.MaxPlayers || dir is not (-1 or 1) ||
           LobbySession.NetRef is not {DrivesCombat:false} net || !EarlyBossLive(b,net) ||
           IsMobCulledLocally(b) || !ImpactPosition(b,x,y) ||
           !KeeperRingCue.Read(data,true,b.bossRushModifiers?.enabled==true,seq,
               KeeperReleasePhase(b),out int phase))return;
        if(KeeperRingOf(b) is {} old && old.Bound(b) && seq<=old.Open)return;
        PlaceReplicaFeet(b,x,y);
        AtKeeperPhase(b,phase,run);
        OpenKeeperRing(b,net,phase,true,seq);
    }

    private static void EndKeeperRing(TimeKeeper b,KeeperRing ring)
    {
        ring.Closed=true;
        int key=KeeperRingCue.Key(ring.Rise,ring.Rush,b.bossLevel,ring.Open);
#if TOGETHER_QA
        QaRingEdge("release",ring,b.bossLevel,key);
#endif
        PublishEarlyBody(b,KeeperRingCue.Release,key,GetWorldX(b),GetWorldY(b));
    }

    private static void ReceiveKeeperRing(TimeKeeper b,string wire,int? data,long seq,double x,double y,bool area,int peer)
    {
        if(area || LobbySession.NetRef is not {DrivesCombat:false} n || peer!=(n.LocalSeat?.Owner??1) ||
           IsMobCulledLocally(b) || KeeperRingOf(b) is not {} ring || !ring.Live(b) ||
           !KeeperRingCue.CanRelease(data,ring.Rise,ring.Rush,ring.Phase,ring.Open,seq,
               GetCurrentFrame(b)-ring.Frame,Environment.TickCount64-ring.At,out int phase) ||
           !ImpactPosition(b,x,y) || seq<=ring.Enabled)return;
        if(wire==KeeperRingCue.Live)
        {
            if(!ring.Rise || phase!=3 || ring.Started ||
               ring.Held is not {k:KeeperDamageField,frames:>0} field || HasMobCooldownKey(b,KeeperDamageField))return;
            ring.Started=true;
            ring.Enabled=seq;
            ring.Held=null;
            b.cd.fastCheck.set(KeeperDamageField,field);
            b.cd.cdList.push(field);
#if TOGETHER_QA
            QaRingEdge("live",ring,phase,data.GetValueOrDefault(),seq);
#endif
            return;
        }
        ring.Closed=true;
        ring.Held=null;
        ring.Phase=phase;
        // #7455 shoots, clears the 99999s field, restores AI, zoom, skills
        // and stun resistance. #7444 by itself is only the smoke release.
        RemoveMobCooldownKey(b,ring.Rise?KeeperStopLevel:SmokeClock);
        PlaceReplicaFeet(b,x,y);
        WithClientNetworkAttackReplayContext(b,()=>AtKeeperPhase(b,phase,()=>
        {
            ShowKeeperRing(b);
            if(ring.Rise)b.endLevelUp();
            else b.shootCircleShuriken();
        }));
#if TOGETHER_QA
        QaRingEdge("release",ring,phase,data.GetValueOrDefault(),seq);
#endif
    }

    private static void AbandonKeeperRing(TimeKeeper b,KeeperRing ring)
    {
        ring.Closed=true;
        ring.Held=null;
        if(b.destroyed || b._level is not {destroyed:false} ||
           !SameNativeMobLevel(b._level,ring.Floor) || !IsSameNativeEntity(ring.Boss,b))return;
        RemoveMobCooldownKey(b,ring.Rise?KeeperStopLevel:SmokeClock);
        if(b.radiusSwords is {length:>0 and <=64} swords)
            for(int i=0;i<swords.length;i++)
                if(swords.getDyn(i) is RadiusSword {isHidden:false} blade)blade.hide();
        if(ring.Rise)
        {
            RemoveMobCooldownKey(b,KeeperDamageField);
            // Never produce an unconfirmed projectile on timeout or disconnect.
            if(!b.isBeaten && b.life>0 && SameNativeMobLevel(currentLevel,b._level) &&
               b.radiusSwords is {length:>0} && !b.circleShurikenAreVisible() &&
               ModEntry.SameNativeProxy(ring.Skill,b.levelUpRadiusAttk))
                AtKeeperPhase(b,ring.Phase,b.endLevelUp);
        }
#if TOGETHER_QA
        QaRingEdge("expired",ring,ring.Phase,0);
#endif
    }

    private static void InstallKeeperRings()
    {
        Hook_TimeKeeper.endLevelUp+=(orig,b)=>
        {
            var r=KeeperRingOf(b);
            bool record=r is {Rise:true,Net.DrivesCombat:true} && r.Live(b);
            orig(b);
            if(record)EndKeeperRing(b,r!);
        };
        Hook_TimeKeeper.shootCircleShuriken+=(orig,b)=>
        {
            var r=KeeperRingOf(b);
            bool visible=b.radiusSwords is {length:>0} && b.circleShurikenAreVisible();
            bool record=visible && r is {Rise:false,Net.DrivesCombat:true} && r.Live(b);
            orig(b);
            if(record && !b.circleShurikenAreVisible())EndKeeperRing(b,r!);
#if TOGETHER_QA
            else if(visible && r is not {Rise:true} && EarlyBossLive(b,LobbySession.NetRef) &&
                    LobbySession.NetRef is {DrivesCombat:true})
                Log.Information("[KeeperGapQA] open={Open} closed={Closed} seat={Seat} valid={Live} age={Age} recorded={Record} phase={Before}->{Phase} same={Same}",
                r?.Open,r?.Closed,r?.Net.LocalSeat==r?.Seat,r?.Live(b),Environment.TickCount64-r?.At,
                record,r?.Phase,b.bossLevel,ModEntry.SameNativeProxy(r?.Skill,b.smokeBombAttk));
#endif
        };
        Hook_TimeKeeper.onCooldownEnd+=(orig,b,key,index)=>
        {
            if(KeeperRingOf(b) is {Closed:false,Net.DrivesCombat:false} r &&
               key?.ToString()==(r.Rise?"stopLU":"circleShuriken") && r.Live(b))
            {
                // #30052 schedules stopLU locally only at level two. Never
                // extend local damage while waiting for the host's release.
                if(r.Rise)RemoveMobCooldownKey(b,KeeperDamageField);
                return;
            }
            orig(b,key,index);
        };
        Hook_TimeKeeper.fixedUpdate+=(orig,b)=>
        {
            if(KeeperRingOf(b) is {Closed:false} r)
            {
                if(!r.Authority && !r.Live(b))AbandonKeeperRing(b,r);
                else if(r is {Authority:true,Rise:true,Phase:3,Started:false} && r.Live(b) &&
                        !b._level.game.hasCinematic() && HasMobCooldownKey(b,KeeperDamageField))
                {
                    r.Started=true;
                    int key=KeeperRingCue.Key(true,r.Rush,3,r.Open);
#if TOGETHER_QA
                    QaRingEdge("live",r,3,key);
#endif
                    PublishEarlyBody(b,KeeperRingCue.Live,key,GetWorldX(b),GetWorldY(b));
                }
            }
            TickKeeperWithoutLocalRain(b,orig);
        };
    }

#if TOGETHER_QA
    private static void QaRingEdge(string kind,KeeperRing ring,int phase,int key,long seq=0)
    {
        var b=ring.Boss;
        var row=new {kind,host=ring.Net.DrivesCombat,id=ApiTryGetSyncId(b),map=b._level.map.id.ToString(),
            opened=ring.Open,phase,key,seq,rise=ring.Rise,rush=ring.Rush,at=Environment.TickCount64,
            active=HasMobCooldownKey(b,KeeperDamageField),visible=b.circleShurikenAreVisible(),held=ring.Held!=null,
            x=GetWorldX(b),y=GetWorldY(b)};
        Log.Information("[KeeperRingQA] {Record:l}",JsonSerializer.Serialize(row));
    }
#endif
}
