using System.Runtime.CompilerServices;
using dc;
using dc.en;
using Room=dc.level.Room;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class Attention
    {
        internal long CheckAt;
        internal readonly (double Damage,long At,long Lease)[] Hits=new (double,long,long)[PartyLimits.Slots];
        internal NetNode? Session;
        internal Level? Level;
        internal int Room=-1;
        internal bool NativeCommitLocked;
        internal ArenaPursuit? Arena;
        internal long LastArenaContact;
        internal int Run;
        internal int ChasedPlayer,ScoredPlayer,PendingPlayer;
        internal long ChasedLease,ChasedMs,LastSample,ScoredLease,ScoredAt,ScoredUntil,PendingLease,PendingSince,PendingSeen;
    }
    private static readonly ConditionalWeakTable<Mob,Attention> attention=new();

    private static Room? GetThreatRoom(Entity e)
    {
        try
        {
            var map=e._level?.map;
            return map?.getRoomAt(e.cx,e.cy)??map?.getRoomAt(e.cx,e.cy+1);
        }
        catch{return null;}
    }

    private static bool SameThreatRoom(Mob mob,Entity target)
    {
        if(mob._level==null || !SameNativeMobLevel(target._level,mob._level))return false;
        var a=GetThreatRoom(mob);
        var b=GetThreatRoom(target);
        return a!=null && b!=null && a.id==b.id;
    }

    private static Attention GetCurrentAttention(Mob mob,NetNode n)
    {
        var state=attention.GetOrCreateValue(mob);
        int room=GetThreatRoom(mob)?.id??-1;
        int run=mob._level?.game?.data?.gameSeed??0;
        if(state.Session!=n || !SameNativeMobLevel(state.Level,mob._level) || state.Room!=room || state.Run!=run)
        {
            state.Session=n;
            state.Level=mob._level;
            state.Room=room;
            state.Run=run;
            System.Array.Clear(state.Hits);
            state.ChasedPlayer=state.ScoredPlayer=state.PendingPlayer=0;
            state.NativeCommitLocked=false;
            state.Arena=null;
            state.LastArenaContact=0;
            state.ChasedLease=state.ChasedMs=state.LastSample=state.CheckAt=state.ScoredLease=state.ScoredAt=state.ScoredUntil=
                state.PendingLease=state.PendingSince=state.PendingSeen=0;
        }
        return state;
    }

    private static bool IsNamedCombatParticipant(Mob mob,Entity? e,NetNode n,int id)
    {
        return id is >=1 and <=PartyLimits.MaxPlayers && e!=null && SameNativeMobLevel(e._level,mob._level) &&
            IsPreservablePlayerCombatTargetForMob(mob,e) && SameThreatRoom(mob,e) &&
            ModEntry.Instance?.IsKnownPeerWorldDivergent(n,id)!=true;
    }

    // #1125 is the patrol detector, with a short behind range. After
    // engagement, admitting a second player to an already running boss
    // fight must not depend on which way the boss faces. Do not wake an
    // inactive encounter, expose another room or bypass a native lock.
    private static bool CanTrackArenaPlayer(Mob m,Entity candidate,NetNode n)
    {
        if(!BossSyncHelpers.IsBossEncounterCombatant(m) || n.CombatPartySize<2 || !n.DrivesCombat ||
            m.destroyed || m.life<=0 || m._level?.game?.curCine is {destroyed:false} ||
            ModEntry.IsRemoteKingTransitionActive || ModEntry.IsRecoveryBarrierBlocking(n))return false;
        var state=GetCurrentAttention(m,n);
        long now=Environment.TickCount64;
        if(m.aTarget is {} enemy && IsKnownPlayerEntity(enemy) && SameThreatRoom(m,enemy) &&
           IsPreservablePlayerCombatTargetForMob(m,enemy))state.LastArenaContact=now;
        bool engaged=state.LastArenaContact>0 && now-state.LastArenaContact is >=0 and <=1600;
        int id=ResolveHostTargetUserId(candidate,n.id);
        if(!engaged || !IsNamedCombatParticipant(m,candidate,n,id))return false;
        bool valid=id==n.id || ModEntry.Instance?.IsActiveCombatPeerOnCurrentGrid(n,id)==true;
        return ArenaPursuit.Admits(engaged,valid,SameThreatRoom(m,candidate),
            !candidate.hasAffect(76) && IsAcquirablePlayerCombatTargetForMob(m,candidate,false),n.MobLease(id));
    }

    private static bool AlternativeReadyForHost(Mob mob,NetNode n,Entity? current,Entity alternative,bool canCommit)
    {
        var s=GetCurrentAttention(mob,n);
        var initiator=ResolveHostTargetUserId(current,n.id);
        var candidate=ResolveHostTargetUserId(alternative,n.id);
        long lease=n.MobLease(candidate),now=Environment.TickCount64;
        if(candidate==initiator || lease==0)
        {s.PendingPlayer=0;s.PendingLease=s.PendingSince=s.PendingSeen=0;return false;}
        if(!IsNamedCombatParticipant(mob,current,n,initiator))
        {
            if(s.PendingPlayer!=candidate || s.PendingLease!=lease)
            {s.PendingPlayer=candidate;s.PendingLease=lease;s.PendingSince=now;}
            s.PendingSeen=now;
            return canCommit;
        }
        if(s.PendingPlayer!=candidate || s.PendingLease!=lease || now-s.PendingSeen>950 || now<s.PendingSeen)
        {s.PendingPlayer=candidate;s.PendingLease=lease;s.PendingSince=s.PendingSeen=now;return false;}
        s.PendingSeen=now;
        return HostTargetPressure.CanMatureAlternate(canCommit,now-s.PendingSince,BossSyncHelpers.IsBossMob(mob));
    }

    private static void RememberNativeFocus(Mob mob, NetNode n, Entity selected)
    {
        var state=GetCurrentAttention(mob,n);
        state.ScoredPlayer=ResolveHostTargetUserId(selected,n.id);
        state.ScoredLease=n.MobLease(state.ScoredPlayer);
        state.ScoredAt=Environment.TickCount64;
        state.ScoredUntil=state.ScoredAt+(BossSyncHelpers.IsBossMob(mob)?HostTargetPressure.BossFocusSettleMs:1650);
    }

    private static bool TryGetOpeningGuest(Mob mob,NetNode n,long now,out Entity target)
    {
        target=null!;
        int id=ModEntry.Instance?.OpeningArenaPeer(n,mob,now)??0;
        if(id<2 || ResolveHostPlayerCombatEntity(id) is not {} player ||
           !IsNamedCombatParticipant(mob,player,n,id) ||
           !IsAcquirablePlayerCombatTargetForMob(mob,player,false))return false;
        target=player;
        return true;
    }

    private static bool TryGetScoredNativeFocus(Mob mob,Entity? nativeRequest,out Entity selected)
    {
        selected=null!;
        if(nativeRequest==null || mob.destroyed || mob.life<=0 ||
            LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true} n || !attention.TryGetValue(mob,out var state) ||
            state.Session!=n || !SameNativeMobLevel(state.Level,mob._level) || state.Room!=GetThreatRoom(mob)?.id || state.ScoredUntil<Environment.TickCount64 ||
            state.ScoredLease==0 || state.ScoredLease!=n.MobLease(state.ScoredPlayer))return false;
        int vanillaId=ResolveHostTargetUserId(nativeRequest,n.id);
        if(vanillaId==state.ScoredPlayer || !IsNamedCombatParticipant(mob,nativeRequest,n,vanillaId))return false;
        var winner=ResolveHostPlayerCombatEntity(state.ScoredPlayer);
        if(!IsNamedCombatParticipant(mob,winner,n,state.ScoredPlayer) || winner==null ||
            !IsAcquirablePlayerCombatTargetForMob(mob,winner,requireDetectArea:true) &&
            !CanTrackArenaPlayer(mob,winner,n) &&
            !CanNoticeRecentAdmittedHit(mob,winner,n) &&
            !(TryGetOpeningGuest(mob,n,Environment.TickCount64,out var entrant) && IsSameNativeEntity(entrant,winner)))return false;
        selected=winner;
        return true;
    }

    // A real nearby hit reaches awareness even outside the facing cone, but
    // cannot expose a player in another room, other floor, or behind geometry.
    private static bool CanNoticeRecentAdmittedHit(Mob mob,Entity candidate,NetNode n)
    {
        int id=ResolveHostTargetUserId(candidate,n.id);
        if(!IsNamedCombatParticipant(mob,candidate,n,id) ||
           !IsAcquirablePlayerCombatTargetForMob(mob,candidate,requireDetectArea:false))return false;
        var a=GetCurrentAttention(mob,n);
        var hit=a.Hits[id];
        if(hit.Lease==0 || hit.Lease!=n.MobLease(id) ||
           !HostTargetPressure.UsesFreshHitAwareness(GetWorldX(candidate)-GetWorldX(mob),GetWorldY(candidate)-GetWorldY(mob),
                hit.Damage,mob.maxLife,Environment.TickCount64-hit.At))return false;
        try{return HasNativeLineToPlayer(mob,candidate);}
        catch{return false;}
    }

    private static void RememberHit(Mob mob,int peer,int hitPoints)
    {
        if(peer is <1 or >PartyLimits.MaxPlayers || hitPoints<=0 || mob.destroyed ||
            LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true} n)return;
        var entity=ResolveHostPlayerCombatEntity(peer);
        if(!IsNamedCombatParticipant(mob,entity,n,peer))return;
        var lease=n.MobLease(peer);
        if(lease==0)return;
        var state=GetCurrentAttention(mob,n);
        long now=Environment.TickCount64;
        if(BossSyncHelpers.IsBossEncounterCombatant(mob))state.LastArenaContact=now;
        var old=state.Hits[peer];
        var recent=old.Lease==lease?HostTargetPressure.Decay(old.Damage,now-old.At):0;
        state.Hits[peer]=(System.Math.Min(System.Math.Max(1d,mob.maxLife)*1.5,recent+hitPoints),now,lease);
        state.CheckAt=0;
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "threat6411" or "threat651")
            Serilog.Log.Information("[QA6411][THREAT] host accepted hit mob={Mob} player={Peer} damage={Damage} lease={Lease}",
                ApiTryGetSyncId(mob),peer,hitPoints,lease);
