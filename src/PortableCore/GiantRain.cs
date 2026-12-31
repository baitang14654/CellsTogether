namespace DeadCellsMultiplayerMod;

// v35 #7819, @29618 and @29619 place both waves on identical columns.
// Preserve integral cells, never a floating position or client-supplied damage.
internal static class GiantRain
{
    internal const string Event="@giant:stalactite";

    internal static bool Encode(int min,int max,int top,double x,double y,out int word)
    {
        word=0;
        if(top is <1 or >32767 || min<1 || max>65535 || max-min is <2 or >1024 ||
           !double.IsFinite(x) || !double.IsFinite(y) ||
           y!=top*24 || x<min*24 || x>=max*24 || x%24!=0)return false;
        int cx=(int)(x/24);
        int offset=cx-min;
        if((offset&1)!=0 || offset/2>=((max-min)>>1))return false;
        word=(top<<16)|cx;
        return true;
    }

    internal static bool Decode(int min,int max,int top,int? word,out double x,out double y)
    {
        x=y=0;
        if(word is not >0)return false;
        double px=(word.Value&65535)*24,py=(word.Value>>16)*24;
        if(!Encode(min,max,top,px,py,out int exact) || exact!=word.Value)return false;
        x=px;
        y=py;
        return true;
    }
}
