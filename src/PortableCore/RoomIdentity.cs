using System.Security.Cryptography;
using System.Text;

namespace DeadCellsMultiplayerMod;

// The host lives in the native save. Players[] only ever stores guests.
// Sharing an installation must not make a guest the owner of the host's
// scrolls, purchases, or trades, even after reconnecting with another peer id.
internal static class RoomIdentity
{
    internal static string Local(string world,string playerId)=>Tag(world+"|"+playerId);
    private static string Tag(string value)=>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..40];

    internal static string Guest(string token,string host)=>
        string.Equals(token,host,StringComparison.OrdinalIgnoreCase)
            ?Tag("relay:guest:"+host.ToUpperInvariant()):token.ToUpperInvariant();

    // An old shared-profile game has one guest in Players under the host's
    // key. Keep their personal inventory. Never copy a host reward to a guest.
    internal static bool RecoverLocalGuest<T>(Dictionary<string,T> players,string host)
    {
        if(!players.TryGetValue(host,out var original))return false;
        string guest=Guest(host,host);
        players.TryAdd(guest,original);
        players.Remove(host);
        return true;
    }

    // R2 also used the host token for its local guest. A host's R3 trade
    // post-image had a mark but never a guest-validated return point. Keep
    // ambiguous data off the roster, including when an alias already exists.
    internal static bool RestoreGuestRoster(Dictionary<string,PersonalRun> players,string host,int seed,
        ref PersonalRun? unassignedTrade)
    {
        if(players.TryGetValue(host,out var copy) && copy.TradeMark!=null &&
           copy.ReturnPoint?.ValidFor(seed)!=true)
        {
            players.Remove(host);
            unassignedTrade=copy with {ReturnPoint=null};
            return false;
        }
        return RecoverLocalGuest(players,host);
    }

    // Seat 1 commits through HostTradeJournal + the native save. Cloning
    // the guest table keeps the old image intact if the room write fails.
    internal static Dictionary<string,PersonalRun> AfterTrade(Dictionary<string,PersonalRun> before,
        (int Player,string Key,PersonalRun Profile) first,(int Player,string Key,PersonalRun Profile) second)
    {
        var after=new Dictionary<string,PersonalRun>(before,StringComparer.Ordinal);
        if(first.Player!=1)after[first.Key]=first.Profile;
        if(second.Player!=1)after[second.Key]=second.Profile;
        return after;
    }

    internal static string Instance(string baseKey,int index)=>index switch
    {
        1=>baseKey,
        >=2 and <=PartyLimits.MaxGuests=>Tag("relay:copy:"+index+":"+baseKey),
        _=>throw new ArgumentOutOfRangeException(nameof(index))
    };
}

// Only clients reserve a seat. A host and the first guest may start in either
// order. Multiple clients from one Windows session can use the same folder.
// Object lifetime, not mutex ownership or a PID, represents the reservation.
// It survives a reconnect and vanishes when the game process exits.
internal sealed class LocalGuestSeat : IDisposable
{
    private Mutex? reservation;
    private string? roomKey;
    private int index;
    internal string? Acquire(string key)
    {
        if(reservation!=null && roomKey==key)return RoomIdentity.Instance(key,index);
        Dispose();
        for(int seat=1;seat<=PartyLimits.MaxGuests;seat++)
        {
            var handle=new Mutex(false,@"Local\CellsTogether.Relay.Guest."+key+"."+seat,out bool created);
            if(!created){handle.Dispose();continue;}
            reservation=handle;roomKey=key;index=seat;
            return RoomIdentity.Instance(key,seat);
        }
        return null;
    }

    public void Dispose()
    {
        reservation?.Dispose();
        reservation=null;
        roomKey=null;
        index=0;
    }
}
