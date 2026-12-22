namespace DeadCellsMultiplayerMod;

// 8 items x (one id + 16 affixes) x 128 ASCII characters, JSON metadata,
// return point and Base64. Use the same limit for saves, joins and trades.
internal sealed class PersonalAssembly
{
    internal const int Size=300,Limit=96;
    // Up to 64 players plus the shared pickup ledger and trade journal.
    internal const int MaxRoomBytes=2*1024*1024;
    private long serial,epoch;
    private int missing;
    private string?[] pieces=[];

    internal void Reset()
    {
        serial=epoch=missing=0;
        pieces=[];
    }

    internal bool Read(long attempt,long version,int index,int count,string data,out string all)
    {
        all="";
        if(attempt<=0 || version<=0 || version<serial || count is <1 or >Limit ||
           index<0 || index>=count || data.Length is <1 or >Size ||
           (index<count-1 && data.Length!=Size) ||
           !data.All(c=>char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' || c=='-' && count==1 && data.Length==1))
            return false;
        if(version!=serial)
        {
            serial=version;
            epoch=attempt;
            pieces=new string[count];
            missing=count;
        }
        if(epoch!=attempt || count!=pieces.Length)return false;
        if(pieces[index] is {} old)
        {
            if(old!=data)return false;
        }
        else
        {
            pieces[index]=data;
            missing--;
        }
        if(missing!=0)return false;
        all=string.Concat(pieces);
        // Let a failed durable write retry on the next full transmission.
        Array.Clear(pieces);
        missing=count;
        return true;
    }
}
