using Xunit;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.AdvancedCoop;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class TogetherTests
{
    [Theory]
    [InlineData(0,1000)]
    [InlineData(1,800)]
    [InlineData(2,600)]
    [InlineData(3,400)]
    [InlineData(4,200)]
    [InlineData(5,100)]
    [InlineData(6,100)]
    public void Revive(int bc,int hp) => Assert.Equal(hp,TogetherRules.ReviveHp(1000,bc));

    [Fact] public void NeverReviveDeadOrOverflow()
    {
        Assert.Equal(1,TogetherRules.ReviveHp(1,5));
        Assert.Equal(11,TogetherRules.ReviveHp(101,5));
        Assert.Equal(int.MaxValue,TogetherRules.ReviveHp(int.MaxValue,0));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EveryoneChoosesOnce(int players)
    {
        var round = new ChoiceRound(29,Enumerable.Range(1,players));
        Assert.False(round.Vote(1,28));
        Assert.False(round.Vote(5,29));
        for (int i=players; i>0; --i)
        {
            Assert.False(round.Complete);
            Assert.True(round.Vote(i,29));
            Assert.False(round.Vote(i,29));
        }
        Assert.True(round.Complete);
        Assert.Equal(players,round.Selected);
    }

    [Theory]
    [InlineData(1,1)]
    [InlineData(2,3)]
    [InlineData(3,5)]
    [InlineData(4,7)]
    [InlineData(0,1)]
    [InlineData(int.MaxValue,7)]
    public void EnemyHpByPartySize(int players,int factor) =>
        Assert.Equal((double)factor,BossSyncConstants.PartyHpMultiplier(players));

    [Fact]
    public void ReducingRosterCannotRoundALivingEnemyToDeathOrReviveADeadOne()
    {
        var living=BossHpScaling.ComputeScaledHpCore(1,210,1,210,30,7);
        Assert.Equal((1,30,30),(living.NewLife,living.NewMaxLife,living.NewBaseMaxLife));
        var dead=BossHpScaling.ComputeScaledHpCore(0,210,1,210,30,7);
        Assert.Equal((0,30,30),(dead.NewLife,dead.NewMaxLife,dead.NewBaseMaxLife));
    }

    [Theory]
    [InlineData(1001)]
    [InlineData(1000000001)]
    [InlineData(int.MaxValue)]
    public void EnemyHpDoesNotStackOrWrapOnRepeatedPartyChanges(int original)
    {
        int life=original, max=original, basis=0, previousMax=0;
        double previousFactor=0;
        foreach(var count in new[]{1,2,3,4,4,3,2,1,4,1})
        {
            double factor=BossSyncConstants.PartyHpMultiplier(count);
            (life,max,basis,_)=BossHpScaling.ComputeScaledHpCore(life,max,factor,previousMax,basis,previousFactor);
            Assert.Equal(original,basis);
            Assert.Equal((int)Math.Min((long)original*(2*count-1),int.MaxValue),max);
            Assert.Equal(max,life);
            previousMax=max;
            previousFactor=factor;
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ScrollCanOnlySettleOnceOnEveryPeer(int players)
    {
        const string first = "AnyUp:22:13", next = "AnyUp:23:13";
        var peers = Enumerable.Range(1,players).Select(_ => new ScrollLedger()).ToArray();
        var round = new ChoiceRound(17,Enumerable.Range(1,players));
        for (int i = 0; i < players; ++i)
        {
            Assert.True(peers[i].Open(17,first));
            Assert.True(peers[i].Open(17,first));
            Assert.False(round.Complete);
            round.Vote(i+1,17);
        }
        Assert.True(round.Complete);
        foreach (var peer in peers)
        {
            Assert.True(peer.Finish(17,first));
            Assert.Equal(0,peer.Ticket);
            Assert.True(peer.Spent(first));
            Assert.False(peer.Finish(17,first));
            Assert.False(peer.Open(17,first));
            Assert.False(peer.Open(18,first));
            Assert.True(peer.Open(18,next));
            Assert.False(peer.Finish(17,first));
            Assert.False(peer.Finish(18,first));
            Assert.False(peer.Finish(19,next));
            Assert.Equal(next,peer.Active);
            Assert.True(peer.Finish(18,next));
            Assert.Equal(17,peer.Receipt(first));
            Assert.Equal(18,peer.Receipt(next));
        }
    }

    [Fact] public void ProjectileTerminalBeforeFirstSampleDoesNotResurrectShot()
    {
        var ledger=new ShotLedger();
        var grenade=new ShotPoint(20,2,90,50,1);
        ledger.End(21,1000);
        ledger.Observe(21,grenade,1003);
        Assert.True(ledger.Finished(21));
        Assert.Equal(0,ledger.Nearest(grenade,1004,_=>false,false));
        Assert.Equal(0,ledger.Claim(21,grenade,1004));
        ledger.Observe(22,grenade,1005); // Next real cast still binds normally.
        Assert.Equal(22,ledger.Nearest(grenade,1006,_=>false,false));
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public void DeathRecoveryPreservesFullKillerId(int killer)
    {
        var rows=new[]{new NetNode.MobStateSnapshot(5,50,60,killer,0,-1,"","Archer","",89)};
        Assert.True(MobWireBinary.TryBuildMobStatesBinary(rows,out var packet));
        var back=new List<NetNode.MobStateSnapshot>();
        Assert.True(MobWireBinary.TryParseMobStatesBase64(Convert.ToBase64String(packet!),back));
        var row=Assert.Single(back);
        Assert.Equal((-1,killer,89),(row.MaxLife,row.Dir,row.Generation));
        Assert.EndsWith($"|{killer}\n",MobWireCodec.BuildMobDieLine(new(1,5,50,60,89,"Archer",killer)));
    }

    [Fact] public void LateScrollAndLevelReset()
    {
        var peer = new ScrollLedger();
        const string spot = "BTUp:18:1";
        Assert.True(peer.Finish(5,spot));
        Assert.False(peer.Open(5,spot));
        peer.ClearLevel();
        Assert.False(peer.Spent(spot));
        Assert.False(peer.Open(5,spot));
        Assert.True(peer.Open(6,spot));
        peer.ResetSession();
        Assert.True(peer.Open(1,spot));
    }

    [Fact] public void OfflineVotersAndNonVotersReleaseWait()
    {
        var round = new ChoiceRound(1,[1,2,3,4]);
        round.Vote(1,1);
        round.Vote(2,1);
        round.Prune([1,3]);
        Assert.False(round.Complete);
        Assert.False(round.Vote(2,1));
        round.Prune([1]);
        Assert.True(round.Complete);
    }

    [Fact] public void EquipmentUsesDistinctReproducibleStreams()
    {
        var seeds = Enumerable.Range(1,4).Select(p => TogetherRules.PersonalSeed(42,p)).ToArray();
        Assert.Equal(4,seeds.Distinct().Count());
        Assert.Equal(seeds[2],TogetherRules.PersonalSeed(42,3));
        Assert.NotEqual(seeds[2],TogetherRules.PersonalSeed(43,3));
    }

    [Fact] public void ChatCannotIntroduceWireCommands()
    {
        Assert.Equal("你好世界",TogetherRules.Clean(" 你好|\r\n世界 "));
        Assert.Equal(80,TogetherRules.Clean(new string('哈',150)).Length);
        Assert.Equal("",TogetherRules.Clean("🙂",1));
    }

    [Fact] public void PrivateGearNeverPartOfKeyStock()
    {
        Assert.Contains("VillageKey",TogetherRules.Keys);
        Assert.Contains("BankFloor1Keycard",TogetherRules.Keys);
        Assert.DoesNotContain("WallJumpKey",TogetherRules.Keys);
        Assert.DoesNotContain("BrutalityUp",TogetherRules.Keys);
        Assert.DoesNotContain("SpecialFlask",TogetherRules.Keys);
        Assert.True(TogetherRules.Scroll("TSUp"));
        Assert.False(TogetherRules.Scroll("TacticUp"));
    }
}
