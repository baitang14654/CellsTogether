using Xunit;
using SyncMobs = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha656Tests
{
    [Theory]
    [InlineData("MOBSTATE|")]
    [InlineData("MOBSTATE2|")]
    [InlineData("MOBMOVE|")]
    [InlineData("MOBDRAW|")]
    public void OnlySeparateGridPeerSkipsFrame(string line)
    {
        Assert.True(NetNode.SkipGridSnapshot(4,2,line));
        Assert.True(NetNode.SkipGridSnapshot(2,1,line));
        Assert.False(NetNode.SkipGridSnapshot(4,3,line));
        Assert.False(NetNode.SkipGridSnapshot(0,2,line));
    }

    [Theory]
    [InlineData("MOBEV|")]
    [InlineData("MOBHIT|")]
    [InlineData("MOBDIE|")]
    [InlineData("MOBSTATE20|")]
    [InlineData("TOGETHER|")]
    public void SeparateGridsKeepEvents(string line) =>
        Assert.False(NetNode.SkipGridSnapshot(4,2,line));

    [Fact] public void OnlyExactTileBoundaryNeedsGroundCheck()
    {
        Assert.True(SyncMobs.FeetAtCellEdge(33*24));
        Assert.False(SyncMobs.FeetAtCellEdge(32.57*24));
        Assert.False(SyncMobs.FeetAtCellEdge(33*24-0.1));
        Assert.False(SyncMobs.FeetAtCellEdge(double.NaN));
    }

    [Fact] public void DashStopMustMatchSweptPathAndPlayer()
    {
        Assert.True(SyncMobs.ValidDashStop(-1,3300,3220,3245,3210,0));
        Assert.True(SyncMobs.ValidDashStop(-1,3260,3192,3170,3132,0));
        Assert.False(SyncMobs.ValidDashStop(-1,3260,3230,3170,3132,0));
        Assert.True(SyncMobs.ValidDashStop(1,3100,3250,3230,3270,5));
        Assert.False(SyncMobs.ValidDashStop(1,3300,3220,3245,3210,0));
        Assert.False(SyncMobs.ValidDashStop(-1,3300,3220,3120,3110,0));
        Assert.False(SyncMobs.ValidDashStop(-1,3300,3220,3245,3020,0));
        Assert.False(SyncMobs.ValidDashStop(-1,3300,3220,3245,3210,96));
        Assert.False(SyncMobs.ValidDashStop(-1,3300,3220,double.NaN,3210,0));
    }
}
