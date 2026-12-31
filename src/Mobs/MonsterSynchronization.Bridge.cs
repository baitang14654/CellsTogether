using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

internal static class BridgeSkills
{
    internal static bool IsRegular(string? map, bool rush) => map == "Bridge" && !rush;

    internal static bool IsRegular(Behemoth boss) =>
        IsRegular(boss._level?.map?.id?.ToString(), boss.bossRushModifiers?.enabled == true);

    // v35 Behemoth.initSkills (#11631), guards at PCs 27, 86 and 140.
    internal static int RequiredLevel(string skill) => skill switch
    {
        "blazeArmor" => 2,
        "shockWave" => 3,
        "jump" => 4,
        _ => 0
    };
}

/// <summary>
/// Pure policy table for all 6 vanilla bosses whose <c>initSkills()</c> conditionally registers
/// phase-gated or toggle-gated skills (Behemoth, MamaTick, Queen, Beholder, BeholderTtcl, TimeKeeper).
/// </summary>
internal static class DynamicBossSkills
{
    internal static int RequiredBossLevel(string? bossClassName, string? skill, int syncedHostPhase)
    {
        if (string.IsNullOrEmpty(bossClassName) || string.IsNullOrEmpty(skill))
            return 0;

        return bossClassName switch
        {
            "Behemoth" => BridgeSkills.RequiredLevel(skill),
            "MamaTick" => skill switch
            {
                "change position" => 1,
                "impale" => syncedHostPhase is 2 or 4 ? syncedHostPhase : 1,
                "change side" or "spit" or "diagonal slash" or "slash 1" or "slash 3" =>
                    syncedHostPhase >= 3 && syncedHostPhase % 2 == 1 ? syncedHostPhase : 3,
                "harvest" or "slash 2" => syncedHostPhase >= 5 && syncedHostPhase % 2 == 1 ? syncedHostPhase : 5,
                _ => 0
            },
            "Queen" => skill switch
            {
                // Even bossLevel (2, 4, 6) registers ONLY splitScreenTest; odd >= 3 exits 0BC tutorial phase.
                "splitScreenTest" => syncedHostPhase >= 2 && syncedHostPhase % 2 == 0 ? syncedHostPhase : 2,
                "lungeAttack" or "firewave" or "ccStrongOvershield" or "ccStrongComboA" or "ccStrongComboB" or
                "grabHero" or "throwHero" or "shockWave" or "parry" or "parryCounterAtk" or "repelBullets" or
                "disableGrenade" or "removeRoot" or "stompAnswer" or "destroyTurret" or "killPet" or "dispelAOE" or
                "ccQuickHigh" or "ccQuickLow" or "ccQuickFull" or "gapCloser" or "swap" or "backDash" or "taunt" or "fallTp"
                    => syncedHostPhase >= 3 && syncedHostPhase % 2 == 1 ? syncedHostPhase : 3,
                _ => 0
            },
            "Beholder" => skill == "shock" ? 3 : 0,
            "TimeKeeper" => skill == "dash" ? 2 : 0,
            "BeholderTtcl" => skill == "sweep" ? 1 : 0,
            _ => 0
        };
    }

    internal static bool NeedsRebuild(string? bossClassName, string? skill, int requiredLevel, int lastBuiltLevel, bool hasSkill)
    {
        if (requiredLevel <= 0)
            return false;
        if (!hasSkill)
            return true;
        // MamaTick registers "impale" at both normal (lvl 1) and Fury (lvl 2/4) phases with
        // different callbacks; rebuild whenever crossing between normal and Fury impale.
        if (bossClassName == "MamaTick" && skill == "impale")
            return (requiredLevel is 2 or 4) != (lastBuiltLevel is 2 or 4);
        // Queen scales splitScreenTest reality-cut count with even bossLevel (2 vs 4 vs 6).
        if (bossClassName == "Queen" && skill == "splitScreenTest")
            return lastBuiltLevel != requiredLevel;
        return false;
    }
}

public partial class MobsSynchronization
{
    private static readonly ConditionalWeakTable<Mob, StrongBox<int>> s_dynamicBossSkillBuiltLevel = new();

    private static void EnsureBridgeSkill(Behemoth boss, string skill) =>
        EnsureDynamicBossSkill(boss, skill);

    // A confirmed host cast proves this skill is unlocked on the authoritative boss.
    // The client never drives bossLevelUp (#4448); rebuild the native skill table for the
    // required phase without firing phase transitions or mutating bossLevel permanently.
    private static void EnsureDynamicBossSkill(Mob? mob, string? skill,int authoredPhase=0)
    {
        if (mob == null || string.IsNullOrEmpty(skill) || !IsClient(LobbySession.NetRef) ||
            mob.destroyed || mob.life <= 0 || !SameNativeMobLevel(mob._level, ModEntry.me?._level))
            return;

        if (mob is BeholderTtcl ttcl)
        {
            if (skill != "sweep")
                return;
            bool hasSweep = false;
            try { hasSweep = ttcl.hasOldSkill(skill.AsHaxeString()); } catch { }
            if (hasSweep)
                return;
            try
            {
                ttcl.sweepEnable = true;
                ttcl.initSkills();
                Log.Information("[DynamicBossSkill] BeholderTtcl unlock sweep registered={Ok}",
                    ttcl.hasOldSkill(skill.AsHaxeString()));
            }
            catch (Exception ex)
            {
                Log.Warning("[DynamicBossSkill] BeholderTtcl registration failed: {Reason}", ex.Message);
            }
            return;
        }

        if (mob is not dc.en.mob.Boss boss)
            return;

        var className = boss.GetType().Name;
        int syncedPhase = 0;
        BossStateSync.TryGetLastSyncedBossPhase(boss, out syncedPhase);
        if(boss is MamaTick && authoredPhase is 3 or 5 && TickBladeCue.Slash(skill))syncedPhase=authoredPhase;
        int needed = DynamicBossSkills.RequiredBossLevel(className, skill, syncedPhase);
        if (needed <= 0)
            return;

        bool hasSkill = false;
        try { hasSkill = boss.hasOldSkill(skill.AsHaxeString()); } catch { }
        int lastBuilt = s_dynamicBossSkillBuiltLevel.TryGetValue(boss, out var box) ? box.Value : boss.bossLevel;
        if (!(authoredPhase>0 && boss is MamaTick && lastBuilt!=needed) &&
            !DynamicBossSkills.NeedsRebuild(className, skill, needed, lastBuilt, hasSkill))
            return;

        int previous = boss.bossLevel;
        try
        {
            // Queen and MamaTick switch skill tables depending on parity (even vs odd bossLevel),
            // so assign exact `needed` rather than Math.Max(needed, previous).
            boss.bossLevel = (boss is Queen or MamaTick) ? needed : System.Math.Max(needed, previous);
            boss.initSkills();
            s_dynamicBossSkillBuiltLevel.GetOrCreateValue(boss).Value = boss.bossLevel;
            Log.Information("[DynamicBossSkill] {Boss} unlock {Skill} registered={Ok} level={Level} synced={Synced}",
                className, skill, boss.hasOldSkill(skill.AsHaxeString()), boss.bossLevel, syncedPhase);
        }
        catch (Exception ex)
        {
            Log.Warning("[DynamicBossSkill] {Boss} registration failed {Skill}: {Reason}", className, skill, ex.Message);
        }
        finally
        {
            boss.bossLevel = previous;
        }
        if (boss is MamaTick mt && needed is 3 or 5 && !mt.isOnSide)
            BossStateSync.SyncMamaTickSidePresentation(mt, wantSide: true);
    }
}
