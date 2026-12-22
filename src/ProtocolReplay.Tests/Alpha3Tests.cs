using Xunit;
using DeadCellsMultiplayerMod.AdvancedCoop;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class Alpha3Tests
{
    [Theory]
    [InlineData("book")]
    [InlineData("invest")]
    [InlineData("rune")]
    [InlineData("lore")]
    [InlineData("receipt")]
    public void LegacyHostProgressCannotEnterLocalSlot(string command) =>
        Assert.True(PersonalSaveBoundary.IsLegacyProgressAction(command));

    [Theory]
    [InlineData("bad:-2:1")]
    [InlineData("foo|bar:2:1")]
    [InlineData("ok:14:3")]
    [InlineData(":8:1")]
    public void RejectInvalidBlueprint(string text) => Assert.False(Blueprint.Parse(text,out _));

    [Fact]
    public void TwoGuestsCompeteForFinalCellAndResendBothRequests()
    {
        var ledger = new CellReceipts();
        int left = 1, calls = 0;
        bool Invest() { calls++; if (left==0) return false; --left; return true; }
        Assert.True(ledger.Apply(2,101,"A",Invest));
        Assert.False(ledger.Apply(3,101,"A",Invest));
        Assert.True(ledger.Apply(2,101,"A",Invest));
        Assert.False(ledger.Apply(2,101,"B",Invest));
        Assert.False(ledger.Apply(3,101,"A",Invest));
        Assert.False(ledger.Apply(2,100,"A",Invest));
        Assert.Equal(0,left);
        Assert.Equal(2,calls);
    }

    [Fact]
    public void IndependentCellContributions()
    {
        var ledger = new CellReceipts();
        int cells = 0;
        for (int i=1;i<=8;i++)
            for (int peer=2;peer<=4;peer++)
                Assert.True(ledger.Apply(peer,i,"A",() => ++cells <= 24));
        Assert.Equal(24,cells);
    }

    [Theory]
    [InlineData(0,0,"w_shield_hold",2)]
    [InlineData(0,0,"w_swing",4)]
    [InlineData(0,0,"throw",3)]
    [InlineData(1,2,"turret",3)]
    [InlineData(2,3,"grenade",0)]
    [InlineData(1,0,"",0)]
    public void VisualsRoundTrip(int id,int lib,string group,int frame)
    {
        var expected = new CoopVisual(id,lib,group,frame,341,29,-100,100,128,"");
        Assert.True(CoopVisual.Read(("vis|level|2|"+expected.Wire).Split('|'),out var actual));
        Assert.Equal(expected,actual);
    }

    [Theory]
    [InlineData("vis|level|2|0|3|shield|0|0|0|100|100|0|")]
    [InlineData("vis|level|2|12|3|item|-1|0|0|100|100|0|")]
    [InlineData("vis|level|2|12|3|item|0|0|0|10000000|100|0|")]
    [InlineData("vis|level|2|12|3|item|0|0|0|100|100|0|bad\nicon")]
    public void RejectBadVisuals(string wire) => Assert.False(CoopVisual.Read(wire.Split('|'),out _));
}
