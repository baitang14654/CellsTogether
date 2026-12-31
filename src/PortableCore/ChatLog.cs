using System.Text;

namespace DeadCellsMultiplayerMod;

internal sealed class ChatLog
{
    internal const int Limit = 72;
    internal const int PageSize = 6;
    private readonly List<string> lines = new();
    internal int Offset {get;private set;}
    internal int Count => lines.Count;
    internal int Revision {get;private set;}
    internal void Clear()
    {
        lines.Clear();
        Offset=0;
        Revision++;
    }

    internal void Page(int direction)
    {
        Offset=Math.Clamp(Offset+Math.Sign(direction)*PageSize,0,Math.Max(0,Count-PageSize));
        Revision++;
    }

    internal void Latest()
    {
        if(Offset==0)return;
        Offset=0;
        Revision++;
    }

    internal void Append(string content)
    {
        // Keep whole Unicode scalars. Avoid separating a surrogate pair across rows.
        var current=new StringBuilder();
        int units=0,offset=0;
        var reaction=EmotePack.Suffix(content);
        int iconStart=reaction==null?-1:content.Length-reaction.Length;
        int iconWidth=reaction?.EnumerateRunes().Sum(c=>c.IsAscii?1:2)??0;
        foreach(var rune in content.EnumerateRunes())
        {
            bool start=offset==iconStart;
            offset+=rune.Utf16SequenceLength;
            if(Rune.IsControl(rune))continue;
            int size=rune.IsAscii ? 1 : 2;
            if(units+(start?iconWidth:size)>58)
            {
                Add(current.ToString());
                current.Clear().Append("  ");
                units=2;
            }
            current.Append(rune);
            units+=size;
        }
        if(current.Length!=0)Add(current.ToString());
    }

    private void Add(string row)
    {
        if(Count==Limit)lines.RemoveAt(0);
        lines.Add(row);
        if(Offset>0)Offset=Math.Min(Offset+1,Count-PageSize);
        Revision++;
    }

    internal IEnumerable<string> Visible() => lines.Skip(Math.Max(0,Count-Offset-PageSize)).Take(PageSize);
}
