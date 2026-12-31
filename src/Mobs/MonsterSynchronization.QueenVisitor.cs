using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static Queen? visitorGuard;
    [ThreadStatic] private static dc.Entity? visitorCounterTarget;

    // A replica can remain at visual bossLevel 2 long after the host
    // finished its first split. Read the same confirmed phase used by
    // EnsureDynamicBossSkill without unlocking local progression.
    internal static int QueenActionPhase(Queen q)=>
        IsClient(LobbySession.NetRef) && SameNativeMobLevel(q._level,currentLevel) &&
        BossStateSync.TryGetLastSyncedBossPhase(QueenKey(q),out int phase) && phase is >=1 and <=7
            ?phase:q.bossLevel;

    // #8707 clears the table on every cut phase. In 0BC #8713 does
    // not register parry/repel/disable at all before the first cuts.
    // P2 can throw a grenade before P1 announces *any* subsequent
    // attack. Prepare the query areas as soon as P1 confirms that odd
    // phase. EnsureDynamicBossSkill restores bossLevel after init.
    internal static int VisitorQueenTable(Queen source,int prior)
    {
        var q=QueenKey(source);
        if(!IsClient(LobbySession.NetRef) || !SameNativeMobLevel(q._level,currentLevel) ||
           !BossStateSync.TryGetLastSyncedBossPhase(q,out int phase))return prior;
        if(phase is not (3 or 5 or 7))return 0;
        if(prior==phase && q.disableGrenadeSkill is {destroyed:false} && q.hasOldSkill("disableGrenade".AsHaxeString()) ||
           q.hasSkillCharging() || q.queuedSkill!=null || q.queuedOldSkill!=null ||
           watchingQueenDevice.TryGetValue(q,out _))return prior;
        EnsureDynamicBossSkill(q,"disableGrenade");
        return q.disableGrenadeSkill!=null && q.repelBulletSkill!=null &&
            q.destroyTurretAttack!=null && q.parrySkill!=null?phase:prior;
    }

    private static bool StompWindow(Queen q)=>
        !q.get_isInCutScreenPhase() && q.cd.fastCheck.exists(35651584) && !q.hasSkillCharging() &&
        q.groundStompAnswerAtk is {owner:{} boss} && IsSameNativeEntity(q,boss);

    internal static bool AcceptVisitorStomp(Queen q)
    {
        if(!IsHost(LobbySession.NetRef) || !StompWindow(q))return false;
        // #8792 PC1-21 returns before Entity.applyAttackResult.
        q.queueAttack(q.groundStompAnswerAtk,false,null);
        return true;
    }

    private static void ReplayQueenVisitor(Queen q,PendingMobHitApply hit)
    {
        // All the existing authority, generation, availability, and queued
        // Boss protections have already run. Preserve the one old replay.
        var mod=ModEntry.Instance;
        var kind=mod?.VisitorCredit(q,hit.QueenTag,hit.SyncId,hit.SourceUserId,
            hit.Generation,hit.HitSerial)??QueenSource.None;
        if(kind>=QueenSource.Stomp && AcceptVisitorStomp(q))
        {
#if TOGETHER_QA
            mod?.QaVisit(q,"answer",hit.SourceUserId,hit.HitSerial,kind.ToString(),0);
#endif
            return;
        }
        int before=q.life;
        int phase=q.bossLevel;
        var m=q.attackReceivedMemory;
        int Count()=>kind switch
        {
            QueenSource.Melee or QueenSource.StompMelee=>m.melee,
            QueenSource.Ranged or QueenSource.StompRanged=>m.ranged,
            QueenSource.Other=>m.other,
            QueenSource.Grenade=>m.grenade,
            QueenSource.Active=>m.turret,
            QueenSource.Pet=>m.pet,
            _=>-1
        };
        int last=m==null?-1:Count(),beforeMelee=m?.melee??-1;
        TryReplayIncomingSpecialHitReaction(q,hit.DamageHint);
        // #8734 can replace the entire memory during a phase transition.
        // Attribute this debit once, without running a second attack or
        // changing any of the original damage tags.
        if(q.destroyed || q.life<=0 || q.life>=before || q.bossLevel!=phase || m==null ||
           !ModEntry.SameNativeProxy(m,q.attackReceivedMemory) ||
           !QueenOrigin.Reconcile(kind,last,Count(),beforeMelee,m.melee,out var undoMelee,out var add))return;
        if(undoMelee)m.melee=beforeMelee;
        if(add)switch(kind)
        {
            case QueenSource.Melee:case QueenSource.StompMelee:m.melee++;break;
            case QueenSource.Ranged:case QueenSource.StompRanged:m.ranged++;break;
            case QueenSource.Other:m.other++;break;
            case QueenSource.Grenade:m.grenade++;break;
            case QueenSource.Active:m.turret++;break;
            case QueenSource.Pet:m.pet++;break;
        }
#if TOGETHER_QA
        mod?.QaVisit(q,"credited",hit.SourceUserId,hit.HitSerial,kind.ToString(),last,beforeMelee);
#endif
    }

    private static bool VisitorCounterContact(Queen q,OldMobSkill? s)
    {
        if(visitorGuard==null || !IsSameNativeEntity(visitorGuard,q) ||
           !SameOriginalSkill(s,q.parryCounterAtk))return false;
        // This exact call is #8792 PC415, after P2's native guard hit,
        // stun, control release, recoil and #29924. The host now owns
        // starting the counter. Do not prepare one speculatively.
        visitorGuard=null;
        ModEntry.Instance?.VisitorContact(q,QueenNotice.Block);
        return true;
    }

    private static void MirrorQueenBlock(Queen q,OldSkill parry,int dir)
    {
        // Mirror only the Queen's section of #8792. Its controller,
        // victim animation, bump and stun belong to the true attacker.
        if(dc.Lang.Class.t?.get("Parade !".AsHaxeString(),null) is {} line)
            q.popText(line,65535);
        if(q.spr?.get_anim()?.play("idleDEFENSEParry".AsHaxeString(),null,null) is
           {destroyed:false,stack:{length:>0} stack} &&
           stack.getDyn(stack.length-1) is dc.libs.heaps.slib._AnimManager.AnimInstance top)top.speed=.75;
        q.recoil(-dir*7);
        parry.playHitSfx(null,null,Ref<bool>.Null,Ref<double>.Null,null);
        var fx=q._level.fx;
        fx.frontShieldHit(q,6921449);
        fx.hitLines(GetWorldX(q),GetWorldY(q)-q.hei*.5,dir,16777215,null,Ref<int>.Null,Ref<int>.Null);
        parry.interrupt();
    }

    internal static bool AcceptVisitorBlock(Queen q,dc.Entity actor)
    {
        if(!IsHost(LobbySession.NetRef) || !IsPreservablePlayerCombatTargetForMob(q,actor) ||
           !SameThreatRoom(q,actor) || q.parryCounterAtk is not {owner:{} source} counter ||
           !IsSameNativeEntity(q,source) || q.parrySkill is not {chargeF:>0} parry ||
           !q.hasAffect(100) || !IsSameNativeEntity(parry.owner,q))return false;
        var previous=visitorCounterTarget;
        var target=q.nemesisTarget;
        try
        {
            visitorCounterTarget=actor;
            q.nemesisTarget=actor;
            MirrorQueenBlock(q,parry,q.dir);
            return counter.prepareOnOwnerTarget(false,null);
        }
        finally{q.nemesisTarget=target;visitorCounterTarget=previous;}
    }

    private static bool VisitorMeleeReady(Queen q)
    {
        if(LobbySession.NetRef is not {DrivesCombat:true} net || q.nemesisTarget is not {} actor ||
           q.parrySkill is not {} parry || q.parrySkillInf?.props?.count is not int threshold ||
           threshold<0 || q.attackReceivedMemory.melee<=threshold || !parry.isReady() ||
           q.get_isInCutScreenPhase() || q.get_isInTutorialPhase())return false;
        if(TryGetHybridHeroProbeGhost(actor,out var remote))actor=remote;
        int peer=ResolveHostTargetUserId(actor,net.id);
        if(peer==net.id || !IsSameNativeEntity(RemoteDrainActor(peer),actor) ||
           ModEntry.Instance?.TakeQueenSwing(q,peer)!=true)return false;
        q.interruptSkills();
        var focus=q.aTarget;
        try
        {
            // OldSkill.prepare publishes aTarget while #29921 aims at
            // nemesisTarget. They must refer to this same live attacker.
            q.aTarget=actor;
            return parry.prepare(null);
        }
        finally{if(IsSameNativeEntity(q.aTarget,actor))q.aTarget=focus;}
    }

    private static void InstallQueenVisitors()
    {
        Hook_Queen.applyAttackResult+=(orig,q,atk)=>
        {
            if(!IsClient(LobbySession.NetRef) || !IsSameNativeEntity(atk?.source,ModEntry.me) ||
               IsReplayingRemotePlayerHit || suppressMobHitSendDepth>0 ||
               q is not {destroyed:false,life:>0} || !IsSameNativeEntity(q,q._level?.boss) ||
               ModEntry.Instance is not {} mod || LobbySession.NetRef is not {} net ||
               mod.QueenReplySeat(net,q)==null){orig(q,atk);return;}
            // A client already in the defensive animation returns before
            // onDamage and therefore sends no hit. Preserve that return.
            if(atk!.hasTag(18) && StompWindow(q) && mod.VisitorContact(q,QueenNotice.Stomp))return;
            var prior=visitorGuard;
            visitorGuard=q.hasAffect(100) && q.parrySkill?.chargeF>0 && !atk.hasTag(7) &&
                (atk.hasTag(18) || atk.carrier==null && !atk.hasTag(14) && !atk.hasTag(29))?q:null;
            try{orig(q,atk);}
            finally{visitorGuard=prior;}
        };
        Hook_Queen.detectedUrgentThreat+=(orig,q)=>VisitorMeleeReady(q) || VisitorArrowReady(q) || orig(q) ||
            IsHost(LobbySession.NetRef) && VisitorGrenade(q);
    }

    // #8747 PC982..1006, after a melee threat and before an incoming
    // grenade. #8746 narrows the trigger to the actual nemesis' bullets.
    private static bool VisitorArrowReady(Queen q)
    {
        if(LobbySession.NetRef is not {DrivesCombat:true} n || q.nemesisTarget is not {} actor ||
           q.repelBulletSkill is not {} s || q.get_isInCutScreenPhase() || q.get_isInTutorialPhase() ||
           q.repelBulletSkillInf?.props?.count is not int threshold || threshold<0 ||
           q.attackReceivedMemory.ranged<=threshold || !s.isReady())return false;
        if(TryGetHybridHeroProbeGhost(actor,out var remote))actor=remote;
        int peer=ResolveHostTargetUserId(actor,n.id);
        if(peer==n.id || !IsSameNativeEntity(RemoteDrainActor(peer),actor) ||
           ModEntry.Instance?.IncomingQueenArrow(q,peer)!=true)return false;
        return s.prepare(null);
    }
}
