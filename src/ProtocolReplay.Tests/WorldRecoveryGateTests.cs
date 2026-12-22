using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class WorldRecoveryGateTests
{
    private static readonly NativeWorldWitness Here=new(9123,"PrisonRoof",9127,0,229,0xa11);
    private static WorldRecoveryTicket Ticket()=>new(12,"room_23",Here,0b11100,0b00100,"PrisonRoof",9,NativeWorldRecipe.Digest("world rows"),8);

    [Fact]
    public void PausedAndVerifiedAreNotInterchangeable()
    {
        var w=new WorldRecoveryGate(Ticket(),100);
        Assert.True(w.Observe(2,1,"-"));
        Assert.True(w.Observe(3,1,"-"));
        Assert.True(w.Observe(4,1,"-"));
        Assert.False(w.CanFinish(4500,0b11100));
        Assert.False(w.Observe(3,2,w.Ticket.SnapshotDigest));
        Assert.True(w.Observe(2,2,w.Ticket.SnapshotDigest));
        Assert.True(w.CanFinish(4550,0b11100));
        Assert.Equal(0,w.Unrepaired(0b11100));
    }

    [Fact]
    public void LeavingAndTimeLimitReleaseTheRestOfTheParty()
    {
        var w=new WorldRecoveryGate(Ticket(),100);
        w.Observe(3,1,"-");
        w.Observe(4,1,"-");
        Assert.True(w.CanFinish(700,0b11000));
        Assert.True(w.CanFinish(100+WorldRecoveryGate.DeadlineMs,0b11100));
        Assert.Equal(4,w.Unrepaired(0b11100));
        Assert.Equal(24,w.Ready(0b11100));
    }

    [Fact]
    public void TwoStableSameAreaMeasurementsDistinguishWrongGridFromNormalBranches()
    {
        var window=new WorldMismatchWindow();
        Assert.False(window.Observe(Here,Here with {Branch=84},1,0,true));
        Assert.False(window.Observe(Here,Here with {Map="T_Bridge"},2,650,true));
        Assert.False(window.Observe(Here,Here with {Layout=0xa12},3,1300,true));
        Assert.False(window.Observe(Here,Here with {Layout=0xa12},3,1700,true));
        Assert.True(window.Observe(Here,Here with {Layout=0xa12},4,1950,true));
        Assert.False(window.Observe(Here,Here,5,2600,true));
    }

    [Fact]
    public void AuthorityTicketRoundTripsWithoutPersonalData()
    {
        var t=Ticket();
        Assert.True(WorldRecoveryTicket.TryRead(t.Wire().Split('|'),out var parsed));
        Assert.Equal(t,parsed);
        Assert.Equal(16,t.Wire().Split('|').Length);
    }

    [Fact]
    public void ManualRefreshOnlyCancelsOnAnUnchangedMatchingGrid()
    {
        var t=Ticket() with {Manual=true};
        Assert.True(WorldRecoveryTicket.TryRead(t.Wire().Split('|'),out var parsed));
        Assert.Equal(t,parsed);
        Assert.True(t.MayRefreshInPlace(Here,true,false));
        Assert.False(Ticket().MayRefreshInPlace(Here,true,false));
        Assert.False(t.MayRefreshInPlace(Here,false,false));
        Assert.False(t.MayRefreshInPlace(Here,true,true));
        foreach(var drift in new[] { Here with {Run=9124},Here with {Map="PrisonStart"},
            Here with {Branch=1},Here with {Seed=12},Here with {Layout=0x222},Here with {Generation=4} })
            Assert.False(t.MayRefreshInPlace(drift,true,false));
        var invalid=t.Wire().Split('|');
        invalid[15]="2";
        Assert.False(WorldRecoveryTicket.TryRead(invalid,out _));
        Assert.False(WorldRecoveryTicket.TryRead(invalid[..15],out _));
    }
}
