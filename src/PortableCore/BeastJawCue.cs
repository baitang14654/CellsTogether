namespace DeadCellsMultiplayerMod;

// V35 @29394 arms ten seconds of travel. At the shortest configured
// interval (0.15 * 0.5 in Boss Rush), 8 bits cover every real emission.
internal static class BeastJawCue
{
    internal const string Open="@oldcc:fireBall",Pulse="@beast:jaw";
    internal const int MaxOpen=int.MaxValue>>8;

    internal static int Pack(long open,int ordinal) =>
        open is >0 and <=MaxOpen && ordinal is >0 and <=255 ? ((int)open<<8)|ordinal : 0;

    // Accept a later real shot after a lost packet, never fabricate the
    // missing one or catch up using a client-side burst.
    internal static bool Read(int? data,long open,long seq,long last,int prior,out int ordinal)
    {
        ordinal=data.GetValueOrDefault()&255;
        return data is >0 && prior is >=0 and <255 && ordinal>prior &&
               open is >0 and <=MaxOpen && last>=open && seq>last &&
               last-open>=prior && seq-last>=ordinal-prior && data.Value==Pack(open,ordinal);
    }

    // Follower only. A later, successfully prepared warning on the same
    // validated cast supersedes even a flight that has not hit the wall.
    internal sealed class Playback(int open)
    {
        private long last=open;
        private int prior;
        private bool closed;

        internal bool Accept(int? data,long seq,out int ordinal)
        {
            ordinal=0;
            if(closed || !Read(data,open,seq,last,prior,out ordinal))return false;
            last=seq;
            prior=ordinal;
            return true;
        }

        internal bool Close(long seq)
        {
            if(closed || open is <=0 or >MaxOpen || seq<=last)return false;
            closed=true;
            return true;
        }
    }

    internal static bool Origin(double x,double y,int width,int height,int ax,int ay,int bx,int by)
    {
        if(!double.IsFinite(x) || !double.IsFinite(y) || width<=0 || height<=0 ||
           ax<0 || bx<0 || ay<0 || by<0 || ax>=width || bx>=width || ay>=height || by>=height ||
           ax==bx || x<0 || y<0 || x>=width*24.0 || y>=height*24.0)return false;
        // The skeleton's head is offset from the feet tween (@29393).
        // Validate against the arena's actual pair of walls. Local actor
        // interpolation must never select the bullet's launch point.
        return x/24>=Math.Min(ax,bx)-8 && x/24<=Math.Max(ax,bx)+8 &&
               y/24>=Math.Min(ay,by)-24 && y/24<=Math.Max(ay,by)+8;
    }
}
