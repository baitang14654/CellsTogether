using dc.en;
using dc.en.mob;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class HybridHeroTests
{
    private static readonly HybridPosition Sample = new(2, 9, 101, 500, 18, 9, .25, .875, 32);

    [Theory]
    [InlineData("Bridge", false, true)]
    [InlineData("Bridge", true, false)]
    [InlineData("BossRush", false, false)]
    [InlineData("T_Bridge", false, false)]
    [InlineData(null, false, false)]
    public void BridgeReplayIsLimitedToTheRegularArena(string? map, bool rush, bool expected) =>
        Assert.Equal(expected, BridgeSkills.IsRegular(map, rush));

    [Theory]
    [InlineData("blazeArmor", 2)]
    [InlineData("shockWave", 3)]
    [InlineData("jump", 4)]
    [InlineData("cc", 0)]
    [InlineData("scream", 0)]
    [InlineData("@contact", 0)]
    [InlineData("jumpDown", 0)]
    public void OnlyNativePhaseAttacksRebuildTheSkillTable(string skill, int level) =>
        Assert.Equal(level, BridgeSkills.RequiredLevel(skill));

    [Fact]
    public void SampleRequiresSamePlayerLeaseAndNativeLevel()
    {
        Assert.True(Sample.Matches(2, 9, 101, 500));
        Assert.False(Sample.Matches(3, 9, 101, 500));
        Assert.False(Sample.Matches(2, 10, 101, 500));
        Assert.False(Sample.Matches(2, 9, 102, 500));
        Assert.False((Sample with { Player = 1 }).Matches(1, 9, 101, 500));
        Assert.False((Sample with { Lease = 0 }).Matches(2, 0, 101, 500));
        Assert.False((Sample with { Level = 0 }).Matches(2, 9, 0, 500));
    }

    [Theory]
    [InlineData(499, false)]
    [InlineData(1500, true)]
    [InlineData(1501, false)]
    public void StaleAndFutureFramesFallBack(long now, bool usable) =>
        Assert.Equal(usable, Sample.Matches(2, 9, 101, now));

    [Fact]
    public void InvalidCoordinatesCannotReachNativeQueries()
    {
        foreach (var invalid in new[] { Sample with { Cx = -1000 }, Sample with { Cy = -1 },
            Sample with { Xr = double.NaN }, Sample with { Yr = double.PositiveInfinity },
            Sample with { Yr = 1.5 }, Sample with { Height = 0 }, Sample with { Height = double.NaN } })
            Assert.False(invalid.Matches(2, 9, 101, 501));
    }

    [Theory]
    [InlineData(typeof(Mob), true)]
    [InlineData(typeof(Zombie), true)]
    [InlineData(typeof(Archer), true)]
    [InlineData(typeof(Bat), true)]
    [InlineData(typeof(Fly), true)]
    [InlineData(typeof(Grenader), false)]
    [InlineData(typeof(Pitcher), false)]
    [InlineData(typeof(Bomber), false)]
    [InlineData(typeof(Hero), false)]
    public void RealGameProxyDispatchIsRestrictedToAuditedDetectionMethods(Type type, bool supported) =>
        Assert.Equal(supported, HybridDetection.Supports(type));

    [Fact]
    public void CompareAndOffPreserveBothPositiveAndNegativeDecisions()
    {
        Assert.Equal(HybridMode.Apply, HybridDetection.ParseMode(null));
        Assert.Equal(HybridMode.Off, HybridDetection.ParseMode("oops"));
        foreach (bool ghost in new[] { true, false })
        {
            foreach (var mode in new[] { "off", " Compare " })
                Assert.Equal(ghost, HybridDetection.Select(HybridDetection.ParseMode(mode), ghost, !ghost));
            Assert.Equal(!ghost, HybridDetection.Select(HybridDetection.ParseMode("apply"), ghost, !ghost));
            Assert.Equal(ghost, HybridDetection.Select(HybridMode.Apply, ghost, null));
        }
    }

    [Theory]
    [InlineData(-144, 60, false, "CheckSight")]
    [InlineData(144.001, 0, false, "Miss")]
    [InlineData(0, -60.001, false, "Miss")]
    [InlineData(-336, 144, true, "Retain")]
    [InlineData(336.001, 0, true, "Miss")]
    [InlineData(0, -144.001, true, "Miss")]
    [InlineData(double.NaN, 0, true, "Miss")]
    [InlineData(0, double.PositiveInfinity, false, "Miss")]
    public void AcquisitionNeedsSightAndRetentionUsesWiderBounds(double dx, double dy, bool keep, string expected) =>
        Assert.Equal(expected, HybridDetection.AfterConeMiss(dx, dy, keep).ToString());

    [Fact]
    public void ADriftingShellCanCrossTheAcquisitionBoundaryBetweenSnapshots()
    {
        double x = (Sample.Cx + Sample.Xr) * 24;
        double mobX = x - 144;
        var snap = HybridDetection.AfterConeMiss(x - mobX, 0, false);
        var drift = HybridDetection.AfterConeMiss(x + .5 - mobX, 0, false);
        Assert.Equal(OutsideCone.CheckSight, snap);
        Assert.Equal(OutsideCone.Miss, drift);
        Assert.Equal(OutsideCone.Retain, HybridDetection.AfterConeMiss(x + .5 - mobX, 0, true));
    }

    [Theory]
    [InlineData(true, 55, 100, false, false, 0, true)]
    [InlineData(true, 56, 100, false, false, 0, false)]
    [InlineData(true, 99, 100, false, false, 1, true)]
    [InlineData(true, 50, 100, true, false, 0, false)]
    [InlineData(true, 50, 100, false, true, 0, false)]
    [InlineData(false, 50, 100, false, false, 1, false)]
    [InlineData(true, 0, 100, false, false, 0, false)]
    public void EliteAngerPhaseMatchesVanillaThresholdAndGuards(bool isElite, int life, int maxLife,
        bool hasAnger, bool hasNoAnger, int brDifficulty, bool expected) =>
        Assert.Equal(expected, MobsSynchronization.ShouldTriggerEliteAngerPhase(
            isElite, life, maxLife, hasAnger, hasNoAnger, brDifficulty));

    [Theory]
    [InlineData(true, 34, false, false)]
    [InlineData(true, 34, true, false)]
    [InlineData(false, 34, false, true)]
    [InlineData(true, 8, false, true)]
    [InlineData(true, 33, false, true)]
    [InlineData(true, 5, false, true)]
    public void ClientAffectSyncNeverPrunesPermanentEliteAnger(bool isElite, int affectId, bool desired, bool expectedPrune) =>
        Assert.Equal(expectedPrune, MobsSynchronization.ShouldPruneSyncedMobAffect(isElite, affectId, desired));

    [Theory]
    [InlineData("EnterThroneRoom", true)]
    [InlineData("EnterThroneRoomAsKing", true)]
    [InlineData("EnterThroneBossRush", true)]
    [InlineData("EnterRoomDeathBoss", true)]
    [InlineData("EnterBehemothRoom", false)]
    [InlineData("EnterQueenRoom", false)]
    [InlineData(null, false)]
    public void PhysicsGatedThroneIntrosAreExcludedFromAutoTurboAndSkip(string? cineName, bool expected) =>
        Assert.Equal(expected, ModEntry.IsPhysicsGatedBossIntroName(cineName));

    [Theory]
    [InlineData(1500.0, 888.0, 1464.0, true, 1392.0)]
    [InlineData(880.0, 888.0, 1464.0, true, 960.0)]
    [InlineData(1180.0, 888.0, 1464.0, false, 1180.0)]
    [InlineData(double.NaN, 888.0, 1464.0, false, double.NaN)]
    public void KingsHandBarrierClampOnlyMovesBossOutsideClosedForceFields(double bossX, double leftX, double rightX,
        bool expectedClamped, double expectedX)
    {
        bool clamped = ModEntry.TryClampKingsHandInsideBarrier(bossX, leftX, rightX, out double result);
        Assert.Equal(expectedClamped, clamped);
        if (!double.IsNaN(expectedX))
            Assert.Equal(expectedX, result, 3);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void PooledDraculaBatsAreProtectedDuringFakeDeathCinematics(bool constructing, bool active, bool expected) =>
        Assert.Equal(expected, ModEntry.ShouldProtectPooledBatFromFakeDeath(constructing, active));

    [Theory]
    [InlineData("Behemoth", "blazeArmor", 1, 2)]
    [InlineData("Behemoth", "shockWave", 1, 3)]
    [InlineData("Behemoth", "jump", 1, 4)]
    [InlineData("MamaTick", "diagonal slash", 1, 3)]
    [InlineData("MamaTick", "slash 1", 1, 3)]
    [InlineData("MamaTick", "slash 3", 1, 3)]
    [InlineData("MamaTick", "harvest", 3, 5)]
    [InlineData("MamaTick", "impale", 1, 1)]
    [InlineData("MamaTick", "impale", 2, 2)]
    [InlineData("MamaTick", "impale", 4, 4)]
    [InlineData("Queen", "splitScreenTest", 1, 2)]
    [InlineData("Queen", "splitScreenTest", 4, 4)]
    [InlineData("Queen", "lungeAttack", 1, 3)]
    [InlineData("Queen", "ccStrongComboA", 1, 3)]
    [InlineData("Queen", "throwHero", 2, 3)]
    [InlineData("Queen", "parry", 2, 3)]
    [InlineData("Beholder", "shock", 1, 3)]
    [InlineData("TimeKeeper", "dash", 1, 2)]
    [InlineData("BeholderTtcl", "sweep", 0, 1)]
    public void DynamicBossSkillsResolveExpectedLevelForAllSixBosses(string boss, string skill, int hostPhase, int expected) =>
        Assert.Equal(expected, DynamicBossSkills.RequiredBossLevel(boss, skill, hostPhase));

    [Theory]
    [InlineData("MamaTick", "impale", 2, 1, true, true)]
    [InlineData("MamaTick", "impale", 1, 2, true, true)]
    [InlineData("MamaTick", "impale", 2, 2, true, false)]
    [InlineData("Queen", "splitScreenTest", 4, 2, true, true)]
    [InlineData("Queen", "splitScreenTest", 4, 4, true, false)]
    [InlineData("Queen", "lungeAttack", 3, 1, false, true)]
    [InlineData("Queen", "lungeAttack", 3, 3, true, false)]
    public void DynamicBossSkillsRebuildOnFuryAndParityTransitions(string boss, string skill,
        int required, int lastBuilt, bool hasSkill, bool expectedRebuild) =>
        Assert.Equal(expectedRebuild, DynamicBossSkills.NeedsRebuild(boss, skill, required, lastBuilt, hasSkill));

    [Theory]
    [InlineData("throwHero", true)]
    [InlineData("parry", true)]
    [InlineData("splitScreenTest", false)]
    public void QueenPlainSkillsAreHostSequenced(string skill, bool expected) =>
        Assert.Equal(expected, MobSyncPlainSkillPolicy.IsQueenCommit(skill));

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void TimeKeeperBotRemainsHittableWhileHidden(bool concealed, bool isTimeKeeperBot, bool expectedBlocked) =>
        Assert.Equal(expectedBlocked, MobsSynchronization.IsMobDamageBlockedByConcealment(concealed, isTimeKeeperBot));

    [Fact]
    public void CrossSpaceBranchCombatAllowsKitedMobsAndRangedHitsInsideMapBounds()
    {
        // Ranged hit 28 tiles X, 12 tiles Y from beacon passes combat intent.
        Assert.True(CoopCombatScopeRules.MayConsiderBranchCombatIntent(78.5 * 24, 97.5 * 24, 50, 85, 24));
        Assert.False(CoopCombatScopeRules.MayConsiderBranchCombatIntent(95.0 * 24, 85.5 * 24, 50, 85, 24));
        // Tick 20-tile reveal wake passes wake intent.
        Assert.True(CoopCombatScopeRules.MayConsiderBranchWakeIntent(70.5 * 24, 85.5 * 24, 50, 85, 24));
        // Sublevel mob kited 25 tiles X and 15 tiles Y from spawn origin still passes.
        Assert.True(CoopCombatScopeRules.MayConsiderBranchMobPosition(75 * 24, 55 * 24, 50 * 24, 40 * 24, 24, 120, 100));
        // Out-of-map coordinates are rejected.
        Assert.False(CoopCombatScopeRules.MayConsiderBranchMobPosition(150 * 24, 55 * 24, 120 * 24, 40 * 24, 24, 120, 100));
    }
}
