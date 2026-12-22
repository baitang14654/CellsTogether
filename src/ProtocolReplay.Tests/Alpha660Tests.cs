using Xunit;
using DeadCellsMultiplayerMod.Interaction;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Serilog;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

[CollectionDefinition("Alpha native singleton loopback",DisableParallelization=true)]
public sealed class AlphaNativeLoopbackCollection { }

[Collection("Alpha native singleton loopback")]
public sealed class Alpha660Tests
{
    [Theory]
    [InlineData("open")]
    [InlineData("cancel")]
    [InlineData("changed-slot")]
    [InlineData("changed-store")]
    [InlineData("native-refusal")]
    [InlineData("native-throws")]
    [InlineData("missing-native-file")]
    [InlineData("confirmed")]
    public void MultiplayerSlotDeletionRequiresTheOriginalSuccessfulConfirmation(string path)
    {
        // Each test uses only owned artificial files in a newly-created OS temporary directory.
        var scratch=Directory.CreateTempSubdirectory("cells-alpha-slot-");
        var live=Path.Combine(scratch.FullName,"synthetic.dat");
        var sidecar=Path.Combine(scratch.FullName,"synthetic.personal.json");
        var neighbor=Path.Combine(scratch.FullName,"different-slot.dat");
        var recoverable=Path.Combine(scratch.FullName,"archive.json");
        try
        {
            if(path!="missing-native-file")File.WriteAllText(live,"own synthetic slot");
            File.WriteAllText(sidecar,"own synthetic metadata");File.WriteAllText(neighbor,"never select this slot");
            var ticket=new ConfirmedSlotRemoval(4,live);
            int yes=0,cancel=0,archived=0;
            void OriginalYes()
            {
                yes++;
                if(path=="native-throws")throw new IOException("test-only: rejected");
                if(path!="native-refusal")File.Delete(live);
            }
            void Archive(){archived++;File.Move(sidecar,recoverable);}
            void Accept()=>ticket.Accept(path=="changed-slot"?6:4,path=="changed-store"?neighbor:live,OriginalYes,()=>cancel++,Archive);
            if(path=="cancel"){ticket.Cancel(()=>cancel++);Accept();}
            else if(path=="native-throws")Assert.Throws<IOException>(Accept);
            else if(path!="open"){Accept();Accept();ticket.Cancel(()=>cancel++);}
            Assert.Equal(path=="confirmed",archived==1);
            Assert.Equal(path!="confirmed",File.Exists(sidecar));
            Assert.Equal(path=="confirmed",File.Exists(recoverable));
            Assert.Equal(path is not ("missing-native-file" or "confirmed"),File.Exists(live));
            Assert.Equal("never select this slot",File.ReadAllText(neighbor));
            Assert.Equal(path is "changed-store" or "changed-slot" or "cancel"?1:0,cancel);
            Assert.Equal(path is "native-refusal" or "native-throws" or "missing-native-file" or "confirmed"?1:0,yes);
        }
        finally
        {
            // The four explicit test-owned paths only; never sweep another directory.
            foreach(var f in new[]{live,sidecar,neighbor,recoverable})if(File.Exists(f))File.Delete(f);
            scratch.Delete();
        }
    }

    [Theory]
    [InlineData(68,98,true)]
    [InlineData(72,98,true)] // source f2048 is inclusive at left+width
    [InlineData(67,98,false)]
    [InlineData(73,98,false)]
    [InlineData(72,97,false)]
    [InlineData(72,99,false)]
    public void RamContactFollowsTheOriginalIntegerFloor(int x,int y,bool expected)=>
        Assert.Equal(expected,new NativeGroundCell(x,y).Matches(68,99,4));

    [Theory]
    [InlineData(72.49,98)]
    [InlineData(72,double.NaN)]
    [InlineData(double.PositiveInfinity,98)]
    [InlineData(72,-2)]
    public void RamReplayDoesNotRoundOrGuess(double x,double y)=>
        Assert.False(NativeGroundCell.TryRead(x,y,out _));

    [Fact]
    public void RamBatchSharesAddressOnlyForAnIdenticalContact()
    {
        Assert.True(NativeGroundCell.TryRead(72,98,out var a));
        Assert.True(NativeGroundCell.TryRead(78,98,out var b));
        var sameBatch=new HashSet<NativeGroundCell>();
        Assert.True(sameBatch.Add(a));Assert.True(sameBatch.Add(b));Assert.False(sameBatch.Add(a));
        Assert.False(a.Matches(73,99,1));Assert.False(b.Matches(73,99,1));
    }

