using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A lease belongs to an actual OldSkill instance. A rebuilt skill
    // table, a phase hand-off or a new combat floor invalidates it.
    private sealed class EyeVolley(NetNode seat,Beholder b,OldSkill skill,long seq,int phase,int spokes,int rounds,bool mega)
    {
        internal readonly NetNode Net=seat;
        internal readonly dc.pr.Level Floor=b._level;
        internal readonly OldSkill Skill=skill;
        internal readonly long Opened=seq;
        internal readonly int Phase=phase,Spokes=spokes;
        internal readonly bool Mega=mega;
        internal int Expected=mega ? EyeVolleyCue.MegaRounds : rounds;
        internal long Last=seq;
        internal double Expiry=GetCurrentFrame(b)+180;
    }
    private static readonly ConditionalWeakTable<Beholder,EyeVolley> eyeVolleys=new();
    private static Beholder EyeActor(Beholder b) =>
        b._level?.boss is Beholder canonical && IsSameNativeEntity(b,canonical) ? canonical : b;

    private static bool LiveEyeVolley(Beholder b,EyeVolley cast)
    {
        if(cast.Net!=LobbySession.NetRef || cast.Expected<=0 || !SameNativeMobLevel(cast.Floor,b._level) ||
           b.isDying || b.bHidden || !b.isAttacking || b.destroyed || b.life<=0 ||
           !ModEntry.SameNativeProxy(b.lastSkillUsed,cast.Skill) ||
           !ModEntry.SameNativeProxy(cast.Mega ? b.megaShootSpikesAtk : b.shootSpikesAtk,cast.Skill) ||
           GetCurrentFrame(b)>cast.Expiry)return false;
        return cast.Net.DrivesCombat ? b.bossLevel==cast.Phase :
            !BossStateSync.TryGetLastSyncedBossPhase(b,out int stage) || stage<=cast.Phase;
    }

    // State and attacks are drained from different queues. A newer phase
    // must not interrupt a matching, already-buffered #7531 before its
    // native final shot and camera restoration. A snapshot is held only in
    // the current frame and released before the next unrelated command.
    private sealed class VolleySnapshot(PendingHostStateApply state,EyeVolley cast,int generation)
    {
        private bool pending=true;

        internal static VolleySnapshot? Hold(PendingHostStateApply state)
        {
            if(state.Mob is not Beholder b || state.Life<=0 || string.IsNullOrEmpty(state.StatePayload) ||
               !eyeVolleys.TryGetValue(EyeActor(b),out var live) || !IsClient(live.Net) ||
               !LiveEyeVolley(b,live) || !TryGetCurrentLevelIdentityToken(out int gen) ||
               !TryDecodeStatePayloadFromWire(state.StatePayload,out string payload) ||
               BossStateSync.IncomingPhase(payload) is not int next || next<=live.Phase)return null;
#if TOGETHER_QA
            QaNativeArena("burstSnapshot",b,true,new {next,live.Last,live.Expected},seq:live.Opened);
#endif
            return new(state,live,gen);
        }

        internal void Before(IReadOnlyList<NetNode.MobAttack> attacks,int index)
        {
            var attack=attacks[index];
            if(!pending || attack.Index!=state.SyncId || attack.Generation!=generation ||
               attack.AttackSeq>0 && attack.AttackSeq<=cast.Last)return;
            if(!attack.RequiresTargetInArea && attack.TargetUserId==(cast.Net.LocalSeat?.Owner??1) &&
               EyeVolleyCue.Continues(cast.Mega,cast.Opened,cast.Last,cast.Expected,
                   attack.SkillId,attack.Data,attack.AttackSeq))return;
            if(cast.Expected==0 && state.Mob is Beholder {destroyed:false,life:>0} b &&
               !attack.RequiresTargetInArea && attack.TargetUserId is >=1 and <=PartyLimits.MaxPlayers)
            {
                bool Wave(NetNode.MobAttack a)=>EyeVolleyCue.BufferedWave(
                    ImpactRush(b),cast.Phase,cast.Expected,cast.Last,a.SkillId,a.Data,a.AttackSeq);
                if(Wave(attack))return;
                if(attack.SkillId=="@oldexec:tentacles" && attack.AttackSeq==cast.Last+1)
                    for(int j=index+1;j<attacks.Count;j++)
                    {
                        var next=attacks[j];
                        if(next.Index!=attack.Index || next.Generation!=generation)continue;
                        if(next.AttackSeq==attack.AttackSeq+1 && !next.RequiresTargetInArea &&
                           next.TargetUserId is >=1 and <=PartyLimits.MaxPlayers && Wave(next))return;
                        break;
                    }
            }
            Apply();
        }

        internal void Apply()
        {
            if(!pending)return;
            pending=false;
            if(cast.Net!=LobbySession.NetRef || !IsClient(cast.Net) || IsSyncQuiescedForTransition() ||
               state.Mob.destroyed || state.Mob.life<=0 || !SameNativeMobLevel(cast.Floor,state.Mob._level) ||
               !SameNativeMobLevel(cast.Floor,currentLevel) || !TryGetCurrentLevelIdentityToken(out int gen) ||
               gen!=generation || !TryGetMobSyncId(state.Mob,out int id) || id!=state.SyncId)return;
            ApplyAuthoritativeAffectState(id,state.Mob,state.StatePayload);
#if TOGETHER_QA
            BossStateSync.TryGetLastSyncedBossPhase(state.Mob,out int observed);
            QaNativeArena("burstApply",state.Mob,true,new {observed,cast.Last,cast.Expected},seq:cast.Opened);
#endif
        }
    }

    private static void StopEyeVolley(Beholder b,bool interrupted)
    {
        var actor=EyeActor(b);
        if(!eyeVolleys.TryGetValue(actor,out var cast))return;
        eyeVolleys.Remove(actor);
        if(interrupted && cast.Expected>0 && cast.Net==LobbySession.NetRef && cast.Net.DrivesCombat &&
           cast.Opened is >0 and <=int.MaxValue && EarlyArenaLive(b,cast.Net) &&
           SameNativeMobLevel(b._level,cast.Floor) && TryGetMobSyncId(b,out int id) &&
           TryGetCurrentLevelIdentityToken(out int token))
        {
            PublishHostMobAttack(cast.Net,b,EyeVolleyCue.Close,false,(int)cast.Opened,id,token,
                cast.Net.id,GetWorldX(b),GetWorldY(b),NormalizeDir(b.dir));
#if TOGETHER_QA
            QaEyeVolleyClosed(b,cast.Opened,cast.Expected);
#endif
        }
        if(!interrupted || cast.Net!=LobbySession.NetRef || cast.Net.DrivesCombat || b.destroyed ||
           !SameNativeMobLevel(cast.Floor,currentLevel) || !SameNativeMobLevel(b._level,cast.Floor))return;
        if(ModEntry.SameNativeProxy(b.lastSkillUsed,cast.Skill))
        {
            b.curNumShootSpikes=0;
            b.isAttacking=false;
        }
        // A lost final #7531 must not strand the player's camera at the
        // centre. Never steal it from an intro, another actor or a new map.
        if(cast.Mega && !b.bHidden && !b.isDying && b._level.game?.curCine is not {destroyed:false} &&
           b._level.viewport is {tracked:null} camera && ModEntry.me is {destroyed:false} hero &&
           SameNativeMobLevel(cast.Floor,hero._level) && b.defaultZoom>0)
        {
            camera.track(hero,null);
            camera.zoom=b.defaultZoom;
            camera.updateSizes();
        }
#if TOGETHER_QA
        QaEyeVolleyClosed(b,cast.Opened,cast.Expected);
#endif
    }

    private static int OpenHostEyeVolley(Beholder b,string wire,long seq,NetNode net)
    {
        bool mega=wire==EyeVolleyCue.Mega;
        OldSkill? selected=mega ? b.megaShootSpikesAtk : b.shootSpikesAtk;
        if(seq<=0 || selected==null || !ModEntry.SameNativeProxy(b.lastSkillUsed,selected) ||
           selected.owner is not Beholder owner || !IsSameNativeEntity(b,owner))return 0;
        int key=EyeVolleyCue.Start(wire,b.bossLevel,b.numSpikesThrowed,b.numShootSpikes);
        if(key==0)return 0;
        StopEyeVolley(b,false);
        if(mega && b.curNumShootSpikes==EyeVolleyCue.MegaRounds)
            eyeVolleys.Add(EyeActor(b),new(net,b,selected,seq,b.bossLevel,b.numSpikesThrowed,b.numShootSpikes,true));
        else if(!mega && b.curNumShootSpikes>0 && b.curNumShootSpikes==b.numShootSpikes-1)
            eyeVolleys.Add(EyeActor(b),new(net,b,selected,seq,b.bossLevel,b.numSpikesThrowed,b.curNumShootSpikes,false));
        return key;
    }

    private static bool EyeOrigin(Beholder b,double x,double y)
    {
        if(b._level?.map is not {} map || b.bossRoom is not {} room || !double.IsFinite(x) ||
           !double.IsFinite(y) || x<24 || y<24 || x>=map.wid*24.0 || y>=map.hei*24.0 ||
           map.getRoomAt((int)(x/24),(int)(y/24))?.id!=room.id)return false;
        return true;
    }

    private static bool PlaceEyeVolley(Beholder b,ClientMobAttackIntent i,long seq,double x,double y)
    {
        if(!IsClient(LobbySession.NetRef) || seq<=0 || i.RequiresTargetInArea ||
           i.TargetUserId is <1 or >PartyLimits.MaxPlayers || b.bHidden || b.isDying || IsMobCulledLocally(b) ||
           !EyeVolleyCue.ReadStart(i.SkillId,i.Data,out int phase,out _,out _) ||
           BossStateSync.TryGetLastSyncedBossPhase(b,out int synced) && synced>phase ||
           !EyeOrigin(b,x,y))return false;
        PlaceReplicaFeet(b,x,y);
        return true;
    }

    private static void ReplayEyeVolley(Beholder b,OldSkill skill,ClientMobAttackIntent intent,long seq)
    {
        bool mega=intent.SkillId==EyeVolleyCue.Mega;
        if(seq<=0 || LobbySession.NetRef is not {DrivesCombat:false} net ||
           !EyeVolleyCue.ReadStart(intent.SkillId,intent.Data,out int phase,out int count,out int rounds) ||
           !ModEntry.SameNativeProxy(skill,mega ? b.megaShootSpikesAtk : b.shootSpikesAtk))return;
        StopEyeVolley(b,true);
        RememberArenaReplica(EyeActor(b));
        b.numSpikesThrowed=count;
        b.numShootSpikes=rounds;
        // @29071 copied this on prepare, possibly before the new phase
        // snapshot was received. @29076 sets its own 20 on execute.
        if(!mega)
        {
            if(!ModEntry.SameNativeProxy(b.lastSkillUsed,skill) || !b.isAttacking)
            {
                skill.resetCoolDown();
                if(!skill.prepare(null))return;
            }
            b.curNumShootSpikes=rounds;
        }
        var cast=new EyeVolley(net,b,skill,seq,phase,count,rounds,mega);
        eyeVolleys.Add(EyeActor(b),cast);
        try{ReplayHostCommittedFinish(skill,()=>skill.execute(null));}
        finally
        {
            if(cast.Expected<=0)StopEyeVolley(b,false);
            else if(!LiveEyeVolley(b,cast))StopEyeVolley(b,true);
        }
    }

    private sealed class EyeStep(Beholder owner,int cx,int cy,bool mega)
    {
        internal readonly Beholder Owner=owner;
        internal readonly int Cx=cx,Cy=cy;
        internal readonly bool Mega=mega;
        internal bool Fired,Bound;
    }
    [ThreadStatic] private static EyeStep? playingEyeStep;

    private static bool ValidEyeSquare(Beholder b,int cx,int cy)
    {
        // #7531 PCs 291..315 enumerates these very same upper squares.
        if(cy>b.initialY/24.0-5 || b.availableSquares is not {length:>0 and <=4096} cells)return false;
        for(int i=0;i<cells.length;i++)
            if(cells.getDyn(i) is dc.tool.CPoint p && p.cx==cx && p.cy==cy)return true;
        return false;
    }

    private static void ReceiveEyeStep(Beholder b,string wire,int? key,bool area,int sender,long seq,double x,double y)
    {
        var n=LobbySession.NetRef;
        if(!IsClient(n) || area || sender!=(n?.LocalSeat?.Owner??1) || !EarlyArenaLive(b,n) ||
           IsMobCulledLocally(b) || !eyeVolleys.TryGetValue(EyeActor(b),out var cast) ||
           cast.Net!=n || !SameNativeMobLevel(cast.Floor,b._level))return;
        if(wire==EyeVolleyCue.Close)
        {
            if(EyeVolleyCue.CanClose(key,cast.Opened,cast.Last,seq))StopEyeVolley(b,true);
            return;
        }
#if TOGETHER_QA
        QaEyeTail(b,cast,seq);
#endif
        if(!LiveEyeVolley(b,cast) || !EyeOrigin(b,x,y))return;
        int left,cx=0,cy=0;
        if(cast.Mega)
        {
            if(wire!=EyeVolleyCue.Step ||
               !EyeVolleyCue.ReadPath(key,cast.Opened,cast.Last,seq,cast.Expected,out left,out cx,out cy) ||
               left>1 && !ValidEyeSquare(b,cx,cy))return;
        }
        else if(wire!=EyeVolleyCue.RingStep ||
                !EyeVolleyCue.ReadRing(key,cast.Opened,cast.Last,seq,cast.Expected,out left))return;
        var prior=playingEyeStep;
        var action=new EyeStep(b,cx,cy,cast.Mega);
        playingEyeStep=action;
        cast.Last=seq;
        cast.Expected=left-1;
        cast.Expiry=GetCurrentFrame(b)+180;
        try
        {
            PlaceReplicaFeet(b,x,y);
            b.numSpikesThrowed=cast.Spokes;
            b.curNumShootSpikes=left;
            WithClientNetworkAttackReplayContext(b,()=>
            {
                if(cast.Mega)b.shootSpikesMega();
                else b.shootSpikes();
            });
        }
        finally
        {
            playingEyeStep=prior;
            if(!action.Fired || cast.Mega && left>1 && !action.Bound)StopEyeVolley(b,true);
            else if(left==1)StopEyeVolley(b,false);
        }
    }

    private static void PublishEyeStep(Beholder b,EyeVolley cast,int before,double x,double y)
    {
        if(before!=cast.Expected || b.curNumShootSpikes!=before-1 || !EyeOrigin(b,x,y) ||
           !TryGetMobSyncId(b,out int id) || !TryGetCurrentLevelIdentityToken(out int token))return;
        int cx=0,cy=0;
        if(cast.Mega && before>1)
        {
            if(b.tX%24!=0 || b.tY%24!=0)return;
            cx=(int)(b.tX/24);
            cy=(int)(b.tY/24);
            if(!ValidEyeSquare(b,cx,cy))return;
        }
        int key=cast.Mega ? EyeVolleyCue.Path(cast.Opened,before,cx,cy) : EyeVolleyCue.NextRing(cast.Opened,before);
        if(key<=0)return;
        cast.Expected--;
        cast.Expiry=GetCurrentFrame(b)+180;
        PublishHostMobAttack(cast.Net,b,cast.Mega ? EyeVolleyCue.Step : EyeVolleyCue.RingStep,
            false,key,id,token,cast.Net.id,x,y,NormalizeDir(b.dir));
        if(before==1)StopEyeVolley(b,false);
    }

    private static void FireEyeSpikes(Beholder b,bool mega,Action fire)
    {
        var n=LobbySession.NetRef;
        if(!EarlyArenaLive(b,n))
        {
            if(!RecentlyRemoteArena(EyeActor(b)))fire();
            return;
        }
        var actor=EyeActor(b);
        if(IsClient(n))
        {
            // @29073 owns the first ring, synchronously inside execute.
            // Later #7517 timer callbacks wait for a single host receipt.
            if(playingEyeStep is {Fired:false} step && step.Mega==mega && IsSameNativeEntity(step.Owner,b))
            {
                step.Fired=true;
                fire();
                return;
            }
            if(mega || !eyeVolleys.TryGetValue(actor,out var opening) || opening.Mega ||
               !LiveEyeVolley(b,opening) || !IsHostCommittedFinish(opening.Skill) ||
               b.curNumShootSpikes!=opening.Expected || opening.Expected!=b.numShootSpikes)return;
            opening.Expected--;
            fire();
            return;
        }
        if(!eyeVolleys.TryGetValue(actor,out var cast) || cast.Mega!=mega || !LiveEyeVolley(b,cast))
        {fire();return;}
        int before=b.curNumShootSpikes;
        double x=GetWorldX(b),y=GetWorldY(b);
        fire();
        if(eyeVolleys.TryGetValue(actor,out var current) && ReferenceEquals(cast,current))
            PublishEyeStep(b,cast,before,x,y);
    }

    private static void InstallEyeVolleys()
    {
        Hook_Beholder.shootSpikes+=(orig,b)=>FireEyeSpikes(b,false,()=>orig(b));
        Hook_Beholder.shootSpikesMega+=(orig,b)=>FireEyeSpikes(b,true,()=>orig(b));
        Hook_Beholder.dashTo+=(orig,b,x,y,speed,cb)=>
        {
            if(playingEyeStep is {Mega:true,Fired:true,Bound:false,Cx:>0,Cy:>0} step &&
               IsSameNativeEntity(step.Owner,b) && cb==null)
            {
                step.Bound=true;
                x=step.Cx*24.0;
                y=step.Cy*24.0;
            }
            orig(b,x,y,speed,cb);
        };
        Hook_Beholder.fixedUpdate+=(orig,b)=>
        {
            if(eyeVolleys.TryGetValue(EyeActor(b),out var cast) &&
               (!EarlyArenaLive(b,LobbySession.NetRef) || !LiveEyeVolley(b,cast)))
                StopEyeVolley(b,true);
            orig(b);
        };
        // Arena impacts stop the volley only on the matching native receipt.
        Hook_Beholder.onScream+=(orig,b)=>RunArenaRoar(b,()=>orig(b));
        Hook_Beholder.onBossLevelUp+=(orig,b)=>RunEyePhase(b,()=>orig(b));
        Hook_Beholder.dispose+=(orig,b)=>{StopEyeVolley(b,false);orig(b);};
    }
}
