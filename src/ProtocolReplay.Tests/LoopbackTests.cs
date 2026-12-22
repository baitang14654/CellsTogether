using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Reflection;
using Xunit;
using Serilog;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

public class LoopbackTests
{
    [Fact]
    public void DroppingRemoteStateAlsoInvalidatesExitCommitAndSpawnAnchor()
    {
        using var log = new LoggerConfiguration().CreateLogger();
        using var node = NetNode.CreateHost(log,new IPEndPoint(IPAddress.Loopback,0));
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=typeof(NetNode);
        var gate=type.GetField("_sync",flags)!.GetValue(node)!;
        lock(gate)
        {
            var queue=(NetNode.PendingQueue<NetNode.ExitTransitionCommit>)type
                .GetField("_pendingExitTransitionCommits",flags)!.GetValue(node)!;
            queue.AddBounded(default);
            type.GetField("_latestHostSpawnAnchor",flags)!.SetValue(node,new NetNode.HostSpawnAnchor(2,3,"PrisonStart"));
            Assert.True(node.TryGetHostSpawnAnchor(out _));
            type.GetMethod("ClearRemoteStateLocked",flags)!.Invoke(node,null);
            Assert.False(node.TryGetHostSpawnAnchor(out _));
            Assert.False(node.TryConsumeExitTransitionCommits(out _));
        }
    }

    [Fact]
    public void TransitionNoticeDoesNotMoveCachedCoordinatesToAnotherMap()
    {
        using var log = new LoggerConfiguration().CreateLogger();
        using var host = NetNode.CreateHost(log,new IPEndPoint(IPAddress.Loopback,0));
        var handle = typeof(NetNode).GetMethod("HandleLine",BindingFlags.Instance|BindingFlags.NonPublic)!;
        void Receive(string line) => Assert.True((bool)handle.Invoke(host,[line,2,null])!);
        Receive("2|3864|3600|1|PrisonStart|25");
        Assert.True(host.TryGetRemotePosition(2,out _,out _,out var before));
        Assert.Equal("PrisonStart",before);
        Receive("LEVEL|2|T_Courtyard");
        Assert.False(host.TryGetRemotePosition(2,out _,out _,out _));
        Receive("2|3864|3600|1|PrisonStart|24");
        Receive("2|3864|3600|1||26");
        Receive("2|NaN|3600|1|T_Courtyard|27");
        Assert.False(host.TryGetRemotePosition(2,out _,out _,out _));
        Receive("2|804|696|1|T_Courtyard|28");
        Receive("LEVEL|2|T_Courtyard");
        Receive("2|3864|3600|1|PrisonStart|27");
        Assert.True(host.TryGetRemotePosition(2,out var x,out var y,out var after));
        Assert.Equal("T_Courtyard",after);
        Assert.Equal(804d,x);
        Assert.Equal(696d,y);
    }