    [Theory]
    [InlineData("p",InterActivatorKind.Plate,"")]
    [InlineData("b",InterActivatorKind.Button,"")]
    [InlineData("t:Brutality",InterActivatorKind.RushTier,"Brutality")]
    [InlineData("t:Survival",InterActivatorKind.RushTier,"Survival")]
    [InlineData("t:Tactic",InterActivatorKind.RushTier,"Tactic")]
    public void InteractionKindSurvivesSendParseAndRelay(string tag,InterActivatorKind kind,string tier)
    {
        var source=new InterPressurePlateEvent(2,6456.5,2136.25,11,"s/AncientTemple",kind,tier);
        var line=NetNode.BuildInterPressurePlateLine(source)!;
        Assert.EndsWith("|"+tag,line);
        Assert.True(NetNode.TryParseInterPressurePlatePayload(line["INTERPLATE|".Length..],2,true,out var ev));
        Assert.Equal((2,6456.5,2136.25,11L,"s/AncientTemple",kind,tier),(ev.UserId,ev.X,ev.Y,ev.Sequence,ev.LevelId,ev.Kind,ev.Tier));
        Assert.Equal(line,NetNode.BuildInterPressurePlateLine(ev));
    }

    [Theory]
    [InlineData("2|7|9|1|map|unknown")]
    [InlineData("2|7|9|1|map|t:FalseTier")]
    [InlineData("2|7|9|1|map|p|extra")]
    [InlineData("2|7|9|0|map|p")]
    [InlineData("2|7|9|1||b")]
    [InlineData("2|NaN|9|1|map|b")]
    public void InvalidTypedInteractionDoesNotFallBackToAnyNearbyActivator(string payload) =>
        Assert.False(NetNode.TryParseInterPressurePlatePayload(payload,2,true,out _));

    [Theory]
    [InlineData("7|9")]
    [InlineData("2|7|9")]
    [InlineData("2|7|9|3")]
    [InlineData("2|7|9|3|map")]
    public void OlderInteractionShapesAreParsedWithoutInventingAType(string payload)
    {
        Assert.True(NetNode.TryParseInterPressurePlatePayload(payload,2,true,out var ev));
        Assert.Equal(InterActivatorKind.Legacy,ev.Kind);
        Assert.True(InterActivatorAddress.MayProject(ev.Kind,InterActivatorKind.Plate,false));
        Assert.True(InterActivatorAddress.MayProject(ev.Kind,InterActivatorKind.Button,false));
        Assert.False(InterActivatorAddress.MayProject(ev.Kind,InterActivatorKind.RushTier,false));
        Assert.False(InterActivatorAddress.MayProject(ev.Kind,InterActivatorKind.Plate,true));
        Assert.False(InterActivatorAddress.MayProject(ev.Kind,InterActivatorKind.Button,true));
    }

    [Theory]
    [InlineData(InterActivatorKind.Button,InterActivatorKind.Plate,false)]
    [InlineData(InterActivatorKind.Plate,InterActivatorKind.Button,false)]
    [InlineData(InterActivatorKind.RushTier,InterActivatorKind.Button,false)]
    [InlineData(InterActivatorKind.Button,InterActivatorKind.RushTier,false)]
    [InlineData(InterActivatorKind.Plate,InterActivatorKind.Plate,true)]
    [InlineData(InterActivatorKind.Button,InterActivatorKind.Button,true)]
    public void KnownInteractionKindsNeverFallThrough(InterActivatorKind requested,InterActivatorKind native,bool okay) =>
        Assert.Equal(okay,InterActivatorAddress.MayProject(requested,native,true));

