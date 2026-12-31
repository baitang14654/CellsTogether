namespace DeadCellsMultiplayerMod;

// One shootGrid release can schedule several columns at different times.
// A hand can be knocked down between them. The scheduled grid alone is
// not proof that the last column actually fired.
internal sealed class GiantGridOrder(long cast,int columns)
{
    internal const string Event="@giant:gridColumn", Ring="@giant:hellWave";
    internal int Through {get;private set;}
    private long last;
    internal static int? Word(long cast,int column)=>
        cast is >0 and <=0x01ffffff && column is >=1 and <=32 ? ((int)cast<<6)|column : null;

    internal int Release(long seq,int? data)
    {
        if(seq<=cast || seq<=last || seq-cast>128 || data is not >0 || (data.Value>>6)!=cast ||
           columns is <1 or >32)return 0;
        int next=data.Value&63;
        if(next<=Through || next>columns)return 0;
        int count=next-Through;
        Through=next;
        last=seq;
        return count;
    }
}
