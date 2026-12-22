using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class TeammateTravelPolicyTests
{
    [Fact]
    public void LockedDestinationDoesNotFollowAMateIntoTheNextRoom()
    {
        Assert.True(TeammateTravelPolicy.IsSameDestination("ClockTower",3,"ClockTower",3));
        Assert.False(TeammateTravelPolicy.IsSameDestination("ClockTower",4,"ClockTower",3));
        Assert.False(TeammateTravelPolicy.IsSameDestination("TopClockTower",3,"ClockTower",3));
    }

    [Theory]
    [InlineData(-1,false)]
    [InlineData(0,true)]
    [InlineData(3000,true)]
    [InlineData(3001,false)]
    public void StalePositionDoesNotAuthorizeTravel(long age,bool expected)=>
        Assert.Equal(expected,TeammateTravelPolicy.PositionFresh(age));

    [Fact]
    public void AirAndWallAreNotNativeLandingChoices()
    {
        Assert.True(TeammateTravelPolicy.HasGroundAndHeadroom(16,17,13));
        Assert.False(TeammateTravelPolicy.HasGroundAndHeadroom(16,20,13));
        Assert.False(TeammateTravelPolicy.HasGroundAndHeadroom(16,17,16));
        Assert.False(TeammateTravelPolicy.InInterior(0,16,30,30));
        Assert.False(TeammateTravelPolicy.InInterior(8,29,30,30));
    }

    [Fact]
    public void OnlyValidatedPlayerLocationCanAdvertiseAStandingAnchor()
    {
        Assert.True(TogetherRules.ReadLocation(["loc","2","ClockTower","3","45","61","1","1"],1,2,true,out _,out _,out _,out _));
        Assert.False(TogetherRules.ReadLocation(["loc","2","ClockTower","3","45","61","1","stand"],1,2,true,out _,out _,out _,out _));
        Assert.True(TogetherRules.ReadLocation(["loc","1","ClockTower","0","45","61","1","230","220","1"],2,1,false,out _,out _,out _,out _));
    }

    [Fact]
    public void MinorMotionDoesNotStealAggroButABetterAlternativeDoes()
    {
        Assert.False(HostTargetPressure.LeadsByUsefulMargin(60,64,false));
        Assert.True(HostTargetPressure.LeadsByUsefulMargin(60,69,false));
        Assert.True(HostTargetPressure.LeadsByUsefulMargin(60,66,true));
        Assert.False(HostTargetPressure.PreserveAttackAim(true,true,false));
        Assert.False(HostTargetPressure.PreserveAttackAim(true,false,true));
        Assert.True(HostTargetPressure.PreserveAttackAim(true,true,true));
        Assert.False(HostTargetPressure.CanAccrueChase(7000));
    }

    [Theory]
    [InlineData(true,0,0,-1)]
    [InlineData(true,13,13,-1)]
    [InlineData(true,0,25,25)]
    [InlineData(true,13,25,0)]
    [InlineData(true,13,0,0)]
    [InlineData(false,13,25,0)]
    [InlineData(false,0,25,-1)]
    public void UsesRealDoorsViaTheNativeMainRoom(bool sameMap,int from,int to,int needed)
        =>Assert.Equal(needed,TeammateTravelPolicy.RequiredDoorBranch(sameMap,from,to));
}
