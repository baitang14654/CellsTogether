namespace DeadCellsMultiplayerMod;

// Acknowledging the seed alone is insufficient. Each participant in the
// door receipt must have the executable launch on its own game thread.
// Stored under RunLaunchCoordinator.Sync, keyed by the transport connection.
internal sealed class RushDoorBarrier
{
    private readonly long[] leases=new long[PartyLimits.Slots];
    private int sequence;

    internal static bool CanQueue(string? route,string? door,bool ready,bool spectator)
    {
        if(!ready)return false;
        if(spectator)return true; // downed travellers follow a host-issued receipt only
        return !string.IsNullOrWhiteSpace(door) && (string.IsNullOrWhiteSpace(route) ||
            string.Equals(route,door,StringComparison.OrdinalIgnoreCase));
    }

    internal void Clear(){sequence=0;Array.Clear(leases);}
    internal void Observe(int seq,int id,long lease,bool accepted)
    {
        if(seq<=0 || seq<sequence || id is <2 or >PartyLimits.MaxPlayers || lease<=0)return;
        if(seq!=sequence){Clear();sequence=seq;}
        if(accepted)leases[id]=lease;
        else if(leases[id]==lease)leases[id]=0;
    }

    internal bool All(int seq,DoorReceipt receipt,Func<int,long> current)
    {
        if(seq<=0 || seq!=sequence || !receipt.Valid || receipt.Kind!="BossRushDoor")return false;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(receipt.Token(id)!=0 && (leases[id]<=0 || current(id)!=leases[id]))return false;
        return true;
    }
}