#endif
    }

    private static long UpdateChaseAndForgetInvalid(Mob mob,Attention state,NetNode n,Entity? current,long now)
    {
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
        {
            var hit=state.Hits[id];
            if(hit.Lease!=0 && (hit.Lease!=n.MobLease(id) ||
                now-hit.At>=HostTargetPressure.DamageWindowMs ||
                !IsNamedCombatParticipant(mob,ResolveHostPlayerCombatEntity(id),n,id)))state.Hits[id]=default;
        }

        var currentId=ResolveHostTargetUserId(current,n.id);
        if(!IsNamedCombatParticipant(mob,current,n,currentId))currentId=0;
        long currentLease=n.MobLease(currentId);
        if(currentId!=state.ChasedPlayer || currentLease!=state.ChasedLease)
        {
            state.ChasedPlayer=currentId;
            state.ChasedLease=currentLease;
            state.ChasedMs=0;
        }
        else if(currentId>0 && state.LastSample!=0 && HostTargetPressure.CanAccrueChase(now-state.LastSample))
        {
            // Only charge time while this native actor is actually being evaluated.
            // A long pause/transition can't instantly make the boss prefer somebody else.
            state.ChasedMs=System.Math.Min(90000,state.ChasedMs+System.Math.Clamp(now-state.LastSample,0,500));
        }
        state.LastSample=now;
        return state.ChasedMs;
    }

