namespace DeadCellsMultiplayerMod;

internal enum CollectorCast { None,Walls,Laser,Energy }
internal enum CollectorEdge { None,BeginLaser,Prepare,Release,End,Interrupt }

// OldSkill.prepare on v35 decrements the room's attack counter before
// returning. Preserve that count, including the last zero. Only the ball
// release carries a direction. Speed and damage still come from local CDB.
internal readonly record struct CollectorCastCue(CollectorCast Kind,int Phase,int Remaining,int Heading=0)
{
    private const int Tag=0x34000000;
    private const string Prefix="@collector:series/";
    internal string Name=>Kind switch
    {
        CollectorCast.Walls=>"fireWalls",
        CollectorCast.Laser=>"laserBeam",
        CollectorCast.Energy=>"energyBall",
        _=>""
    };

    internal static bool Handles(string key,int? data)=>
        key.StartsWith(Prefix,StringComparison.Ordinal) || data is not (null or 0) &&
        key is ("@oldprep:fireWalls" or "@oldexec:fireWalls" or "@oldprep:laserBeam" or
            "@oldexec:laserBeam" or "@oldprep:energyBall" or "@oldexec:energyBall");

    internal string Mark(CollectorEdge edge,long actor,long epoch)=>
        FormattableString.Invariant($"{Prefix}{(int)edge}/{actor}/{epoch}");

    internal int? Encode()=>
        Kind is (CollectorCast.Walls or CollectorCast.Laser or CollectorCast.Energy) &&
        Phase is (3 or 4) && Remaining is >=0 and <=15 &&
        Heading is >=0 and <=65535 && (Kind==CollectorCast.Energy || Heading==0)
        ? Tag|((int)Kind<<23)|(Phase<<20)|(Remaining<<16)|Heading : null;

    internal static int Direction(double x,double y)=>
        double.IsFinite(x) && double.IsFinite(y) && (x!=0 || y!=0)
            ? ((int)Math.Round(Math.Atan2(y,x)*65536.0/Math.Tau))&65535 : -1;
    internal double Angle=>Heading*Math.Tau/65536.0;

    internal static bool Read(string raw,int? data,bool area,int target,long seq,long actor,
        CombatSeat seat,int local,int phase,out CollectorCastCue cue,out CollectorEdge edge)
    {
        cue=default;
        edge=CollectorEdge.None;
        if(area || data is not int bits || seq is <=0 or >int.MaxValue || actor<=0 ||
           seat.Epoch<=0 || !seat.World.IsValid || seat.World.Map!="Observatory" ||
           !seat.Contains(local) || !seat.Contains(target) || !seat.Contains(seat.Owner) ||
           seat.Owner==local)return false;
        cue=new((CollectorCast)((bits>>23)&3),(bits>>20)&7,(bits>>16)&15,bits&65535);
        if(cue.Encode()!=bits || cue.Phase!=phase)return false;
        if(raw=="@oldprep:"+cue.Name)edge=CollectorEdge.Prepare;
        else if(raw=="@oldexec:"+cue.Name)edge=CollectorEdge.Release;
        else if(target==seat.Owner)
        {
            if(cue.Kind==CollectorCast.Laser && cue.Remaining>0 &&
                raw==cue.Mark(CollectorEdge.BeginLaser,actor,seat.Epoch))edge=CollectorEdge.BeginLaser;
            else if(cue.Kind!=CollectorCast.Walls && cue.Remaining==0 &&
                raw==cue.Mark(CollectorEdge.End,actor,seat.Epoch))edge=CollectorEdge.End;
            else if(raw==cue.Mark(CollectorEdge.Interrupt,actor,seat.Epoch))edge=CollectorEdge.Interrupt;
        }
        return edge!=CollectorEdge.None && (edge==CollectorEdge.Release || cue.Heading==0);
    }

    internal bool Allows(CollectorCastCue next,CollectorEdge edge,bool charging,long last,long seq)=>
        last>0 && seq>last && seq<=int.MaxValue && seq-last<=48 && Kind==next.Kind && Phase==next.Phase &&
        (edge switch
        {
            CollectorEdge.Prepare => !charging && next.Remaining==Remaining-1,
            CollectorEdge.Release => charging && next.Remaining==Remaining,
            CollectorEdge.End => !charging && Remaining==0 && next.Remaining==0,
            CollectorEdge.Interrupt => next.Remaining==Remaining,
            _ => false
        });
}
