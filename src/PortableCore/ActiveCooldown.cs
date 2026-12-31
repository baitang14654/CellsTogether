using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Cooldowns in the save use a native permanentId, which changes when an
// inventory is rebuilt. Transfer only remaining time for matching active slots.
internal readonly record struct ActiveCooldown(int Slot,string Item,int Level,int Milliseconds)
{
    internal string Wire=>FormattableString.Invariant($"{Slot},{Item},{Level},{Milliseconds}");

    internal bool Matches(int slot,string item,int level)=>Slot==slot&&Item==item&&Level==level;

    internal static bool Read(string? value,out ActiveCooldown[] entries)
    {
        entries=[];
        if(value==null)return true;
        if(value.Length is 0 or >1280)return false;
        var fields=value.Split(';');
        if(fields.Length>8)return false;
        var rows=new ActiveCooldown[fields.Length];
        int mask=0;
        for(int i=0;i<rows.Length;i++)
        {
            var p=fields[i].Split(',');
            if(p.Length!=4||!Number(p[0],out int slot)||slot>7||(mask&(1<<slot))!=0||
               !PersonalProfile.Resource(p[1])||!Number(p[2],out int level)||level>200||
               !Number(p[3],out int ms)||ms is <1 or >3600000)return false;
            rows[i]=new(slot,p[1],level,ms);
            mask|=1<<slot;
        }
        entries=rows;
        return true;

        static bool Number(string input,out int n)=>int.TryParse(input,NumberStyles.None,CultureInfo.InvariantCulture,out n)&&n>=0;
    }
}
