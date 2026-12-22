using Xunit;
using DeadCellsMultiplayerMod.AdvancedCoop;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class Alpha5Tests
{
    [Fact]
    public void ProjectPagesSurviveReorderingAndDuplicates()
    {
        string payload=string.Join(",",Enumerable.Range(0,645).Select(i=>$"Item{i}:{i}:0"))+";ExploKey,WallJumpKey";
        var packets=ProgressPages.Encode(payload,12).ToArray();
        Assert.All(packets,p=>Assert.InRange(p.Length,1,508));
        ProgressPages receiver=new();
        foreach(var p in packets.Skip(1).Reverse())
        {
            Assert.Null(receiver.Read(p.Split('|')));
            Assert.Null(receiver.Read(p.Split('|')));
        }
        Assert.Equal(payload,receiver.Read(packets[0].Split('|')));
        Assert.Null(receiver.Read(packets[0].Split('|')));
        Assert.Null(receiver.Read("book|11|0|1|;".Split('|')));
    }

    [Fact]
    public void NoMixingIncompleteNewSnapshots()
    {
        ProgressPages receiver=new();
        Assert.Null(receiver.Read("book|3|0|2|Sk".Split('|')));
        Assert.Null(receiver.Read("book|4|1|2|;".Split('|')));
        Assert.Null(receiver.Read("book|3|1|2|in".Split('|')));
        Assert.Null(receiver.Read("book|4|0|301|bad".Split('|')));
        Assert.Equal("Flask1:0:0;",receiver.Read("book|4|0|2|Flask1:0:0".Split('|')));
    }

    [Theory]
    [InlineData("ExploKey",true)]
    [InlineData("LadderKey",true)]
    [InlineData("TeleportKey",true)]
    [InlineData("WallJumpKey",true)]
    [InlineData("BreakableGroundKey",true)]
    [InlineData("HomKey",true)]
    [InlineData("VillageKey",false)]
    [InlineData("BossRune5",false)]
    [InlineData("Flask4",false)]
    public void OnlyProgressRunesAreRequestedByGuest(string id,bool shared) =>
        Assert.Equal(shared,TogetherRules.SharedRune(id));

    [Fact]
    public void RecentAttackerAndDistanceMatterRegardlessOfSlot()
    {
        double host=TogetherCombat.ThreatScore(110,0,true,false);
        Assert.True(TogetherCombat.ThreatScore(40,0,false,false)<host);
        Assert.True(TogetherCombat.ThreatScore(120,0,false,true)<host);
        Assert.True(TogetherCombat.ThreatScore(100,0,false,false)>host);
        Assert.True(TogetherCombat.ThreatScore(80,160,false,true)>host);
    }

    [Theory]
    [InlineData(60,60,12,12)]
    [InlineData(60,47,13,13)]
    [InlineData(60,60,0,0)]
    [InlineData(60,0,90,60)]
    public void ResolvedHitsDoNotDependOnCallbackOrder(int before,int after,int inflicted,int result) =>
        Assert.Equal(result,TogetherCombat.ResolvedShieldDamage(before,after,inflicted));
}
