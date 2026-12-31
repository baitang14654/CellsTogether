using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int MedusaLookCooldown=1694498816;

    // An attack sequence is unique to one live actor on one seat. The head
    // animation runs independently and may consume intervening sequence IDs.
    private sealed record MedusaCast(NetNode Session,CombatSeat Seat,long Actor,int Id,int Uid,
        OldSkill Skill,int Stamp,double Frame,long At);
    private static readonly ConditionalWeakTable<Medusa,MedusaCast> activeMedusaCast=new();

    private static MedusaCast? LiveMedusaCast(Medusa m,OldSkill? skill)
    {
        if(!activeMedusaCast.TryGetValue(m,out var c) || !SameOriginalSkill(c.Skill,skill) ||
           m.__uid!=c.Uid || c.Session!=LobbySession.NetRef ||
           c.Session is not {IsAlive:true,DrivesCombat:true,LeadsResidentMotion:false} ||
           ModEntry.Instance is not {} mod || c.Actor!=mod.PassageRoom || mod.MedusaSeat(c.Session,m)!=c.Seat ||
           !SameNativeMobLevel(m._level,currentLevel) || !IsSameNativeEntity(m,ApiTryGetMobBySyncId(c.Id)) ||
           Environment.TickCount64-c.At is <0 or >6500 || m._level.ftime-c.Frame is not (>=0 and <=360))return null;
        return c;
    }

    private static int PublishMedusaStage(Medusa source,string raw,long seq,int fallback)
    {
        var m=MedusaKey(source);
        if(raw==MedusaStage.TailFinish)
        {
            if(LiveMedusaCast(m,m.tailWhipAtk) is not {} tail)return fallback;
            activeMedusaCast.Remove(m);
            return MedusaStage.Matches(tail.Stamp,seq,m._level.ftime-tail.Frame)?tail.Stamp:fallback;
        }
        var skill=raw==MedusaStage.Gaze?m.gorgonLookAtk:m.tailWhipAtk;
        activeMedusaCast.Remove(m);
        if(seq is <=0 or >int.MaxValue || skill==null || !IsSameNativeEntity(m,skill.owner) ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true,LeadsResidentMotion:false} n ||
           ModEntry.Instance is not {PassageRoom:>0} mod || mod.MedusaSeat(n,m) is not {} seat ||
           ApiTryGetSyncId(m) is not (>0 and var id) || !IsSameNativeEntity(m,ApiTryGetMobBySyncId(id)) ||
           !SameNativeMobLevel(m._level,currentLevel) ||
           (raw==MedusaStage.Gaze ? !HasMobCooldownKey(m,MedusaLookCooldown) : skill.chargeF<=0))return fallback;
        activeMedusaCast.Add(m,new(n,seat,mod.PassageRoom,id,m.__uid,skill,(int)seq,m._level.ftime,Environment.TickCount64));
        return raw==MedusaStage.TailPrepare?(int)seq:fallback;
    }

    private static void PublishMedusaEdge(Medusa m,MedusaCast cast,bool gaze)
    {
        if(!ReferenceEquals(cast,LiveMedusaCast(m,cast.Skill)))return;
        activeMedusaCast.Remove(m);
        var wire=gaze?MedusaStage.LookEnd(cast.Actor,cast.Seat.Epoch):MedusaStage.TailCancel(cast.Actor,cast.Seat.Epoch);
        TrySendHostMobAttack(m,wire,false,cast.Stamp,null,cast.Session.id);
#if TOGETHER_QA
        if(gaze)ModEntry.Instance?.QaMedusaCut(m,cast.Stamp,"owner");
        else ModEntry.Instance?.QaMedusaCancel(m,cast.Stamp);
#endif
    }

    private static void InstallMedusaEdges()
    {
        Hook_Medusa.medusaLookEnd+=(orig,source)=>
        {
            var m=MedusaKey(source);
            var gaze=LiveMedusaCast(m,m.gorgonLookAtk);
            orig(source);
            if(gaze!=null)PublishMedusaEdge(m,gaze,true);
        };
        Hook_OldSkill.interrupt+=(orig,skill)=>
        {
            if(skill.owner is not Medusa source || skill.chargeF<=0 ||
               !SameOriginalSkill(skill,source.tailWhipAtk) || LiveMedusaCast(MedusaKey(source),skill) is not {} tail)
            {orig(skill);return;}
            orig(skill);
            if(skill.chargeF<=0)PublishMedusaEdge(MedusaKey(source),tail,false);
        };
    }

    private static void CloseReplicaLook(Medusa m,MedusaReplay r)
    {
        // #12289 shortens the gaze to .3 s on a *local* petrification. Never
        // lengthen that interval or replay #12290 after the local timer ends.
        // If the owner ended first, retire the remaining timer before its next
        // local check. #12288 invokes this same callback once on expiry.
        if(r.Look<=0)return;
        r.Look=0;
        if(!HasMobCooldownKey(m,MedusaLookCooldown) || m.destroyed || m.__uid!=r.Uid ||
           m.spr==null || m.tw==null || m.sbFx==null || m._level?.fx==null ||
           !SameNativeMobLevel(m._level,currentLevel))return;
        RemoveMobCooldownKey(m,MedusaLookCooldown);
        if(!HasMobCooldownKey(m,MedusaLookCooldown))m.medusaLookEnd();
    }

    private static void ReceiveMedusaEdge(Medusa m,MedusaReplay r,MedusaStep step,long seq,int? stamp)
    {
        if(step==MedusaStep.TailCancel)
        {
            if(SameOriginalSkill(m.tailWhipAtk,r.Pending) && MedusaStage.Bound(r.Start,seq,stamp,
                m._level.ftime-r.StartFrame,Environment.TickCount64-r.StartTick))
            {
                StopMedusaCharge(m,r);
#if TOGETHER_QA
                ModEntry.Instance?.QaMedusaCancel(m,stamp.GetValueOrDefault());
#endif
            }
            return;
        }
        if(!MedusaStage.Bound(r.Look,seq,stamp,m._level.ftime-r.LookFrame,Environment.TickCount64-r.LookTick))return;
#if TOGETHER_QA
        bool local=HasMobCooldownKey(m,MedusaLookCooldown);
#endif
        CloseReplicaLook(m,r);
#if TOGETHER_QA
        ModEntry.Instance?.QaMedusaCut(m,stamp.GetValueOrDefault(),local?"closed":"alreadyEnded");
#endif
    }
}
