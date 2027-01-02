using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Only narrows a native result. Steam remains the sole source of ownership.
internal static class RoomDlc
{
    internal const int All=31;
    internal static ReadOnlySpan<int> Apps=>[1046440,1204130,1451460,1580050,2101430];
    internal static readonly string[] Names=["巨人崛起","坏种","致命坠落","王后与海","重返恶魔城"];

    internal static bool IsMask(int mask)=>mask is >=0 and <=All;
    internal static bool Parse(string text,out int mask)=>
        int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out mask) && IsMask(mask);
    internal static bool Covers(int owned,int requested)=>
        IsMask(requested) && IsMask(owned) && (requested & ~owned)==0;
    internal static bool Allowed(bool installed,int appId,int shared)
    {
        if(!installed)return false;
        int bit=Apps.IndexOf(appId);
        return bit<0 || (shared & (1<<bit))!=0;
    }
    internal static string Describe(int mask)=>mask==0?"本体":
        string.Join("、",Names.Where((name,index)=>(mask&(1<<index))!=0));
}

// Written during HELLO and disconnection. Once a run begins neither a
// departure nor a new arrival can change the inputs to native generation.
internal sealed class RoomContent
{
    private readonly int[] peers=Enumerable.Repeat(-1, PartyLimits.Slots).ToArray();
    private int shared;
    private int frozen=-1;
    internal int Installed { get; }
    internal int Shared=>Volatile.Read(ref shared);
    internal int Frozen=>Volatile.Read(ref frozen);

    internal RoomContent(int installed)=>shared=Installed=RoomDlc.IsMask(installed)?installed:0;

    internal bool Admit(int id,int installed)
    {
        lock(peers)
        {
            if(id is <2 or >PartyLimits.MaxPlayers || !RoomDlc.IsMask(installed) ||
               peers[id]>=0 && peers[id]!=installed ||
               frozen>=0 && !RoomDlc.Covers(installed,frozen))return false;
            peers[id]=installed;
            if(frozen<0)Volatile.Write(ref shared,shared & installed);
            return true;
        }
    }

    internal void Leave(int id)
    {
        if(id is <2 or >PartyLimits.MaxPlayers)return;
        lock(peers)
        {
            peers[id]=-1;
            if(frozen>=0)return;
            int mask=Installed;
            foreach(int peer in peers)if(peer>=0)mask&=peer;
            Volatile.Write(ref shared,mask);
        }
    }

    internal int Commit(int? required=null)
    {
        lock(peers)
        {
            int mask=required??shared;
            if(!RoomDlc.Covers(shared,mask) || frozen>=0 && frozen!=mask)return -1;
            Volatile.Write(ref shared,mask);
            Volatile.Write(ref frozen,mask);
            return mask;
        }
    }
}
