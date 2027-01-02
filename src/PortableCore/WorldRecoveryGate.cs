using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Coordination for one paused world transaction. Only the game's host can issue
// a ticket. The ticket never contains a save, player HP, position, gear or wallet.
internal readonly record struct WorldRecoveryTicket(long Epoch,string Room,NativeWorldWitness Target,
    int Peers,int Repairs,string MapOfRecipe,long RecipeSerial,string SnapshotDigest,int SnapshotRows,bool Manual=false)
{
    internal const int AllGuests=PartyLimits.GuestMask;
    internal const int MaxRows=1500;
    internal bool IsValid=>Epoch>0 && NativeWorldRecipe.Name(Room) && Target.IsValid &&
        Peers!=0 && (Peers&~AllGuests)==0 && Repairs!=0 && (Repairs&~Peers)==0 &&
        NativeWorldRecipe.Name(MapOfRecipe,64) && RecipeSerial>0 && SnapshotRows is >=0 and <=MaxRows &&
        SnapshotDigest is {Length:64} && SnapshotDigest.All(char.IsAsciiHexDigit);

    internal static int Bit(int player)=>player is >=2 and <=PartyLimits.MaxPlayers?1<<player:0;
    internal bool Contains(int id)=>(Peers&Bit(id))!=0;
    internal static bool CanRetargetSuperseded(NativeWorldWitness previous,NativeWorldWitness local,
        NativeWorldWitness host,long after,long sequence)=>
        sequence>after && host.IsValid && (local.SameGrid(host) || !previous.SameGrid(host));
    internal bool NeedsRestore(int id)=>(Repairs&Bit(id))!=0;

    // Only an optional refresh that never left the original, synchronised
    // native grid can be cancelled. This is NOT a verified recovery receipt.
    internal bool MayRefreshInPlace(NativeWorldWitness observed,bool sameInstance,bool pendingRepair) =>
        Manual && IsValid && sameInstance && !pendingRepair && Target.SameGrid(observed);

    internal string Wire()=>FormattableString.Invariant(
        $"wbegin|{Epoch}|{Room}|{Target.Run}|{Target.Map}|{Target.Seed}|{Target.Branch}|{Target.Generation}|{Target.Layout:x16}|{Peers}|{Repairs}|{MapOfRecipe}|{RecipeSerial}|{SnapshotDigest}|{SnapshotRows}|{(Manual?1:0)}");

    internal string Acknowledge(bool applied)=>FormattableString.Invariant(
        $"wback|{Epoch}|{Room}|{(applied?2:1)}|{(applied?SnapshotDigest:"-")}");

    internal bool ReadEnd(string[] p,int sender,out int ready,out bool current)
    {
        ready=0;current=false;
        if(sender!=1 || p.Length!=6 || p[0]!="wend" || p[5] is not ("0" or "1") ||
           !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var serial) || serial!=Epoch ||
           p[2]!=Room || !int.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out var accepted) ||
           !int.TryParse(p[4],NumberStyles.None,CultureInfo.InvariantCulture,out var failed) ||
           (accepted&~Peers)!=0 || (failed&~Repairs)!=0 || (accepted&failed)!=0 ||
           p[5]=="0" && (accepted&Repairs)!=0)return false;
        ready=accepted;
        current=p[5]=="1";
        return true;
    }

    internal string End(int ready,int unrepaired,bool current)=>FormattableString.Invariant(
        $"wend|{Epoch}|{Room}|{ready}|{unrepaired}|{(current?1:0)}");

    internal static bool TryRead(string[] a,out WorldRecoveryTicket ticket)
    {
        ticket=default;
        if(a.Length!=16 || a[15] is not ("0" or "1") || a[0]!="wbegin" || !long.TryParse(a[1],NumberStyles.None,CultureInfo.InvariantCulture,out long epoch) ||
            !int.TryParse(a[3],out int run) || !int.TryParse(a[5],out int seed) || !int.TryParse(a[6],out int branch) ||
            !int.TryParse(a[7],out int generation) || !ulong.TryParse(a[8],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong layout) ||
            !int.TryParse(a[9],out int peers) || !int.TryParse(a[10],out int repairs) ||
            !long.TryParse(a[12],NumberStyles.None,CultureInfo.InvariantCulture,out long recipe) ||
            !int.TryParse(a[14],out int rows))return false;
        ticket=new(epoch,a[2],new(run,a[4],seed,branch,generation,layout),peers,repairs,a[11],recipe,a[13],rows,a[15]=="1");
        return ticket.IsValid;
    }
}

