using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private sealed record PublishedSeat(CombatSeat Seat,long Lease,long Actor,NativeWorldWitness Host,
        WorldPeerFrame? Witness);
    private volatile CombatSeat? localSeat;
    private volatile PublishedSeat?[] combatSeats=new PublishedSeat?[PartyLimits.Slots];
    internal CombatSeat? LocalSeat
    {
        get=>localSeat;
        set
        {
            lock(_sync)
            {
                if(localSeat?.Delegated==true || value?.Delegated==true)
                {
                    ClearMobSyncQueuesLocked();
                    _pendingInterElevatorStateEvents.Clear();
                }
                if(localSeat is {MotionOwner:>0} || value is {MotionOwner:>0})
                {
                    _pendingMobMoves.Clear();
                    _pendingMobAttacks.Clear();
                }
                localSeat=value;
            }
        }
    }
    internal bool DrivesCombat => IsHost ? localSeat is not {HostedArena:true} : localSeat is {Delegated:true} s && s.Owner==id;
    internal bool DrivesMap=>IsHost || localSeat?.MapOwner==id;
    // Player one may send guest combat commands only while following an
    // authenticated arena seat. Keep permanent room authority independent.
    internal bool IsCombatFollower(int peer)=>DrivesCombat && peer!=id && (localSeat is {Delegated:true} group
        ? group.Contains(peer) && (peer!=1 || group.HostedArena) : peer is >=2 and <=PartyLimits.MaxPlayers);
    internal bool LeadsResidentMotion => !IsHost && id>=2 && localSeat?.MotionOwner==id;
    internal bool LeadsEnemyActions => DrivesCombat || LeadsResidentMotion;
    internal int ActivePartyCount {get;set;}
    internal int CombatPartySize => IsHost ? (ActivePartyCount>0 ? ActivePartyCount : 1+ConnectedClientCount) :
        localSeat?.Count??1;
    internal long InteractionLease(int player)
    {
        if(IsHost || player==1)return CombatPlayerLease(player);
        return localSeat is {} s && s.Contains(player)?s.Epoch:0;
    }

    internal long MobLease(int player) =>
        localSeat is {} s && (s.Delegated || s.MotionOwner>0) ? (s.Contains(player)?s.Epoch:0) : CombatPlayerLease(player);

    internal void PublishCombatSeats(CombatSeat?[] seats,long[] leases,long actor=0,NativeWorldWitness host=default,
        IReadOnlyDictionary<int,WorldPeerFrame>? witnesses=null)
    {
        var published=new PublishedSeat?[PartyLimits.Slots];
        for(int i=2;i<PartyLimits.Slots;i++)
            if(seats[i] is {} seat && leases[i]!=0)
            {
                WorldPeerFrame? peer=null;
                witnesses?.TryGetValue(i,out peer);
                published[i]=new(seat,leases[i],actor,host,peer);
            }
        combatSeats=published;
    }

    private CombatSeat? Published(int peer) => peer is >=2 and <=PartyLimits.MaxPlayers &&
        combatSeats[peer] is {} entry && entry.Lease==CombatPlayerLease(peer) ? entry.Seat : null;
    private bool SkipRoomCombat(int peer,string line)=>SkipGridSnapshot(separateMobGrids,peer,line) ||
        CombatWire.RejectPlain(Published(peer),line);

    private string? WrapCombat(CombatSeat seat,string line,int dest=0)=>
        CombatWire.Wrap(seat,id,line,dest);

    private void SendCombatTo(int peer,string line,CombatSeat seat)
    {
        ClientConnection? tcp;
        SteamClientConnection? steam;
        lock(_clientsLock)
        {
            if(Published(peer)!=seat)return;
            _clients.TryGetValue(peer,out tcp);
            _steamClients.TryGetValue(peer,out steam);
        }
        if(steam!=null)_=SendLineToSteamClientSafe(steam,line);
        else if(tcp!=null)_=SendLineToClientSafe(tcp,line);
    }

    // Socket thread. No native game objects. The host can relay a validated
    // battle without loading its level or applying it to the host's own mobs.
    private bool TryHandleCombatRoute(string line,int? source)
    {
        if(!line.StartsWith("FM|",StringComparison.Ordinal))
            return CombatWire.RejectPlain(IsHost ? Published(source??0) : localSeat,line);
        try { return HandleCombatEnvelope(line, source); }
        catch (Exception ex)
        {
            _log.Warning("[Relay] Dropped invalid combat frame {Error}", ex.Message);
            return true;
        }
    }

    private bool HandleCombatEnvelope(string line,int? source)
    {
        bool arena=IsHost ? Published(source??0) is {HostedArena:true} : localSeat is {HostedArena:true};
        if(!CombatWire.Decode(line,out long epoch,out int from,out int to,out var body,arena))return true;
        if(IsHost)
        {
            if(from==1 || source!=from || Published(from) is not {} seat || !seat.Accepts(from,epoch,body) ||
                !IsHostClientHandshakeComplete(from))return true;
            // A moving actor in a parked room has no target on the
            // host's floor. Drop stale intents before relaying them.
            if(!seat.Delegated && body.StartsWith("MOBATK|",StringComparison.Ordinal) &&
               (body.Length>2048 || !TryParseMobAttackPayload(body[7..],out var attack,strict:true) ||
                attack.Index<=0 || attack.Generation!=seat.World.Generation ||
                attack.Dir is < -1 or > 1 || attack.TargetUserId!=0 && !seat.Contains(attack.TargetUserId)))
                return true;
            string packet=line.EndsWith('\n')?line:line+"\n";
            for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                if((to==0 || to==peer) && CombatWire.Allows(seat,from,peer,body))
                    SendCombatTo(peer,packet,seat);
            if(!seat.HostedArena || to>1 || localSeat!=seat)return true;
        }
        lock(_sync)
        {
            if(localSeat is not {} seat || !seat.Accepts(from,epoch,body) || to!=0 && to!=id ||
                (from==1 || to==1) && !seat.HostedArena ||
                !CombatWire.Allows(seat,from,id,body))return true;
#if TOGETHER_QA
            QaInspectHandoffEnvelope(line,body,from);
#endif
            if(body.StartsWith("CT1|",StringComparison.Ordinal))
                QueueTogether(CombatWire.DeliveredAs(seat,from,body),body[4..],epoch);
            else if(body.StartsWith(CombatWire.Lift,StringComparison.Ordinal))
            {
                if(TryParseInterElevatorStatePayload(body[CombatWire.Lift.Length..],from,true,out var car))
                    _pendingInterElevatorStateEvents.AddBounded(car with {Connection=seat.Epoch});
            }
            else if(body.StartsWith("MOBDIE|",StringComparison.Ordinal))
                ReceiveMobDeath(body,from,true,seat);
            else
                TryHandleMobTrafficLineCore(body,from,true,out _);
        }
        return true;
    }
}
