using System.Text.Json;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha6411Tests
{
    private static NativeWorldRecipe Sample()=>new("room_1",9,25,26,"PrisonRoof",31,734,14,
        NativeWorldRecipe.Digest("nativeLayout1"),1239,2,false,["LadderKey"],[2,6],
        new(){["visited"]=3},new(){["Fly"]=true});

    [Fact]
    public void OnlyExactRoomAndRunAndNewerSerialAndExactGraphPass()
    {
        var r=Sample();
        Assert.True(r.IsValid());
        Assert.True(r.Matches("room_1",25,"PrisonRoof",8));
        Assert.True(r.Matches("room_1",26,"PrisonRoof",8));
        Assert.False(r.Matches("room_1",26,"PrisonRoof",9));
        Assert.False(r.Matches("room_0",26,"PrisonRoof",8));
        Assert.False(r.Matches("room_1",27,"PrisonRoof",8));
        Assert.False(r.Matches("room_1",26,"T_Roof",8));
        Assert.False(r.MatchesGraph(14,NativeWorldRecipe.Digest("nativeLayout2")));
        Assert.False(r.MatchesGraph(13,r.GraphDigest));
        Assert.True(r.MatchesGraph(14,r.GraphDigest));
    }

    [Fact]
    public void RecipeIsDataOnlyAndBoundsLorePermanentsAndWorldGraph()
    {
        var sample=Sample();
        Assert.NotNull(NativeWorldRecipe.Parse(JsonSerializer.Serialize(sample)));
        var earlier=JsonSerializer.Deserialize<NativeWorldRecipe>(JsonSerializer.Serialize(sample));
        Assert.Equal(2,earlier!.LorePlan.Length);
        Assert.Equal("LadderKey",Assert.Single(earlier.Permanent));
        Assert.False(earlier.Custom);
    }

    [Theory]
    [InlineData("1|72|50|T_Roof|PrisonRoof|883823|883826|0|100|3301|4|-|0",true)]
    [InlineData("1|72|50|T_Roof|PrisonRoof|883823|883826|0|100|3301|-1|883827|3302",true)]
    [InlineData("1|72|50|T_Roof|PrisonRoof",false)]
    [InlineData("1|72|50|T_Roof|PrisonRoof|0|883826|0|100|3301|4|-|0",false)]
    [InlineData("1|72|50|T_Roof|PrisonRoof|883823|883826|0|0|3301|4|-|0",false)]
    [InlineData("1|72|50|T_Roof|PrisonRoof|883823|883826|0|100|3301|-1|883827|0",false)]
    [InlineData("1|72|50|T_Roof|PrisonRoof|883823|883826|0|100|3301|4|883827|3302",false)]
    public void EveryExitRequiresAuthoredNativeSourceAndOneDestinationRule(string wire,bool expected)=>
        Assert.Equal(expected,NetNode.TryParseExitCommitPayload(wire,out _));

    [Fact]
    public void SameVisibleSeedDoesNotMeanTheSameWorld()
    {
        var source=new NativeWorldWitness(55,"PrisonRoof",100,0,77,123);
        Assert.True(source.SameGrid(source with{}));
        Assert.False(source.SameGrid(source with{Run=54}));
        Assert.False(source.SameGrid(source with{Branch=1}));
        Assert.False(source.SameGrid(source with{Layout=124}));
        Assert.False(source.SameGrid(source with{Generation=87}));
    }
}
