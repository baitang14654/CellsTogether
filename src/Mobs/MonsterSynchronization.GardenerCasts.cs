using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed record GardenWindup(OldMobSkill Skill,long Open,double Frame,int Phase,bool Rush)
    {
        internal bool Thrown;
    }
    private sealed class GardenBook(NetNode net,GardenerBoss owner)
    {
        internal readonly NetNode Net=net;
        internal readonly dc.pr.Level Floor=owner._level;
        internal readonly Dictionary<string,GardenWindup> Active=new(StringComparer.Ordinal);
        internal int LastExposure=-1;
        internal GardenFork? Fork;
        internal long Last;
    }
    private sealed record GardenPlaying(GardenerBoss Boss,OldMobSkill Skill,GardenerCue Cue,long Seq,int Key);
    private static readonly ConditionalWeakTable<GardenerBoss,GardenBook> gardenCasts=new();
    [ThreadStatic] private static GardenPlaying? gardenPlaying;

    private static GardenBook GardenState(GardenerBoss b,NetNode n)
    {
        var actor=b._level.boss is GardenerBoss live && IsSameNativeEntity(live,b) ? live : b;
        if(gardenCasts.TryGetValue(actor,out var book) && book.Net==n &&
           SameNativeMobLevel(book.Floor,b._level))return book;
        gardenCasts.Remove(actor);
        gardenCasts.Add(actor,book=new(n,b));
        return book;
    }

    private static bool GardenOwns(GardenerBoss b,OldMobSkill? skill,string name) =>
        skill?.owner is Mob owner && IsSameNativeEntity(b,owner) && skill.id?.ToString()==name &&
        TryGetMobOldSkill(b,name,out var resolved) && ModEntry.SameNativeProxy(resolved,skill) &&
        (skill.chargeMaxF<=0)==GardenerCue.Immediate(name);

    private static int GardenSlot(OldMobSkill skill,dc.tool.Area? area)
    {
        if(area==null)return 0;
        for(int i=0;i<skill.areas.length && i<2;i++)
            if(skill.areas.getDyn(i) is dc.tool.Area a && ModEntry.SameNativeProxy(a,area))return i+1;
        return -1;
    }

    private static GardenerCue GardenFacts(GardenerBoss b,OldMobSkill skill,double spray,bool prepare=false) =>
        new(b.phase,b.currentSpeed,b.bossRushModifiers?.enabled==true,b.onCeiling,
            GardenSlot(skill,skill.chargeArea),b.currentHoeNbHit,b.plantAMush,b.spawnCarn,spray,
            // #9403 PC489 increments after prepare. #9404 reads this
            // counter later, in the comeBackCeiling timer callback.
            b.nbPitchFork+(prepare ? 1 : 0),
            prepare ? b.looped && !b.plantAMush && !b.spawnCarn && b.currentHoeNbHit==1 :
                skill.speedMod==b.currentSpeed*1.5);

    // Capture before #4961 clears chargeArea and @29518 decrements the hoe counter.
    private static int? GardenFinish(GardenerBoss b,OldMobSkill? skill,NetNode? net)
    {
        if(net is not {DrivesCombat:true} n || !EarlyBossLive(b,n) || skill?.id?.ToString() is not {} name ||
           !GardenerCue.Known(name) || !GardenOwns(b,skill,name))return null;
        var book=GardenState(b,n);
        long stamp=1;
        if(!GardenerCue.Immediate(name))
        {
            if(!book.Active.Remove(name,out var start) || !ModEntry.SameNativeProxy(start.Skill,skill))return null;
            stamp=start.Open;
        }
        double spray=0;
        if(name=="wateringCan" && gardenWater is {} water && IsSameNativeEntity(water.Owner,b))
        {
            spray=water.Spray;
            water.Fired=true;
        }
        int key=GardenFacts(b,skill,spray).Pack(name,stamp);
        return key>0 ? key : null;
    }

    private static int PublishGardenCue(GardenerBoss b,string wire,int original,long seq)
    {
        if(LobbySession.NetRef is not {DrivesCombat:true} n || !EarlyBossLive(b,n) || seq<=0)return original;
        if(wire==GardenDigCue.Wire)return StampGardenDig(b,original,seq);
#if TOGETHER_QA
        if(wire==GardenThrowCue.Wire && gardenThrow is {} lift && IsSameNativeEntity(lift.Boss,b))
            QaGardenThrow("sent",lift,seq);
        if(wire==GardenerCue.Mist)
            QaGarden("mist",b,"wateringCan",seq,original,new {});
        if(wire.StartsWith(GardenerCue.Cancel,StringComparison.Ordinal))
            QaGarden("cancel",b,wire[GardenerCue.Cancel.Length..],seq,original,new {});
#endif
        string name=RootAttackSkill(wire);
        if(!GardenerCue.Known(name))return original;
        int key=original;
        if(wire=="@oldcc:pitchForkAtk" && GardenerCue.Stamped(original))
            GardenState(b,n).Fork=new(seq,b.nbPitchFork,GetCurrentFrame(b),0);
        if(wire==OldSkillPreparePacketPrefix+name && original==0 && !GardenerCue.Immediate(name) &&
           TryGetMobOldSkill(b,name,out var selected) && selected is OldMobSkill skill &&
           GardenOwns(b,skill,name) && skill.chargeF>0)
        {
            key=GardenFacts(b,skill,0,true).Pack(name,seq);
            if(key>0)GardenState(b,n).Active[name]=new(skill,seq,GetCurrentFrame(b),
                b.phase,b.bossRushModifiers?.enabled==true);
        }
        else if(wire==OldSkillChargeCompletePacketPrefix+name && GardenerCue.Immediate(name) &&
                GardenerCue.Decode(name,key,b.bossRushModifiers?.enabled==true,1,out var body))
            key=body.Pack(name,seq);
#if TOGETHER_QA
        if(wire==OldSkillPreparePacketPrefix+name || wire==OldSkillChargeCompletePacketPrefix+name)
            QaGarden("sent",b,name,seq,key,new {prepare=wire==OldSkillPreparePacketPrefix+name});
#endif
        return key;
    }

    private static void InstallGardenerCasts()
    {
        InstallGardenWater();
        InstallGardenRecruit();
        InstallGardenThrow();
        InstallGardenDig();
#if TOGETHER_QA
        InstallGardenEvidence();
#endif
        Hook_OldSkill.interrupt+=(orig,s)=>
        {
            if(s is not OldMobSkill skill || skill.owner is not GardenerBoss b || skill.chargeF<=0 ||
               LobbySession.NetRef is not {DrivesCombat:true} n || !EarlyBossLive(b,n) ||
               skill.id?.ToString() is not {} name || !GardenerCue.Known(name))
            {orig(s);return;}
            var book=GardenState(b,n);
            book.Active.TryGetValue(name,out var before);
            orig(s);
            if(before==null || skill.chargeF>0 || !ModEntry.SameNativeProxy(before.Skill,s) ||
               !book.Active.TryGetValue(name,out var current) || !ReferenceEquals(current,before))return;
            book.Active.Remove(name);
            PublishEarlyBody(b,GardenerCue.Cancel+name,(int)before.Open,GetWorldX(b),GetWorldY(b));
        };
    }

    private static bool GardenHeader(string wire,int? key)
    {
        if(wire is GardenerCue.Mist or GardenerCue.Recruit or GardenThrowCue.Wire or GardenDigCue.Wire ||
           wire.StartsWith(GardenerCue.Cancel,StringComparison.Ordinal))return true;
        if(!GardenerCue.Stamped(key))return false;
        return wire.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal) ||
               wire.StartsWith(OldSkillChargeCompletePacketPrefix,StringComparison.Ordinal);
    }

    private static void ReceiveGardenerCast(GardenerBoss b,string wire,int? key,bool area,int peer,int dir,
        long seq,double x,double y)
    {
        if(area || peer is <1 or >PartyLimits.MaxPlayers || dir is not (-1 or 1) || seq is <=0 or >int.MaxValue ||
           LobbySession.NetRef is not {DrivesCombat:false} n || !EarlyBossLive(b,n) ||
           IsMobCulledLocally(b) || !ImpactPosition(b,x,y))return;
        var book=GardenState(b,n);
        if(seq<=book.Last)return;
        if(wire==GardenerCue.Recruit)
        {
            if(n.LocalSeat is {} seat && seat.Owner==peer && n.MobLease(peer)>0)
                ReceiveGardenAlly(b,book,key,seq,x,y,n.MobLease(peer));
            return;
        }
        if(wire==GardenDigCue.Wire)
        {
            if(peer==(n.LocalSeat?.Owner??1))ReceiveGardenDig(b,book,key,seq,x,y);
            return;
        }
        if(wire==GardenThrowCue.Wire)
        {
            if(peer==(n.LocalSeat?.Owner??1))ReceiveGardenThrow(b,book,key,seq,x,y);
            return;
        }
        if(wire==GardenerCue.Mist)
        {
            if(peer!=(n.LocalSeat?.Owner??1) || key!=1)return;
            book.Last=seq;
            RenderGardenWater(b,x,y,dir,null,seq);
            return;
        }
        bool cancel=wire.StartsWith(GardenerCue.Cancel,StringComparison.Ordinal);
        string name=cancel ? wire[GardenerCue.Cancel.Length..] : RootAttackSkill(wire);
        if(!GardenerCue.Known(name) || !TryGetMobOldSkill(b,name,out var selected) ||
           selected is not OldMobSkill skill || !GardenOwns(b,skill,name))return;
        if(cancel)
        {
            if(peer!=(n.LocalSeat?.Owner??1) || !book.Active.TryGetValue(name,out var windup) ||
               windup.Open!=key || !ModEntry.SameNativeProxy(windup.Skill,skill))return;
            book.Active.Remove(name);
            book.Last=seq;
            if(skill.chargeF>0)skill.interrupt();
            return;
        }
        bool prepare=wire==OldSkillPreparePacketPrefix+name;
        bool instant=GardenerCue.Immediate(name);
        long open=seq;
        if(!prepare && !instant)
        {
            if(!book.Active.TryGetValue(name,out var active) || !ModEntry.SameNativeProxy(active.Skill,skill) ||
               GetCurrentFrame(b)-active.Frame is <0 or >300)return;
            open=active.Open;
        }
        if(!GardenerCue.ValidStamp(open,book.Last,seq,prepare,instant) ||
           !GardenerCue.Decode(name,key,b.bossRushModifiers?.enabled==true,open,out var cue))return;
        book.Last=seq;
        if(prepare)book.Active[name]=new(skill,seq,GetCurrentFrame(b),cue.Phase,cue.Rush);
        else book.Active.Remove(name);
        var previous=gardenPlaying;
        gardenPlaying=new(b,skill,cue,seq,key.GetValueOrDefault());
        try
        {
            WithClientNetworkAttackReplayContext(b,()=>RunGardenCast(b,skill,name,
                new(wire,false,null,peer,dir),cue,seq,x,y,prepare));
            if(!prepare && name=="pitchForkAtk" && ClientAreaCompletion(b,name,false).HasExecuted &&
               n.LocalSeat is {} group && n.MobLease(group.Owner)>0)
                book.Fork=new(seq,cue.ForkIndex,GetCurrentFrame(b),n.MobLease(group.Owner));
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Gardener callback failed skill={Skill} seq={Seq}",name,seq);
        }
        finally{gardenPlaying=previous;}
    }

    private static void RunGardenCast(GardenerBoss b,OldMobSkill skill,string name,ClientMobAttackIntent intent,
        GardenerCue cue,long seq,double x,double y,bool prepare)
    {
        NoteClientAttackCommit(b,intent);
        RegisterClientNetworkAttackExecuted(b);
        TrySetClientMobAttackTarget(b,intent.TargetUserId,intent.AttackDir,forceRetarget:true);
        TryWakeMobForForcedSimulation(b);
        if(!TryResolveClientExecuteTargetEntity(b,intent.TargetUserId,out var target))return;
        // Guard only this authenticated opening/instant. Distinct casts of
        // the same original can be 16ms apart. Generic guards stay intact.
        var action=ClientAreaCompletion(b,name,false);
        if(prepare || GardenerCue.Immediate(name))
            clientCommittedArea.GetOrCreateValue(b).Skills[name]=new();
        else if(action.HasExecuted)return;

        b.aTarget=target;
        b.dir=intent.AttackDir;
        b.phase=cue.Phase;
        b.phaseName=cue.Phase switch
        {
            1=>new Phase.HoeFork(),2=>new Phase.HoeForkSickles(),
            3=>new Phase.HoeForkSicklesShovel(),_=>new Phase.HoeForkSicklesShovelPlant()
        };
        b.currentSpeed=cue.Speed;
        b.onCeiling=cue.Ceiling;
        if(name=="hoe")
        {
            b.plantAMush=cue.Plant;
            b.spawnCarn=cue.Carn;
            b.currentHoeNbHit=cue.HoeHits;
        }
        if(name=="pitchForkAtk")b.nbPitchFork=cue.ForkIndex;
        if(GardenerCue.Scaled(name))skill.speedMod=cue.Speed*(cue.FastHoe && !prepare ? 1.5 : 1);
        PlaceReplicaFeet(b,x,y);
        if(prepare)
        {
            if(skill.chargeF>0)skill.resetCharge();
            skill.resetCoolDown();
            bool armed=skill.prepareOnOwnerTarget(null,null) && skill.chargeF>0 && BindGardenArea(b,skill);
            if(armed && cue.FastHoe)skill.speedMod=cue.Speed*1.5;
            b.dir=intent.AttackDir;
#if TOGETHER_QA
            QaGarden("armed",b,name,seq,gardenPlaying?.Key??0,
                new {armed,skill.chargeF,slot=GardenSlot(skill,skill.chargeArea)});
#endif
            if(!armed && skill.chargeF>0)skill.resetCharge();
            return;
        }

        WithReplicaNativeEffectTransaction(b,()=>
        {
            if(GardenerCue.Immediate(name))
            {
                if(name=="wateringCan")
                {
                    RenderGardenWater(b,x,y,intent.AttackDir,cue.Spray,seq);
                    skill.removeAllAreas();
                    skill.addBelowRect(3,10,0,1,false);
                }
                // #4959 issues #4962 synchronously for both -1-charge
                // entries. There is no second dynOnChargeComplete here.
                ReplayHostCommittedFinish(skill,()=>skill.prepareOnOwnerTarget(null,null));
                if(name=="wateringCan")AnimateGardenWater(b);
                return;
            }
            skill.chargeF=0;
            if(!skill.attackAnimDone)
            {
                skill.attackAnimDone=true;
                // @29539 consumes index zero. An unmatched client mushroom
                // must never become a second, client-aimed explosive.
                if(name!=GardenThrowCue.Skill || b.mushes is {length:0})
                    skill.dynOnAttackAnim?.Invoke();
                skill.fxAnimStartF=skill.chargeMaxF;
            }
            InvokeOldSkillChargeComplete(skill);
            ReplayHostCommittedFinish(skill,()=>skill.execute(null));
        });
        lock(Sync)clientQueuedOldSkillMarkers.Remove(b);
    }

    private static bool BindGardenArea(GardenerBoss b,OldMobSkill skill)
    {
        if(gardenPlaying is not {} cast || !IsSameNativeEntity(cast.Boss,b) ||
           !ModEntry.SameNativeProxy(cast.Skill,skill))return true;
        int index=cast.Cue.Area-1;
        if(index<0){skill.chargeArea=null;return true;}
        if(index>=skill.areas.length || skill.areas.getDyn(index) is not dc.tool.Area a ||
           !IsSameNativeEntity(a.relativeTo,b))return false;
        skill.chargeArea=a;
        return true;
    }
}
