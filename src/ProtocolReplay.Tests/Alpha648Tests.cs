using DeadCellsMultiplayerMod;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha648Tests
{
    [Theory]
    [InlineData(130,129,false)]
    [InlineData(130,130,true)]
    [InlineData(130,131,true)]
    [InlineData(130,0,false)]
    [InlineData(0,0,true)]
    [InlineData(0,-1,false)]
    [InlineData(130,double.PositiveInfinity,false)]
    public void HealthFramesDoNotReplaceAConfirmedWorldValueWithAnOlderSnapshot(double current,double received,bool expected) =>
        Assert.Equal(expected,TogetherRules.IsFreshHostHealthFrame(current,received));

    [Fact]
    public void ActualInitialProjectileVelocityDrivesFirstFrameAndShortExtrapolation()
    {
        Assert.Equal((100d,160d),TogetherRules.ProjectileSamplePoint(100,160,1,-.5,-90));
        var initial=TogetherRules.ProjectileSamplePoint(100,160,1,-.5,20);
        Assert.Equal(128.8,initial.X,6);
        Assert.Equal(145.6,initial.Y,6);
        var bound=TogetherRules.ProjectileSamplePoint(100,160,1,-.5,200);
        Assert.Equal(154.72,bound.X,6);
        Assert.Equal(132.64,bound.Y,6);
    }

    [Theory]
    [InlineData("CustomKey",true)]
    [InlineData("TeleportKey",true)]
    [InlineData("RustySword",false)]
    [InlineData("VillageKey",false)]
    public void SharedPermanentRuneDoesNotAcceptPersonalGearOrPhysicalMapKeys(string id,bool expected) =>
        Assert.Equal(expected,TogetherRules.SharedRune(id));
}
