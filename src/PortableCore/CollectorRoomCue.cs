namespace DeadCellsMultiplayerMod;

// v35 @29186 first increments phase, wraps 3->1 and finally consults
// drinkPhase. Never take a destination coordinate from another player.
internal readonly record struct CollectorRoomCue(int Before,int Drink)
{
    private const int Tag=0x435700;
    internal bool Valid => Before is >=1 and <=3 && Drink is >=1 and <=4;
    internal int After => Drink==4?4:Before==3?1:Before+1;
    internal int? Encode() => Valid?Tag+(Before<<4)+Drink:null;
    internal static bool Read(int? data,out CollectorRoomCue cue)
    {
        int word=data.GetValueOrDefault();
        cue=new((word>>4)&15,word&15);
        return cue.Valid && cue.Encode()==word;
    }

    // A boss-state snapshot may already reflect the destination. The
    // ordered attack sequence drives the callback.
    internal bool CanFinish(CollectorRoomCue finish,int replica,long prepared,long seq) =>
        Valid && this==finish && (replica==Before || replica==After) &&
        prepared>0 && seq>prepared && seq-prepared<=32;

    // One wave opens a subset of the three physical doors. Zero is
    // reserved for backToFight after the simulator observed all adds dead.
    internal static int? Wave(int step,int mask) =>
        step is >=1 and <=1023 && mask is >=0 and <=7 ? 0x440000+(step<<3)+mask : null;
    internal static bool ReadWave(int? data,int step,bool returning,out int mask)
    {
        mask=data.GetValueOrDefault()&7;
        return data.HasValue && (mask==0)==returning && data==Wave(step,mask);
    }
}
