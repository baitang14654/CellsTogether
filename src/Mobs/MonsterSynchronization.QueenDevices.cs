using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using HaxeProxy.Runtime;
using HaxeProxy.Runtime.Internals;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Remote equipment is presentation only. It must never be substituted
    // with a bystander's grenade, pet, turret, inventory or captured arrow.
    private sealed class QueenDeviceWindup(Queen q,OldMobSkill skill,string name,
        NetNode net,CombatSeat seat,long room,long seq,QueenPoint point)
    {
        internal readonly Queen Boss=q;
        internal readonly OldMobSkill Skill=skill;
        internal readonly string Name=name;
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly int Id=ApiTryGetSyncId(q);
        internal readonly long Room=room,Sequence=seq,Started=Environment.TickCount64,Lease=net.MobLease(seat.Owner);
        internal readonly QueenPoint Start=point;
        internal string? GrenadeGroup;
        internal ModEntry.QueenOffer? Held;
        internal dc.Entity? Archer;
        internal int ItemOwner=seat.Owner;
        internal ModEntry.QueenOffer? Observed;
        internal int Visual;
        private static int entityIndex;
        private HlAction<double>? onCharge;
        private HlAction<dc.libs.heaps.HParticle>? follow;
        private dc.Entity? anchor;
        private QueenPoint? offset;
        private double nextSmoke=double.MaxValue;
#if TOGETHER_QA
        private int puffs,chargeTicks;
#endif
        internal HlAction<double> Charging=>onCharge??=new(Charge);

        internal void FinishEffects()
        {
            // Fx._trackEntity kills only particles still tracking this
            // instance. Do not hold or clear a recycled pool slot.
            if(anchor==null)return;
            anchor.destroyed=true;
#if TOGETHER_QA
            ModEntry.Instance?.QaQueenCharge(Boss,Name,ItemOwner,Visual,anchor,puffs,chargeTicks);
#endif
        }

        private QueenPoint FollowPoint()
        {
            if(Observed!=null)return Observed.Center;
            var last=anchor!=null?new QueenPoint(GetWorldX(anchor),GetWorldY(anchor)):Start;
            if(ModEntry.Instance?.QueenItemPosition(ItemOwner,Visual) is not {} art)return last;
            // The initial cue is the object's center, whereas the remote
            // sprite may have an offset pivot. Follow only this visual.
            if(offset==null && Math.Abs(art.X-Start.X)<=96 && Math.Abs(art.Y-Start.Y)<=96)
                offset=new(Start.X-art.X,Start.Y-art.Y);
            if(offset is not {} pivot)return last;
            var next=new QueenPoint(art.X+pivot.X,art.Y+pivot.Y);
            return next.Inside(Boss._level.map.wid,Boss._level.map.hei) &&
                Math.Abs(next.X-Start.X)<=20*24 && Math.Abs(next.Y-Start.Y)<=12*24?next:last;
        }

        private dc.Entity Track(QueenPoint c)
        {
            // #8769 and Fx._trackEntity need an Entity for coordinates.
            // This inert point never runs an Entity constructor or init,
            // joins a level or team, or enters the Queen's focus slots.
            anchor??=HaxeProxyHelper.CreateInstance(
                HaxeProxyHelper.GetTypeIndexFromType<dc.Entity>(ref entityIndex)).AsHaxe<dc.Entity>();
            anchor.cx=(int)(c.X/24);
            anchor.cy=(int)(c.Y/24);
            anchor.xr=c.X/24-anchor.cx;
            anchor.yr=c.Y/24-anchor.cy;
            return anchor;
        }

        // Pet and Entity start 24 pixels high. #3874 samples the foot,
        // unlike #29966's lightning and burst which both use the center.
        internal void PetGlow(QueenPoint end)=>Boss._level.fx.petSpawn(Track(new(end.X,end.Y+12)),8947967);

        private void Charge(double ratio)
        {
            var boss=Boss;
            if(boss.destroyed || boss.getOldSkillInfos(Skill.id) is not {} info)return;
            if(Name=="repelBullets"){boss.fxChargeHand(ratio,info.charge);return;}
            var c=FollowPoint();
            var marker=Track(c);
            if(Name=="destroyTurret")
            {
                boss.fxChargeEntity(marker,ratio,info.charge);
#if TOGETHER_QA
                chargeTicks++;
#endif
                return;
            }
            FaceQueenDevice(boss,c.X);
            if(Name=="killPet" && Skill.attackAnimDone)
            {
                // #29963 calls these in this order. Both use the Queen's
                // lastChargeRatio and must share it.
                boss.fxChargeHand(ratio,info.charge);
                boss.fxChargeEntity(marker,ratio,info.charge);
            }
            if(Skill.chargeF>nextSmoke)return;
            nextSmoke=Skill.chargeF-.04*boss.cd.baseFps;
            // #29939 / #29963. Two tracked puffs per 40ms of game time.
            var fx=boss._level.fx;
            var tile=fx.getTile("fxBlurrySmoke".AsHaxeString(),Ref<double>.Null,Ref<double>.Null);
            if(tile==null)return;
            double size=Name=="killPet"?2:1.5;
            static double R()=>Random.Shared.NextDouble();
            for(int i=0;i<2;i++)
            {
                var p=fx.allocBgNormal(tile,c.X+(R()-.5)*10*size,c.Y+(R()-.5)*10*size,Ref<bool>.Null,null,Ref<bool>.Null);
                p.t.dx=-(p.t.width/2);
                p.t.dy=-(p.t.height/2);
                p.animXr=p.animYr=.5;
                p.r=p.g=p.b=0;
                p.rotation=(R()-.5)*Math.Tau;
                p.setFadeS(1,0,.15);
                p.scaleX=(.25+.15*R())*size;
                p.scaleY=(.25+.15*R())*size;
                p.scaleYMul=.98;
                p.data0=1;
                p.set_lifeS(.15);
                p.userData=marker;
                p.onUpdate=follow??=new(fx._trackEntity);
#if TOGETHER_QA
                puffs++;
#endif
            }
        }
    }
    private static readonly ConditionalWeakTable<Queen,QueenDeviceWindup> watchingQueenDevice=new();

    private static OldMobSkill? QueenDeviceSkill(Queen q,string name)=>name switch
    {
        "repelBullets"=>q.repelBulletSkill,
        "disableGrenade"=>q.disableGrenadeSkill,
        "destroyTurret"=>q.destroyTurretAttack,
        "killPet"=>q.killPetSkill,
        _=>null
    };

    private static dc.Entity? QueenFocus(Queen q,string name)=>name switch
    {
        "disableGrenade"=>q.focusedGrenade,
        "destroyTurret"=>q.focusedActive,
        "killPet"=>q.focusedPet,
        _=>null
    };

    private static int? QueenDeviceCenter(Queen q,string name,bool preparing=false)
    {
        if(TryQueenObjectCue(q,name,out int? signal))return signal;
        if(LobbySession.NetRef is not {DrivesCombat:true} net || ModEntry.Instance?.QueenReplySeat(net,q)==null ||
           QueenFocus(q,name) is not {destroyed:false} obj || !SameNativeMobLevel(obj._level,q._level))return null;
        var p=new QueenPoint(GetWorldX(obj),GetWorldY(obj)-obj.hei*.5);
        if(!p.Inside(q._level.map.wid,q._level.map.hei))return null;
        if(preparing && ModEntry.Instance?.ShowQueenItem(q,obj,name) is int marker)
            TrySendHostMobAttack(q,QueenPick.Prefix+name,false,marker,q.nemesisTarget??q.aTarget,null);
        // Owl.depop #30438 adds an outward frost burst. Do not apply
        // that effect to other pets or to their owners' local inventory.
        if(obj is dc.en.pet.Owl {parent:{} parent} && name=="killPet")
            return p.PackIndexed(GetWorldX(parent)<p.X?2:1);
        return p.Pack();
    }

    private static void FinishQueenPet(Queen q,Action release)
    {
        // #29966 reads game.hero.inventory after depop. An aiming probe
        // may have a safe spatial body but it does not own this item.
        if(q.focusedPet is not {destroyed:false} pet || q._level?.game is not {} game ||
           ModEntry.me is not {destroyed:false} owner || !IsSameNativeEntity(owner,pet.parent) ||
           !SameNativeMobLevel(owner._level,q._level) || IsSameNativeEntity(owner,game.hero))
        {release();return;}
        var before=game.hero;
        game.hero=owner;
        try{release();}
        finally{game.hero=before;}
    }

    private static void PublishQueenThreat(Queen q,OldMobSkill skill,NetNode n)
    {
        string name=skill.id?.ToString()??"";
        if(n.LeadsResidentMotion || ModEntry.Instance is not {} mod || mod.QueenReplySeat(n,q)==null ||
           !SameOriginalSkill(skill,QueenDeviceSkill(q,name)))return;
        int? cue=name=="repelBullets"?mod.BeginQueenCounters(q):QueenDeviceCenter(q,name,true);
        // #8747 prepares these two directly, bypassing #4959.
        if(cue!=null)TrySendHostMobAttack(q,"@oldprep:"+name,false,cue,q.nemesisTarget??q.aTarget,null);
    }

    private static bool CurrentQueenDevice(QueenDeviceWindup row)
    {
        var q=row.Boss;
        return q is {destroyed:false,life:>0} && LobbySession.NetRef==row.Net && IsClient(row.Net) && row.Net.LocalSeat==row.Seat &&
            row.Lease>0 && row.Net.MobLease(row.Seat.Owner)==row.Lease &&
            ModEntry.Instance is {} mod && mod.PassageRoom==row.Room && mod.QueenReplySeat(row.Net,q)==row.Seat &&
            row.Id>0 && IsSameNativeEntity(q,ApiTryGetMobBySyncId(row.Id)) &&
            SameNativeMobLevel(q._level,currentLevel) && IsSameNativeEntity(q,q._level.boss) &&
            SameOriginalSkill(QueenDeviceSkill(q,row.Name),row.Skill) &&
            IsSameNativeEntity(q,row.Skill.owner) && MatchingQueenObject(row) &&
            Environment.TickCount64-row.Started is >=0 and <=10000;
    }

    private static void CloseQueenDevice(QueenDeviceWindup row,bool interrupted)
    {
        if(!watchingQueenDevice.TryGetValue(row.Boss,out var active) || active!=row)return;
        watchingQueenDevice.Remove(row.Boss);
        row.FinishEffects();
        if(!interrupted)return;
        if(row.Held!=null)
        {
            DropLocalQueenObject(row);
            return;
        }
        if(row.Name=="repelBullets")ModEntry.Instance?.CancelQueenCounters(row.Boss);
        if(row.Boss.destroyed || !SameOriginalSkill(QueenDeviceSkill(row.Boss,row.Name),row.Skill) ||
           !IsSameNativeEntity(row.Skill.owner,row.Boss) || QueenFocus(row.Boss,row.Name)!=null)return;
        if(row.Skill.chargeF>0)row.Skill.interrupt();
        if(row.Name is "killPet" or "repelBullets")row.Boss.stopHandSmoke();
    }

    private static bool TickQueenDevice(Queen q,OldMobSkill skill,Hook_OldMobSkill.orig_update update)
    {
        if(skill.id?.ToString() is not {} name || !QueenReply.Device(name) || HasResidentBranchPresentation(q))
            return false;
        if(!watchingQueenDevice.TryGetValue(QueenKey(q),out var row) || !SameOriginalSkill(row.Skill,skill))
        {
            // No dated host windup can own this timer. In particular,
            // never let a stale replica reacquire P2's original bullets.
            if(LobbySession.NetRef is not {DrivesCombat:false} n ||
               ModEntry.Instance?.QueenReplySeat(n,q)==null ||
               QueenFocus(q,name)!=null || !SameOriginalSkill(skill,QueenDeviceSkill(q,name)))return false;
            skill.chargeF=0;
            return true;
        }
        if(!CurrentQueenDevice(row))
        {
            CloseQueenDevice(row,true);
            return true;
        }
        var before=skill.dynOnCharging;
        var previous=q.nemesisTarget;
        try
        {
            // #29928 must see all of this player's real incoming arrows.
            // Only the host can turn a captured bullet into a live shot.
            if(name=="repelBullets" && row.Archer is {destroyed:false,life:>0} archer &&
               SameNativeMobLevel(archer._level,q._level))q.nemesisTarget=archer;
            if(row.Held==null && name is ("disableGrenade" or "killPet" or "destroyTurret") ||
               name=="repelBullets" && ModEntry.Instance?.QueenArrowsActive(q)!=true)
                skill.dynOnCharging=row.Charging;
            UpdateReplicaCharge(skill,update,ClientAreaCompletion(row.Boss,row.Name,false));
        }
        catch(Exception ex)
        {
            CloseQueenDevice(row,true);
            HandleClientSkillReplayException(q,skill,"Queen device update",ex);
        }
        finally
        {
            skill.dynOnCharging=before;
            if(name=="repelBullets" && !q.destroyed)q.nemesisTarget=previous;
        }
        return true;
    }

    private static void QueenPropCharge(QueenDeviceWindup row)
    {
        // #29938 and #29962 share the two-stage hand animation. Their
        // remaining callbacks suspend and move an actual local object.
        var q=row.Boss;
        var s=row.Skill;
        var info=q.getOldSkillInfos(s.id);
        if(row.Name=="disableGrenade")q.removeAllAffects(9);
        q.startDelayedBreach(Ref<double>.Null);
            // #29938 looks towards the grenade *before* dashTo changes
            // the Queen's direction. The prepare packet can already show
            // the opposite facing, while the grenade is behind her.
            FaceQueenDevice(q,row.Start.X);
        if(info.chargeAnim is {} anim)
        {
            var manager=q.spr.get_anim();
            manager.play(q.idleToAnim(anim),null,null);
            SetSpeed();
            manager.play(anim,null,true);
            SetSpeed();
            void SetSpeed()
            {
                if(!manager.destroyed && manager.stack is {length:>0} stack &&
                   stack.getDyn(stack.length-1) is dc.libs.heaps.slib._AnimManager.AnimInstance top)
                    top.speed=info.chargeAnimSpd??1;
            }
        }
        s.playChargeSfx(null,null,Ref<bool>.Null,Ref<double>.Null,null);
        if(row.Name=="killPet")q.startHandSmokeS(info.charge+info.lockAiAfter*.5);
        else
        {
            dc.Boot.Class.ME.slowMo(.5,.5,false,true);
            if(q.get_pf() is {wid:>0} pf && info.props?.distance is double distance && distance is >=0 and <=16)
                q.dashTo(Math.Clamp(row.Start.X-q.dir*distance*24,pf.left*24,(pf.left+pf.wid)*24));
        }
    }

    private static void WindQueenDevice(QueenDeviceWindup row)
    {
        var q=row.Boss;
        var s=row.Skill;
        if(row.Name=="destroyTurret")
        {
            // #8748 first warns on the tower. Local ghosts must not be
            // selected to satisfy the #29954 focusedActive condition.
            q._level.fx.secretHint(row.Start.X,row.Start.Y,16755200,1);
            q._level.fx.attackAnnounceFree(row.Start.X,row.Start.Y,null);
        }
        var before=s.dynOnChargeStart;
        try
        {
            if(row.Held==null && row.Name is ("disableGrenade" or "killPet"))
                s.dynOnChargeStart=()=>QueenPropCharge(row);
            s.chargeArea=null;
            s.prepare(null);
        }
        finally{s.dynOnChargeStart=before;}
    }

    private static void ReleaseQueenDevice(QueenDeviceWindup row,QueenPoint end,int variant)
    {
        var q=row.Boss;
        var s=row.Skill;
        bool guard=s.interruptIfCannotUseAnymore;
        try
        {
            // The host has already rechecked the live object. Natural
            // null-focus branches play the release without killing a prop
            // here. #29966 returns early, so replay its endpoint below.
            s.interruptIfCannotUseAnymore=false;
            s.chargeArea=null;
            s.chargeF=0;
            void DoExecute()=>ReplayHostCommittedFinish(s,()=>s.execute(null));
            WithReplicaNativeEffectTransaction(q,()=>
            {
                if(row.Held!=null && row.Name=="killPet")FinishQueenPet(q,DoExecute);
                else if(row.Name=="repelBullets" && ModEntry.Instance is {} mod)
                    mod.ReplayQueenReturn(q,DoExecute);
                else DoExecute();
            });
            if(!ClientAreaCompletion(q,row.Name,false).HasExecuted || row.Held!=null)return;
            if(row.Name=="repelBullets")ModEntry.Instance?.CommitQueenOrbits(q);
            else MirrorQueenObject(row,end,variant);
        }
        finally{s.interruptIfCannotUseAnymore=guard;}
    }

    private static void MirrorQueenObject(QueenDeviceWindup row,QueenPoint end,int variant)
    {
            var q=row.Boss;
            var s=row.Skill;
            if(row.Name=="killPet")
            {
                if(variant is 1 or 2)
                    q._level.fx.frostExplosion(end.X,end.Y,variant==1?-1:1,24,2415519);
                q._level.fx.trueLightningBolt(end.X,end.Y-240,end.X,end.Y,15,Ref<int>.Null,Ref<double>.Null);
                row.PetGlow(end);
                q._level.fx.radiusExplosion(end.X,end.Y,30,11184895,Ref<double>.Null);
                q._level.viewport.bumpAng(Math.PI*.5,1);
                s.playReleaseSfx(null,null,Ref<bool>.Null,Ref<double>.Null,null);
            }
            else if(row.Name=="disableGrenade")
                ModEntry.Instance?.QueenGrenadePieces(q,row.ItemOwner,end,row.GrenadeGroup);
            else if(row.Name=="destroyTurret")
            {
                // #4643 Active.onDie. The owner runs on-destroy affixes.
                double scale=.7;
                q._level.fx.solidExplosion(end.X,end.Y,4678275,8672070,Ref<double>.From(ref scale),Ref<double>.Null);
            }
    }

    private static void ReceiveQueenDevice(Queen q,ClientMobAttackIntent i,long seq,double x,double y,CombatSeat seat)
    {
        if(LobbySession.NetRef is not {} net || ModEntry.Instance is not {} mod)return;
        bool stop=i.SkillId.StartsWith(QueenReply.Stop,StringComparison.Ordinal);
        string name=stop?i.SkillId[QueenReply.Stop.Length..]:RootAttackSkill(i.SkillId);
        if(!QueenReply.Device(name))return;
        watchingQueenDevice.TryGetValue(q,out var prior);
        if(prior!=null && !CurrentQueenDevice(prior))
        {
            CloseQueenDevice(prior,true);
            prior=null;
        }
        if(prior!=null && seq<=prior.Sequence)return;
        if(stop)
        {
            if(prior!=null && prior.Name==name && i.Data is null or 0)CloseQueenDevice(prior,true);
            return;
        }
        if(Math.Abs(GetWorldX(q)-x)>24*24 || Math.Abs(GetWorldY(q)-y)>16*24)return;
        bool prepare=i.SkillId=="@oldprep:"+name;
        var map=q._level.map;
        QueenPoint point=default;
        int variant=0;
        if(name=="repelBullets")
        {
            if(!QueenBatch.Read(i.Data,out var batch) || prepare && batch.Count!=0)return;
        }
        else if(!QueenPoint.ReadIndexed(i.Data,map.wid,map.hei,out point,out variant) ||
                variant>(name=="killPet"?2:0) ||
                Math.Abs(point.X-x)>48*24 || Math.Abs(point.Y-y)>24*24)return;
        if(prepare)
        {
            if(prior!=null)CloseQueenDevice(prior,true);
            EnsureDynamicBossSkill(q,name);
        }
        else if(prior==null || prior.Name!=name || !CurrentQueenDevice(prior))return;
        if((prepare && QueenFocus(q,name)!=null) || QueenDeviceSkill(q,name) is not {chargeMaxF:>0} s ||
           !IsSameNativeEntity(s.owner,q) || s.id?.ToString()!=name ||
           !TryResolveClientExecuteTargetEntity(q,i.TargetUserId,out var target) ||
           target.destroyed || !SameNativeMobLevel(target._level,q._level))return;
        var row=prepare?new QueenDeviceWindup(q,s,name,net,seat,mod.PassageRoom,seq,point):prior!;
        if(!CurrentQueenDevice(row))return;
        if(name=="repelBullets" &&
           (prepare?mod.BeginQueenCounters(q,i.Data):mod.EndQueenCounters(q,i.Data))==null)return;
        var nemesis=q.nemesisTarget;
        try
        {
            if(prepare)
            {
                if(name=="repelBullets")row.Archer=target;
                if(!BindLocalQueenObject(row))return;
                if(clientCommittedArea.TryGetValue(q,out var book))book.Skills.Remove(name);
                watchingQueenDevice.Add(q,row);
                if(name=="disableGrenade")row.GrenadeGroup=mod.QueenGrenadeGroup(row.ItemOwner,point);
            }
            NoteClientAttackCommit(q,new(i.SkillId,false,null,i.TargetUserId,i.AttackDir));
            RegisterClientNetworkAttackExecuted(q);
            TryWakeMobForForcedSimulation(q);
            PlaceQueenFeet(q,x,y);
            q.dir=i.AttackDir;
            q.aTarget=q.nemesisTarget=target;
            if(prepare)
            {
                WindQueenDevice(row);
                if(row.Held!=null && row.Skill.chargeF<=0)CloseQueenDevice(row,true);
            }
            else
            {
                if(!PlaceQueenObject(row,point)){CloseQueenDevice(row,true);return;}
                ReleaseQueenDevice(row,point,variant);
                if(row.Held!=null)
                {
                    if(QueenFocus(q,name)!=null){CloseQueenDevice(row,true);return;}
                    mod.EndQueenOffer(row.Held);
                }
                CloseQueenDevice(row,false);
                lock(Sync)clientQueuedOldSkillMarkers.Remove(q);
            }
        }
        catch(Exception ex)
        {
            CloseQueenDevice(row,true);
            HandleClientSkillReplayException(q,s,"Queen device replay",ex);
        }
        finally{q.nemesisTarget=nemesis;}
    }

    private static void InstallQueenDeviceHooks()
    {
        InstallQueenInventory();
        Hook_Queen.createCounterBullet+=(orig,q,b)=>
        {
            if(IsHost(LobbySession.NetRef))ModEntry.Instance?.ReadyQueenArrow(q,b);
            var turned=orig(q,b);
            if(IsHost(LobbySession.NetRef) && turned!=null)ModEntry.Instance?.TrackQueenCounter(q,turned);
            else if(turned!=null && IsClient(LobbySession.NetRef))ModEntry.Instance?.HoldQueenReturn(q,turned);
            return turned!;
        };
        Hook_OldSkill.interrupt+=(orig,s)=>
        {
            if(s is not OldMobSkill || s.owner is not Queen q || s.chargeF<=0 ||
               s.id?.ToString() is not {} name || !QueenReply.Device(name) ||
               !SameOriginalSkill(s,QueenDeviceSkill(q,name)) ||
               LobbySession.NetRef is not {DrivesCombat:true} n || ModEntry.Instance?.QueenReplySeat(n,q)==null)
            {orig(s);return;}
            orig(s);
            if(s.chargeF>0)return;
            CancelQueenObject(q,s);
            if(name=="repelBullets")ModEntry.Instance?.CancelQueenCounters(q);
            if(!q.destroyed && q.life>0)
                TrySendHostMobAttack(q,QueenReply.Stop+name,false,null,q.nemesisTarget??q.aTarget,null);
        };
        Hook_Queen.dispose+=(orig,q)=>
        {
            CancelQueenObject(q,null);
            if(watchingQueenDevice.TryGetValue(QueenKey(q),out var row))CloseQueenDevice(row,true);
            ModEntry.Instance?.ForgetQueenCounters(q);
            orig(q);
        };
    }
}