    [Fact]
    public async Task WireRelaysTypedButtonAndPlateButDoesNotPublishUnconfirmedRushChoices()
    {
        using var log=new LoggerConfiguration().CreateLogger();
        using var host=NetNode.CreateHost(log,new IPEndPoint(IPAddress.Loopback,0));
        var listener=(TcpListener)typeof(NetNode).GetField("_listener",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(host)!;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));var ct=timeout.Token;
        using var sender=new TcpClient();using var observer=new TcpClient();
        var previous=LobbySession.NetRef;
        LobbySession.NetRef=host;
        try
        {
        async Task<StreamReader> Register(TcpClient peer,int id)
        {
            await peer.ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);
            var stream=peer.GetStream();var reader=new StreamReader(stream,Encoding.UTF8,leaveOpen:true);
            Assert.Equal($"WELCOME|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}",await reader.ReadLineAsync(ct));
            Assert.Equal("ID|"+id,await reader.ReadLineAsync(ct));
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"HELLO|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}\n"),ct);
            return reader;
        }
        using var sr=await Register(sender,2);using var or=await Register(observer,3);
        var ids=new HashSet<int>();
        while(true){MainThreadPump.ProcessMainThreadQueue();host.CopyConnectedClientIdsTo(ids);if(ids.Contains(2) && ids.Contains(3))break;await Task.Delay(5,ct);}
        string P(InterActivatorKind kind,int seq,string tier="")=>NetNode.BuildInterPressurePlateLine(new(2,12,18,seq,"test-world",kind,tier))!;
        var lines=new[]{P(InterActivatorKind.Button,1),P(InterActivatorKind.RushTier,2,"Tactic"),P(InterActivatorKind.Plate,3)};
        await sender.GetStream().WriteAsync(Encoding.UTF8.GetBytes(string.Join("\n",lines)+"\n"),ct);
        var hostEvents=new List<InterPressurePlateEvent>();
        while(hostEvents.Count<3)
        {
            MainThreadPump.ProcessMainThreadQueue();
            if(host.TryConsumeInterPressurePlateEvents(out var got))hostEvents.AddRange(got);
            if(hostEvents.Count<3)await Task.Delay(5,ct);
        }
        Assert.Equal(new[]{InterActivatorKind.Button,InterActivatorKind.RushTier,InterActivatorKind.Plate},hostEvents.Select(e=>e.Kind));
        var relayed=new List<string>();
        while(true)
        {
            var next=await or.ReadLineAsync(ct);Assert.NotNull(next);
            if(next!.StartsWith("INTERPLATE|"))relayed.Add(next);
            if(next==lines[2])break;
        }
        Assert.Equal(new[]{lines[0],lines[2]},relayed);
        host.SendInterPressurePlate(1,12,18,4,"test-world",InterActivatorKind.RushTier,"Tactic");
        var commit=NetNode.BuildInterPressurePlateLine(new(1,12,18,4,"test-world",InterActivatorKind.RushTier,"Tactic"));
        while(true){var next=await or.ReadLineAsync(ct);Assert.NotNull(next);if(next==commit)break;}
        }
        finally{if(ReferenceEquals(LobbySession.NetRef,host))LobbySession.NetRef=previous;}
    }

    [Theory]
    [InlineData("throwBomb",false)] // Legacy host: no slot discriminator.
    [InlineData("throwBomb@spin",true)]
    [InlineData("throwBomb@lob",true)]
    [InlineData("throwBomb@unknown",false)]
    [InlineData("smallDash",true)]
    [InlineData("bigStomp",true)]
    [InlineData("switchRoom",false)]
    [InlineData("teleportJump",false)]
    public void OnlyVerifiedCollectorAttacksWaitForTheHost(string skill,bool allowed) =>
        Assert.Equal(allowed,MobSyncPlainSkillPolicy.IsCollectorCommit(skill));

    [Theory]
    [InlineData(0,0)]
    [InlineData(91,96)]
    [InlineData(16383,32767)]
    public void CollectorThrowCarriesExactNativeGroundCells(int cx,int cy)
    {
        Assert.True(CoopCombatScopeRules.TryPackCollectorCell(cx,cy,out int data));
        Assert.True(CoopCombatScopeRules.TryUnpackCollectorCell(data,cx+1,cy+1,out int x,out int y));
        Assert.Equal((cx,cy),(x,y));
        Assert.False(CoopCombatScopeRules.TryUnpackCollectorCell(data,cx,cy+1,out _,out _));
        Assert.False(CoopCombatScopeRules.TryUnpackCollectorCell(data,cx+1,cy,out _,out _));
        Assert.False(CoopCombatScopeRules.TryUnpackNativeDash(data,10000,10000,out _,out _));
    }
    [Theory]
    [InlineData(-1,2)]
    [InlineData(2,-1)]
    [InlineData(12.5,2)]
    [InlineData(2,12.5)]
    [InlineData(16384,2)]
    [InlineData(2,32768)]
    [InlineData(double.NaN,2)]
    [InlineData(2,double.PositiveInfinity)]
    public void CollectorThrowDoesNotGuessInvalidDestinations(double x,double y)
    {
        Assert.False(CoopCombatScopeRules.TryPackCollectorCell(x,y,out _));
        Assert.False(CoopCombatScopeRules.TryUnpackCollectorCell(null,200,200,out _,out _));
        Assert.False(CoopCombatScopeRules.TryUnpackCollectorCell(0,200,200,out _,out _));
        Assert.True(CoopCombatScopeRules.TryPackNativeDash(24,24,out int unrelated));
        Assert.False(CoopCombatScopeRules.TryUnpackCollectorCell(unrelated,200,200,out _,out _));
    }

    [Fact]
    public void BossChargeWaitsForOneHostFinishAndHasABoundedLifetime()
    {
        var action=new ReplicaMeleeAction();
        Assert.False(action.TryExecute(false));
        Assert.True(action.TryExecute(true));
        Assert.False(action.TryExecute(true));
        Assert.True(action.IsExpired(Environment.TickCount64+6501));
    }

    [Theory]
    [InlineData(23,3,750,0.25)]
    [InlineData(8,0.8,400,0.5)]
    [InlineData(5,1.5,0,0)]
    [InlineData(15,1,-1,0)]
    [InlineData(46,0.2,400,1)]
    [InlineData(5,99999,0,1)]
    [InlineData(33,1,0,1)]
    [InlineData(23,double.NaN,20,1)]
    public void ResumeOnlyShortensKnownFiniteControls(int effect,double current,long left,double expected) =>
        Assert.Equal(expected,TimedControl.ResumeFactor(effect,current,left),8);

    [Fact]
    public void ExtendedEquipmentRoundTripsOutOfOrderAndAfterRetry()
    {
        string row=new('Z',128);
        var gear=Enumerable.Range(0,8).Select(i=>new {Id=row,Level=200,Slot=i,Backpack=false,Affixes=Enumerable.Repeat(row,16)});
        string wire=Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{Gold=100000000,Gear=gear}));
        var pieces=wire.Chunk(PersonalAssembly.Size).Select(chars=>new string(chars)).ToArray();
        Assert.InRange(pieces.Length,13,PersonalAssembly.Limit);
        var buffer=new PersonalAssembly();
        for(int retry=0;retry<2;retry++)
        {
            for(int i=pieces.Length-1;i>0;i--)
                Assert.False(buffer.Read(8,90,i,pieces.Length,pieces[i],out _));
            Assert.False(buffer.Read(9,90,0,pieces.Length,pieces[0],out _));
            Assert.True(buffer.Read(8,90,0,pieces.Length,pieces[0],out string body));
            Assert.Equal(wire,body);
        }
        Assert.False(buffer.Read(8,89,0,1,"-",out _));
        buffer.Reset();
        Assert.True(buffer.Read(9,1,0,1,"-",out _));
    }

    [Fact]
    public void ConflictingPagesCannotOverwriteAnAcceptedFragment()
    {
        var pages=new ProgressPages();
        Assert.Null(pages.Read("book|7|0|2|first".Split('|')));
        Assert.Null(pages.Read("book|7|0|2|other".Split('|')));
        Assert.Equal("firstlast",pages.Read("book|7|1|2|last".Split('|')));
        var personal=new PersonalAssembly();
        Assert.False(personal.Read(2,5,0,2,new string('A',300),out _));
        Assert.False(personal.Read(2,5,0,2,new string('B',300),out _));
        Assert.True(personal.Read(2,5,1,2,"AAAA",out string body));
        Assert.Equal(new string('A',304),body);
    }

    [Fact]
    public void CounterReceiptsAreSingleUsePerConnectionDespiteReordering()
    {
        var seen=new ParryReceipts();
        Assert.False(seen.Accept(2,0,1));
        Assert.True(seen.Accept(2,1,2));
        Assert.True(seen.Accept(2,1,1));
        Assert.False(seen.Accept(2,1,1));
        Assert.True(seen.Accept(3,2,1));
        Assert.True(seen.Accept(2,1,66));
        Assert.False(seen.Accept(2,1,2));
        Assert.True(seen.Accept(2,4,1));
    }
}
