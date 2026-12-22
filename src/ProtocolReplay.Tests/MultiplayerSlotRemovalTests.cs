using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public sealed class MultiplayerSlotRemovalTests : IDisposable
{
    private readonly DirectoryInfo root=Directory.CreateTempSubdirectory("cells-delete-slot-");
    private string Write(string relative)
    {
        string path=Path.Combine(root.FullName,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,relative);
        return path;
    }
    public void Dispose()=>root.Delete(recursive:true);

    [Theory]
    [InlineData(true,true)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public void ConfirmMovesOnlySelectedMultiplayerFiles(bool native,bool guest)
    {
        var names=new List<string>{"user_1.coop.json","user_1.modded.json","room_1.json",
            "player_states_1.json","user_1.dat.bak","user_1.dat.bak2","launch_guard_1.txt"};
        if(native)names.Add("user_1.dat");
        if(guest)names.Add("user_1.personal.json");
        foreach(string name in names)Write("MSave/"+name);
        var keep=new[]{"user_1.dat","user_1.modded.json","MSave/user_10.dat",
            "MSave/player_states_10.json","MSave/user_1.dat.previous"};
        foreach(string file in keep)Write(file);
        var files=MultiplayerSlotFiles.Find(root.FullName,1)!;
        Assert.EndsWith(native?"user_1.dat":"user_1.personal.json",files.Live);
        var ticket=new ConfirmedSlotRemoval(files.Slot,files.Live);
        int refresh=0;
        for(int i=0;i<2;i++)ticket.Accept(1,files.Live,files.Archive,null,()=>refresh++);
        Assert.Equal(1,refresh);
        Assert.Null(MultiplayerSlotFiles.Find(root.FullName,1));
        var archive=Assert.Single(Directory.GetDirectories(Path.Combine(files.Folder,"BeforeSlotDelete")));
        foreach(string name in names)
        {
            Assert.False(File.Exists(Path.Combine(files.Folder,name)));
            Assert.Equal("MSave/"+name,File.ReadAllText(Path.Combine(archive,name)));
        }
        foreach(var file in keep)Assert.Equal(file,File.ReadAllText(Path.Combine(root.FullName,file)));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("different-slot")]
    [InlineData("new-native")]
    [InlineData("gone")]
    public void DeferredConfirmationCannotRemoveChangedSelection(string reason)
    {
        var original=Write("MSave/user_0.personal.json");
        var neighbor=Write("MSave/user_1.dat");
        var files=MultiplayerSlotFiles.Find(root.FullName,0)!;
        var ticket=new ConfirmedSlotRemoval(0,files.Live);
        if(reason=="cancel")ticket.Cancel(null);
        if(reason=="new-native")Write("MSave/user_0.dat");
        if(reason=="gone")File.Delete(original);
        var current=MultiplayerSlotFiles.Find(root.FullName,reason=="different-slot"?1:0);
        ticket.Accept(current?.Slot,current?.Live,files.Archive,null,()=>Assert.Fail("Unexpected deletion"));
        Assert.Equal(reason!="gone",File.Exists(original));
        Assert.True(File.Exists(neighbor));
        Assert.False(Directory.Exists(Path.Combine(files.Folder,"BeforeSlotDelete")));
    }

    [Fact] public void EmptyOrInvalidSlotDoesNotFallBackToAnotherSave()
    {
        Write("user_0.dat");
        Write("MSave/user_0.dat.bak");
        Write("MSave/user_1.dat");
        Write("MSave/user_256.dat");
        foreach(int slot in new[]{-1,0,256})Assert.Null(MultiplayerSlotFiles.Find(root.FullName,slot));
    }
}
