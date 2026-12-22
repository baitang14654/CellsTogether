using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class Alpha4Tests
{
    [Fact]
    public void PerkMenuOnlyDelaysExitWhileConnectedAndActive()
    {
        Dictionary<int,long> remote=new(){{2,1400},{3,2900}};
        HashSet<int> online=[1,2,3];
        Assert.True(TogetherCombat.WaitingOnPerks(false,remote,online,1500));
        online.Remove(3);
        Assert.False(TogetherCombat.WaitingOnPerks(false,remote,online,1500));
        Assert.True(TogetherCombat.WaitingOnPerks(true,remote,online,1500));
        remote.Clear();
        Assert.False(TogetherCombat.WaitingOnPerks(false,remote,online,1500));
    }

    [Fact]
    public void ReviveWaitsUntilPlayableWithoutOverridingMenus()
    {
        Assert.True(TogetherCombat.CanRestoreControls(false,false,false,false,false,false));
        for (int flag=0;flag<6;flag++)
            Assert.False(TogetherCombat.CanRestoreControls(flag==0,flag==1,flag==2,flag==3,flag==4,flag==5));
    }

    [Fact]
    public void GroundMotionOnlyReplacesStaleAirFrames()
    {
        PeerMovement movement=new();
        movement.Observe(50,30,100);
        movement.Observe(51,27,200);
        Assert.Equal("jumpDown",movement.Resolve("jumpDown",320));
        Assert.Equal("idle",movement.Resolve("jumpDown",360));
        movement.Observe(60,27,370);
        Assert.Equal("run",movement.Resolve("fall",375));
        Assert.Equal("w_shield_hold",movement.Resolve("w_shield_hold",380));
        movement.Observe(60,12,390);
        Assert.Equal("jumpUp",movement.Resolve("jumpUp",405));
    }

    [Theory]
    [InlineData(50,50,0)]
    [InlineData(50,45,5)]
    [InlineData(20,-50,20)]
    [InlineData(20,30,0)]
    public void ShieldOnlyForwardsResolvedDamage(int before,int after,int expected)
        => Assert.Equal(expected,TogetherCombat.ShieldDamage(before,after));

    [Fact]
    public void SimultaneousShieldHitsAccumulateWithoutReplayingAttacker()
    {
        int hp=TogetherCombat.ApplyShieldDamage(20,5);
        hp=TogetherCombat.ApplyShieldDamage(hp,7);
        Assert.Equal(8,hp);
        Assert.Equal(8,TogetherCombat.ApplyShieldDamage(hp,double.NaN));
        Assert.Equal(0,TogetherCombat.ApplyShieldDamage(hp,11));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void OnlyOneWinnerPerProjectile(int kind)
    {
        ShotLedger ledger=new();
        ShotPoint a=new(23,kind,130,140,-1);
        ledger.Observe(41,a,100);
        ledger.Observe(42,a with {X=175},100);
        Assert.Equal(41,ledger.Claim(0,a,101));
        ledger.Observe(41,a,102);
        Assert.True(ledger.Finished(41));
        Assert.Equal(0,ledger.Claim(41,a,103));
        Assert.Equal(0,ledger.Claim(0,a,104));
        Assert.Equal(42,ledger.Claim(42,a with {X=175},105));
    }

    [Fact]
    public void MatchByShooterClassDirectionAndDistance()
    {
        ShotLedger ledger=new();
        ShotPoint a=new(7,1,250,112,-1);
        ledger.Observe(1,a with {Kind=2},10);
        ledger.Observe(2,a with {Dir=1},10);
        ledger.Observe(3,a with {Owner=8},10);
        ledger.Observe(4,a with {X=800},10);
        ledger.Observe(5,a with {X=225},10);
        Assert.Equal(5,ledger.Nearest(a,20,_=>false,false));
        Assert.Equal(0,ledger.Nearest(a,20,id=>id==5,false));
        foreach (int id in new[]{1,2,3,4}) Assert.Equal(0,ledger.Claim(id,a,30));
    }

    [Fact]
    public void LateContactAndLevelReset()
    {
        ShotLedger ledger=new();
        ShotPoint a=new(30,2,10,23,0);
        ledger.Observe(9,a,100);
        ledger.End(9,110);
        Assert.Equal(0,ledger.Nearest(a,140,_=>false,false));
        Assert.Equal(9,ledger.Claim(9,a,200));
        ledger.Observe(10,a,200);
        ledger.End(10,250);
        Assert.Equal(0,ledger.Claim(10,a,1000));
        ledger.Prune(2000);
        Assert.False(ledger.Finished(9));
        ledger.Observe(11,a,2000);
        ledger.Clear();
        Assert.Equal(0,ledger.Claim(11,a,2001));
    }

    [Fact]
    public void ProjectileSnapshotAndThrowRoundTrip()
    {
        ShotPoint a=new(22,2,201,220,1);
        CoopVisual v=new(11,2,"grenade",3,201,220,100,100,-311,"");
        var wire=$"orb|PrisonStart|11|{a.Wire}|{v.Wire}".Split('|');
        Assert.True(ShotPoint.Read(wire,out var point));
        Assert.Equal(a,point);
        Assert.True(CoopVisual.Read(wire[5..],out var image));
        Assert.Equal(v,image);
        var flight=v with { Group="flight", Icon="IceGrenade",Library=0 };
        Assert.True(CoopVisual.Read($"vis|PrisonStart|2|{flight.Wire}".Split('|'),out var sent));
        Assert.Equal(flight,sent);
        wire[4]="3";
        Assert.False(ShotPoint.Read(wire,out _));
        wire[4]="1";
        wire[6]="2147483647";
        Assert.False(ShotPoint.Read(wire,out _));
    }
}
