using System.Security.Cryptography;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class Alpha645Tests
{
    [Fact]
    public void AnExplicitLocalSlotWinsTheProcessDefaultWithoutHijackingSlotListReads()
    {
        Assert.Equal(8,PersonalSaveBoundary.ResolveSlot(null,8,"7",0));
        Assert.Equal(6,PersonalSaveBoundary.ResolveSlot(6,8,"7",0));
        Assert.Equal(7,PersonalSaveBoundary.ResolveSlot(null,null,"7",0));
        Assert.Equal(4,PersonalSaveBoundary.ResolveSlot(null,null,"-1",4));
    }

    [Fact]
    public void PersonalCheckpointCannotBeReusedInAnotherSlotOrWorld()
    {
        var data=new byte[104];
        new byte[]{0xde,0xad,0xce,0x11}.CopyTo(data,0);
        var seal=PersonalSaveBoundary.Seal(8,"same_coop_id",data);
        Assert.True(PersonalSaveBoundary.IsCheckpoint(8,"same_coop_id",data,seal));
        Assert.False(PersonalSaveBoundary.IsCheckpoint(7,"same_coop_id",data,seal));
        Assert.False(PersonalSaveBoundary.IsCheckpoint(8,"another_coop_id",data,seal));
        Assert.False(PersonalSaveBoundary.IsCheckpoint(8,"same_coop_id",data,Convert.ToHexString(SHA256.HashData(data))));
        data[40]=1;
        Assert.False(PersonalSaveBoundary.IsCheckpoint(8,"same_coop_id",data,seal));
    }

    [Theory]
    [InlineData(3,"my_world",79213,true)]
    [InlineData(2,"my_world",79213,false)]
    [InlineData(3,"their_world",79213,false)]
    [InlineData(3,"my_world",79214,false)]
    public void LateJoinCheckpointBindsTheWorldRunAndOwnSlot(int slot,string world,int seed,bool expected)
    {
        var bytes=new byte[104];
        new byte[]{0xde,0xad,0xce,0x11}.CopyTo(bytes,0);
        var seal=PersonalSaveBoundary.SealRun(3,"my_world",79213,bytes);
        Assert.Equal(expected,PersonalSaveBoundary.IsCheckpoint(slot,world,bytes,seal,seed));
        var old=PersonalSaveBoundary.Seal(3,"my_world",bytes);
        Assert.True(PersonalSaveBoundary.IsCheckpoint(3,"my_world",bytes,old));
        Assert.False(PersonalSaveBoundary.IsCheckpoint(3,"my_world",bytes,old,79213));
    }

    [Theory]
    [InlineData("PrisonStart@8:32:0",true)]
    [InlineData("PrisonStart@8:32:7",false)]
    [InlineData("PrisonStart@8:33:0",false)]
    [InlineData("PrisonStart@9:32:0",false)]
    [InlineData("PrisonRoof@8:32:0",false)]
    public void NativeTelegraphCantLeakToAFormerRoom(string sent,bool expected)
    {
        var words=new[]{"prewarn",sent,"34","8"};
        Assert.Equal(expected,AttackCue.TryRead(words,"PrisonStart@8:32:0",out _));
    }

    [Theory]
    [InlineData(320,1100,632,1190,true)]
    [InlineData(220,400,231,409,false)]
    [InlineData(330,600,330,530,true)]
    [InlineData(double.NaN,600,330,530,false)]
    public void OnlyValidSubstantialDormantPositionChangesRelocate(double oldX,double oldY,double x,double y,bool expected) =>
        Assert.Equal(expected,ReplicaPlacement.ShouldMove(oldX,oldY,x,y));
}
