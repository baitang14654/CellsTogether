using System.Globalization;
using DeadCellsMultiplayerMod.PortableCore;

namespace DeadCellsMultiplayerMod;

// Native #25173 iterates pickedBoss, not the indices in the gallery.
// State 2 is enhanced. Reordering or silently downgrading a row would
// generate a different next arena even when all peers share the seed.
internal readonly record struct RushRow(int Index,string Kind,int State)
{
    internal bool Valid=>Index is >=0 and <64 && State is 1 or 2 &&
        Kind is {Length:>0 and <=40} && Kind.All(c=>char.IsAsciiLetterOrDigit(c) || c=='_');
    public override string ToString()=>FormattableString.Invariant($"{Index}:{Kind}:{State}");
}

internal readonly record struct RushDraft(Guid Room,long Run,int Sequence,char Step,string List)
{
    internal const string Tag="RUSHSEL|";
    internal bool Matches(RunLaunchDescriptor? d)=>d is {BossRush:true,Route:"custom"} &&
        d.SessionId==Room && d.RunId==Run && d.Sequence==Sequence;

    internal bool FromHost=>Step is 'P' or 'G' or 'X'; // propose, launch, cancel
    internal bool SameChoice(RushDraft other)=>Room==other.Room && Run==other.Run &&
        Sequence==other.Sequence && List==other.List && List.Length>0;
    internal string Encode()=>FormattableString.Invariant($"{Tag}{Room:N}|{Run}|{Sequence}|{Step}|{List}");

    internal static bool TryRows(string? data,out RushRow[] rows)
    {
        rows=[];
        if(data is not {Length:>0 and <=1024})return false;
        var entries=data.Split(',');
        if(entries.Length>24)return false;
        var result=new RushRow[entries.Length];
        for(int i=0;i<entries.Length;i++)
        {
            var item=entries[i].Split(':');
            if(item.Length!=3 || !int.TryParse(item[0],NumberStyles.None,CultureInfo.InvariantCulture,out int index) ||
               !int.TryParse(item[2],NumberStyles.None,CultureInfo.InvariantCulture,out int state))return false;
            var row=new RushRow(index,item[1],state);
            if(!row.Valid || entries[i]!=row.ToString())return false;
            for(int j=0;j<i;j++)
                if(result[j].Index==index || result[j].Kind==row.Kind)return false;
            result[i]=row;
        }
        rows=result;
        return true;
    }

    internal static bool TryRead(string line,bool localHost,out RushDraft draft)
    {
        draft=default;
        if(line.Length>1160 || !line.StartsWith(Tag,StringComparison.Ordinal))return false;
        var f=line[Tag.Length..].Split('|');
        if(f.Length!=5 || !Guid.TryParseExact(f[0],"N",out var room) || room==Guid.Empty ||
           !long.TryParse(f[1],NumberStyles.None,CultureInfo.InvariantCulture,out long run) || run<=0 ||
           !int.TryParse(f[2],NumberStyles.None,CultureInfo.InvariantCulture,out int seq) || seq<=0 ||
           f[3].Length!=1 || f[3][0] is not ('P' or 'G' or 'X' or 'Y' or 'N'))return false;
        var msg=new RushDraft(room,run,seq,f[3][0],f[4]);
        if(msg.FromHost==localHost || msg.Encode()!=line ||
           (msg.Step is 'X' or 'N' ? msg.List.Length>0 : !TryRows(msg.List,out _)))return false;
        draft=msg;
        return true;
    }
}

// The host may release #37935 only for the people who used that door,
// on the same transport connections, for the same ordered route.
internal sealed class RushVotes
{
    private readonly long[] leases=new long[PartyLimits.Slots];
    private int mask,ready;
    internal bool Capture(DoorReceipt door,Func<int,long> current)
    {
        mask=ready=0;
        if(!door.Valid || door.Kind!="BossRushDoor")return false;
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
        {
            if(door.Token(i)==0)continue;
            if((leases[i]=current(i))<=0){mask=0;return false;}
            mask|=1<<i;
        }
        return mask!=0;
    }
    internal bool Live(Func<int,long> current)
    {
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
            if((mask&(1<<i))!=0 && current(i)!=leases[i])return false;
        return mask!=0;
    }
    internal bool Member(int id,long lease)=>id is >=2 and <=PartyLimits.MaxPlayers && (mask&(1<<id))!=0 &&
        lease>0 && lease==leases[id];
    internal bool Accept(int id,long lease,RushDraft proposal,RushDraft reply)
    {
        if(proposal.Step!='P' || reply.Step!='Y' || !proposal.SameChoice(reply) || !Member(id,lease))return false;
        ready|=1<<id;
        return mask==ready;
    }
}