    [Fact]
    public async Task ThreeClientsExchangeUtf8VotesAndDisconnect()
    {
        using var log = new LoggerConfiguration().CreateLogger();
        using var host = NetNode.CreateHost(log,new IPEndPoint(IPAddress.Loopback,0));
        LobbySession.NetRef = host;
        var listener = (TcpListener)typeof(NetNode).GetField("_listener", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(host)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        TcpClient[] peers = [new(),new(),new()];
        try
        {
            var readers = new List<StreamReader>();
            foreach (var socket in peers)
            {
                await socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);
                var stream = socket.GetStream();
                var reader = new StreamReader(stream,Encoding.UTF8);
                readers.Add(reader);
                Assert.Equal($"WELCOME|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}",await reader.ReadLineAsync(ct));
                Assert.Equal($"ID|{readers.Count+1}",await reader.ReadLineAsync(ct));
                string msg = $"HELLO|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}\nCT1|chat|你好{readers.Count}\nCT1|vote|PrisonStart|3|AnyUp:8:9\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(msg),ct);
            }
            var votes = new HashSet<int>();
            var chat = new HashSet<string>();
            while (votes.Count != 3 || chat.Count != 3)
            {
                MainThreadPump.ProcessMainThreadQueue();
                while (host.ReadTogether(out var packet))
                    if (packet.Data.StartsWith("chat|")) chat.Add(packet.Data);
                    else if (packet.Data == "vote|PrisonStart|3|AnyUp:8:9") votes.Add(packet.Sender);
                await Task.Delay(10,ct);
            }
            Assert.True(votes.SetEquals([2,3,4]));
            Assert.True(chat.SetEquals(["chat|你好1","chat|你好2","chat|你好3"]));
            var ids = new HashSet<int>();
            host.CopyConnectedClientIdsTo(ids);
            Assert.Equal(3,ids.Count);
            host.SendTogether("say|2|出发");
            foreach (var reader in readers)
            {
                while (await reader.ReadLineAsync(ct) is { } line)
                    if (line == "CT1|say|2|出发") goto received;
                Assert.Fail("Disconnected before receiving chat");
                received: ;
            }
            const string body = "vis|PrisonCourtyard|2|0|0|w_shield_hold|2|0|0|100|100|0|";
            const string device = "vis|PrisonCourtyard|2|7|1|turret|3|100|14|-100|100|0|";
            const string payment = "invest|T_Courtyard|1234|Project_1";
            var stream2 = peers[0].GetStream();
            await stream2.WriteAsync(Encoding.UTF8.GetBytes($"CT1|{body}\nCT1|{device}\nCT1|{payment}\nCT1|{payment}\n"),ct);
            int poses = 0;
            while (poses < 2)
            {
                MainThreadPump.ProcessMainThreadQueue();
                while (host.ReadTogether(out var packet))
                {
                    Assert.Equal(2,packet.Sender);
                    var parts = packet.Data.Split('|');
                    if (parts[0]=="vis")
                    {
                        Assert.True(CoopVisual.Read(parts,out var image));
                        Assert.Equal(poses++ == 0 ? 0 : 7,image.Id);
                    }
                    else Assert.Fail("Legacy collector commands must not reach local gameplay: "+packet.Data);
                }
                await Task.Delay(10,ct);
            }
            // Two players predict a parry of one shot on separate TCP connections.
            ShotLedger shots=new();
            ShotPoint arrow=new(2,1,812,333,1);
            shots.Observe(15,arrow,10);
            foreach (var peer in peers.Take(2))
                await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes($"CT1|parry|PrisonStart|15|{arrow.Wire}|1\n"),ct);
            int claims=0,winner=0;
            while (claims<2)
            {
                MainThreadPump.ProcessMainThreadQueue();
                while (host.ReadTogether(out var packet))
                {
                    var p=packet.Data.Split('|');
                    Assert.Equal("parry",p[0]);
                    Assert.True(ShotPoint.Read(p,out var claim));
                    if (shots.Claim(int.Parse(p[2]),claim,20)>0)
                    {
                        Assert.Equal(0,winner);
                        winner=packet.Sender;
                        host.SendTogether($"turned|PrisonStart|15|{claim.Wire}|{winner}|1");
                    }
                    claims++;
                }
                await Task.Delay(10,ct);
            }
            Assert.InRange(winner,2,3);
            foreach (var reader in readers)
                Assert.Equal($"CT1|turned|PrisonStart|15|{arrow.Wire}|{winner}|1",await reader.ReadLineAsync(ct));
            long priorLease=host.CombatPlayerLease(3);
            Assert.True(priorLease>0);
            await peers[1].GetStream().WriteAsync(Encoding.UTF8.GetBytes("CT1|chat|old-session\n"),ct);
            peers[1].Dispose();
            while (ids.Count == 3)
            {
                await Task.Delay(10,ct);
                ids.Clear();
                host.CopyConnectedClientIdsTo(ids);
            }
            Assert.True(ids.SetEquals([2,4]));
            Assert.Equal(0,host.CombatPlayerLease(3));
            peers[1]=new();
            await peers[1].ConnectAsync((IPEndPoint)listener.LocalEndpoint,ct);
            var replacement=peers[1].GetStream();
            using var freshReader=new StreamReader(replacement,Encoding.UTF8);
            Assert.StartsWith("WELCOME|",await freshReader.ReadLineAsync(ct));
            Assert.Equal("ID|3",await freshReader.ReadLineAsync(ct));
            Assert.True(host.CombatPlayerLease(3)>priorLease);
            await replacement.WriteAsync(Encoding.UTF8.GetBytes(
                $"HELLO|{BuildInfo.NetworkProtocolVersion}|{BuildInfo.Version}\nCT1|chat|new-session\n"),ct);
            while(true)
            {
                MainThreadPump.ProcessMainThreadQueue();
                if(host.ReadTogether(out var next))
                {
                    Assert.Equal((3,"chat|new-session"),next);
                    break;
                }
                await Task.Delay(10,ct);
            }
        }
        finally
        {
            LobbySession.NetRef = null;
            foreach (var peer in peers) peer.Dispose();
        }
    }
}
