using System.Runtime.CompilerServices;
using dc.en;
using dc.en.gr;
using dc.en.mob.boss;
using dc.tool.skill;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class ThroneThrow(KingsHand hand,ThroneGrenades? pair,ThroneWindup? release=null)
    {
        internal readonly KingsHand Owner=hand;
        internal readonly ThroneGrenades? Replay=pair;
        internal readonly ThroneWindup? Release=release;
        internal BossGrenade? First,Second;
        internal int Count;
        internal double X,Y;
        internal int? Packed;
    }
    [ThreadStatic] private static ThroneThrow? throneThrow;

    private sealed class ThroneWindup(KingsHand h,OldMobSkill skill,NetNode net,CombatSeat seat,long actor,long seq,int remaining)
    {
        internal readonly int Id=ApiTryGetSyncId(h),Uid=h.__uid;
        internal readonly OldMobSkill Skill=skill;
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly long Actor=actor,Lease=net.MobLease(seat.Owner),Seq=seq;
        internal readonly double Frame=h._level.ftime;
        internal readonly int Remaining=remaining;
        internal readonly ReplicaMeleeAction Completion=new();
    }
    private static readonly ConditionalWeakTable<KingsHand,ThroneWindup> throneWindups=new();

    // @29690 can enqueue pairs much faster than the ordinary area
    // cooldown. Scope end-of-charge arbitration to the accepted prepare,
    // including when OldSkill.owner returns another managed proxy.
    private static ReplicaMeleeAction? GrenadeCompletion(KingsHand h)
    {
        if(throneThrow is {Release:{} live} e && IsSameNativeEntity(h,e.Owner))
            return live.Completion;
        return throneWindups.TryGetValue(ThroneKey(h),out var start)?start.Completion:null;
    }

    private static bool IsThroneGrenade(KingsHand hand,OldMobSkill skill)=>
        IsSameNativeEntity(hand,skill.owner) && skill.id?.ToString()=="grenade" &&
        SameOriginalSkill(skill,hand.getOldSkill("grenade".AsHaxeString()));

    private static readonly ConditionalWeakTable<KingsHand,ThroneThrow> pendingGrenades=new();

    private static void BindThronePair(KingsHand h,long seq,int? packed)
    {
        var key=ThroneKey(h);
        if(!pendingGrenades.TryGetValue(key,out var row))return;
        pendingGrenades.Remove(key);
        if(packed!=null && packed==row.Packed && row.Count==2 && IsSameNativeEntity(row.Owner,h))
            ModEntry.Instance?.TagThronePair(h,seq,row.First,row.Second);
    }

    private static int? CaptureThroneGrenades(KingsHand hand,Action native)
    {
        var prior=throneThrow;
        var row=throneThrow=new(hand,null);
        try
        {
            native();
            var key=ThroneKey(hand);
            pendingGrenades.Remove(key);
            if(row.Count!=2 || row.Packed==null)return null;
            pendingGrenades.Add(key,row);
            return row.Packed;
        }
        finally{throneThrow=prior;}
    }

    private static bool CurrentThroneGrenade(KingsHand h,ThroneWindup r)=>
        ThroneReady(h) && h.__uid==r.Uid && r.Id>0 && IsSameNativeEntity(h,ApiTryGetMobBySyncId(r.Id)) &&
        LobbySession.NetRef is {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} n &&
        n==r.Net && n.LocalSeat==r.Seat && r.Lease>0 && n.MobLease(r.Seat.Owner)==r.Lease &&
        r.Actor==ModEntry.Instance?.PassageRoom && !ModEntry.IsRecoveryBarrierBlocking(n) &&
        h._level.ftime-r.Frame is >=0 and <=240;

    private static void CancelThroneGrenade(KingsHand hand,ThroneWindup r)
    {
        throneWindups.Remove(hand);
        if(hand.destroyed || hand.__uid!=r.Uid || !IsSameNativeEntity(hand,r.Skill.owner))return;
        if(r.Skill.chargeF>0)
        {
            if(ThroneReady(hand))r.Skill.interrupt();
            else r.Skill.chargeF=0;
        }
        if(ThroneReady(hand) && hand.action is KHAction.KH_Grenade &&
           NativeBossActions.Throne(hand,0) is {} idle)hand.action=idle;
    }

    private static void ReceiveThroneGrenades(KingsHand source,ClientMobAttackIntent intent,long seq,double x,double y)
    {
        if(intent.RequiresTargetInArea || seq is <=0 or >int.MaxValue || intent.AttackDir is not (-1 or 1) ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} n ||
           ModEntry.Instance is not {PassageRoom:>0} mod || !ThroneReady(source) ||
           mod.ActiveThroneSeat(n,source) is not {Epoch:>0} seat || n.LocalSeat!=seat ||
           seat.Owner==n.id || !seat.Contains(intent.TargetUserId) || n.MobLease(seat.Owner)<=0)return;
        var h=ThroneKey(source);
        if(h.getOldSkill("grenade".AsHaxeString()) is not OldMobSkill skill || !IsThroneGrenade(h,skill) ||
           skill.infos?.props?.count is not int count || count is <1 or >16 || skill.chargeMaxF<=0 ||
           h._team==null || h._level.fx==null || h._level.map is not {} map ||
           !double.IsFinite(x) || !double.IsFinite(y) || x<0 || y<0 || x>=map.wid*24.0 || y>=map.hei*24.0 ||
           Math.Abs(x-GetWorldX(h))>480 || Math.Abs(y-GetWorldY(h))>240)return;
#if TOGETHER_QA
        Serilog.Log.Information("[ThroneGateQA] seq={Seq} key={Skill} charge={Charge} data={Code} active={Ready}",
            seq,intent.SkillId,skill.chargeF,intent.Data,skill.active);
