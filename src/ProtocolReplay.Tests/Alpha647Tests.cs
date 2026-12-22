using Xunit;
namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;
public sealed class Alpha647Tests
{
    [Theory]
    [InlineData(62,55,8,7,true)]
    [InlineData(55,55,8,7,false)]
    [InlineData(48,55,8,7,false)]
    [InlineData(10,0,8,7,false)]
    [InlineData(0,10,8,7,false)]
    [InlineData(62,55,7,7,false)]
    [InlineData(62,55,6,7,false)]
    [InlineData(62,-1,8,7,false)]
    [InlineData(53,46,9,8,true)]
    public void HitReceiptCanFastForwardButNeverRewindOrInventDeath(int actual,int accepted,int serial,int previous,bool expected) =>
        Assert.Equal(expected,TogetherRules.ShouldApplyGuestHitReceipt(actual,accepted,serial,previous));

    [Fact]
    public void CollectorRetransmissionNeverChargesSharedCellTwice()
    {
        var book=new CellReceipts();
        int wallet=2,investment=0;
        bool Debit(){if(wallet==0)return false;wallet--;investment++;return true;}
        Assert.True(book.Apply(2,81,"Flask1",Debit));
        Assert.True(book.Apply(2,81,"Flask1",Debit));
        Assert.False(book.Apply(2,81,"Flask2",Debit));
        Assert.True(book.Apply(3,81,"Flask1",Debit));
        Assert.False(book.Apply(2,82,"Flask1",Debit));
        Assert.Equal(0,wallet);
        Assert.Equal(2,investment);
    }
}
