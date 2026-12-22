using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha654AuthorityTests
{
    private const string A="DookuCastle@821:90:44:0123456789abcdef";
    private const string B="DookuCastle@821:90:45:0123456789abcdef";
    private const string C="DookuCastle@821:90:44:1123456789abcdef";

    [Fact] public void SwappingColourOnReplicaCannotSpendAgain()
    {
        var seen=new WorldPickups();
        Assert.True(seen.Commit(new(A,"scroll",14,5,"BTUp",1)));
        Assert.False(seen.Commit(new(A,"scroll",14,5,"TSUp",2)));
        Assert.Equal("BTUp",seen.Get(A,"scroll",14,5)!.Kind);
    }
    [Fact] public void SameNamedBranchAndDifferentLayoutAreIndependent()
    {
        var seen=new WorldPickups();
        Assert.True(seen.Commit(new(A,"scroll",14,5,"BTUp",1)));
        Assert.True(seen.Commit(new(B,"scroll",14,5,"TSUp",2)));
        Assert.True(seen.Commit(new(C,"scroll",14,5,"AnyUp",3)));
    }
    [Fact] public void ReloadRetainsCollectionAndCurrentSharedStock()
    {
        var seen=new WorldPickups();
        Assert.True(seen.Commit(new(A,"key",3,5,"CastleKey",4)));
        seen.SetStock("CastleKey",0);
        var clone=new WorldPickups();clone.Restore(seen.Capture());
        Assert.True(clone.HasStock("CastleKey"));Assert.Equal(0,clone.KeyCount("CastleKey"));
        Assert.False(clone.Commit(new(A,"key",3,5,"CastleKey",5)));
    }
    [Fact] public void ReopeningNewAttemptDoesNotKeepOldReceipt()
    {
        var seen=new WorldPickups();
        seen.Commit(new(A,"key",3,5,"CastleKey",4));
        seen.Restore(null);
        Assert.True(seen.Commit(new(A,"key",3,5,"CastleKey",1)));
    }
    [Fact] public void SameCellDifferentPhysicalFamiliesDoNotEraseEachOther()
    {
        var seen=new WorldPickups();
        Assert.True(seen.Commit(new(A,"scroll",11,2,"BSUp",1)));
        Assert.True(seen.Commit(new(A,"key",11,2,"CastleKey",2)));
    }
    [Theory]
    [InlineData(-1,5,7)]
    [InlineData(20,-2,7)]
    [InlineData(20,5,0)]
    public void MalformedReceiptsAreNotPersisted(int x,int y,int ticket)
    {
        var seen=new WorldPickups();
        Assert.Equal(x==-1 && y==5 && ticket==7,seen.Commit(new(A,"scroll",x,y,"BSUp",ticket)));
    }
    [Fact] public void ReloadCannotEraseEarnedTiersButNextAttemptMayStartFresh()
    {
        var before=new PersonalTierSnapshot(4,3,6);
        Assert.Equal(new(4,5,6),PersonalTierSnapshot.MostProgress(before,new(0,5,1)));
        Assert.Equal(new(0,5,1),PersonalTierSnapshot.MostProgress(null,new(0,5,1)));
    }
    [Theory]
    [InlineData("SewerTtcl|dc.en.mob.SewerTtcl",false)]
    [InlineData("BeholderTtcl|dc.en.mob.boss.BeholderTtcl",true)]
    [InlineData("dc.en.MessengerTtcl",true)]
    [InlineData("Scorpio|Scorpio",false)]
    public void OrdinarySewerTentacleIsNotMistakenForBossPart(string signature,bool attached) =>
        Assert.Equal(attached,ReplicaPartIdentity.IsScriptOwnedTentacle(signature));

    [Fact] public void SupersededRecoveryIgnoresOldPresenceEvenWhenMapNameAndSeedAreReused()
    {
        var former=new NativeWorldWitness(400,"PrisonStart",50,0,11,0x123UL);
        var newer=former with {Generation=12,Layout=0xfedUL};
        var local=former with {Generation=10,Layout=0x456UL};
        Assert.False(WorldRecoveryTicket.CanRetargetSuperseded(former,local,newer,101,100));
        Assert.False(WorldRecoveryTicket.CanRetargetSuperseded(former,local,former,101,102));
        Assert.True(WorldRecoveryTicket.CanRetargetSuperseded(former,local,newer,101,102));
        Assert.True(WorldRecoveryTicket.CanRetargetSuperseded(former,former,former,101,102));
    }

    [Fact] public void RestartRequiresNewerEntranceEvenWhenItReusesSameRunSeed()
    {
        var recipe=new NativeWorldRecipe("room",50,736400,736400,"PrisonStart",736400,17,
            29,new string('A',64),12,0,false,[],[],[],[]);
        Assert.True(recipe.IsFreshEntrance("room",736400,49));
        Assert.False(recipe.IsFreshEntrance("room",736400,50));
        Assert.False(recipe.IsFreshEntrance("room",736400,51));
        Assert.False((recipe with {Run=736401}).IsFreshEntrance("room",736400,49));
        Assert.False((recipe with {Map="DookuCastle"}).IsFreshEntrance("room",736400,49));
    }

    [Fact] public void SwapsNeedBothAuthenticatedLeasesAndNoTimeout()
    {
        var swap=new TradeConsent(1,55,3,89,4000);
        Assert.True(swap.Approve(1,55,2000)); Assert.False(swap.BothConfirmed);
        Assert.False(swap.Approve(3,90,2000)); Assert.False(swap.BothConfirmed);
        Assert.True(swap.Approve(1,55,2000)); Assert.False(swap.BothConfirmed);
        Assert.False(swap.Approve(3,89,4000)); Assert.False(swap.BothConfirmed);
        Assert.True(swap.Approve(3,89,3999)); Assert.True(swap.BothConfirmed);
        Assert.False(swap.Matches(3999,55,90));
        Assert.False(swap.Matches(4000,55,89));
        Assert.True(swap.Matches(3999,55,89));
    }
}