internal sealed class WorldRecoveryGate(WorldRecoveryTicket ticket,long started)
{
    internal const long DeadlineMs=24000;
    internal WorldRecoveryTicket Ticket {get;}=ticket;
    internal long Started {get;}=started;
    internal int Paused {get;private set;}
    internal int Verified {get;private set;}

    internal bool Accept(string[] p,int sender,ReadOnlySpan<long> offeredTo,long currentLease) =>
        p.Length==5 && p[0]=="wback" && sender is >=2 and <=PartyLimits.MaxPlayers && sender<offeredTo.Length &&
        currentLease>0 && offeredTo[sender]==currentLease &&
        long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var serial) &&
        serial==Ticket.Epoch && p[2]==Ticket.Room &&
        int.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out int phase) &&
        Observe(sender,phase,p[4]);

    internal bool Observe(int id,int phase,string proof)
    {
        int bit=WorldRecoveryTicket.Bit(id);
        if((Ticket.Peers&bit)==0)return false;
        if(phase==1 && proof=="-"){Paused|=bit;return true;}
        if(phase==2 && Ticket.NeedsRestore(id) &&
            string.Equals(proof,Ticket.SnapshotDigest,StringComparison.OrdinalIgnoreCase))
        {Paused|=bit;Verified|=bit;return true;}
        return false;
    }

    internal int Ready(int connected)
    {
        int healthy=Ticket.Peers&~Ticket.Repairs;
        return ((healthy&Paused)|(Ticket.Repairs&Verified))&connected;
    }

    internal bool CanFinish(long now,int connected)=> ((Ticket.Peers&connected)&~Ready(connected))==0 || now-Started>=DeadlineMs;
    internal int Unrepaired(int connected)=>(Ticket.Repairs&connected)&~Verified;
    internal int MissingPause(int connected)=>(Ticket.Peers&connected)&~Paused;
}

// This request is scoped to the host's current branch. A seed or
// layout mismatch within the branch can itself justify a repair.
internal readonly record struct ManualRecoveryRequest(long Serial,string Room,int Run,string Map,int Branch)
{
    internal static string Wire(long serial,string room,NativeWorldWitness here) =>
        FormattableString.Invariant($"wman|{serial}|{room}|{here.Run}|{here.Map}|{here.Branch}");
    internal string Refuse()=>FormattableString.Invariant($"wmanNo|{Serial}|{Room}");
    internal bool Matches(NativeWorldWitness here)=>here.IsValid && here.Run==Run && here.Map==Map && here.Branch==Branch;

    internal static bool Refused(string[] p,int sender,string room,long pending,long until,long now)=>
        sender==1 && p.Length==3 && p[0]=="wmanNo" && p[2]==room && until>now && pending>0 &&
        long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var serial) && serial==pending;

    internal static bool TryAccept(string[] p,int sender,string room,long lease,long now,
        Dictionary<int,(long Lease,long Serial,long Next)> rates,out ManualRecoveryRequest request)
    {
        request=default;
        if(sender is <2 or >PartyLimits.MaxPlayers || lease<=0 || p.Length!=6 || p[0]!="wman" || p[2]!=room ||
           !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var serial) || serial<=0 ||
           !int.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out int run) || run<=0 ||
           !NativeWorldRecipe.Name(p[4],64) ||
           !int.TryParse(p[5],NumberStyles.None,CultureInfo.InvariantCulture,out int branch) ||
           rates.TryGetValue(sender,out var old) && old.Lease==lease &&
           (serial<=old.Serial || now<old.Next))return false;
        rates[sender]=(lease,serial,now+10000);
        request=new(serial,room,run,p[4],branch);
        return true;
    }
}

internal sealed class WorldMismatchWindow
{
    private NativeWorldWitness host,guest;
    private long first,last,sequence;
    private int samples;
    internal void Clear(){host=guest=default;first=last=sequence=0;samples=0;}

    // Different named biomes and legitimate branch exploration are not proof.
    // No camera, coordinates, live health or personal inventory enter this key.
    internal bool Observe(NativeWorldWitness a,NativeWorldWitness b,long seq,long now,bool stable)
    {
        if(!stable || seq<=0 || !a.IsValid || !b.IsValid || a.Map!=b.Map || a.Branch!=b.Branch || a.SameGrid(b))
        {Clear();return false;}
        if(!a.SameGrid(host)||!b.SameGrid(guest)||now-last>3200)
        {host=a;guest=b;sequence=seq;first=last=now;samples=1;return false;}
        if(seq>sequence){sequence=seq;samples++;last=now;}
        return samples>=2 && now-first>=500 && now-last<3200;
    }
}
