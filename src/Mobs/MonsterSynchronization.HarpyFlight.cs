using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.tool.skill;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class HarpyCast(Harpy actor,NetNode net,CombatSeat seat,int id,int open)
    {
        internal readonly Harpy Actor=actor;
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Lease=net.MobLease(seat.Owner),Started=Environment.TickCount64;
        internal readonly int Id=id,Open=open,Uid=actor.__uid,Generation=s_levelIdentityGeneration;
        internal long Last=open;
        internal bool Drew,Released;
        internal int Peer,Dir,Key;
        internal HarpyFlightCue? Aim;
#if TOGETHER_QA
        internal bool Moved;
#endif
    }

    private static readonly ConditionalWeakTable<Harpy,HarpyCast> harpyFlights=new();
    [ThreadStatic] private static HarpyCast? previewingHarpy,releasingHarpy;

    private static bool BeastAllySeat(dc.en.Mob h,NetNode n,CombatSeat seat) =>
        n==LobbySession.NetRef && n.IsAlive && n.HasRemote && !n.LeadsResidentMotion &&
        LobbySession._inActualRun && !ModEntry.IsRecoveryBarrierBlocking(n) &&
        seat is {MotionOwner:0,Epoch:>0,Count:>=2} && seat==ModEntry.Instance?.BeastShotSeat(n,h) &&
        seat.Contains(n.id) && seat.Contains(seat.Owner) && n.MobLease(seat.Owner)>0 &&
        n.DrivesCombat==(seat.Owner==n.id) && seat.World.Map=="DookuArena" &&
        h is {destroyed:false,life:>0,_level:{destroyed:false,fx:not null} level} &&
        level.map?.id?.ToString()=="DookuArena" && SameNativeMobLevel(level,currentLevel) &&
        seat.World.SameGrid(ModEntry.CurrentNativeWorld(level)) && !HasResidentBranchPresentation(h);

    private static Harpy? FlightActor(Harpy h) =>
        ApiTryGetSyncId(h) is >0 and var id && ApiTryGetMobBySyncId(id) is Harpy live &&
        IsSameNativeEntity(h,live)?live:null;

    // The first #20269 can precede the summon gaining its on-screen
    // state. Only promote a fully initialized member of this fight. The
    // normal owner, target and cull checks still apply to the execution.
    private static void WakeBeastArrival(Harpy h,ClientMobAttackIntent i,long seq)
    {
        if(seq<=0 || i.SkillId!="@oldexec:flee" || i.RequiresTargetInArea ||
           i.AttackDir is not (-1 or 1) || !h.initDone || h.destroyed || h.life<=0 ||
           h.cd?.fastCheck==null || h.spr is not {destroyed:false,_animManager:not null} || h.move==null ||
           LobbySession.NetRef is not {DrivesCombat:false} n ||
           ModEntry.Instance?.BeastShotSeat(n,h) is not {} seat || !BeastAllySeat(h,n,seat) ||
           !seat.Contains(i.TargetUserId) || FlightActor(h)==null ||
           ModEntry.me is not {destroyed:false,life:>0} player || !SameNativeMobLevel(h._level,player._level) ||
           !BeastFieldSkill(h,"flee",out _) || !TryResolveClientExecuteTargetEntity(h,i.TargetUserId,out _))return;
        PromoteMobToSyncVisibleState(h);
    }

    private static bool LiveHarpy(Harpy h,HarpyCast f)=>
        BeastAllySeat(h,f.Net,f.Seat) && f.Generation==s_levelIdentityGeneration &&
        f.Net.MobLease(f.Seat.Owner)==f.Lease && Environment.TickCount64-f.Started is >=0 and <12000 &&
        h.__uid==f.Uid && ApiTryGetSyncId(h)==f.Id && IsSameNativeEntity(h,f.Actor);

    private static HarpyCast? BeginHarpyFlight(Harpy h,long seq,int peer,int dir,bool host)
    {
        if(LobbySession.NetRef is not {} net || net.DrivesCombat!=host ||
           ModEntry.Instance?.BeastShotSeat(net,h) is not {} seat || !BeastAllySeat(h,net,seat) || !seat.Contains(peer) || dir is not (-1 or 1) ||
           HarpyFlightCue.Prepare(seq)==0 || FlightActor(h) is not {} live)return null;
        var cast=new HarpyCast(live,net,seat,ApiTryGetSyncId(live),(int)seq){Peer=peer,Dir=dir};
        harpyFlights.AddOrUpdate(live,cast);
#if TOGETHER_QA
        QaHarpyFlight(h,cast,"start",new {key=HarpyFlightCue.Prepare(seq)});
#endif
        return cast;
    }

    private static HarpyCast? PendingHarpy(Harpy h) =>
        h._level?.map?.id?.ToString()=="DookuArena" && FlightActor(h) is {} live &&
        harpyFlights.TryGetValue(live,out var f) && !f.Released &&
        LiveHarpy(h,f)?f:null;

    private static int SendHarpyFlight(Harpy h,string skill,long seq,int peer,int dir,int data)
    {
        if(h._level?.map?.id?.ToString()!="DookuArena")return data;
        if(skill==HarpyFlightCue.Start)
        {
            if(FlightActor(h) is {} previous)harpyFlights.Remove(previous);
            return data==0 && BeginHarpyFlight(h,seq,peer,dir,true)!=null?HarpyFlightCue.Prepare(seq):data;
        }
        if(PendingHarpy(h) is not {} f || !f.Net.DrivesCombat || !f.Seat.Contains(peer) ||
           dir is not (-1 or 1) || seq<=f.Last)return data;
        int key=skill==HarpyFlightCue.Aim?data:HarpyFlightCue.Pack(f.Open,h.chargeAng,h.side);
        if(!HarpyFlightCue.Read(key,f.Open,f.Last,seq,out var cue))return data;
        if(skill==HarpyFlightCue.End && (data!=0 || !h.charging || h.remainingDist<=0))return data;
        f.Peer=peer;f.Dir=dir;f.Key=key;f.Last=seq;f.Aim=cue;
        f.Released=skill==HarpyFlightCue.End;
#if TOGETHER_QA
        QaHarpyFlight(h,f,f.Released?"release":"aim",new {key});
#endif
        return key;
    }

    private static void InstallHarpyFlight()
    {
        // @28095 uses #1043's one-shot timer. Do not consume another
        // local target position once the cast has an authoritative start.
        Hook_Harpy.decideChargeAng+=(orig,h)=>
        {
            if(PendingHarpy(h) is not {} f){orig(h);return;}
            if(!f.Net.DrivesCombat)return;
            var previous=previewingHarpy;
            previewingHarpy=f;
            try {orig(h);}
            finally {previewingHarpy=previous;}
            if(!f.Drew || f.Aim!=null || !LiveHarpy(h,f) || !MayPublishAttack(f.Net,h))return;
            int key=HarpyFlightCue.Pack(f.Open,h.chargeAng,h.dir);
            if(key>0)TrySendHostMobAttack(h,HarpyFlightCue.Aim,false,key,h.aTarget);
        };
        dc.Hook_Fx.linePreview+=(orig,fx,x,y,angle,length,seconds,color,delay,keep)=>
        {
            orig(fx,x,y,angle,length,seconds,color,delay,keep);
            if(previewingHarpy is not {} f || f.Drew || f.Actor.destroyed ||
               !ModEntry.SameNativeProxy(fx,f.Actor._level?.fx) || length!=240 || Math.Abs(seconds-.3)>.000001 ||
               color!=12877850 || Math.Abs(angle-f.Actor.chargeAng)>.000001 ||
               Math.Abs(x-GetWorldX(f.Actor))>.001 ||
               Math.Abs(y-(GetWorldY(f.Actor)-f.Actor.hei*.5))>.001)return;
            f.Drew=true;
#if TOGETHER_QA
            QaHarpyFlight(f.Actor,f,"line",new {x,y,angle,length,seconds,color});
#endif
        };
#if TOGETHER_QA
        InstallQaHarpyFlight();
#endif
    }

    private static bool ReceiveHarpyFlight(Harpy h,ClientMobAttackIntent i,long seq)
    {
        string skill=i.SkillId;
        if(skill is not (HarpyFlightCue.Start or HarpyFlightCue.Aim or HarpyFlightCue.End))return false;
        if(h._level?.map?.id?.ToString()!="DookuArena")return skill==HarpyFlightCue.Aim;
        if(i.Data is null or 0)
        {
            if(skill==HarpyFlightCue.Start && FlightActor(h) is {} live)harpyFlights.Remove(live);
            return skill==HarpyFlightCue.Aim;
        }
        if(i.RequiresTargetInArea || i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1) ||
           seq<=0 || !IsClient(LobbySession.NetRef) || IsMobCulledLocally(h))return true;
        var clean=new ClientMobAttackIntent(skill,false,null,i.TargetUserId,i.AttackDir);
        if(skill==HarpyFlightCue.Start)
        {
            if(i.Data!=HarpyFlightCue.Prepare(seq) ||
               BeginHarpyFlight(h,seq,i.TargetUserId,i.AttackDir,false)==null)return true;
            NoteClientAttackCommit(h,clean);
            ProcessClientOldSkillPrepare(h,"charge",clean);
            return true;
        }
        if(PendingHarpy(h) is not {} f || f.Net.DrivesCombat || !f.Seat.Contains(i.TargetUserId) ||
           !HarpyFlightCue.Read(i.Data,f.Open,f.Last,seq,out var cue) ||
           !TryResolveClientExecuteTargetEntity(h,i.TargetUserId,out var target) || target==null)return true;
        if(skill==HarpyFlightCue.Aim && (f.Drew || cue.Facing!=i.AttackDir || cue.Side!=cue.Facing))return true;
        if(f.Aim is {} seen && seen.Angle!=cue.Angle)return true;
        f.Aim=cue;f.Peer=i.TargetUserId;f.Dir=i.AttackDir;f.Key=i.Data.Value;f.Last=seq;
        if(skill==HarpyFlightCue.Aim)
        {
            // The same #20267 line follows the actual local centre.
            h.aTarget=target;h.dir=cue.Facing;h.chargeAng=cue.Angle;
            var prior=previewingHarpy;
            previewingHarpy=f;
            try {h._level.fx.linePreview(GetWorldX(h),GetWorldY(h)-h.hei*.5,cue.Angle,
                    240,.3,12877850,null,Ref<bool>.Null);}
            finally {previewingHarpy=prior;}
#if TOGETHER_QA
            QaHarpyFlight(h,f,"aim",new {key=f.Key});
#endif
            return true;
        }
        NoteClientAttackCommit(h,clean);
        var previous=releasingHarpy;
        releasingHarpy=f;
        try {ProcessClientOldSkillExecute(h,"charge",clean,seq);}
        finally {releasingHarpy=previous;}
        return true;
    }

    private static bool ReleaseHarpyFlight(Harpy h,HarpyCast f,ClientMobAttackIntent i,
        dc.Entity? target,OldMobSkill skill)
    {
        // @28096 reads side from aTarget but never recalculates chargeAng.
        // Restore the exact side after that callback, before #20281 drives
        // movement. Keep native speed, distance, slow and collision rules.
        if(f.Released || f.Aim is not {} cue || !LiveHarpy(h,f) || target==null ||
           i.TargetUserId!=f.Peer || i.AttackDir!=f.Dir || !SameNativeMobLevel(h._level,target._level))return false;
        h.aTarget=target;h.dir=i.AttackDir;h.chargeAng=cue.Angle;
        InvokeOldSkillChargeComplete(skill);
        if(h.destroyed || !h.charging || h.remainingDist<=0)return false;
        h.side=cue.Side;
        f.Released=true;
#if TOGETHER_QA
        QaHarpyFlight(h,f,"release",new {key=f.Key});
#endif
        return true;
    }
}
