using dc.en;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static readonly Dictionary<int,long> residentMotionAt=[];
    private static readonly List<NetNode.MobMoveSnapshot> residentMoves=[];
#if TOGETHER_QA
    internal static string ResidentView(Mob m) =>
        $"verified={HasVerifiedResidentMob(m)} localAi={HasResidentBranchPresentation(m)} held={clientAiLockedMobs.TryGetValue(m,out _)} cd={m.getAiLockS():F2} out={m.isOutOfGame} on={m.isOnScreen} queued={HasLocalQueuedOrChargingSkill(m)} hidden={m.hidden} sleeping={m.hasAffect(33)} target={m.aTarget?.GetType().Name}";
#endif
    private static long nextResidentMove;
    private static int residentCursor;

    // A parked Level cannot advance decisions. Bind only actors that have
    // already appeared on its host-signed roster. A broken downstream
    // link releases the replica back to local behaviour, not a frozen mob.
    private static bool IsResidentFollower(NetNode? n) =>
        n is {IsAlive:true,IsHost:false,LocalSeat:{MotionOwner:>0} s} && s.MotionOwner!=n.id;

    internal static bool HasResidentBranchPresentation(Mob? m)
    {
        if(!HasVerifiedResidentMob(m))return false;
        return !IsResidentFollower(LobbySession.NetRef) || !TryGetMobSyncId(m!,out var id) ||
            !residentMotionAt.TryGetValue(id,out long at) || Environment.TickCount64-at>1200;
    }

    private static bool MayPublishAttack(NetNode? n,Mob? m) =>
        IsHost(n) || n is {IsAlive:true,LeadsResidentMotion:true} && HasVerifiedResidentMob(m);

    internal static void ChangeResidentMotion(NetNode n,CombatSeat? prior,CombatSeat? next)
    {
        nextResidentMove=0;
        residentCursor=0;
        residentMotionAt.Clear();
        if(!n.LeadsEnemyActions)
            foreach(var player in ModEntry.clients)
                if(player!=null)ReleaseHybridPosition(player);
        if(!SameNativeMobLevel(currentLevel,residentPresentationLevel) || residentWireSession!=n)return;
        lock(Sync)
        {
            foreach(int id in residentPresentationIds)
            {
                clientLastAcceptedHostPositionFrameBySyncId.Remove(id);
                if(!IdToMob.TryGetValue(id,out var m) || m.destroyed)continue;
                clientMobTargets.Remove(m);
                clientTargetLease.Remove(m);
                clientCachedAttackTargetByMob.Remove(m);
                clientActiveNetworkAttackMobs.Remove(m);
                clientNetworkAttackStartFrame.Remove(m);
                clientQueuedOldSkillMarkers.Remove(m);
                clientCommittedSwing.Remove(m);
                clientCommittedArea.Remove(m);
                hostCommittedSwing.Remove(m);
                contactNotices.Remove(m);
#if TOGETHER_QA
                if(m.elite)Log.Information("[RelayQA] Before motion {Id} {Before}",id,ResidentView(m));
#endif
                if(n.LeadsResidentMotion || next?.MotionOwner==0)TryUnlockClientMobAiAuthority(m);
#if TOGETHER_QA
                if(m.elite)Log.Information("[RelayQA] After motion {Id} {After}",id,ResidentView(m));
#endif
            }
        }
        Log.Information("[Relay] Resident motion {From}->{To} gen={Gen} epoch={Epoch}",
            prior?.MotionOwner??0,next?.MotionOwner??0,residentPresentationGeneration,next?.Epoch);
    }

    private static void TickResidentMotion(NetNode n,long now)
    {
        if(!n.LeadsResidentMotion || now<nextResidentMove || n.LocalSeat is not {} seat ||
            residentWireSession!=n || now>residentPresentationUntil || IsSyncQuiescedForTransition() ||
            seat.World.Generation!=residentPresentationGeneration || residentPresentationIds.Count==0 ||
            !SameNativeMobLevel(residentPresentationLevel,currentLevel))return;
        nextResidentMove=now+33;
        residentMoves.Clear();
        // Keep the packet count proportional to active encounters. Rotate a
        // bounded subset of distant actors for guests outside this viewport.
        int index=0,pass=residentCursor++ & 7;
        foreach(int id in residentPresentationIds)
        {
            if(!IdToMob.TryGetValue(id,out var m) || m.destroyed || m.life<=0 ||
                !SameNativeMobLevel(m._level,currentLevel))continue;
            if(!m.elite && !m.isOnScreen && m.aTarget==null && (index++ & 7)!=pass)continue;
            double x=GetWorldX(m),y=GetWorldY(m);
            if(!double.IsFinite(x) || !double.IsFinite(y))continue;
            int target=ResolveHostTargetUserId(m.aTarget,n.id);
            residentMoves.Add(new(id,x,y,NormalizeDir(m.dir),BuildAnimPayload(m),residentPresentationGeneration,
                GetCurrentFrame(m),m.dx+m.bdx,m.dy+m.bdy,seat.Contains(target)?target:0));
        }
        if(residentMoves.Count!=0)n.SendMobMoves(residentMoves);
        residentMoves.Clear();
    }

    // A parked host sends no target keyframes. Carry a two-byte idle
    // focus hint so followers need not wait until the next skill. Do not
    // cancel a local charge, publish threat or touch a native cooldown.
    private static void ApplyResidentFocus(Mob m,int peer)
    {
        if(peer==0 || LobbySession.NetRef?.LocalSeat is not {MotionOwner:>0} seat ||
           !seat.Contains(peer) || HasLocalQueuedOrChargingSkill(m) ||
           !TryResolveClientDirectPlayerCombatTarget(m,peer,out var player) ||
           IsSameNativeEntity(m.aTarget,player) || !SameThreatRoom(m,player))return;
        m.aTarget=player;
    }

    // Called under Sync on the game thread. Motion never carries a roster,
    // creates an entity, changes HP or confirms a death.
    private static bool AcceptResidentAction(Mob? m,int id,int generation)
    {
        var n=LobbySession.NetRef;
        if(n?.LocalSeat is not { MotionOwner:>0 } seat)return true;
        if(!IsResidentFollower(n) || generation!=seat.World.Generation || m==null ||
            !residentPresentationIds.Contains(id) || !HasVerifiedResidentMob(m))return false;
        long now=Environment.TickCount64;
        if(!residentMotionAt.TryGetValue(id,out long prior) || now-prior>1200)
        {
            clientLastAcceptedHostPositionFrameBySyncId.Remove(id);
            clientMobTargets[m]=new ClientMobState(GetWorldX(m),GetWorldY(m),NormalizeDir(m.dir),
                m.life,m.maxLife,"","");
            if(HasLocalQueuedOrChargingSkill(m))TryInterruptMobSkillsSafe(m,clearClientAttackState:true);
        }
        residentMotionAt[id]=now;
        return true;
    }
}
