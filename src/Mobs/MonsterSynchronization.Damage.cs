using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using dc;
using dc.en;
using dc.h2d;
using dc.libs.heaps.slib;
using dc.libs.heaps.slib._AnimManager;
using dc.pr;
using dc.tool;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.Tools;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        private static void RunWithSuppressedMobHitSend(Action action)
        {
            if (action == null)
                return;

            suppressMobHitSendDepth++;
            try
            {
                action();
            }
            finally
            {
                suppressMobHitSendDepth--;
            }
        }

        // v35 #21070 first applies normal mob damage, then uses the source
        // Hero's X alone to reflect a melee hit. The attacking player already
        // ran that check. The local Hero borrowed for replay never made contact.
        private static void ResolveSpikedSatyrHit(dc.en.mob.Hook_SpikedSatyr.orig_applyAttackResult orig,
            dc.en.mob.SpikedSatyr mob, AttackData attack)
        {
            const int ranged = 14;
            if (remoteStrike == null || !IsSameNativeEntity(remoteStrike,mob) ||
                attack?.source is not Hero source || !IsSameNativeEntity(source,ModEntry.me ?? ModCore.Modules.Game.Instance?.HeroInstance) ||
                attack.hasTag(ranged))
            {
                orig(mob,attack);
                return;
            }
            attack.addTag(ranged);
            try { orig(mob,attack); }
            finally { attack.removeTag(ranged); }
        }

        // v35 Entity.applyAttackResult (#852) changes life at pc 207-209,
        // then calls onDamage at 219, before onDie. Preserve the entry value
        // only for the matching native invocation, including nested attacks.
        [ThreadStatic] private static (Mob? Target, AttackData? Attack, int Life) activeDebit;

        private static void SampleMobAttack(Hook_Entity.orig_applyAttackResult orig, Entity self, AttackData attack)
        {
            if (self is not Mob target || attack == null || LobbySession.NetRef is not {DrivesCombat:true})
            {
                orig(self,attack);
                return;
            }
            var prior = activeDebit;
            activeDebit = (target,attack,GetMobLifeOrFallback(target,0));
            try
            {
#if TOGETHER_QA
                ModEntry.Instance?.QaMobEntry(target,activeDebit.Life);
#endif
                orig(self,attack);
            }
            finally { activeDebit = prior; }
        }

        private void Hook_Mob_onDamage(Hook_Mob.orig_onDamage orig, Mob self, AttackData i)
        {
            if (self is dc.en.mob.Shield && ReferenceEquals(activeShield,self))
            {
                orig(self,i);
                return;
            }
            // Keep prediction, hit construction and correction on their original
            // inputs. Only the simulator's accounting uses the earlier sample.
            var preDamageLife = GetMobLifeOrFallback(self, 0);
            int measuredBefore = preDamageLife;
            if (activeDebit.Target is {} target && IsSameNativeEntity(target,self) &&
                ModEntry.SameNativeProxy(activeDebit.Attack,i))
            {
                measuredBefore = activeDebit.Life;
                activeDebit = default;
            }
            var localAttack=i!=null && LobbySession.NetRef!=null && IsDamageFromLocalPlayer(i);
            #if TOGETHER_QA
            if(self?.elite==true && IsClient(LobbySession.NetRef))
                Serilog.Log.Information("[QA655] Damage callback actor={Id} local={Local} allowed={Allowed} intent={Damage}",self.cx,localAttack,CanGuestDamageRoomMob(self),ReadAttackIntentDamage(i));
#endif
            if(localAttack && self!=null && IsClient(LobbySession.NetRef) && IsSyncMob(self) &&
                !CanGuestDamageRoomMob(self)) return;
            // Lethal damage runs onDie inside orig, which removes the mob from tracking before this hook resumes.
            // Cache ids before orig so hit|life still sends when the mob is already untracked/destroyed.
            var preSyncOk = false;
            var cachedMobSyncId = -1;
            if (self != null && i != null && LobbySession.NetRef != null && IsSyncMob(self))
            {
                preSyncOk = TryGetMobSyncId(self, out cachedMobSyncId);
            }

            // Read the attack's construction input before vanilla resolves the hit: resolution
            // rewrites the per-target damage fields, and AttackData instances are recycled.
            var attackIntentDamage = ReadAttackIntentDamage(i);
            // Capture provenance before a native onDamage can detach
            // the source or recycle its AttackData. Only attach it to
            // the very same generation and canonical recipient below.
            int visitorGeneration=0;
            var visit=localAttack && preSyncOk && self is dc.en.mob.boss.Queen queen &&
                IsClient(LobbySession.NetRef) && TryGetCurrentLevelIdentityToken(out visitorGeneration)
                ? ModEntry.Instance?.VisitorSource(queen,i!,cachedMobSyncId,visitorGeneration) : null;
            int teamTarget = localAttack && preSyncOk && suppressMobHitSendDepth == 0 && !IsReplayingRemotePlayerHit &&
                self!=null && LobbySession.NetRef is {DrivesCombat:true,CombatPartySize:>=2} && IsMobHostileToPlayers(self)
                ? self.__uid : -1;

            var localClaim = localAttack && preSyncOk && suppressMobHitSendDepth==0 &&
                !IsReplayingRemotePlayerHit && IsHost(LobbySession.NetRef)
                ? remoteHitter.Begin(cachedMobSyncId,0) : default;
            try { orig(self, i); }
            finally
            {
                if(localClaim.Id>0)
                    remoteHitter.Finish(localClaim,measuredBefore>0 &&
                        (preDamageLife<measuredBefore || GetMobLifeOrFallback(self!,preDamageLife)<measuredBefore));
            }

            try
            {
                if (self == null || i == null)
                    return;

                var net = LobbySession.NetRef;
                if (net == null)
                    return;

                if (!IsSyncMob(self) && !preSyncOk)
                    return;

                var isClient = IsClient(net);
                var suppressedClientLethal = isClient && WasClientMobDeathSuppressed(self);
                var tookLifeDelta = self.life < preDamageLife || suppressedClientLethal;
                var becameDead = self.life <= 0 || suppressedClientLethal;
                // Prefer the first native debit. A chain reaction inside
                // onDamage can have a separate owner and a separate receipt.
                int measuredAfter = measuredBefore > preDamageLife ? preDamageLife : self.life;
                bool actualLoss = measuredBefore > 0 && measuredAfter < measuredBefore;
#if TOGETHER_QA
                if(actualLoss)ModEntry.Instance?.QaMobDebit(self,measuredBefore,measuredAfter);
#endif
                if (net.DrivesCombat && localAttack && suppressMobHitSendDepth == 0 &&
                    !IsReplayingRemotePlayerHit && actualLoss)
                {
                    ModEntry.Instance?.CountDamage(net, measuredBefore, measuredAfter);
                    if (teamTarget >= 0)
                        ModEntry.Instance?.RecordTeamHit(net, net.id, cachedMobSyncId, teamTarget, measuredBefore, measuredAfter, 0);
                }
                if(actualLoss && !becameDead && FloorOrigin(self,net) is {} site)
                    ModEntry.Instance?.RecordFloorHealth(net,ModEntry.CurrentNativeWorld(currentLevel),site,
                        FloorProgress.Fraction(self.life,self.maxLife));
                bool shouldReport = false;
                if (IsHost(net))
                {
                    shouldReport = true;
                }
                else if (isClient)
                {
                    shouldReport = localAttack || IsDamageFromLocalPlayer(i);
                    // Fallback for damage-source edge cases: never drop a lethal hit report.
                    if (!shouldReport && tookLifeDelta && becameDead)
                        shouldReport = true;
                }

                if (!shouldReport)
                    return;

                if (System.Threading.Volatile.Read(ref suppressMobHitSendDepth) > 0)
                    return;

                if (!TryGetMobSyncId(self, out var mobSyncId))
                {
                    if (!preSyncOk || !shouldReport)
                        return;
                    mobSyncId = cachedMobSyncId;
                }

                // NetId 0 is reserved. Never report damage against it — that is the courtyard
                // syncId=0 thrash vector once the real owner was gone.
                if (mobSyncId <= 0)
                    return;

                // A locally lethal client hit temporarily restores the mob so the client does not
                // run an unsanctioned death. Still report life=0 to the host; reporting the restored
                // value (usually 1) was the source of elites becoming permanently unkillable.
                var life = suppressedClientLethal ? 0 : GetMobLifeOrFallback(self, 0);
                var damageHint = isClient && shouldReport
                    ? EstimateClientAttackDamageHint(attackIntentDamage, preDamageLife, life, suppressedClientLethal)
                    : 0.0;
                // A front block is resolved only by the attacker. Do not forward the
                // unmitigated input and have the host's own Hero hit the shield again.
                if (isClient && self is dc.en.mob.Shield)
                {
                    damageHint = TogetherCombat.ResolvedShieldDamage(preDamageLife,life,i.inflictedDmg);
                    if (!shouldReport || damageHint <= 0) return;
                }
                bool branch=isClient && HasVerifiedResidentMob(self);
                // A ZDoor can switch authority between hit and receipt, before
                // the first resident snapshot arrives. Only the host knows which
                // path to use. Preserve both native input and resolved damage.
                int parkedDamage=System.Math.Max(i.inflictedDmg,System.Math.Max(0,preDamageLife-life));
                var x = branch ? GetWorldX(self) : GetSyncX(self);
                var y = branch ? GetWorldY(self) : GetSyncY(self);
                var mobType = BuildMobStateTypeSignature(self);

                if (IsHost(net))
                {
                    if (localAttack && actualLoss && !IsReplayingRemotePlayerHit && !self.destroyed)
                        RememberHit(self,net.id,measuredBefore-System.Math.Max(0,measuredAfter));
                    var hx = GetWorldX(self);
                    var hy = GetWorldY(self);
                    var hitEvent = FormattableString.Invariant($"hit|{life}|0|0|{GetCurrentFrame(self):R}");
                    if (TryGetCurrentLevelIdentityToken(out var identityToken))
                    {
                        var update = new NetNode.MobEventUpdate(mobSyncId, hx, hy, NormalizeDir(self.dir), SingleEvent(hitEvent), mobType, identityToken);
                        MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(update));
                        net.SendMobEvents(SingleUpdate(update));
                    }
                }

                if (IsClient(net))
                {
                    lock (Sync)
                    {
                        if (!clientLastReportedMobLife.TryGetValue(self, out var lastLife))
                        {
                            // First locally-confirmed hit for this tracked mob: establish baseline and
                            // propagate immediately when damage actually reduced life.
                            clientLastReportedMobLife[self] = life;
                            var maxLife = self.maxLife;
                            if (life >= maxLife && life > 0 && damageHint <= 0.0)
                                return;
                        }
                        else
                        {
                            // Never drop a killing blow: stale lastLife or host sync can make life look non-decreasing.
                            if (life >= lastLife)
                            {
                                var lethalReport = shouldReport && life <= 0 && lastLife > 0 && preDamageLife > 0;
                                var authoritativeProbe = shouldReport && damageHint > 0.0;
                                if (!lethalReport && !authoritativeProbe)
                                    return;
                            }

                            clientLastReportedMobLife[self] = life;
                        }
                    }

                    if(!TryGetCurrentLevelIdentityToken(out var clientGen))return;
                    var clientHitEvent=GuestHitEvent(net,clientGen,mobSyncId,self,life,damageHint,parkedDamage);
                    if(visit!=null && clientGen==visitorGeneration && cachedMobSyncId==mobSyncId && damageHint>0)
                        clientHitEvent+="|"+visit;
                    if (branch)
                        ModEntry.Instance?.FlushBranchLocationIfDue(net, Environment.TickCount64);
#if TOGETHER_QA
                    if(self.elite || Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="relay")Serilog.Log.Information("[QA655] Sending hit {Hit} branch={Branch} id={Id}",clientHitEvent,branch,mobSyncId);
#endif
                    var clientUpdate = new NetNode.MobEventUpdate(mobSyncId, x, y, 0, SingleEvent(clientHitEvent), mobType, clientGen);
                    MobSyncTrace.LogSendMobEvents(MobSyncNetRoleForTrace(net), SingleUpdate(clientUpdate));
                    if (ModEntry.Instance?.HoldReflectedDamage(i,clientUpdate)!=true)
                        net.SendMobEvents(SingleUpdate(clientUpdate));
                }
            }
            finally
            {
                if (!IsLocalOnlyEphemeralBranchMob(self))
                {
                    TryRecoverClientSyncMobLifeAfterLocalDamage(self, preDamageLife);
                    TryRecoverSuppressedClientMobDie(self, preDamageLife);
                    TryRecoverSuppressedClientBossDie(self, preDamageLife);
                }
            }
        }

    }
}
