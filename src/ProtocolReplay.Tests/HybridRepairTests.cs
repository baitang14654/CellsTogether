using System.Text.Json;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class HybridRepairTests
{
    [Theory]
    [InlineData(8,50,100,13)]
    [InlineData(11,51,73,16)]
    [InlineData(15,0,0,16)]
    public void VisualRoundTrips(int layer,int x,int y,int length)
    {
        var visual=new CoopVisual(3,1,"turret",42,350,580,-100,100,0,"",layer,x,y);
        var parts=("vis|2|1|"+visual.Wire).Split('|');
        Assert.Equal(length,parts.Length);
        Assert.True(CoopVisual.Read(parts,out var decoded));
        Assert.Equal(visual,decoded);
    }

    [Theory]
    [InlineData("16|50|100")]
    [InlineData("8|101|0")]
    [InlineData("8|50|-1")]
    [InlineData("11|50")]
    public void RejectUnsafeSpritePlacement(string extra)=>
        Assert.False(CoopVisual.Read(("vis|2|1|3|1|trap|0|10|20|100|100|0||"+extra).Split('|'),out _));

    [Theory]
    [InlineData("scroll","AnyUp")]
    [InlineData("scroll","AllUp")]
    [InlineData("key","STSEliteKey")]
    public void DropDriftIsIndependentOfPickupReach(string type,string kind)
    {
        Assert.True(DynamicDrop.InRange(50,50,26,62));
        Assert.False(DynamicDrop.InRange(50,50,25,62));
        Assert.False(DynamicDrop.InRange(50,50,26,63));
        Assert.False(DynamicDrop.InRange(int.MinValue,0,int.MaxValue,0));
        Assert.True(DynamicDrop.WithinReach(50,50,55,46));
        Assert.False(DynamicDrop.WithinReach(50,50,56,50));
        Assert.False(DynamicDrop.WithinReach(50,50,50,45));
        if(type=="scroll")Assert.True(TogetherRules.Scroll(kind));
        var ledger=new WorldPickups();
        var receipt=new WorldPickups.Receipt("where",type,50,50,kind,1,true);
        Assert.True(ledger.Commit(receipt));
        var resumed=new WorldPickups();
        resumed.Restore(JsonSerializer.Deserialize<WorldPickups.Save>(JsonSerializer.Serialize(ledger.Capture())));
        Assert.True(resumed.Observe(receipt));
        Assert.True(resumed.Observe(receipt with {Dynamic=false}));
        Assert.False(resumed.Commit(receipt with {Ticket=2}));
        Assert.True(resumed.Get("where",type,50,50,kind)!.Dynamic);
    }

    [Fact] public void RoomProjectionDiscardsLegacyWallet()
    {
        var room=JsonSerializer.Deserialize<RoomResources>("""{"World":"w","Seed":8,"Cells":234,"Revision":3,"Projects":[{"Id":"Sword","Cells":7}],"Permanent":[],"Forge":{},"Blueprints":[]}""");
        Assert.Equal(7,Assert.Single(room!.Projects).Cells);
        Assert.False(JsonSerializer.SerializeToElement(room).TryGetProperty("Cells",out _));
    }

    [Theory]
    [InlineData("Sword",true)]
    [InlineData("forge_1",true)]
    [InlineData("Sword",false)]
    public void OnePersonalDebitOnlyAfterMatchingAcceptance(string project,bool accepted)
    {
        var ledger=new CellReceipts();
        int calls=0,guest=23;
        bool Invest(){calls++;return accepted;}
        (string Scope,long Id,string Project)? pending=("room",7,project);
        Assert.Equal(accepted,ledger.Apply(2,7,project,Invest));
        Assert.Equal(accepted,ledger.Apply(2,7,project,Invest));
        Assert.False(ledger.Apply(2,7,"other",Invest));
        Assert.False(ledger.Apply(2,6,project,Invest));
        Assert.Equal(1,calls);
        Assert.False(InvestmentResult.Settle(ref pending,"old",7,"1"));
        Assert.False(InvestmentResult.Settle(ref pending,"room",6,"1"));
        Assert.False(InvestmentResult.Settle(ref pending,"room",7,"2"));
        Assert.NotNull(pending);
        if(InvestmentResult.Settle(ref pending,"room",7,accepted?"1":"0"))guest--;
        Assert.Null(pending);
        Assert.False(InvestmentResult.Settle(ref pending,"room",7,"1"));
        Assert.Equal(accepted?22:23,guest);
    }

    [Fact] public void GraphPreservesFalseZeroAndMissingValues()
    {
        var data=new GameDataSync.LevelGraphGenDataSync{Locked=false,SpecificBiome="Tumulus",ZDoorLock=true,
            Merchant=0,ShouldBeFlipped=false,ZDoorType=new(){RawIndex=3,IntParam0=0}};
        var round=JsonSerializer.Deserialize<GameDataSync.LevelGraphGenDataSync>(JsonSerializer.Serialize(data))!;
        Assert.False(round.Locked);
        Assert.Null(round.NoHealingShop);
        Assert.True(round.ZDoorLock);
        Assert.False(round.ShouldBeFlipped);
        Assert.Equal(0,round.Merchant);
        Assert.Equal("Tumulus",round.SpecificBiome);
        Assert.Equal(3,round.ZDoorType!.RawIndex);
        Assert.Equal(0,round.ZDoorType.IntParam0);
    }

    private static NativeWorldRecipe Start=>new("room",12,100,100,"PrisonStart",101,42,8,new string('a',64),
        5,0,false,[],[],[],[],Unlocked:["Sword"],Revealed:["Sword","FlyingSword"]);

    [Fact] public void RevealedCanContainLockedItems()
    {
        Assert.True(Start.IsValid());
        Assert.True((Start with {Revealed=null}).IsValid());
        Assert.False((Start with {Revealed=["FlyingSword"]}).IsValid());
        Assert.False((Start with {Revealed=["Sword","bad|id"]}).IsValid());
    }

    [Fact] public void VictoryRejectsReplayedOrCrossRunEntrance()
    {
        Assert.True(Start.IsFreshEntrance("room",100,11));
        Assert.False(Start.IsFreshEntrance("room",100,12));
        Assert.False(Start.IsFreshEntrance("room",100,0));
        Assert.False(Start.IsFreshEntrance("other",100,11));
        Assert.False((Start with {Run=101}).IsFreshEntrance("room",100,11));
        Assert.False((Start with {Map="Tumulus"}).IsFreshEntrance("room",100,11));
    }

    [Fact] public void CellSwitchRequiresNewerSameRunMainLevel()
    {
        var here=new NativeWorldWitness(100,"PrisonStart",101,0,1,42);
        var one=Start with {BossCells=1,Serial=13,Layout=67};
        Assert.True(one.IsCellChange(Start,here));
        Assert.True((Start with {Serial=14}).IsCellChange(one,here with {Layout=67}));
        Assert.False(Start.IsCellChange(one,here with {Layout=67}));
        Assert.False(one.IsCellChange(Start,here with {Branch=1}));
        Assert.False(one.IsCellChange(Start,here with {Layout=19}));
        Assert.False((one with {Run=101}).IsCellChange(Start,here));
        Assert.False((one with {BossCells=0}).IsCellChange(Start,here));
    }
}
