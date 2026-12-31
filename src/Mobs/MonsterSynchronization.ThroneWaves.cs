using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool.skill;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #10510 -> plain OldSkill @29700-02 -> #10509. Only the simulator
    // rolls #10479 and #10488. Runtime monsters then take the ordinary
    // MOBREG+MOBSTATE route, including the elite flag and their own net IDs.
    private sealed class ThroneVisit(KingsHand hand,NetNode net,CombatSeat seat,ThroneWave cue,long seq)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat Seat=seat;
        internal readonly ThroneWave Cue=cue;
        internal readonly long Lease=net.MobLease(seat.Owner);
        internal readonly int Id=ApiTryGetSyncId(hand),Uid=hand.__uid;
        internal readonly double Frame=hand._level.ftime;
        internal readonly bool Gravity=hand.hasGravity;
        internal long Seq=seq;
        internal int Stage;
    }

    private static readonly ConditionalWeakTable<KingsHand,ThroneVisit> throneVisits=new();
    [ThreadStatic] private static KingsHand? replayThroneWave;

    private static KingsHand ThroneKey(KingsHand hand) =>
        ApiTryGetMobBySyncId(ApiTryGetSyncId(hand)) is KingsHand key && IsSameNativeEntity(hand,key)?key:hand;

    private static bool ThroneReady(KingsHand hand) =>
        hand is {destroyed:false,life:>0,playZone:{wid:>0},spr:{destroyed:false},cd:{},delayer:{},
            _level:{destroyed:false,map:{}} level} && SameNativeMobLevel(level,currentLevel) &&
        IsSameNativeEntity(level.boss,hand);

    private static ThroneWave? ThroneWaveFor(KingsHand hand,NetNode? net)
    {
        if(net is not {IsAlive:true,DrivesCombat:true} || !ThroneReady(hand) ||
           hand.combatPhase is not (0 or 1) || ModEntry.Instance is not {PassageRoom:>0} mod ||
           mod.ActiveThroneSeat(net,hand) is not {} seat || seat.Owner!=net.id)return null;
        return new(hand.combatPhase,mod.PassageRoom,seat.Epoch);
    }

    private static bool ReplicaThroneWave(KingsHand hand) =>
        LobbySession.NetRef is {IsAlive:true,DrivesCombat:false} n && ThroneReady(hand) &&
        ModEntry.Instance?.ActiveThroneSeat(n,hand)!=null;

    private static bool CurrentThroneVisit(KingsHand hand,ThroneVisit visit) =>
        !hand.destroyed && hand.life>0 && hand.__uid==visit.Uid && visit.Net==LobbySession.NetRef &&
        !visit.Net.DrivesCombat && visit.Lease>0 && visit.Net.MobLease(visit.Seat.Owner)==visit.Lease &&
        IsSameNativeEntity(hand,ApiTryGetMobBySyncId(visit.Id)) && SameNativeMobLevel(hand._level,currentLevel) &&
        ModEntry.Instance is {} mod && visit.Cue.Actor==mod.PassageRoom &&
        mod.ActiveThroneSeat(visit.Net,hand)==visit.Seat &&
        hand._level.ftime-visit.Frame is >=0 and <=7200;

    private static void CancelThroneVisit(KingsHand hand,ThroneVisit visit)
    {
        throneVisits.Remove(hand);
        if(!ThroneReady(hand) || hand.__uid!=visit.Uid || visit.Net!=LobbySession.NetRef ||
           visit.Net.DrivesCombat)return;
        if(visit.Stage==1 && hand.getOldSkill("castElites".AsHaxeString()) is {chargeF:>0} skill)
            skill.interrupt();
        if(visit.Stage>=1)hand.hasGravity=visit.Gravity;
        if(visit.Stage==2)hand.setTopFloorState(false);
        if(hand.action is KHAction.KH_OutOfCombat or KHAction.KH_NextPhase)hand.resetAction();
    }

    private static void ReceiveThroneWave(KingsHand source,string edge,int? data,bool area,int peer,long seq)
    {
        if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false} n || !ThroneReady(source) ||
           ModEntry.Instance is not {} mod || mod.ActiveThroneSeat(n,source) is not {} seat ||
           !ThroneWave.Read(edge,data,area,peer,seq,mod.PassageRoom,seat,n.id,out var cue,out int stage))return;
        var hand=ThroneKey(source);
        if(hand.getOldSkill("castElites".AsHaxeString()) is not {} skill || skill is OldMobSkill ||
           skill.owner is not KingsHand owner || !IsSameNativeEntity(owner,hand) ||
           skill.id?.ToString()!="castElites")return;
        throneVisits.TryGetValue(hand,out var visit);
        if(visit!=null && !CurrentThroneVisit(hand,visit))
        {
            CancelThroneVisit(hand,visit);
            visit=null;
        }
        if(stage==0)
        {
            if(visit!=null || hand.combatPhase!=cue.Phase)return;
            visit=new(hand,n,seat,cue,seq);
            throneVisits.Add(hand,visit);
        }
        else if(visit==null || !visit.Cue.Allows(cue,visit.Stage,stage,hand.combatPhase,visit.Seq,seq))
        {
            // Missing prepare or execute must not strand a raised replica.
            // Release only our matching windup. Never invent a summon.
            if(stage==3 && visit!=null && visit.Cue==cue && visit.Seq<seq && visit.Stage<2)
                CancelThroneVisit(hand,visit);
            return;
        }

        var previous=replayThroneWave;
        replayThroneWave=hand;
        visit.Seq=seq;
        visit.Stage=stage;
        try
        {
            TryWakeMobForForcedSimulation(hand);
            if(stage==0)hand.nextPhase();
            else if(stage==1)
            {
                RegisterClientNetworkAttackExecuted(hand);
                if(!skill.prepare(null))CancelThroneVisit(hand,visit);
            }
            else if(stage==2)
            {
                RegisterClientNetworkAttackExecuted(hand);
                ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            }
            else
            {
                // An earlier MOBSTATE can already carry the post-increment
                // phase. #10509 must still run its native gravity, floor,
                // landing animation, sound and first-wave timer transition.
                hand.combatPhase=cue.Phase;
                hand.onElitesDone();
                throneVisits.Remove(hand);
            }
        }
        catch(Exception ex)
        {
            CancelThroneVisit(hand,visit);
            HandleClientSkillReplayException(hand,skill,"KingsHand.castElites",ex);
        }
        finally{replayThroneWave=previous;}
    }

    private static void InstallThroneWaves()
    {
        InstallThroneGrenades();
        Hook_KingsHand.nextPhase+=(orig,hand)=>
        {
            bool echo=IsSameNativeEntity(hand,replayThroneWave);
            if(!echo && ReplicaThroneWave(hand))return;
            orig(hand);
#if TOGETHER_QA
            ModEntry.Instance?.QaThroneWave(hand,"rise",echo);
#endif
            if(!echo && LobbySession.NetRef is {} n && ThroneWaveFor(hand,n) is {} cue)
                TrySendHostMobAttack(hand,cue.Edge(false),false,cue.Code,null,n.id);
        };
        Hook_KingsHand.doActionAi+=(orig,hand)=>
        {
            // The local class bucket is briefly empty while MOBREG arrives.
            // Never use #10502 pc1812 to end the replica's wave early.
            if(hand.action is (KHAction.KH_OutOfCombat or KHAction.KH_NextPhase) && ReplicaThroneWave(hand))return;
            orig(hand);
        };
        Hook_KingsHand.createAllies+=(orig,hand)=>
        {
            bool echo=IsSameNativeEntity(hand,replayThroneWave);
            if(!echo && !ReplicaThroneWave(hand))orig(hand);
#if TOGETHER_QA
            ModEntry.Instance?.QaThroneWave(hand,"summon",echo);
#endif
        };
        Hook_KingsHand.onElitesDone+=(orig,hand)=>
        {
            bool echo=IsSameNativeEntity(hand,replayThroneWave);
            if(!echo && ReplicaThroneWave(hand))return;
            var n=LobbySession.NetRef;
            var marker=echo?null:ThroneWaveFor(hand,n);
            orig(hand);
#if TOGETHER_QA
            ModEntry.Instance?.QaThroneWave(hand,"land",echo);
#endif
            if(n!=null && marker is {} cue && !hand.destroyed && hand.combatPhase==cue.Phase+1)
                TrySendHostMobAttack(hand,cue.Edge(true),false,cue.Code,null,n.id);
        };
        Hook_KingsHand.fixedUpdate+=(orig,hand)=>
        {
            var key=ThroneKey(hand);
            if(throneVisits.TryGetValue(key,out var visit) && !CurrentThroneVisit(key,visit))
                CancelThroneVisit(key,visit);
            orig(hand);
#if TOGETHER_QA
            if(!hand.destroyed)ModEntry.Instance?.QaThroneRoster(hand);
#endif
        };
        Hook_KingsHand.dispose+=(orig,hand)=>
        {
            throneVisits.Remove(ThroneKey(hand));
            orig(hand);
        };
#if TOGETHER_QA
        Hook_KingsHand.createAlly+=(orig,hand,k,marker,elite)=>
        {
            var body=orig(hand,k,marker,elite);
            if(body!=null)ModEntry.Instance?.QaThroneAlly(hand,body,k?.ToString(),marker?.ToString(),elite??false);
            return body!;
        };
#endif
    }
}
