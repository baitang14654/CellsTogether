using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class Alpha6410Tests
{
    [Theory]
    [InlineData("loc|1|PrisonRoof|0|72|50|1|883827|883823",2,1,false,true)]
    [InlineData("loc|1|PrisonRoof|0|72|50|1|-773|883823",4,1,false,true)]
    [InlineData("loc|1|PrisonRoof|0|72|50|1|883827|0",2,1,false,false)]
    [InlineData("loc|1|PrisonRoof|0|72|50|1|n|883823",2,1,false,false)]
    [InlineData("loc|1|PrisonRoof|0|72|50|1|883827",2,1,false,false)]
    [InlineData("loc|1|PrisonRoof|0|72|50|1|883827|883823",2,3,false,false)]
    [InlineData("loc|2|PrisonRoof|0|72|50|1|883827|883823",1,2,true,false)]
    [InlineData("loc|2|PrisonRoof|0|72|50|1|883827|883823",3,1,false,false)]
    [InlineData("loc|2|PrisonRoof|0|72|50|1",1,2,true,true)]
    [InlineData("loc|2|PrisonRoof|0|72|50|1",3,1,false,true)]
    public void OnlyTheHostCanAttachItsNativeMapAndRunSeed(string wire,int receiver,int sender,bool host,bool expected) =>
        Assert.Equal(expected,TogetherRules.ReadLocation(wire.Split('|'),receiver,sender,host,out _,out _,out _,out _));

    [Fact]
    public void PermanentRuneBitsKeepTheLegacyMovementFlagsDistinctFromCustomMode()
    {
        Assert.Equal(1,TogetherRules.RoomRuneBit("LadderKey"));
        Assert.Equal(2,TogetherRules.RoomRuneBit("TeleportKey"));
        Assert.Equal(4,TogetherRules.RoomRuneBit("WallJumpKey"));
        Assert.Equal(8,TogetherRules.RoomRuneBit("BreakableGroundKey"));
        Assert.Equal(16,TogetherRules.RoomRuneBit("CustomKey"));
        Assert.Equal(TogetherRules.RoomRuneMaskLimit,TogetherRules.RoomRuneIds.Sum(TogetherRules.RoomRuneBit));
        Assert.All(TogetherRules.RoomRuneIds,k=>Assert.DoesNotContain(k,TogetherRules.Keys));
        Assert.Equal(0,TogetherRules.RoomRuneBit("StartSword"));
        Assert.Equal(0,TogetherRules.RoomRuneBit(null));
    }

    [Fact]
    public void ShrineLocationIsOptionalAndEncodedOnTheSpecificAuthoritativeId()
    {
        NetNode.MobRegistryEntry normal=new(361,99,"Zombie",100,200);
        NetNode.MobRegistryEntry shrine=new(480,99,"Zombie",200,300,78,50);
        Assert.False(normal.HasShrineOrigin);
        Assert.True(shrine.HasShrineOrigin);
        Assert.Equal("MOBREG|99|361,Zombie,100,200;480,Zombie,200,300,78,50\n",MobWireCodec.BuildMobRegistryLine(99,[normal,shrine]));
    }
}
