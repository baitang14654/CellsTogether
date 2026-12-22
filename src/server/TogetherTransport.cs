using DeadCellsMultiplayerMod;
public sealed partial class NetNode
{
    internal bool HasTravelMap(string id)
    {
        lock (_hostCacheSync) return _cachedHostLevelGraphsByLevelId.ContainsKey(id);
    }
    private string? travelPacket;
    internal void SendTravelPacket(int peer,string packet)
    {
        if(!IsHost || packet.Length>=950000) return;
        var line=$"CTMAP|{peer}|{packet}\n";
        ClientConnection? tcp;
        SteamClientConnection? steam;
        lock(_clientsLock)
        {
            _clients.TryGetValue(peer,out tcp);
            _steamClients.TryGetValue(peer,out steam);
        }
        if(steam!=null) _=SendLineToSteamClientSafe(steam,line);
        else if(tcp!=null) _=SendLineToClientSafe(tcp,line);
    }
    internal string? TakeTravelPacket()=>Interlocked.Exchange(ref travelPacket,null);
    private readonly Queue<(int Sender,long Lease,string Data)> together = new();
    private void ClearTogetherTransport()
    {
        Interlocked.Exchange(ref travelPacket,null);
        lock (together) together.Clear();
    }
    private void QueueTogether(int sender,string data)
    {
        var split=data.IndexOf('|');
        if (split>=0 && PersonalSaveBoundary.IsLegacyProgressAction(data[..split])) return;
        var lease=CombatPlayerLease(sender);
        if (lease==0) return;
        lock (together)
            if (together.Count < 512) together.Enqueue((sender,lease,data));
    }
    internal bool ReadTogether(out (int Sender,string Data) item)
    {
        lock (together)
        {
            while (together.TryDequeue(out var pending))
            {
                if (pending.Lease!=CombatPlayerLease(pending.Sender)) continue;
                item=(pending.Sender,pending.Data);
                return true;
            }
        }
        item=default;
        return false;
    }
    internal void SendTogetherTo(int peer,string data)
    {
        if(!IsHost || peer is <2 or >4 || data.Length>508 || data.IndexOfAny(['\r','\n'])>=0) return;
        var line="CT1|"+data+"\n";
        ClientConnection? tcp;
        SteamClientConnection? steam;
        lock(_clientsLock)
        {
            _clients.TryGetValue(peer,out tcp);
            _steamClients.TryGetValue(peer,out steam);
        }
        if(steam!=null) _=SendLineToSteamClientSafe(steam,line);
        else if(tcp!=null) _=SendLineToClientSafe(tcp,line);
    }

    internal void SendTogether(string data)
    {
        if (data.Length <= 508 && data.IndexOfAny(['\r','\n']) < 0) SendRaw("CT1|" + data);
    }
}
