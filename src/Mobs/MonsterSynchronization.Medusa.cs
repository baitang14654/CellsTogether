using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int HeadSnakesCooldown=178257920;
    private sealed class MedusaReplay(Medusa m,NetNode n,CombatSeat seat,long actor,int id)
    {
        internal readonly NetNode Session=n;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Lease=n.MobLease(seat.Owner),Actor=actor;
        internal readonly int Id=id,Uid=m.__uid,Hero=ModEntry.me.__uid;
        internal long Last,Head,Start,StartTick,Look,LookTick;
        internal double HeadFrame,StartFrame,LookFrame;
        internal OldMobSkill? Pending;
        internal int Peer;
    }
    private static readonly ConditionalWeakTable<Medusa,MedusaReplay> medusaReplay=new();

    private static Medusa MedusaKey(Medusa m)=>
        ApiTryGetSyncId(m) is >0 and var id && ApiTryGetMobBySyncId(id) is Medusa live &&
        IsSameNativeEntity(live,m)?live:m;

    private static bool SameMedusa(Medusa m,MedusaReplay r)=>
        m is {destroyed:false,life:>0,isPlayingDeathAnim:false,_level:{destroyed:false} level} &&
        m.__uid==r.Uid && SameNativeMobLevel(currentLevel,level) &&
        IsSameNativeEntity(m,ApiTryGetMobBySyncId(r.Id)) &&
        ModEntry.me is {destroyed:false} hero && hero.__uid==r.Hero && SameNativeMobLevel(hero._level,level) &&
        LobbySession.NetRef is {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} n &&
        r.Session==n && n.LocalSeat==r.Seat && r.Lease>0 && r.Lease==n.MobLease(r.Seat.Owner) &&
        r.Actor==ModEntry.Instance?.PassageRoom && !ModEntry.IsRecoveryBarrierBlocking(n);

    private static OldMobSkill? MedusaSkill(Medusa m,string name)=>name switch
    {
        "frenzy"=>m.frenzyAtk,
        "frenzyFollowUp"=>m.frenzyFollowUpAtk,
        "gorgonLook"=>m.gorgonLookAtk,
        "tailWhip"=>m.tailWhipAtk,
        _=>null
    };

    private static void StopMedusaCharge(Medusa m,MedusaReplay r)
    {
        var old=r.Pending;
        r.Pending=null;
        r.Start=0;
        if(old is not {chargeF:>0} || m.destroyed || m.__uid!=r.Uid || !IsSameNativeEntity(m,old.owner))return;
        if(m.spr!=null && m._level is {destroyed:false} level && SameNativeMobLevel(level,currentLevel))
            old.interrupt(); // @28313 removes the charge overlay.
        else old.chargeF=0;
    }

    private static void DropMedusa(Medusa m,MedusaReplay r)
    {
        medusaReplay.Remove(m);
        StopMedusaCharge(m,r);
        if(r.Head>0 && !m.destroyed && m.__uid==r.Uid && m.headSnakes!=null)m.headSnakes.visible=false;
    }

    private static void ReceiveMedusa(Medusa source,ClientMobAttackIntent intent,long seq,double x,double y)
    {
        if(!IsClient(LobbySession.NetRef) || LobbySession.NetRef is not
           {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} n ||
           ModEntry.Instance is not {PassageRoom:>0} mod ||
           mod.MedusaSeat(n,source) is not {} seat || seat!=n.LocalSeat || n.MobLease(seat.Owner)<=0 ||
           !SameNativeMobLevel(source._level,currentLevel))return;
        var step=MedusaStage.Read(intent.SkillId,intent.Data,intent.RequiresTargetInArea,
            intent.TargetUserId,intent.AttackDir,seq,mod.PassageRoom,seat,n.id,out string name);
        if(step==MedusaStep.None)return;
        var m=MedusaKey(source);
        int id=ApiTryGetSyncId(m);
        if(id<=0 || !IsSameNativeEntity(m,ApiTryGetMobBySyncId(id)) || m.spr==null || m.delayer==null ||
           m.cd==null || m._level?.map is not {} map || m._level.fx==null)return;
        medusaReplay.TryGetValue(m,out var r);
        if(r!=null && !SameMedusa(m,r)){DropMedusa(m,r);r=null;}
        if(r==null)
        {
            if(step is MedusaStep.HeadStrike or MedusaStep.LookEnd or MedusaStep.TailCancel)return;
            r=new(m,n,seat,mod.PassageRoom,id);
            medusaReplay.Add(m,r);
        }
        if(seq<=r.Last)return;
        r.Last=seq;
        double now=m._level.ftime;
        if(step is MedusaStep.LookEnd or MedusaStep.TailCancel)
        {
            ReceiveMedusaEdge(m,r,step,seq,intent.Data);
            return;
        }
        if(step is MedusaStep.HeadOpen or MedusaStep.HeadStrike)
        {
            if(m.headSnakes is not {destroyed:false} head || m.headSnakesInf==null || m.headSnakesArea==null)return;
            if(step==MedusaStep.HeadOpen)
            {
                // #12293 makes this separate sprite visible and schedules
                // #12294. Only the host owns that delay and its cancellation.
                r.Head=seq;
                r.HeadFrame=now;
                head.visible=true;
#if TOGETHER_QA
                mod.QaMedusaHead(m,"open");
#endif
            }
            else if(MedusaStage.Matches(r.Head,seq,now-r.HeadFrame))
            {
                r.Head=0;
                // A previous @28333 can finish after the new #12293
                // marker. #12294 itself never restores visibility.
                head.visible=true;
                m.executeheadSnakes(); // #12294, @28333 hides it on completion.
            }
            return;
        }
        if(m._team==null || m.sbFx==null || MedusaSkill(m,name) is not {} skill || skill.id?.ToString()!=name ||
           !IsSameNativeEntity(skill.owner,m) || skill.infos==null ||
           skill.areas is not {length:1} areas || areas.getDyn(0) is not dc.tool.Area area ||
           !IsSameNativeEntity(area.relativeTo,m) || area.widPx<=0 || area.heiPx<=0 ||
           name=="gorgonLook" && (m._level.lDisp?.tgSmoke==null || m._level.scroller==null ||
               m._level.viewport==null || m.tw==null || skill.chargeMaxF<=0) ||
           name=="frenzyFollowUp" && (m.frenzyFollowUpAnimSuffixes is not {length:>0 and <=32} suffixes ||
               m.frenzyFollowUpAnimId<0 || m.frenzyFollowUpAnimId>=suffixes.length))return;
        bool instant=skill.chargeMaxF<=0 && name!="gorgonLook";
        if(name=="tailWhip" && instant)return; // CDB v35 has a .6 s windup, never an instant tail.
        if(step==MedusaStep.Charge && instant)return; // #4959 sends prepare after instant execute.
#if TOGETHER_QA
        if(name=="tailWhip")mod.QaMedusaGate(m,seq,intent.Data,r.Start,SameOriginalSkill(skill,r.Pending));
#endif
        if(step==MedusaStep.Finish && !instant &&
           (!SameOriginalSkill(skill,r.Pending) || !MedusaStage.CanFinish(name,skill.chargeF,r.Start,seq,
                intent.Data,now-r.StartFrame,Environment.TickCount64-r.StartTick) ||
            name=="gorgonLook" && (m.lookDarkness==null || m.sightCone==null)))return;
        if(!TryResolveClientExecuteTargetEntity(m,intent.TargetUserId,out var target) ||
           !double.IsFinite(x) || !double.IsFinite(y) || x<0 || y<0 || x>=map.wid*24.0 || y>=map.hei*24.0 ||
           Math.Abs(x-GetWorldX(m))>480 || Math.Abs(y-GetWorldY(m))>216 ||
           map.getRoomAt((int)(x/24),Math.Max(0,(int)((y-.02)/24))) is not {} room ||
           map.getRoomAt(m.cx,m.cy)?.id!=room.id)
        {StopMedusaCharge(m,r);return;}
        try
        {
            if(step==MedusaStep.Charge || instant)
            {
                // A later native attack also supersedes the previous gaze if
                // the explicit end was lost. Never close it on a head marker.
                CloseReplicaLook(m,r);
                StopMedusaCharge(m,r);
                // New seq already passed MOBEVENT high-water. Frenzy often
                // prepares again in 200 ms, below the generic 360 ms debounce.
                if(clientCommittedArea.TryGetValue(m,out var book))book.Skills.Remove(name);
            }
            RegisterClientNetworkAttackExecuted(m);
            TryWakeMobForForcedSimulation(m);
            PlaceReplicaFeet(m,x,y);
            NoteClientAttackCommit(m,intent);
            r.Peer=intent.TargetUserId;
            m.aTarget=target;
            m.dir=intent.AttackDir;
            // #12282 binds exactly one relative front rect per old skill.
            // #4959 otherwise asks whether the *replica's* target is inside it.
            skill.chargeArea=area;
            if(step==MedusaStep.Charge)
            {
                r.Start=seq;
                r.StartFrame=now;
                r.StartTick=Environment.TickCount64;
                r.Pending=skill;
                skill.coolDownF=0;
                bool prepared=false;
                if(name is ("frenzy" or "frenzyFollowUp") && target is GhostKing ghost)
                    WithScopedGameHeroProbe(m._level,ghost,()=>prepared=skill.prepare(null));
                else prepared=skill.prepare(null);
                // @28319 looks at game.hero and advances the animation
                // suffix once. Preserve the suffix and restore the wire aim.
                m.dir=intent.AttackDir;
                if(name is "frenzy" or "frenzyFollowUp")m.frenzyDirToHero=m.dir;
                // @28308 creates both Graphics. @28309 and @28312
                // dereference them during the charge and release.
                if(!prepared || skill.chargeF<=0 || name=="gorgonLook" &&
                   (m.lookDarkness==null || m.sightCone==null))StopMedusaCharge(m,r);
                return;
            }
            r.Pending=null;
            r.Start=0;
            WithReplicaNativeEffectTransaction(m,()=>
            {
                skill.chargeF=0;
                if(!instant)InvokeOldSkillChargeComplete(skill);
                ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            });
            if(name=="gorgonLook" && HasMobCooldownKey(m,MedusaLookCooldown))
            {
                r.Look=seq;
                r.LookFrame=now;
                r.LookTick=Environment.TickCount64;
            }
            lock(Sync)clientQueuedOldSkillMarkers.Remove(m);
        }
        catch(Exception ex)
        {
            StopMedusaCharge(m,r);
            HandleClientSkillReplayException(m,skill,"Medusa."+name,ex);
        }
    }

    private static void MedusaSpatialRead(Medusa m,Action work)
    {
        // Only #12289's first side check and the delayed miss callback
        // #12292 read game.hero. Leave the death scene and controls alone.
        if(IsHost(LobbySession.NetRef)){WithScopedBossHeroProbe(m,work);return;}
        if(medusaReplay.TryGetValue(MedusaKey(m),out var r) && r.Peer>0 && SameMedusa(m,r) &&
           TryResolveClientExecuteTargetEntity(m,r.Peer,out var actor) && actor is GhostKing ghost)
            WithScopedGameHeroProbe(m._level,ghost,work);
        else work();
    }

    private static void SendMedusaHead(Medusa m,int edge)
    {
        if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n ||
           ModEntry.Instance is not {PassageRoom:>0} mod || mod.MedusaSeat(n,m) is not {} seat ||
           !SameNativeMobLevel(m._level,currentLevel) || ApiTryGetSyncId(m) is not (>0 and var id) ||
           !IsSameNativeEntity(m,ApiTryGetMobBySyncId(id)))return;
        TrySendHostMobAttack(m,MedusaStage.Marker(mod.PassageRoom,seat.Epoch),false,edge,null,n.id);
    }

    private static void InstallMedusa()
    {
        InstallMedusaEdges();
        Hook_Medusa.fixedUpdate+=(orig,boss)=>
        {
            var m=MedusaKey(boss);
            if(medusaReplay.TryGetValue(m,out var r))
            {
                if(!SameMedusa(m,r))DropMedusa(m,r);
                else
                {
                    double now=m._level.ftime;
                    if(r.Pending!=null && now-r.StartFrame is <0 or >360)StopMedusaCharge(m,r);
                    if(r.Look>0 && (now-r.LookFrame is <0 or >360 ||
                       Environment.TickCount64-r.LookTick is <0 or >6500))r.Look=0;
                    if(r.Head>0 && now-r.HeadFrame is <0 or >360)
                    {r.Head=0;if(m.headSnakes!=null)m.headSnakes.visible=false;}
                    else if(r.Head>0 && m.headSnakes is {destroyed:false,visible:false} pending)
                        pending.visible=true;
                }
            }
            orig(boss);
#if TOGETHER_QA
            ModEntry.Instance?.QaMedusaTick(boss);
#endif
        };
        Hook_Medusa.dispose+=(orig,boss)=>
        {
            var m=MedusaKey(boss);
            activeMedusaCast.Remove(m);
            if(medusaReplay.TryGetValue(m,out var r))DropMedusa(m,r);
            orig(boss);
        };
        Hook_Medusa.medusaLookUpdate+=(orig,m)=>
        {
            MedusaSpatialRead(m,()=>orig(m));
#if TOGETHER_QA
            ModEntry.Instance?.QaMedusaLook(m,"cone");
#endif
        };
        Hook_Medusa.tryStopFrenzyAttack+=(orig,m)=>MedusaSpatialRead(m,()=>orig(m));
        Hook_Medusa.prepareheadSnakes+=(orig,m)=>
        {
            // Replica AI is always locked. Running #12284's final branch
            // on this artificial lock would generate an extra snake cycle.
            if(IsClient(LobbySession.NetRef) && IsSyncMob(m) && !HasResidentBranchPresentation(m))return;
            bool ready=!HasMobCooldownKey(m,HeadSnakesCooldown);
            orig(m);
            if(ready && HasMobCooldownKey(m,HeadSnakesCooldown) && m.headSnakes is {visible:true})
            {
                SendMedusaHead(m,1);
#if TOGETHER_QA
                ModEntry.Instance?.QaMedusaHead(m,"open");
#endif
            }
        };
        Hook_Medusa.executeheadSnakes+=(orig,m)=>
        {
            orig(m);
            SendMedusaHead(m,2);
#if TOGETHER_QA
            ModEntry.Instance?.QaMedusaHead(m,"snake");
#endif
        };
#if TOGETHER_QA
        ModEntry.InstallMedusaProbe();
#endif
    }
}
