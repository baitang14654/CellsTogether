using System.Net.Sockets;
using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    // Only unconsumed, authenticated, canonical deaths. Stored on this NetNode,
    // never forwarded and never returned to ReadTogether or a replacement lease.
    private readonly record struct ClosingDeath(PublishedSeat Grant,FloorSpawn Site,long At,string Line);
    private readonly List<ClosingDeath>?[] closingDeaths=new List<ClosingDeath>?[PartyLimits.Slots];
    private const int ClosingDeathLimit=32;

    // Called only after observing this lease transition to zero.
    internal bool HasClosingDeaths(int id)=>id is >=2 and <=PartyLimits.MaxPlayers &&
        Volatile.Read(ref closingDeaths[id]) is {Count:>0};

    private static bool FreshFloorPeer(CombatSeat seat,WorldPeerFrame? peer,long now)=>
        peer is {Ready:true} && peer.World.SameGrid(seat.World) && now-peer.At is >=0 and <=4000;

    // Both transports call this after fast-path dispatch declined the exact line.
    // No game object, native callback or room mutation runs on the reader thread.
    private void ObserveClosingDeath(int id,string line,NetworkStream? tcp,SteamClientConnection? steam)
    {
        if(id is <2 or >PartyLimits.MaxPlayers || line.Length>512 || !line.StartsWith("CT1|floorHP|",StringComparison.Ordinal) ||
           !line.EndsWith("|0",StringComparison.Ordinal) || !IsHost || !IsCurrentNetworkSession() ||
           combatSeats[id] is not {Lease:>0,Actor:>0,Seat:{Delegated:true,World.Branch:0}} grant ||
           CombatPlayerLease(id)!=grant.Lease)return;
        long now=Environment.TickCount64;
        var seat=grant.Seat;
        if(seat.Owner!=id || !seat.Contains(id) || seat.Contains(1) || !seat.World.IsValid ||
           !grant.Host.IsValid || grant.Host.Run!=seat.World.Run || grant.Host.SameGrid(seat.World) ||
           !FreshFloorPeer(seat,grant.Witness,now) ||
           !FloorSpawn.Read(line[4..].Split('|'),seat,grant.Actor,id,out var site,out int hp) || hp!=0 ||
           !line.AsSpan(4).SequenceEqual(site.Encode(grant.Actor,seat.Epoch,0)))return;
        lock(_clientsLock)
        {
            if(!IsCurrentNetworkSession() || CombatPlayerLease(id)!=grant.Lease ||
               !ReferenceEquals(combatSeats[id],grant))return;
            if(_useSteamTransport)
            {
                if(steam==null || steam.Closing || steam.AssignedId!=id || !steam.HandshakeComplete ||
                   !_steamClients.TryGetValue(id,out var live) || !ReferenceEquals(live,steam))return;
            }
            else if(tcp==null || !_clients.TryGetValue(id,out var client) || !ReferenceEquals(client.Stream,tcp) ||
                    client.AssignedId!=id || !client.HandshakeComplete || client.Lifetime.IsCancellationRequested)return;
            var rows=closingDeaths[id]??=new();
            for(int i=rows.Count-1;i>=0;i--)
            {
                var entry=rows[i];
                if(now-entry.At>4000 || !ReferenceEquals(entry.Grant.Seat,seat) ||
                   entry.Grant.Actor!=grant.Actor || entry.Grant.Lease!=grant.Lease ||
                   !entry.Grant.Host.SameGrid(grant.Host))rows.RemoveAt(i);
                else if(entry.Site==site)return; // retries cannot extend a death's lifetime
            }
            if(rows.Count<ClosingDeathLimit)rows.Add(new(grant,site,now,line));
        }
    }

    // Once processed on a live lease the normal handler has the final say.
    // If the connection closed between dequeue and the gameplay lease check,
    // keep the receipt. A successful Put is already idempotent.
    internal void ForgetClosingDeath(int id,string data)
    {
        if(id is <2 or >PartyLimits.MaxPlayers || !data.EndsWith("|0",StringComparison.Ordinal))return;
        lock(_clientsLock)
            if(closingDeaths[id] is {} rows)
                for(int i=rows.Count-1;i>=0;i--)
                    if(rows[i].Grant.Lease==CombatPlayerLease(id) &&
                       rows[i].Line.AsSpan(4).SequenceEqual(data))rows.RemoveAt(i);
    }

    // Consume once, before RefreshTravelLeases destroys the old grant. The normal
    // cancellation, session checks, and generic queue lease checks remain intact.
    internal FloorSpawn[] TakeClosingDeaths(int id,long lease,CombatSeat seat,long actor,
        NativeWorldWitness here,WorldPeerFrame peer)
    {
        if(id is <2 or >PartyLimits.MaxPlayers || !IsHost || !IsCurrentNetworkSession())return [];
        List<ClosingDeath>? rows;
        lock(_clientsLock)
        {
            if(CombatPlayerLease(id)!=0 || _clients.ContainsKey(id) || _steamClients.ContainsKey(id))return [];
            rows=Interlocked.Exchange(ref closingDeaths[id],null);
        }
        long now=Environment.TickCount64;
        if(rows is not {Count:>0} || lease<=0 || actor<=0 || !FreshFloorPeer(seat,peer,now) ||
           combatSeats[id] is not {} latest || latest.Lease!=lease || latest.Actor!=actor ||
           !ReferenceEquals(latest.Seat,seat) || !latest.Host.SameGrid(here) || !FreshFloorPeer(seat,latest.Witness,now) ||
           !IsCurrentNetworkSession())return [];
        var sites=new List<FloorSpawn>();
        foreach(var row in rows)
            if(now-row.At is >=0 and <=4000 && row.Grant.Lease==lease && row.Grant.Actor==actor &&
               ReferenceEquals(row.Grant.Seat,seat) && row.Grant.Host.SameGrid(here) &&
               row.Grant.Witness is {} saw && saw.Seq<=peer.Seq && FreshFloorPeer(seat,saw,now))
                sites.Add(row.Site);
        return sites.ToArray();
    }
}
