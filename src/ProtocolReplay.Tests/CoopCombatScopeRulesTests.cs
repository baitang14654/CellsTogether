using Xunit;
namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class CoopCombatScopeRulesTests
{
    private static readonly NativeWorldWitness Tower=new(917429,"ClockTower",917440,0,1511921750,0x40cd8c8ac4ca86e5);

    [Fact]
    public void ManualRepairAcceptsOnlyTheSameRunBiomeAndBranchButCanCorrectLayout()
    {
        Assert.True(CoopCombatScopeRules.SameBranch(Tower,Tower with {Layout=1,Generation=42}));
        Assert.False(CoopCombatScopeRules.SameBranch(Tower,Tower with {Branch=23}));
        Assert.False(CoopCombatScopeRules.SameBranch(Tower,Tower with {Map="Bridge"}));
        Assert.False(CoopCombatScopeRules.SameBranch(Tower,Tower with {Run=7}));
        Assert.False(CoopCombatScopeRules.SameBranch(Tower,default));
    }

    [Fact]
    public void BranchGamePlayDoesNotTreatLeavingABiomeOrACurrentScopeAsASiblingDoor()
    {
        Assert.True(CoopCombatScopeRules.SiblingBranch(Tower,Tower with {Branch=23}));
        Assert.False(CoopCombatScopeRules.SiblingBranch(Tower,Tower with {Layout=1}));
        Assert.False(CoopCombatScopeRules.SiblingBranch(Tower,Tower with {Map="T_ClockTower",Branch=23}));
        Assert.False(CoopCombatScopeRules.SiblingBranch(Tower,Tower with {Run=7,Branch=23}));
    }

    [Fact]
    public void ASingleNativeDirectionalAttackCannotBeExecutedByBothTimerAndAuthority()
    {
        var attack=new ReplicaMeleeAction();
        Assert.False(attack.TryExecute(hostCommit:false));
        Assert.False(attack.HasExecuted);
        Assert.True(attack.TryExecute());
        Assert.True(attack.HasExecuted);
        Assert.False(attack.TryExecute());
        Assert.True(new ReplicaMeleeAction().TryExecute());
    }

    [Theory]
    [InlineData(76,100,1,true)]
    [InlineData(124,100,-1,true)]
    [InlineData(124,100,1,false)]
    [InlineData(76,100,-1,false)]
    [InlineData(94,100,1,false)]
    [InlineData(76,100,0,false)]
    public void DirectionalSwingExcludesOnlyDefiniteRearOfItsCommittedFacing(double hero,double source,int facing,bool expected)=>
        Assert.Equal(expected,CoopCombatScopeRules.IsBehindFacing(hero,source,facing));

    [Fact]
    public void SeparateRegionCombatUsesTheNearbyActorCoordinatesNotHostCameraCoordinates()
    {
        Assert.True(CoopCombatScopeRules.MayConsiderBranchIntent(49.5*24,84.5*24,49,85,24));
        Assert.False(CoopCombatScopeRules.MayConsiderBranchIntent(69.5*24,84.5*24,49,85,24));
        Assert.False(CoopCombatScopeRules.MayConsiderBranchIntent(49.5*24,57.5*24,49,85,24));
    }

    [Fact]
    public void AreaCompletionCannotRearmFromTheFinishingAnimationOrRepeatedCommit()
    {
        var attack=new ReplicaMeleeAction();
        Assert.False(attack.TryExecute(hostCommit:false));
        Assert.True(attack.TryExecute(hostCommit:true));
        Assert.False(attack.TryExecute(hostCommit:true));
        Assert.False(ReplicaMeleeAction.ShouldOpenNextArea(false,true,900));
        Assert.False(ReplicaMeleeAction.ShouldOpenNextArea(true,true,120));
        Assert.False(ReplicaMeleeAction.ShouldOpenNextArea(true,false,1200));
        Assert.True(ReplicaMeleeAction.ShouldOpenNextArea(true,true,360));
    }

    [Theory]
    [InlineData("shuriken",true)]
    [InlineData("front",true)]
    [InlineData("hook",true)]
    [InlineData("levelUpRadius",true)]
    [InlineData("attack",false)]
    [InlineData("shockWave",false)]
    public void HostSequentialFinishRemainsLimitedToAuditedTimeKeeperPlainSkills(string skill,bool expected)
        =>Assert.Equal(expected,MobSyncPlainSkillPolicy.IsTimeKeeperCommit(skill));

    [Theory]
    [InlineData("dash",true)]
    [InlineData("spikesShoot",true)]
    [InlineData("shock",true)]
    [InlineData("tentacles",false)]
    [InlineData("eliteTeleport",false)]
    public void BeholderHostFinishDoesNotControlScriptedPhaseTransitions(string skill,bool expected)
        =>Assert.Equal(expected,MobSyncPlainSkillPolicy.IsBeholderCommit(skill));
    [Theory]
    [InlineData(true,"cc",true)]
    [InlineData(true,"cc2",true)]
    [InlineData(false,"cc2",false)]
    [InlineData(true,"teleport",false)]
    [InlineData(true,"teleportJump",false)]
    [InlineData(true,"wreckingBallThrow",false)]
    public void LighthouseFollowupUsesOneHostFinishNotReplicaTimer(bool survival,string skill,bool expected)
    {
        bool guarded=CoopCombatScopeRules.IsAuthorityTimedAmazonMelee(survival,skill);
        Assert.Equal(expected,guarded);
        if(!guarded)return;
        var action=new ReplicaMeleeAction();
        Assert.False(action.TryExecute(hostCommit:false)); // same native frame, before @oldcc
        Assert.True(action.TryExecute(hostCommit:true));
        Assert.False(action.TryExecute(hostCommit:true)); // duplicate marker
    }

    [Theory]
    [InlineData("@oldprep:shootGrid","Prepare")]
    [InlineData("@oldcc:shootGrid","Finish")]
    [InlineData("shootGrid","Ignore")]
    [InlineData("@oldexec:shootGrid","Ignore")]
    [InlineData("@new:shootGrid","Ignore")]
    [InlineData("@oldcc:stomp","Other")]
    public void NativeHandGridAcceptsOnlyHostPatternAtItsTwoRealBoundaries(string wire,string phase) =>
        Assert.Equal(phase,CoopCombatScopeRules.HandGridCue(wire).ToString());

    [Fact]
    public void NativeConciergeGroundStrikesKeepAdjacentTilesIndependently()
    {
        var native=new double[]{1620,1572,1548,1524,1500,1476,1452,1428,1404};
        Assert.Equal(native.Length,native.Select(x=>CoopCombatScopeRules.NativeFxCell(x,648)).Distinct().Count());
        Assert.Equal(CoopCombatScopeRules.NativeFxCell(1500,648),CoopCombatScopeRules.NativeFxCell(1505,651));
        Assert.NotEqual(CoopCombatScopeRules.NativeFxCell(1500,648),CoopCombatScopeRules.NativeFxCell(1500,672));
    }
    [Fact]
    public void EyeBossNativeDashCarriesItsTwoDimensionalEndpointInTheCommittedStrike()
    {
        Assert.True(CoopCombatScopeRules.TryPackNativeDash(1068.12,948.13,out var p));
        Assert.True(CoopCombatScopeRules.TryUnpackNativeDash(p,2784,1536,out var x,out var y));
        Assert.Equal(1068,x);Assert.Equal(948.25,y);
        Assert.False(CoopCombatScopeRules.TryUnpackNativeDash(p,800,1536,out _,out _));
        Assert.False(CoopCombatScopeRules.TryUnpackNativeDash(0,2784,1536,out _,out _));
        Assert.False(CoopCombatScopeRules.TryUnpackNativeDash(-5,2784,1536,out _,out _));
        Assert.False(CoopCombatScopeRules.TryPackNativeDash(double.NaN,10,out _));
        Assert.False(CoopCombatScopeRules.TryPackNativeDash(8200,10,out _));
    }

    [Theory]
    [InlineData(null,false,false,2)]
    [InlineData(null,false,true,2)]
    [InlineData(42,false,false,2)]
    [InlineData(42,true,false,1)]
    public void PrepareFallbackInvokesEachDistinctNativeModeAtMostOnce(int? data,bool first,bool alternate,int calls)
    {
        var seen=new List<(bool?,int?)>();
        bool worked=CoopCombatScopeRules.PrepareDistinctNativeModes("live-skill",data,(s,mode,value)=>
        {
            Assert.Equal("live-skill",s);seen.Add((mode,value));return mode==null?first:alternate;
        });
        Assert.Equal(first||alternate,worked);
        Assert.Equal(calls,seen.Count);
        Assert.Equal(calls,seen.Distinct().Count());
        Assert.Equal(((bool?)null,data),seen[0]);
        if(calls==2)Assert.Equal(((bool?)true,data),seen[1]);
    }

    [Fact]
    public void PrepareExceptionCannotRepeatAPartiallyAppliedNativeSideEffect()
    {
        int calls=0;
        Assert.Throws<InvalidOperationException>(()=>CoopCombatScopeRules.PrepareDistinctNativeModes(3,null,(s,m,v)=>
        {calls++;throw new InvalidOperationException("native callback");}));
        Assert.Equal(1,calls);
    }
}
