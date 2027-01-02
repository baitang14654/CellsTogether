using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        internal Delegate[] DamageCallbacks() =>
        [
            FilterRelayHit, Hook_Hero_onDamage, Hook_Hero_checkCursedWeaponHit, RecordLocalDamageContext,
            IsEnvironmentalDamageSource, IsDebugImmortalLocalHero, ShouldEnterFakeDeathFromEarlyDeathHook,
            IsVanillaHeroDeathCineActive, IsClientAwayFromHostInResidentBranch, IsKnownPeerWorldDivergent,
            TryGetRemoteLocationBranch, EmitPartyCue
        ];
    }
}

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    public partial class MobsSynchronization
    {
        // The shipped launcher disables tiered compilation. In a cold session the
        // first remote wind-up or local hit can compile an entire chain on one frame.
        // Bind only our managed callbacks, never call them to warm up the game.
        internal RuntimeMethodHandle[] CombatMethods(ModEntry entry)
        {
            Delegate[] methods =
            [
                Hook_OldSkill_prepare, Hook_OldSkill_execute, Hook_OldMobSkill_prepareOnOwnerTarget,
                Hook_OldMobSkill_execute, Hook_OldMobSkill_executeOnArea, Hook_Mob_setAttackTarget,
                ConsumeIncomingHostMobAttacks, ApplyIncomingHostMobAttacks, ProcessClientMobAttackIntent,
                ProcessClientOldSkillPrepare, ProcessClientOldSkillExecute, NoteClientAttackCommit,
                TryGetMobOldSkill, TrySetClientMobAttackTarget, ResolveClientAttackTargetEntity,
                TrySetMobAttackTargetsExact, TrySetNemesisTargetExact, TryRepairClientMobAttackTarget,
                TryResolveClientDirectPlayerCombatTarget, UpdateReplicaCharge, BindEarlyRelease,
                EnsureDynamicBossSkill, ProcessServantTravel, ProcessServantRoom, ProcessBeastWarning,
                WaitForAuthoritativeCharge, ClientAreaCompletion, EnsureClientMobSkillTargetOrAbort,
                TryGetNativeSurvivor, TryGetScoredNativeFocus, TryResolveSafeBossNemesisTarget,
                TryResolveClientExecuteTargetEntity, TryWakeMobForForcedSimulation,
                IsPreservablePlayerCombatTargetEntity, IsPreservablePlayerCombatTargetForMob,
                IsHardInvalidPlayerTargetEntity, CanHostMobChooseRemotePlayer,
                ShouldPreserveClientAttackMotion, ConsumeHostBossOldSkillFocus,
                RejectUnverifiedReplicaContact, RejectRearReplicaHit, RejectUnverifiedReplicaAttack,
                ..entry.DamageCallbacks()
            ];
            return Array.ConvertAll(methods,static callback=>callback.Method.MethodHandle);
        }

        internal static void CompileCombatMethods(RuntimeMethodHandle[] methods)
        {
            foreach(var method in methods)
            {
                try { RuntimeHelpers.PrepareMethod(method); }
                catch(Exception ex)
                {
                    // A failed preparation must not prevent the original callbacks
                    // from running through the normal runtime compilation path.
                    Serilog.Log.Debug(ex,"[Together] Skipped combat method preparation");
                }
            }
        }
    }
}
