using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.tool.atk;
using dc.tool.skill;
using HaxeProxy.Runtime;
using Math=System.Math;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static Mob? nativeHostDecision,remoteStrike;
    internal static bool InRemoteMobStrike(dc.pr.Level? level)=>
        remoteStrike is {destroyed:false} target && SameNativeMobLevel(target._level,level);

    private static void ReplicateMobStrike(Mob target,Action hit)
    {
        var previous=remoteStrike;
        remoteStrike=target;
        try{RunWithRemotePlayerHitReplay(hit);}
        finally{remoteStrike=previous;}
    }
    private sealed class CommittedSwing
    {
        internal NetNode? Net;
        internal dc.pr.Level? Level;
        internal string Skill="";
        internal int Target,Direction;
        internal double OriginX;
        internal long Until;
        internal readonly ReplicaMeleeAction Completion=new();
    }
    private static readonly ConditionalWeakTable<Mob,CommittedSwing> hostCommittedSwing=new(),clientCommittedSwing=new();
    private static readonly ConditionalWeakTable<Mob,CommittedSwing> clientTargetLease=new();
    [ThreadStatic] private static OldSkill? clientCommittedFinish;
    private static void ReplayHostCommittedFinish(OldSkill skill,Action execute)
    {
        var previous=clientCommittedFinish;
        clientCommittedFinish=skill;
        try {execute();}
        finally {clientCommittedFinish=previous;}
    }
    private static bool IsHostCommittedFinish(OldSkill skill)
    {
        if(clientCommittedFinish==null)return false;
        if(ReferenceEquals(clientCommittedFinish,skill))return true;
        var a=((HaxeProxyBase)clientCommittedFinish).HashlinkPointer;
        return a!=0 && a==((HaxeProxyBase)skill).HashlinkPointer;
    }

    internal static bool InMobDecision(dc.pr.Level? level) =>
        nativeHostDecision is {destroyed:false} mob && SameNativeMobLevel(mob._level,level);

    private static void RunNativeHostDecision(Mob mob,Action decide)
    {
        var previous=nativeHostDecision;
        nativeHostDecision=mob;
        try{decide();}
        finally{nativeHostDecision=previous;}
    }

    // GhostKing is a read-only spatial stand-in for a real connected player. Expose its
    // hit eligibility solely to native enemy decisions; actual damage is settled by
    // that player's native Hero, never by changing the replica's HP.
    internal static bool CanHostMobChooseRemotePlayer(GhostKing remote,Entity? by)
    {
        if(LobbySession.NetRef is not {IsAlive:true} n ||
           !LobbySession._inActualRun || ModEntry.IsRemoteKingTransitionActive ||
           ModEntry.IsRecoveryBarrierBlocking(n))return false;
        if(!n.LeadsEnemyActions)
        {
            var replay=by as Mob??clientNetworkAttackReplayMob;
            return replay is not null && IsStrictSpatialBossReplay(replay) &&
                SameNativeMobLevel(replay._level,remote._level) &&
                (IsClientNetworkAttackReplayAllowed(replay) || IsClientBossSkillCallbackLeaseActive(replay)) &&
                TryGetNamedSpatialClientTarget(replay,out var target) && IsSameNativeEntity(remote,target);
        }
        var mob=by as Mob??nativeHostDecision;
        if(mob==null || n.LeadsResidentMotion && !HasVerifiedResidentMob(mob) ||
           by!=null && !IsSameNativeEntity(by,mob) || !IsMobHostileToPlayers(mob) ||
           !SameNativeMobLevel(remote._level,mob._level) || !SameNativeMobLevel(ModEntry.me?._level,mob._level) ||
           remote.destroyed || !remote._targetable || remote.life<=0 || ModEntry.IsEntityDownedForCombat(remote))
            return false;
        int id=ResolveHostTargetUserId(remote,n.id);
        if ((!n.LeadsResidentMotion ? !n.IsCombatFollower(id) : id < 2) || n.MobLease(id) == 0 || ModEntry.Instance?.IsKnownPeerWorldDivergent(n,id)==true)
            return false;
        return mob is not Behemoth b || !TryBridgeBody(b,remote,out var body) || body.canBeHitBy(b);
    }

    private static bool TryGetNativeSurvivor(Mob m,Entity? requested,out Entity alternate)
    {
        alternate=null!;
        if(LobbySession.NetRef is not {IsAlive:true} n || !MayPublishAttack(n,m) ||
           !SameNativeMobLevel(ModEntry.me?._level,m._level) || m.destroyed || m.life<=0 || !IsMobHostileToPlayers(m) ||
           (!m.elite && !Bosses.BossSyncHelpers.IsBossMob(m) && !ModEntry.HasAnyPlayerDownedForCombat()))return false;
        if(requested!=null && (!IsKnownPlayerEntity(requested) || !IsHardInvalidPlayerTargetEntity(requested)))return false;
        if(requested==null && !IsSameNativeEntity(nativeHostDecision,m))return false; // don't replace explicit script resets
        if(HasLocalQueuedOrChargingSkill(m))return false;
        var winner=TryResolveDetectedHostCombatTarget(m,out var selected)?selected:
            ModEntry.HasAnyPlayerDownedForCombat()?ResolveClosestLivingHostCombatTarget(m,
                Bosses.BossSyncHelpers.IsBossMob(m)?HostBossSurvivorRetargetMaxDistancePx:HostDownedRetargetMaxDistancePx):null;
        if(winner==null || !SameThreatRoom(m,winner))return false;
        var id=ResolveHostTargetUserId(winner,n.id);
        if(id<=0 || ModEntry.Instance?.IsKnownPeerWorldDivergent(n,id)==true)return false;
        alternate=winner;
        return true;
    }

    private static void WakeNearbyNativeEliteForSurvivor(Mob m)
    {
        if(m is not {elite:true,destroyed:false,life:>0} || !IsHost(LobbySession.NetRef) ||
           HasLocalQueuedOrChargingSkill(m) || !SameNativeMobLevel(m._level,ModEntry.me?._level))
            return;
        // Enum slot 33 is the game's EliteSleep affect used by the sync decoder.
        // An active elite or native attack is never forcibly unlocked.
        var aff=m.getAllAffects();
        if(aff==null || aff.length<=33 || TryGetDynLength(aff.getDyn(33))==0)return;
        foreach(var player in ModEntry.clients)
        {
            if(player is not GhostKing remote || !CanHostMobChooseRemotePlayer(remote,m) ||
               !SameThreatRoom(m,remote) || remote.hasAffect(76) ||
               !IsAcquirablePlayerCombatTargetForMob(m,remote,true))continue;
            RunNativeHostDecision(m,()=>m.eliteWakeUp(remote));
            TryMarkMobAffectDirty(m);
            break;
        }
    }

    internal static Behemoth? NativeBehemothFxOwner(dc.pr.Level? l) =>
        (nativeHostDecision??clientNetworkAttackReplayMob) is Behemoth {destroyed:false} b &&
        SameNativeMobLevel(b._level,l)?b:null;

    private sealed class EyeDashCapture(Beholder mob)
    {
        internal Beholder Mob=mob;
        internal int? NativePath;
    }
    private sealed class EyeDashReplay(Beholder mob,double x,double y)
    {
        internal Beholder Mob=mob;
        internal double X=x,Y=y;
        internal bool Used;
    }
    [ThreadStatic] private static EyeDashCapture? hostEyeDash;
    [ThreadStatic] private static EyeDashReplay? clientEyeDash;

    private static int? RunPreparedHostEyeDash(Beholder eye,Action execute)
    {
        var prev=hostEyeDash;
        var current=new EyeDashCapture(eye);
        hostEyeDash=current;
        try{execute();return current.NativePath;}
        finally{hostEyeDash=prev;}
    }

    private static void ReplayEyeDashFinish(Beholder eye,OldSkill skill,int? path)
    {
        if(eye._level is not {destroyed:false,map:{} m} ||
            !SameNativeMobLevel(eye._level,currentLevel) ||
            !CoopCombatScopeRules.TryUnpackNativeDash(path,m.wid*24,m.hei*24,out var x,out var y) ||
            Math.Abs(x-GetWorldX(eye))>24*60 || Math.Abs(y-GetWorldY(eye))>24*60)return;
        var prev=clientEyeDash;
        clientEyeDash=new(eye,x,y);
        try{ReplayHostCommittedFinish(skill,()=>skill.execute(null));}
        finally{clientEyeDash=prev;}
    }

    private static readonly ConditionalWeakTable<NetNode,object> collectorSlotPeers=new();
    private static bool SameOriginalSkill(OldSkill? left,OldSkill? right)
    {
        if(left==null || right==null)return false;
        if(ReferenceEquals(left,right))return true;
        var p=((HaxeProxyBase)left).HashlinkPointer;
        return p!=0 && p==((HaxeProxyBase)right).HashlinkPointer;
    }
    private static string NativeCollectorSlot(Mob? mob,OldSkill? skill,string id)
    {
        if(id!="throwBomb" || mob is not dc.en.mob.boss.Collector c)return id;
        if(SameOriginalSkill(skill,c.spinSkill))return MobSyncPlainSkillPolicy.CollectorSpin;
        if(SameOriginalSkill(skill,c.throwBombSkill))return MobSyncPlainSkillPolicy.CollectorLob;
        return id;
    }
    private static bool TryGetCollectorSlot(dc.en.mob.boss.Collector c,string tag,out OldSkill skill)
    {
        skill=null!;
        var native=tag==MobSyncPlainSkillPolicy.CollectorSpin?c.spinSkill:c.throwBombSkill;
        if(native==null || native.owner is not Mob owner || !IsSameNativeEntity(owner,c) ||
           native.id?.ToString()!="throwBomb" || LobbySession.NetRef is not {DrivesCombat:false} guest)return false;
        collectorSlotPeers.GetValue(guest,static _=>new object());
        skill=native;
        return true;
    }
    private static bool HoldPlainReplicaFinish(NetNode? n,Mob owner,OldSkill skill)
    {
        string native=skill.id?.ToString()??"";
        if(owner is AmazonBrutal && native=="teleport" && !HasResidentBranchPresentation(owner))return true;
        if(owner is KingsHand hand && native=="castElites" && ReplicaThroneWave(hand))return true;
        if(owner is dc.en.mob.boss.Collector && native=="throwBomb")
            return n!=null && collectorSlotPeers.TryGetValue(n,out _) &&
                MobSyncPlainSkillPolicy.IsCollectorAlias(NativeCollectorSlot(owner,skill,native));
        return IsHostSequencedPlainBossSkill(owner,native);
    }

    private sealed class CollectorThrowScope(dc.en.mob.boss.Collector owner)
    {
        internal readonly dc.en.mob.boss.Collector Owner=owner;
        internal int? PackedCell;
    }
    [ThreadStatic] private static CollectorThrowScope? hostCollectorThrow;
    [ThreadStatic] private static CollectorThrowScope? guestCollectorThrow;

    private static int? CaptureCollectorThrow(dc.en.mob.boss.Collector owner,Action native)
    {
        var previous=hostCollectorThrow;
        var step=new CollectorThrowScope(owner);
        hostCollectorThrow=step;
        try{native();return step.PackedCell;}
        finally{hostCollectorThrow=previous;}
    }
    private static void ReplayCollectorThrow(dc.en.mob.boss.Collector owner,OldSkill skill,int? data)
    {
        if(owner._level is not {destroyed:false,map:{} map} l || !SameNativeMobLevel(l,currentLevel) ||
           !CoopCombatScopeRules.TryUnpackCollectorCell(data,map.wid,map.hei,out _,out _))return;
        var previous=guestCollectorThrow;
        guestCollectorThrow=new(owner){PackedCell=data};
        try{WithReplicaNativeEffectTransaction(owner,()=>ReplayHostCommittedFinish(skill,()=>skill.execute(null)));}
        finally{guestCollectorThrow=previous;}
    }
    private static void InstallNativeCollectorThrow()
    {
        // This is the original lob made by dynOnExecute (HL 29167 -> 7629),
        // not every bomb the Collector can spawn (e.g. stomp or ceiling).
        dc.en.mob.boss.collector.Hook_CollectorBomb.throwUsingFakePhysics+=(orig,bomb,cx,cy)=>
        {
            if(guestCollectorThrow is {PackedCell:{} packed} client && bomb.collector is {} owner &&
               IsSameNativeEntity(client.Owner,owner) && owner._level is {destroyed:false,map:{} map} &&
               CoopCombatScopeRules.TryUnpackCollectorCell(packed,map.wid,map.hei,out int x,out int y))
            {
                client.PackedCell=null;
                cx=x;cy=y;
            }
            orig(bomb,cx,cy);
            if(hostCollectorThrow is {PackedCell:null} host && bomb.collector is {} caster &&
               IsSameNativeEntity(host.Owner,caster) && CoopCombatScopeRules.TryPackCollectorCell(cx,cy,out var chosen))
                host.PackedCell=chosen;
#if TOGETHER_QA
            if(ModEntry.Qa660CollectorTrace && bomb.collector is {} boss)
                Serilog.Log.Information("[QA660-Col] gate=native-lob id={Id} cell={X},{Y} origin={Cx},{Cy} committed={Commit}",
                    ApiTryGetSyncId(boss),cx,cy,bomb.cx,bomb.cy,guestCollectorThrow!=null || hostCollectorThrow!=null);
#endif
        };
    }

    private static void InstallNativeSurvivorCombat()
    {
#if TOGETHER_QA
        ModEntry.InstallBridgeWitness();
#endif
        InstallNativeCollectorThrow();
        Hook_Beholder.dashTo+=(orig,eye,x,y,speed,cb)=>
        {
            if(hostEyeDash is {} h && IsSameNativeEntity(h.Mob,eye) && h.NativePath==null &&
                CoopCombatScopeRules.TryPackNativeDash(x,y,out var data))
                h.NativePath=data;
            if(clientEyeDash is {Used:false} r && IsSameNativeEntity(r.Mob,eye))
            {
                r.Used=true;
#if TOGETHER_QA
                ModEntry.Qa651NativeDashApplied(eye,r.X,r.Y,speed);
#endif
                orig(eye,r.X,r.Y,speed,cb);
            }
            else orig(eye,x,y,speed,cb);
        };
        Hook_Behemoth.behaviourAi+=(orig,boss)=>
        {
            if(!IsHost(LobbySession.NetRef)) {orig(boss);return;}
            RunNativeHostDecision(boss,()=>
            {
                // HL#11641 navigates and re-sets aTarget from nemesisTarget (PC0-21).
                // Repair an invalid nemesisTarget even when aTarget was already moved to a
                // survivor in preUpdate; HL#11646 delegates to #1037 and updates targetless clones.
                bool nemesisInvalid=boss.nemesisTarget==null || IsHardInvalidPlayerTargetEntity(boss.nemesisTarget);
                if(nemesisInvalid && TryGetNativeSurvivor(boss,boss.nemesisTarget,out var nemesisSurvivor))
                    boss.setNemesisTarget(nemesisSurvivor);
                else if(TryGetNativeSurvivor(boss,boss.aTarget,out var survivor))
                    boss.aTarget=survivor;
                WithArenaDecision(boss,()=>RunBridgeAi(orig,boss));
            });
        };
        Hook_Entity.applyAttackResult+=(orig,target,atk)=>
        {
            if(target is Mob victim && ModEntry.Instance is {} entry)
            {
                if(entry.HoldArenaMob(victim))return;
                // Replayed peer damage borrows the local Hero. It belongs to the
                // original attacker and cannot spend the new driver's protection.
                if(entry.ArenaRunning && !IsReplayingRemotePlayerHit &&
                    atk?.source is Hero attacker && IsSameNativeEntity(attacker,ModEntry.me) &&
                    LobbySession.NetRef is {IsAlive:true} local)
                {
                    if(!entry.ArenaCanDamage(victim,local.id))return;
                    entry.ReleaseArenaGuard();
                }
            }
            if(target is GhostKing)return; // read-only target marker, not a damageable entity
            if(target is Hero hero && RejectRearReplicaHit(hero,atk))
            {
#if TOGETHER_QA
                if(atk?.source is Zombie zombie)ModEntry.QaRelayStrike(zombie, "behind");
#endif
                return;
            }
            if(steppingDash!=null && IsSameNativeEntity(target,ModEntry.me) && IsSameNativeEntity(atk?.source,steppingDash))dashTouchedHero=true;
            orig(target,atk);
        };
    }

    private static bool IsStrictSpatialBossReplay(Mob m) => m is MamaTick or Beholder;
    private static bool HasSpatialAuthoritativeOrigin(Mob m,string raw)
    {
        string skill=RootAttackSkill(raw);
        return m is MamaTick && skill is ("impale" or "diagonal slash") ||
            m is Shocker && skill=="shock" ||
            m is LancerPurple && BeastAddFinish(m,skill) ||
            m is Merman && raw is ("@oldexec:swap" or "@oldcc:shoot") && BeastArenaAdd(m) ||
            m is dc.en.mob.boss.death.Death && raw=="@oldcc:scytheThrow" ||
            m is HauntedArmor && raw=="@oldcc:throw" && BeastArenaAdd(m) ||
            m is BoneThrower && raw=="@oldcc:ThrowBone" && BeastArenaAdd(m) ||
            m is Werewolf && WolfStrike(skill) && BeastArenaAdd(m) ||
            m is Behemoth && (skill=="shockWave" || ArenaImpactCue.BridgeSkill(skill) && EarlyArenaLive(m,LobbySession.NetRef)) ||
            m is Beholder && (skill=="dash" || skill=="shock" && EarlyArenaLive(m,LobbySession.NetRef)) ||
            m is AmazonBase && IsServantCommit(m,skill) ||
            m is dc.en.mob.boss.giant.HandBase && skill is ("stomp" or "doubleStomp" or "stompHell" or
                "swipe" or "shootGrid" or "bulletHell") ||
            m is Dooku && skill=="grab" ||
            m is dc.en.mob.boss.Collector && skill==MobSyncPlainSkillPolicy.CollectorLob;
    }

    private static bool TryGetNamedSpatialClientTarget(Mob m,out Entity target)
    {
        target=null!;
        return IsClient(LobbySession.NetRef) && IsStrictSpatialBossReplay(m) &&
            RecentSwing(clientTargetLease,m,out var aim) && aim.Target>0 && HasSpatialAuthoritativeOrigin(m,aim.Skill) &&
            TryResolveClientDirectPlayerCombatTarget(m,aim.Target,out target);
    }

    private static void PlaceClientSpatialBossAtCommittedOrigin(Mob m,string skill,double x,double y)
    {
        if(!skill.StartsWith(OldSkillChargeCompletePacketPrefix,StringComparison.Ordinal) &&
           !skill.StartsWith(OldSkillExecutePacketPrefix,StringComparison.Ordinal) &&
           !(m is (AmazonBase or Shocker or LancerPurple) && skill.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal)))return;
        if(!HasSpatialAuthoritativeOrigin(m,skill) || !double.IsFinite(x) || !double.IsFinite(y) ||
           m._level is not {destroyed:false,map:{} map} l ||
           !SameNativeMobLevel(l,currentLevel) ||
           ModEntry.Instance?.CombatSourceOnThisFloor()!=true ||
           Math.Abs(GetWorldX(m)-x)>24*20 || Math.Abs(GetWorldY(m)-y)>24*12)return;
        double gx=x/24,gy=y/24;
        if(gx<0 || gy<0 || gx>=map.wid || gy>=map.hei || gx>50000 || gy>50000)return;
        int cx=(int)Math.Floor(gx),cy=(int)Math.Floor(gy);
        if(map.getRoomAt(cx,Math.Min(map.hei-1,Math.Max(0,cy-1)))==null)return;
        PlaceReplicaFeet(m,x,y);
    }

    private static string RootAttackSkill(string attack)
    {
        int split=attack.IndexOf(':');
        return split<0?attack:attack[(split+1)..];
    }
    private static bool IsDirectionalMelee(Mob m,string root) =>
        ((m is Shield || m is Behemoth) && root is ("@contact" or "cc" or "melee" or "attack")) ||
        (m is Shield && root=="dash");

    private static bool RecentSwing(ConditionalWeakTable<Mob,CommittedSwing> source,Mob m,out CommittedSwing s)
    {
        if(source.TryGetValue(m,out s!) && s.Net==LobbySession.NetRef && SameNativeMobLevel(s.Level,m._level) &&
           s.Until>=Environment.TickCount64)return true;
        s=null!;
        return false;
    }

    private static void StoreSwing(ConditionalWeakTable<Mob,CommittedSwing> book,Mob m,
        string skill,int player,int direction,double origin,long until)
    {
        var s=book.GetOrCreateValue(m);
        s.Net=LobbySession.NetRef;s.Level=m._level;s.Skill=skill;s.Target=player;
        s.Direction=direction;s.OriginX=origin;s.Until=until;
    }

    private static int CommitHostSwing(Mob mob,string attack,int target,int direction,double x)
    {
        var skill=RootAttackSkill(attack);
        if(direction==0 || !IsDirectionalMelee(mob,skill) || skill=="@contact")return direction;
        long now=Environment.TickCount64;
        bool prepare=attack.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal) || attack==skill;
        if(RecentSwing(hostCommittedSwing,mob,out var prior) && prior.Skill==skill &&
            (!prepare || prior.Until-now>1250))
            return prior.Direction;
        if(prepare)StoreSwing(hostCommittedSwing,mob,skill,target,direction,x,now+1625);
        return direction;
    }

    private sealed class CommittedAreaBook
    {
        internal NetNode? Session;
        internal dc.pr.Level? Level;
        internal readonly Dictionary<string,ReplicaMeleeAction> Skills=new();
        internal long LastSweep;
        internal int LastSweepData;
    }
    private static readonly ConditionalWeakTable<Mob,CommittedAreaBook> clientCommittedArea=new();

    // v35 #19507 and #20266 put these in fields, not necessarily
    // getOldSkill(). Validate the actual instance on this NPC. Ordinary
    // archers outside this encounter retain their existing network path.
    private static bool BeastArenaAdd(Mob m) =>
        m is Merman or Harpy or BoneThrower or LancerPurple or HauntedArmor or Werewolf &&
        m._level?.map?.id?.ToString()=="DookuArena" && !HasResidentBranchPresentation(m);

    private static bool BeastAddFinish(Mob m,string name) =>
        (m is Merman && name is ("swap" or "dodge") ||
         m is Harpy && name=="flee" || m is BoneThrower && name=="jump" ||
         m is LancerPurple && name is ("cc1" or "cc2" or "cc3" or "ccBot" or "ccTop")) && BeastArenaAdd(m);

    private static bool VerticalBeastLance(Mob m,string skill) =>
        m is LancerPurple && skill is ("ccTop" or "ccBot") && BeastArenaAdd(m);

    // #1527 runs @28254/@28260 (release sound) *before* #1505.
    // Rejecting a local execute alone plays the sound at the wrong time.
    // Leave the windup intact, hold the last frame for the matching finish.
    private static void UpdateBeastLance(LancerPurple lancer,OldSkill skill,string name,
        Hook_OldSkill.orig_update update)
    {
        var action=ClientAreaCompletion(lancer,name,false);
        if(lancer.destroyed || lancer.life<=0 || action.IsExpired(Environment.TickCount64))
        {
            if(!lancer.destroyed && lancer.life>0 && !skill.ignoreInterrupt)skill.interrupt();
            skill.chargeF=0;
            return;
        }
        if(skill.chargeF<=.010001)return;
        bool dynamic=skill.hasDynamicCharge;
        skill.hasDynamicCharge=true;
        try{update(skill);}
        finally{skill.hasDynamicCharge=dynamic;}
    }

    private static void ReleaseBeastLance(Mob mob,OldSkill skill,string name,long seq)
    {
        ReplayHostCommittedFinish(skill,()=>
        {
            var action=ClientAreaCompletion(mob,name,false);
            action.TryExecute();
            skill.chargeF=0;
            InvokeOldSkillChargeComplete(skill);
#if TOGETHER_QA
            Serilog.Log.Information("[LanceReleaseQA] id={Id} seq={Seq} skill={Name}",ApiTryGetSyncId(mob),seq,name);
#endif
            skill.execute(null);
        });
    }

    private static bool BeastFieldSkill(Mob m,string name,out OldSkill result)
    {
        result=null!;
        if(!BeastAddFinish(m,name))return false;
        var candidate=m switch
        {
            Merman a when name=="swap"=>a.swap,
            Merman a when name=="dodge"=>a.dodge,
            Harpy h=>h.flee,
            _=>null
        };
        if(candidate==null || candidate.id?.ToString()!=name || candidate.owner is not Mob who ||
           !IsSameNativeEntity(m,who))return false;
        result=candidate;
        return true;
    }

    private static bool IsHostSequencedPlainBossSkill(Mob mob,string skill) =>
        BeastAddFinish(mob,skill) ||
        mob is DookuBeast && skill is ("spawnMobs" or "grabWall" or "goBackground") && !HasResidentBranchPresentation(mob) ||
        mob is dc.en.mob.boss.Collector && MobSyncPlainSkillPolicy.IsCollectorCommit(skill) ||
        mob is TimeKeeper && MobSyncPlainSkillPolicy.IsTimeKeeperCommit(skill) ||
        mob is Beholder && (MobSyncPlainSkillPolicy.IsBeholderCommit(skill) ||
            skill=="megaSpikesShoot" && EarlyArenaLive(mob,LobbySession.NetRef)) ||
        mob is Queen && MobSyncPlainSkillPolicy.IsQueenCommit(skill);

    // OldSkill.update (HL 1527) dispatches dynOnChargeComplete *before*
    // execute. Suppressing execute alone would still fire the native hazard twice.
    private static bool WaitForAuthoritativeCharge(Mob mob,string skill) =>
        // Zombie.cc completes on its own charge timer. Letting it run ahead
        // of @oldcc can issue two different AttackData hits in one frame.
        (mob is Zombie && skill=="cc" ||
         // #20266 binds cc to @28100 and charge to @28096. A replay
         // without consuming chargeF can strike twice on the same tick.
         mob is Harpy && skill is ("cc" or "charge") && BeastArenaAdd(mob) ||
         mob is HauntedArmor && skill is ("cc" or "throw") && BeastArenaAdd(mob) ||
         // #20626 replaces Archer.shoot's native release. A fast replica can
         // otherwise fire before the owner and consume the volley guard.
         mob is Merman && skill=="shoot" && BeastArenaAdd(mob) ||
         mob is Werewolf && skill is ("chain 1" or "chain 2" or "jumpBack" or "rampage" or WolfJump) && BeastArenaAdd(mob) ||
         // #19756 ThrowBone is an OldMobSkill. The plain "jump" is
         // separate. A locally completed timer used to throw a second
         // native bone before the host's release arrived.
         mob is BoneThrower && skill=="ThrowBone" && BeastArenaAdd(mob) ||
         // @28755 opens #20996's live discharge window. The replica
         // must not open it early and then re-arm it on @oldcc:shock.
         mob is Shocker && skill=="shock" ||
         mob is Grenader && skill=="grenade" ||
         mob is Medusa && MedusaStage.IsSkill(skill) ||
         mob is Behemoth && (BridgeSkills.RequiredLevel(skill)>0 ||
             skill=="cc" && EarlyArenaLive(mob,LobbySession.NetRef)) ||
         mob is (MamaTick or GardenerBoss or KingsHand or Queen or Dooku or DookuBeast or
                 dc.en.mob.boss.death.Death or BeholderTtcl or dc.en.mob.boss.giant.HandBase) ||
         mob is Giant && skill=="laserVise" ||
         mob is AmazonBase && IsServantCommit(mob,skill)) &&
        !string.IsNullOrEmpty(skill) &&
        (!skill.Contains("teleport",StringComparison.OrdinalIgnoreCase) || IsServantTravel(mob,skill) ||
         mob is Werewolf && skill==WolfJump || mob is Dooku && skill=="teleport") &&
        !HasResidentBranchPresentation(mob);

    // HandBase.startAction pops from a shuffled RandDeck. A deck index is
    // not stable between peers. Match the original cell pattern, never pop a
    // second value or call a delayed callback with an empty native grid.
    private static int GridSignature(dc.en.mob.boss.giant.ShootGridPattern? grid)
    {
        if(grid is not {wid:>0 and <=32,hei:>0 and <=32,grid:{length:>0}} ||
           grid.grid.length!=grid.wid*grid.hei)return 0;
        uint hash=(uint)(grid.wid*64+grid.hei);
        for(int y=0;y<grid.hei;y++)
            for(int x=0;x<grid.wid;x++)
                hash=unchecked(hash*16777619u^(grid.get(x,y)?1u:0u));
        return (int)(hash&0x7fffffff)|1;
    }

    private static bool BindHandGrid(dc.en.mob.boss.giant.HandBase hand,int? key)
    {
        if(key is not >0 || hand.shootGridPatterns is not {size:>0 and <=64,a:{} entries} deck ||
           deck.max<deck.size)return false;
        dc.en.mob.boss.giant.ShootGridPattern? match=null;
        for(int i=0;i<deck.size;i++)
        {
            if(entries.getDyn(i) is not dc.en.mob.boss.giant.ShootGridPattern pattern ||
               GridSignature(pattern)!=key)continue;
            if(match!=null && match!=pattern)return false;
            match=pattern;
        }
        if(match==null)return false;
        hand.shootGrid=match;
        return true;
    }

    private static bool WaitForHostAreaCompletion(Mob mob,string skill) =>
        skill=="shockWave" && mob is (Behemoth or Queen) || WaitForAuthoritativeCharge(mob,skill);

    private static void UpdateReplicaCharge(OldMobSkill skill,Hook_OldMobSkill.orig_update update,
        ReplicaMeleeAction action)
    {
        if(skill.owner is not {destroyed:false,life:>0} || action.HasExecuted || action.IsExpired(Environment.TickCount64))
        {
            if(!action.HasExecuted && skill.owner is AmazonTactic {destroyed:false,life:>0} archer &&
                skill.id?.ToString() is ("shoot" or "airShoot"))
                CancelServantShot(archer,skill);
            skill.chargeF=0;
            return;
        }
        // Vanilla dynamic charges clamp to .01 at the end of their windup (#1527 PC188-192).
        // Keep all normal charging/animation ticks, wait at that boundary for @oldcc.
        if(skill.chargeF<=0.010001)return;
        bool dynamicBefore=skill.hasDynamicCharge;
        if(skill.owner is MamaTick)FaceTickSwipe(skill);
        bool waiting=HoldBladeAnimation(skill) || HoldGardenThrow(skill);
        skill.hasDynamicCharge=true;
        try
        {
            if(waiting)skill.attackAnimDone=true;
            update(skill);
        }
        finally
        {
            if(waiting)skill.attackAnimDone=false;
            skill.hasDynamicCharge=dynamicBefore;
        }
    }

    private static ReplicaMeleeAction ClientAreaCompletion(Mob mob,string skill,bool prepared,bool orderedWindup=false)
    {
        if(mob is KingsHand hand && skill=="grenade" && GrenadeCompletion(hand) is {} pair)return pair;
        var b=clientCommittedArea.GetOrCreateValue(mob);
        if(b.Session!=LobbySession.NetRef || !SameNativeMobLevel(b.Level,mob._level))
        {
            b.Skills.Clear();
            b.LastSweep=0;
            b.LastSweepData=0;
            b.Session=LobbySession.NetRef;b.Level=mob._level;
        }
        long now=Environment.TickCount64;
        if(!b.Skills.TryGetValue(skill,out var old) || (prepared && old.IsExpired(now)) ||
           ReplicaMeleeAction.ShouldOpenNextArea(old.HasExecuted,prepared,now-old.ExecutedAt,orderedWindup))
            b.Skills[skill]=old=new();
        return old;
    }

    private static void NoteClientAttackCommit(Mob m,ClientMobAttackIntent i,long sequence=0)
    {
#if TOGETHER_QA
        if(m is Shield && Environment.GetEnvironmentVariable("QA652_CASE")?.Contains("dash656")==true)
            Serilog.Log.Information("[QA656] intent={Skill} peer={Id} dir={Dir} x={X}",i.SkillId,i.TargetUserId,i.AttackDir,GetWorldX(m));
        ModEntry.Qa6413GuestIntent(m,i.SkillId,i.TargetUserId,i.AttackDir);
        if(m is Zombie && Environment.GetEnvironmentVariable("QA_MAPS") is "modal" or "near" or "stats" or "toggle")
            Serilog.Log.Information("[RelayQA] Intent {Id} skill={Skill} target={Target} at={Now}",
                ApiTryGetSyncId(m),i.SkillId,i.TargetUserId,Environment.TickCount64);
#endif
        string skill=RootAttackSkill(i.SkillId);
        long now=Environment.TickCount64;
        // Contacts have their own named target directly from the packet and
        // must not overwrite a distinct old skill's committed target lease.
        if(skill=="@contact")return;
        if(sequence>0 && VerticalBeastLance(m,skill) &&
           i.SkillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal))
            ClientAreaCompletion(m,skill,true,true);
        if(WaitForHostAreaCompletion(m,skill) || m is Archer && skill=="shoot")
        {
            // An accepted @oldprep for a servant or a selected native impale
            // is a real windup. #20512 may prepare a different fury object
            // <300ms after an ordinary stab, with the same "impale" string.
            // Both live and deferred paths checked this mob's high-water
            // mark. Cooldown heuristics lose every other rapid arrow.
            bool prep=i.SkillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal);
            // #20296 / @28110 may commit a new axe without a prepare
            // packet. The per-actor receive watermark already deduplicates
            // it, so do not turn a short throw cooldown into a lost axe.
            bool axe=sequence>0 && i.SkillId=="@oldcc:throw" && !i.RequiresTargetInArea &&
                i.TargetUserId is >=1 and <=PartyLimits.MaxPlayers && i.AttackDir is (-1 or 1) &&
                m is HauntedArmor {throwAtk:{owner:Mob owner} throwing} && BeastArenaAdd(m) &&
                throwing.id?.ToString()==skill && IsSameNativeEntity(m,owner);
            // #20658 binds a distinct rampageSkl. It can complete directly
            // with no preceding @oldprep. A fresh ordered release within the
            // 6500 ms expiry belongs to a new strike, even in a rapid chain.
            bool rampage=sequence>0 && i.SkillId=="@oldcc:rampage" && !i.RequiresTargetInArea &&
                i.TargetUserId is >=1 and <=PartyLimits.MaxPlayers && i.AttackDir is (-1 or 1) &&
                m is Werewolf {rampageSkl:{owner:Mob attacker} rush} && BeastArenaAdd(m) &&
                rush.id?.ToString()==skill && IsSameNativeEntity(m,attacker);
            bool release=axe || rampage;
            _=ClientAreaCompletion(m,skill,release || prep || i.SkillId==skill,
                release || prep && sequence>0 && (m is Werewolf && WolfStrike(skill) && BeastArenaAdd(m) ||
                m is AmazonBase && IsServantCommit(m,skill) ||
                m is MamaTick && UsingTickSkill(m,skill,out _)));
        }
        if(i.TargetUserId>0)StoreSwing(clientTargetLease,m,skill,i.TargetUserId,i.AttackDir,GetWorldX(m),now+1550);
        else if(!RecentSwing(clientTargetLease,m,out var old) || old.Skill!=skill)clientTargetLease.Remove(m);
        if(i.AttackDir!=0 && IsDirectionalMelee(m,skill))
        {
            bool same=RecentSwing(clientCommittedSwing,m,out var oldSwing) && oldSwing.Skill==skill;
            if(i.SkillId.StartsWith(OldSkillPreparePacketPrefix,StringComparison.Ordinal) ||
               !same)
            {
                if(oldSwing==null || !same || oldSwing.Completion.HasExecuted ||
                   oldSwing.Direction!=i.AttackDir || oldSwing.Target!=i.TargetUserId)
                {
                    clientCommittedSwing.Remove(m);
                    StoreSwing(clientCommittedSwing,m,skill,i.TargetUserId,i.AttackDir,GetWorldX(m),now+1900);
                }
                else oldSwing.Until=now+1900;
            }
        }
        else clientCommittedSwing.Remove(m);
    }

    // Archer.shoot can finish on the replica's native timer immediately
    // before the wire finish. Preserve the full native volley (elite shoots
    // several arrows) and suppress only a *second* execute. Failed prepares
    // and aborted skills do not count as shots.
    internal static void ObserveReplicaArrow(Archer archer)
    {
        if(!IsClient(LobbySession.NetRef) || HasResidentBranchPresentation(archer))return;
        ClientAreaCompletion(archer,"shoot",true).TryExecute();
    }

    private static bool HasReplicaVolley(Mob mob,string skill)
    {
        if(mob is not Archer || skill!="shoot" || HasResidentBranchPresentation(mob))return false;
        var shot=ClientAreaCompletion(mob,skill,false);
        return shot.HasRecentVolley(Environment.TickCount64);
    }

    private static bool TryGetReplicaCompletion(Mob m,string skill,out ReplicaMeleeAction action)
    {
        if(WaitForHostAreaCompletion(m,skill))
        {action=ClientAreaCompletion(m,skill,false);return true;}
        action=null!;
        if(!IsDirectionalMelee(m,skill) || skill=="@contact" ||
           !RecentSwing(clientCommittedSwing,m,out var swing) || swing.Skill!=skill)return false;
        action=swing.Completion;
        return true;
    }

    private static bool RejectRearReplicaHit(Hero hero,AttackData? atk)
    {
        if(!IsClient(LobbySession.NetRef) || !IsSameNativeEntity(hero,ModEntry.me) || atk?.source is not Mob m ||
           !SameNativeMobLevel(m._level,hero._level) || HasResidentBranchPresentation(m) ||
           !RecentSwing(clientCommittedSwing,m,out var s) || !IsDirectionalMelee(m,s.Skill))return false;
        // Do not classify ranged/contact-under-aura/carried hazards as the hand swing.
        // Actual native area scripts keep their own collision path.
        if(atk.carrier!=null && !IsSameNativeEntity(atk.carrier,m))return false;
        return IsStrictlyBehindCommittedSwing(GetWorldX(hero),GetWorldX(m),s.Direction);
    }

    internal static bool IsStrictlyBehindCommittedSwing(double actorX,double mobX,int direction)=>
        CoopCombatScopeRules.IsBehindFacing(actorX,mobX,direction);
}
