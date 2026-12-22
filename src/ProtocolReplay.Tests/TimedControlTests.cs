using Xunit;
namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class TimedControlTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(23)]
    [InlineData(46)]
    public void ControlNeedsFiniteNativeDuration(int id)
    {
        Assert.True(TimedControl.Valid(id,1.6));
        foreach(double bad in new[]{0,-2,12.01,99999,double.NaN,double.PositiveInfinity})
            Assert.False(TimedControl.Valid(id,bad));
        Assert.Equal(1.6,TimedControl.Remaining($"5.{id}:1600.33",id));
        foreach(var wire in new[]{$"{id}",$"{id}:12001",$"{id}:-1",$"{id}:NaN",$"1{id}:230"})
            Assert.Equal(0,TimedControl.Remaining(wire,id));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(33)]
    [InlineData(76)]
    [InlineData(-1)]
    public void NeverGrantScriptLocksOrImmunity(int id)
    {
        Assert.False(TimedControl.Valid(id,1));
        Assert.Equal(0,TimedControl.Remaining($"{id}:250",id));
    }

    [Theory]
    [InlineData(2, "hit|786|12|1|24", 24, 0)]
    [InlineData(2, "hit|786|12|1", -1, 0)]
    [InlineData(1, "hit|786|12|1|151.75", -1, 151.75)]
    public void NativeDamageAndHostFrameHaveDifferentSenders(int sender,string wire,int resolved,double frame)
    {
        Assert.True(NetNode.TryParseMobHitEvent(wire,71,24,48,sender,"Zombie",99,out var h));
        Assert.Equal(12,h.DamageHint);
        Assert.Equal(resolved,h.ResolvedDamage);
        Assert.Equal(frame,h.HostFrame);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("99999999999")]
    public void DiscardInvalidBranchDamage(string value)
    {
        Assert.False(NetNode.TryParseMobHitEvent($"hit|786|12|1|{value}",71,24,48,2,"Zombie",99,out _));
    }

    [Fact]
    public void BothThePlayerAndHostActorMustBeNear()
    {
        Assert.True(TimedControl.InReach(240,240,275,237,10,12));
        Assert.False(TimedControl.InReach(240,240,900,237,10,12));
        Assert.False(TimedControl.InReach(240,240,275,237,80,12));
        Assert.False(TimedControl.InReach(double.NaN,240,275,237,10,12));
    }
}
