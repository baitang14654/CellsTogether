namespace DeadCellsMultiplayerMod;

// #7662 sets up [-pi/8, -pi/4, -3*pi/8]. #7663 removes one element,
// consumes one more random draw for its sign, and stops after at most
// three balls. The sender never specifies speed, physics, damage or HP.
internal readonly record struct CollectorSpikeCue(int X,int Y,int Step,int Slot,int Eighths)
{
    internal const string Prefix="@collector:spike/";
    internal const int Close=4;
    internal int Count=>Math.Min(Step-1,3);
    internal double Angle=>Eighths*Math.PI/8.0;
    internal bool Ball=>Slot is >=1 and <=3;
    internal int? Encode()=>X is >=0 and <512 && Y is >=4 and <512 && Step is >=2 and <=31 &&
        (Ball && Slot<=Count && Eighths is -3 or -2 or -1 or 1 or 2 or 3 ||
         Slot is 0 or Close && Eighths==0)
        ? 0x40000000|X|(Y<<9)|(Step<<18)|(Slot<<23)|((Eighths&7)<<26) : null;

    internal static string Mark(long actor,long epoch)=>FormattableString.Invariant($"{Prefix}{actor}/{epoch}");
    internal static bool Read(string key,int? payload,long seq,bool area,int peer,long actor,CombatSeat seat,
        int local,int phase,int step,int width,int height,out CollectorSpikeCue cue)
    {
        cue=default;
        if(area || actor<=0 || seq is <=0 or >int.MaxValue || payload is not {} code ||
           phase!=1 || seat.World.Map!="Observatory" || !seat.World.IsValid || seat.Epoch<=0 ||
           local==seat.Owner || peer!=seat.Owner || !seat.Contains(local) || !seat.Contains(peer) ||
           key!=Mark(actor,seat.Epoch))return false;
        cue=new(code&511,(code>>9)&511,(code>>18)&31,(code>>23)&7,(code<<3)>>29);
        return cue.Encode()==code && cue.Step==step && cue.X<width && cue.Y<height;
    }

    internal static int FromAngle(double angle)
    {
        if(!double.IsFinite(angle) || Math.Abs(angle)>Math.PI/2)return 0;
        int units=(int)Math.Round(angle*8/Math.PI);
        return units is >=-3 and <=3 && Math.Abs(angle-units*Math.PI/8)<.000001?units:0;
    }
}

internal sealed class CollectorSpikeOrder
{
    private CollectorSpikeCue opened;
    private int last,angles;
    private long seq;
    internal int Next=>last+1;
    internal bool Complete=>last==CollectorSpikeCue.Close;

    internal bool Advance(CollectorSpikeCue v,long number)
    {
        if(number<=seq || v.Encode()==null || Complete)return false;
        if(seq==0)
        {
            if(v.Slot!=0)return false;
            opened=v;
        }
        else
        {
            if((v.X,v.Y,v.Step)!=(opened.X,opened.Y,opened.Step))return false;
            if(v.Ball)
            {
                int bit=1<<Math.Abs(v.Eighths);
                if(v.Slot!=Next || (angles&bit)!=0)return false;
                angles|=bit;
            }
            else if(v.Slot!=CollectorSpikeCue.Close || last!=v.Count)return false;
        }
        last=v.Slot;
        seq=number;
        return true;
    }
}
