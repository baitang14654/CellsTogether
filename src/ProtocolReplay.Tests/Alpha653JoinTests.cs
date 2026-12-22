using Xunit;

namespace DeadCellsMultiplayerMod;

public sealed class Alpha653JoinTests
{
    private static NativeWorldWitness W(string map,int seed=11,int branch=0,int gen=10,ulong layout=423)=>
        new(123,map,seed,branch,gen,layout);

    [Fact] public void FullCacheNeverEvictsItsJustWrittenLevel()
    {
        var a=new BoundedNativeLevelPayload(12,"PrisonStart");
        a.Set("PrisonStart","entry");
        for(int i=1;i<=25;i++)a.Set("m"+i,"g"+i);
        a.Set("TopClockTower","clock-recipe");
        Assert.True(a.TryGetValue("TopClockTower",out var body));
        Assert.Equal("clock-recipe",body);
        Assert.True(a.ContainsKey("PrisonStart"));
        Assert.True(a.ContainsKey("m25"));
        Assert.False(a.ContainsKey("m15"));
        Assert.Equal(12,a.Pairs.Count());
    }

    [Fact] public void RevisitsRefreshOrderAndClearRemovesThePriorRun()
    {
        var a=new BoundedNativeLevelPayload(3,"PrisonStart");
        a.Set("PrisonStart","entry");
        a.Set("ClockTower","old");
        a.Set("StiltVillage","newer");
        a.Set("ClockTower","refreshed");
        a.Set("TopClockTower","new");
        Assert.Equal(new[]{"PrisonStart","ClockTower","TopClockTower"},a.Pairs.Select(x=>x.Key));
        Assert.True(a.TryGetValue("ClockTower",out var body));
        Assert.Equal("refreshed",body);
        a.Clear();
        Assert.Empty(a.Values);
    }

    [Fact] public void SameInstanceUsesTheActorsOwnTileEvenWhenBootstrapBeganElsewhere()
    {
        var host=W("ClockTower");
        var saved=new JoinReturnPoint(host,67,19);
        Assert.Equal(JoinLandingAction.RestoreOwn,JoinLandingPolicy.Decide(false,host,W("PrisonStart"),host,true,true,true,saved,true,true));
        Assert.Equal(JoinLandingAction.Keep,JoinLandingPolicy.Decide(false,host,W("PrisonStart"),host,true,true,true,saved,false,true));
    }

    [Theory]
    [InlineData(12,0,10,423)]
    [InlineData(11,1,10,423)]
    [InlineData(11,0,11,423)]
    [InlineData(11,0,10,424)]
    public void SameMapNameButDifferentSeedBranchGraphOrGenerationCannotUseOldPosition(int seed,int branch,int gen,int layout)
    {
        var host=W("ClockTower");var stale=W("ClockTower",seed,branch,gen,(ulong)layout);
        var saved=new JoinReturnPoint(stale,67,19);
        Assert.Equal(JoinLandingAction.Converge,JoinLandingPolicy.Decide(false,stale,stale,host,true,true,true,saved,true,true));
        Assert.Equal(JoinLandingAction.MeetHost,JoinLandingPolicy.Decide(false,host,stale,host,true,true,true,saved,true,true));
    }

    [Fact] public void NewOrOldProfilesWithoutCoordinatesNeverInventAPosition()
    {
        var host=W("ClockTower");var prev=W("StiltVillage");
        Assert.Equal(JoinLandingAction.Keep,JoinLandingPolicy.Decide(false,host,host,host,true,true,true,null,false,false));
        Assert.Equal(JoinLandingAction.Hold,JoinLandingPolicy.Decide(false,host,prev,host,true,true,true,null,false,false));
        Assert.Equal(JoinLandingAction.MeetHost,JoinLandingPolicy.Decide(false,host,prev,host,true,true,true,null,false,true));
    }

    [Fact] public void StaleHostMissingProfileAndTimeoutAreDistinct()
    {
        var h=W("ClockTower");var p=W("StiltVillage");
        var old=new JoinReturnPoint(h,10,11);
        Assert.Equal(JoinLandingAction.Hold,JoinLandingPolicy.Decide(false,h,p,h,true,false,true,old,true,true));
        Assert.Equal(JoinLandingAction.Hold,JoinLandingPolicy.Decide(false,h,p,h,true,true,false,old,true,true));
        Assert.Equal(JoinLandingAction.Expired,JoinLandingPolicy.Decide(true,h,p,h,true,true,true,old,true,true));
        Assert.Equal(JoinLandingAction.Hold,JoinLandingPolicy.Decide(false,h,p,default,true,true,true,old,true,true));
    }
}
