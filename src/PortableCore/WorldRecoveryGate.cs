using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Coordination for one paused world transaction. Only the game's host can issue
// a ticket. The ticket never contains a save, player HP, position, gear or wallet.
internal readonly record struct WorldRecoveryTicket(long Epoch,string Room,NativeWorldWitness Target,
    int Peers,int Repairs,string MapOfRecipe,long RecipeSerial,string SnapshotDigest,int SnapshotRows,bool Manual=false)
{
    internal const int AllGuests=0b11100;
    internal const int MaxRows=1500;
    internal bool IsValid=>Epoch>0 && NativeWorldRecipe.Name(Room) && Target.IsValid &&
        Peers!=0 && (Peers&~AllGuests)==0 && Repairs!=0 && (Repairs&~Peers)==0 &&
        NativeWorldRecipe.Name(MapOfRecipe,64) && RecipeSerial>0 && SnapshotRows is >=0 and <=MaxRows &&
        SnapshotDigest is {Length:64} && SnapshotDigest.All(char.IsAsciiHexDigit);

    internal static int Bit(int player)=>player is >=2 and <=4?1<<player:0;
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