#if TOGETHER_QA
    internal static int Qa6411ActualAttackTarget(Mob mob)=>ResolveHostTargetUserId(mob.aTarget,LobbySession.NetRef?.id??0);
    internal static long Qa6411ChasedFor(Mob mob)=>attention.TryGetValue(mob,out var a)?a.ChasedMs:0;
    internal static string Qa651TargetWitness(Mob mob)
    {
        if(LobbySession.NetRef is not {IsAlive:true,LeadsEnemyActions:true} n ||
            !attention.TryGetValue(mob,out var a) || ResolveHostPlayerCombatEntity(2) is not {} guest)return "unbound";
        long now=Environment.TickCount64;var hit=a.Hits[2];
        double dx=GetWorldX(guest)-GetWorldX(mob),dy=GetWorldY(guest)-GetWorldY(mob);
        bool wanted=a.PendingPlayer==2, same=SameThreatRoom(mob,guest), raw=IsAcquirablePlayerCombatTargetForMob(mob,guest,true);
        bool aware=CanNoticeRecentAdmittedHit(mob,guest,n);
        var score=HostTargetPressure.Score(dx,dy,hit.Lease!=0?HostTargetPressure.Decay(hit.Damage,now-hit.At):0,
            mob.maxLife,false,BossSyncHelpers.IsBossMob(mob),true,a.ChasedMs);
        return $"same={same} acquire={raw} fromHit={aware} delta={dx:F1},{dy:F1} pressure={a.Hits[2].Damage:F0} age={now-hit.At} score={score:F1} pending={a.PendingPlayer} pendingMs={(wanted?now-a.PendingSince:0)}";
    }
#endif
}
