using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Keep the skill alive for the duration of its windup. A native object
    // can otherwise be re-wrapped between prepare and execute.
    private sealed record PendingGrab(NetNode Net,OldMobSkill Skill,GrabWindup Aim,Entity? Body);
    private static readonly ConditionalWeakTable<Mob,PendingGrab> pendingGrabs=new();

    private static bool TargetedGrab(Mob m,string id)=>
        m is Dooku && id=="grab" || m is Queen && id=="grabHero";

    private static int BeginGrab(NetNode n,Mob m,OldMobSkill skill,Entity? body)
    {
        if(TryGetHybridHeroProbeGhost(body,out var ghost))body=ghost;
        int id=ResolveHostTargetUserId(body,n.id);
        if(!IsNamedCombatParticipant(m,body,n,id))id=0;
        int level=TryGetCurrentLevelIdentityToken(out var floor)?floor:0;
        var aim=new GrabWindup(id,n.MobLease(id),level,m.__uid,GetCurrentFrame(m));
        pendingGrabs.Remove(m);
        pendingGrabs.Add(m,new(n,skill,aim,body));
        return id;
    }

    private static int FinishGrab(NetNode n,Mob m,OldMobSkill skill,out Entity? target)
    {
        target=null;
        if(!pendingGrabs.TryGetValue(m,out var claim))return 0;
        pendingGrabs.Remove(m);
        if(claim.Net!=n || !ModEntry.SameNativeProxy(claim.Skill,skill) ||
           !TryGetCurrentLevelIdentityToken(out int floor))return 0;
        var actor=claim.Aim.Actor;
        var live=ResolveHostPlayerCombatEntity(actor);
        bool same=IsSameNativeEntity(live,claim.Body);
        int id=claim.Aim.Resolve(n.MobLease(actor),floor,m.__uid,GetCurrentFrame(m),same,
            same && IsNamedCombatParticipant(m,live,n,actor));
        if(id!=0)target=live;
#if TOGETHER_QA
        Serilog.Log.Information("[GrabAimQA] name={Name} actor={Aim} final={Peer} same={Live} frames={Frames:0.00}",
            skill.id,actor,id,same,GetCurrentFrame(m)-claim.Aim.Start);
#endif
        return id;
    }

    // This only applies inside the ordered finish of a missed hand attack.
    // Both native callbacks (#29302 and #29902) safely return after their
    // release sound on a null nemesis, without querying a replacement Hero.
    private static bool ReplicaEmptyGrab(Mob m,string id) =>
        m is Dooku && id=="grab" && replayGrab is {Target:0} d && IsSameNativeEntity(m,d.Boss) ||
        m is Queen && id=="grabHero" && queenReplay is {Target:0} q && IsSameNativeEntity(m,q.Boss);
}
