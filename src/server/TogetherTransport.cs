using DeadCellsMultiplayerMod;
public sealed partial class NetNode
{
    internal bool HasTravelMap(string id)
    {
        lock (_hostCacheSync) return _cachedHostLevelGraphsByLevelId.ContainsKey(id);
    }
    internal volatile RescueReceipt? PendingRescue;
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
    private readonly Queue<(int Sender,long Lease,string Data,long Epoch,long Until)> together = new();
    private readonly VisualBacklog frameBudget = new();
    private void ClearTogetherTransport()
    {
        PendingRescue=null;
        Interlocked.Exchange(ref travelPacket,null);
        lock (together) together.Clear();
    }
    private void QueueTogether(int sender,string data,long epoch=0)
    {
        if (TogetherDelivery.Retired(data)) return;
        var lease=epoch!=0?epoch:CombatPlayerLease(sender);
        if (lease==0) return;
        lock (together)
        {
            long now=Environment.TickCount64;
#if TOGETHER_QA
            QaBurstIncoming(sender,data,now);
#endif
            frameBudget.Enqueue(together,(sender,lease,data,epoch,TogetherDelivery.Expires(data,now)),now);
        }
    }
    internal bool ReadTogether(out (int Sender,string Data) item)=>ReadTimedTogether(out item,out _);

    internal bool ReadTimedTogether(out (int Sender,string Data) item,out long until)
    {
        until=0;
        lock (together)
        {
#if TOGETHER_QA
            if(QaBurstHold()){item=default;return false;}
            QaCaptureAidMailbox();
#endif
            while (together.TryDequeue(out var pending))
            {
                long lease=pending.Epoch==0 ? CombatPlayerLease(pending.Sender) : 0;
                var seat=IsHost && pending.Epoch==0 ? Published(pending.Sender) : localSeat;
                if(!TogetherDelivery.Current(pending,Environment.TickCount64,lease,seat))continue;
#if TOGETHER_QA
                QaBurstOut(pending.Sender,pending.Data);
#endif
                until=pending.Until;
                item=(pending.Sender,pending.Data);
                return true;
            }
        }
        item=default;
        return false;
    }
    internal void SendTogetherTo(int peer,string data)
    {
        if(peer is <1 or >PartyLimits.MaxPlayers || peer==1 && (IsHost || localSeat is not {HostedArena:true}) || data.Length>508 || data.IndexOfAny(['\r','\n'])>=0) return;
        var line="CT1|"+data+"\n";
        if(!IsHost)
        {
            if(localSeat is {Delegated:true} seat && WrapCombat(seat,line,peer) is {} packet)_=SendLineSafe(packet);
            return;
        }
        if(localSeat is {HostedArena:true} arena && CombatWire.Scoped(line))
        {
            if(WrapCombat(arena,line,peer) is {} packet)SendCombatTo(peer,packet,arena);
            return;
        }
        if(SkipRoomCombat(peer,line))return;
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
