using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha644Tests
{
    [Fact]
    public void DebugWarpRejectsNativeMapsThatCannotLoadStandalone()
    {
        Assert.False(ModEntry.IsValidDebugWarpTarget("PrisonRoofCorrupt"));
        Assert.False(ModEntry.IsValidDebugWarpTarget("BossRushHUB"));
    }

    [Theory]
    [InlineData("0;",true)]
    [InlineData("14;3,7,9",true)]
    [InlineData("14;3,3",false)]
    [InlineData("14;15",false)]
    [InlineData("14;0",false)]
    [InlineData("14;1,",false)]
    [InlineData("0",false)]
    [InlineData("-1;",false)]
    public void RosterManifestAcceptsOnlyCompleteBoundedMembership(string wire,bool valid)
    {
        Assert.Equal(valid,MobRosterManifest.TryRead(wire,out var parsed));
        if(valid) Assert.NotNull(parsed);
    }

    [Fact]
    public void TwoSpacedCompleteRostersProveAbsenceOnlyForPreviouslyAllocatedIds()
    {
        var fence=new MobRosterFence();
        Assert.True(fence.Observe(new(8,[2,6]),1000));
        Assert.False(fence.Absent(4));
        // Two halves/late packets read in the same instant aren't evidence.
        Assert.True(fence.Observe(new(9,[2,6,9]),1250));
        Assert.False(fence.Absent(4));
        Assert.True(fence.Observe(new(12,[2,9,12]),4000));
        Assert.True(fence.Absent(4));
        Assert.False(fence.Absent(6)); // present in one of the two complete rosters
        Assert.False(fence.Absent(11)); // newer than the earlier issuance watermark
        Assert.False(fence.Absent(12));
        Assert.False(fence.Observe(new(7,[]),6000));
        Assert.False(fence.Absent(12));
        Assert.True(fence.Observe(new(12,[2,9,12]),7000));
        Assert.True(fence.Absent(6));
        fence.Clear();
        Assert.False(fence.Absent(6));
    }

    [Fact]
    public void RosterSnapshotsDeliveredInShortIntervalsStillEventuallyConfirmAbsence()
    {
        var fence=new MobRosterFence();
        fence.Observe(new(8,[2]),1000);
        fence.Observe(new(8,[2]),1600);
        Assert.False(fence.Absent(4));
        fence.Observe(new(8,[2]),2300);
        Assert.True(fence.Absent(4));
    }

    [Fact]
    public void RosterSnapshotsCannotRetireAnEntityJustReportedPresent()
    {
        var fence=new MobRosterFence();
        fence.Observe(new(8,[2]),1000);
        fence.Observe(new(8,[2]),4000);
        Assert.True(fence.Absent(4));
        fence.Observe(new(8,[2,4]),4100);
        Assert.False(fence.Absent(4));
        fence.Observe(new(8,[2]),4350);
        Assert.False(fence.Absent(4));
        fence.Observe(new(8,[2]),5600);
        fence.Observe(new(8,[2]),7200);
        Assert.True(fence.Absent(4));
    }

    [Fact]
    public void RosterCannotUseAnIdThatWasNotAllocatedAtThePeriodStart()
    {
        var f=new MobRosterFence();
        f.Observe(new(3,[2]),10);
        f.Observe(new(8,[2]),900);
        f.Observe(new(8,[2]),1300);
        Assert.False(f.Absent(6));
        Assert.False(f.Observe(new(8,[6]),1000)); // older local clock sample
        Assert.False(f.Absent(6));
        f.Observe(new(8,[2]),2600);
        Assert.True(f.Absent(6));
    }

    [Fact]
    public void RosterPresenceOverflowFailsClosedUntilTwoCleanWindows()
    {
        var f=new MobRosterFence();
        for(int k=0;k<3;k++)
            f.Observe(new(15000,Enumerable.Range(1+k*4096,4096).ToHashSet()),100+k);
        f.Observe(new(15000,[]),1500);
        Assert.False(f.Absent(14000));
        f.Observe(new(15000,[]),3000);
        Assert.True(f.Absent(14000));
    }

    [Fact]
    public void UnboundMembershipSurvivesBurstButCannotCrossGapsOrRecycleAUid()
    {
        var w=new PersistentRosterMembers<(int,int)>();
        var a=(1,7);var b=(2,3);var recycled=(1,8);
        Assert.Empty(w.Observe(true,0,[a,b]));
        Assert.Empty(w.Observe(true,700,[a]));
        Assert.Equal([a],w.Observe(true,1400,[a,b,recycled]));
        Assert.Empty(w.Observe(false,1500,[a]));
        Assert.Empty(w.Observe(true,3000,[recycled]));
        Assert.Empty(w.Observe(true,3750,[a]));
        Assert.Empty(w.Observe(true,4500,[a,recycled]));
        Assert.Empty(w.Observe(true,4400,[a])); // no proof across clock reset
        Assert.Empty(w.Observe(true,5900,[a]));
        Assert.Equal([a],w.Observe(true,7200,[a]));
    }

    [Fact]
    public void FirstTrulyEmptyRoomStillHasAnAuthoritativeRoster()
    {
        var wire=MobRosterManifest.Encode(0,Array.Empty<int>());
        Assert.Equal("0;",wire);
        Assert.True(MobRosterManifest.TryRead(wire!,out var clean));
        Assert.Empty(clean!.Present);
        Assert.Null(MobRosterManifest.Encode(3,[4]));
    }

    [Theory]
    [InlineData(42,43,7,true)]
    [InlineData(41,43,7,false)]
    [InlineData(42,44,7,false)]
    [InlineData(42,43,8,false)]
    [InlineData(42,43,0,false)]
    public void SameBiomeNameIsNotEnoughToRouteWorldInteractionsOrReflectedShots(int run,int seed,int branch,bool allowed)
    {
        var local=CoopWorldScope.Encode("StiltVillage",42,43,7);
        Assert.Equal(allowed,CoopWorldScope.Matches(local,CoopWorldScope.Encode("StiltVillage",run,seed,branch)));
        Assert.False(CoopWorldScope.Matches(local,"StiltVillage"));
        Assert.False(CoopWorldScope.Matches("",""));
    }

    [Fact]
    public void ConcurrentParriesClaimOneRealShotAndCannotReviveTheHostileVisual()
    {
        var ledger=new ShotLedger();
        var inbound=new ShotPoint(307,1,100,225,-1);
        ledger.Observe(4,inbound,1000);
        Assert.Equal(4,ledger.Claim(4,inbound with {X=80},1100));
        ledger.Observe(4,inbound,1110);
        Assert.True(ledger.Finished(4));
        Assert.Equal(0,ledger.Claim(4,inbound,1120));
        Assert.Equal(0,ledger.Nearest(inbound,1130,_=>false,false));
    }
}
