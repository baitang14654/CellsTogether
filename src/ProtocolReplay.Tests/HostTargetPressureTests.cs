using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class HostTargetPressureTests
{
    [Fact]
    public void DistanceAndConfirmedDamageCanIndependentlyDetermineFocus()
    {
        var closer=HostTargetPressure.Score(24,0,0,100,true,false,true,0);
        Assert.True(closer>HostTargetPressure.Score(126,0,0,100,false,false,true,0));
        Assert.True(HostTargetPressure.Score(126,0,23,100,false,false,true,0)>closer);
        Assert.True(closer>HostTargetPressure.Score(126,0,HostTargetPressure.Decay(23,8500),100,false,false,true,0));
    }

    [Fact]
    public void RecentBossSwitchCanSettleForOneActionWithoutLockingTarget()
    {
        var old=HostTargetPressure.Score(48,0,0,4000,false,true,true,0);
        var current=HostTargetPressure.Score(96,0,0,4000,true,true,true,0);
        Assert.True(old>current);
        Assert.True(current+HostTargetPressure.BossFocusSettle(1300)>old);
        Assert.True(HostTargetPressure.BossFocusSettle(3200)<HostTargetPressure.BossFocusSettle(1300));
        Assert.Equal(0,HostTargetPressure.BossFocusSettle(4000));
        Assert.True(HostTargetPressure.Score(48,0,2000,4000,false,true,true,0)>current+HostTargetPressure.BossFocusSettle(1000));
    }

    [Fact]
    public void ChaseAttractionIncreasesSmoothlyAndHasNoEffectWithoutAlternatives()
    {
        Assert.Equal(0,HostTargetPressure.ChaseAttraction(4400));
        Assert.InRange(HostTargetPressure.ChaseAttraction(4600),0,.75);
        Assert.True(HostTargetPressure.ChaseAttraction(20000)>HostTargetPressure.ChaseAttraction(8000));
        Assert.InRange(HostTargetPressure.ChaseAttraction(179000),0,46);
        var busy=HostTargetPressure.Score(48,0,0,4000,true,true,false,0);
        Assert.Equal(busy,HostTargetPressure.Score(48,0,0,4000,true,true,false,65000));
        Assert.True(HostTargetPressure.Score(126,0,0,4000,false,true,true,20000)>busy);
        Assert.True(HostTargetPressure.Score(700,0,0,4000,false,true,true,20000)<busy);
    }
    [Fact]
    public void AConfirmedCloseRecentHitCanRevealTheAttackerRatherThanTheWholeRoom()
    {
        Assert.True(HostTargetPressure.UsesFreshHitAwareness(-24*7,12,18,100,500));
        Assert.False(HostTargetPressure.UsesFreshHitAwareness(-24*10,12,18,100,500));
        Assert.False(HostTargetPressure.UsesFreshHitAwareness(-24*7,49,18,100,500));
        Assert.False(HostTargetPressure.UsesFreshHitAwareness(-24*7,12,5,100,500));
        Assert.False(HostTargetPressure.UsesFreshHitAwareness(-24*7,12,18,100,2101));
    }
    [Fact]
    public void AlternateCanBecomeReadyDuringACommitButCannotTurnAnAttackWhileLocked()
    {
        Assert.False(HostTargetPressure.CanMatureAlternate(false,900,false));
        Assert.False(HostTargetPressure.CanMatureAlternate(false,900,true));
        Assert.True(HostTargetPressure.CanMatureAlternate(true,900,false));
        Assert.True(HostTargetPressure.CanMatureAlternate(true,900,true));
        Assert.False(HostTargetPressure.CanMatureAlternate(true,180,false));
    }
}