#endif
        bool preparing=intent.SkillId=="@oldprep:grenade";
        throneWindups.TryGetValue(h,out var previous);
        if(previous!=null && !CurrentThroneGrenade(h,previous))
        {CancelThroneGrenade(h,previous);previous=null;}
        if(previous!=null && previous.Seq>=seq)return;
        ThroneGrenades pair=default;
        int remaining=intent.Data??0;
        if(preparing)
        {
            if(remaining<0 || remaining>=count)return;
            if(previous!=null)CancelThroneGrenade(h,previous);
        }
        else if(intent.SkillId!="@oldcc:grenade" || previous==null ||
                !SameOriginalSkill(skill,previous.Skill) || previous.Completion.HasExecuted ||
                previous.Completion.IsExpired(Environment.TickCount64) ||
                !ThroneGrenades.Follows(previous.Seq,seq,h._level.ftime-previous.Frame) ||
                !ThroneGrenades.Read(intent.Data,map.wid,map.hei,(int)(x/24),(int)(y/24),out pair))return;
        if(!TryResolveClientExecuteTargetEntity(h,intent.TargetUserId,out var target))return;
        try
        {
            if(preparing && clientCommittedArea.TryGetValue(h,out var book))
                book.Skills.Remove("grenade");
            RegisterClientNetworkAttackExecuted(h);
            TryWakeMobForForcedSimulation(h);
            PlaceReplicaFeet(h,x,y);
            // The finish payload is geometry. Only #10502's original
            // countdown can be passed to #29690 as OldSkill.data.
            NoteClientAttackCommit(h,new(intent.SkillId,false,preparing?remaining:null,intent.TargetUserId,intent.AttackDir));
            h.aTarget=target;
            h.dir=intent.AttackDir;
            if(preparing)
            {
                if(NativeBossActions.Throne(h,6) is not {} grenade)return;
                var start=new ThroneWindup(h,skill,n,seat,mod.PassageRoom,seq,remaining);
                throneWindups.Add(h,start);
                h.action=grenade;
                // #1515. A queued local copy of a previous throw can
                // still have a positive charge. Only this new validated
                // host windup is allowed to own the next pair.
                skill.chargeF=0;
                skill.coolDownF=0;
                bool ready=skill.prepare(remaining) && skill.chargeF>0;
#if TOGETHER_QA
                Serilog.Log.Information("[ThroneGateQA] seq={Seq} prepared={Ok} charge={Charge}",seq,ready,skill.chargeF);
#endif
                if(!ready)CancelThroneGrenade(h,start);
                return;
            }
            throneWindups.Remove(h);
            var prior=throneThrow;
            var launch=throneThrow=new(h,pair,previous);
#if TOGETHER_QA
            Serilog.Log.Information("[ThroneGateQA] seq={Seq} release={From} charge={Charge}",seq,previous!.Seq,skill.chargeF);
#endif
            try
            {
                WithReplicaNativeEffectTransaction(h,()=>
                {
                    // A local pose correction can clear chargeF. The
                    // ordered prepare and validated cast above own the
                    // completion. Never re-prepare or queue a second throw.
                    skill.data=previous!.Remaining;
                    skill.chargeF=0;
                    InvokeOldSkillChargeComplete(skill);
                    ReplayHostCommittedFinish(skill,()=>skill.execute(null));
                });
            }
            finally{throneThrow=prior;}
            if(launch.Count==2)mod.TagThronePair(h,seq,launch.First,launch.Second);
            lock(Sync)clientQueuedOldSkillMarkers.Remove(h);
        }
        catch(Exception ex)
        {
            if(throneWindups.TryGetValue(h,out var active))CancelThroneGrenade(h,active);
            HandleClientSkillReplayException(h,skill,"KingsHand.grenade",ex);
        }
    }

    private static void InstallThroneGrenades()
    {
        Hook_Grenade.throwUsingFakePhysics+=(orig,g,x,y)=>
        {
            if(throneThrow is not {} row || g is not BossGrenade || !IsSameNativeEntity(g.parent,row.Owner) ||
               !SameNativeMobLevel(g._level,row.Owner._level)){orig(g,x,y);return;}
            int slot=++row.Count;
            if(row.Replay is {} pair)
            {
                if(slot==1){x=pair.X;y=pair.Y;}
                if(slot==2){x=pair.NextX;y=pair.NextY;}
            }
            else if(slot==1){row.X=x;row.Y=y;}
            else if(slot==2)row.Packed=ThroneGrenades.Pack(row.X,row.Y,x,y);
            orig(g,x,y);
            if(slot==1)row.First=(BossGrenade)g;
            if(slot==2)row.Second=(BossGrenade)g;
#if TOGETHER_QA
            ModEntry.Instance?.QaThroneGrenade(row.Owner,g,slot,row.Replay!=null);
#endif
        };
        Hook_KingsHand.fixedUpdate+=(orig,boss)=>
        {
            var h=ThroneKey(boss);
            if(throneWindups.TryGetValue(h,out var r) && !CurrentThroneGrenade(h,r))
                CancelThroneGrenade(h,r);
            orig(boss);
        };
        Hook_KingsHand.dispose+=(orig,boss)=>
        {
            var h=ThroneKey(boss);
            if(throneWindups.TryGetValue(h,out var r))CancelThroneGrenade(h,r);
            orig(boss);
        };
        Hook_KingsHand.grenadeExplosion+=(orig,h,info,g,feedback)=>
        {
            if(g is BossGrenade body)ModEntry.Instance?.AlignThroneBlast(h,body);
            orig(h,info,g,feedback);
#if TOGETHER_QA
            if(g is BossGrenade)ModEntry.Instance?.QaThroneExplosion(h,g,feedback);
#endif
        };
    }
}
