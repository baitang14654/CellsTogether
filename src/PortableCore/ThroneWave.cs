namespace DeadCellsMultiplayerMod;

// v35 #10522 starts on phase one at BC>=1. #10512 does the same for
// modified rush. Phase 0 and 1 are both legitimate first waves.
internal readonly record struct ThroneWave(int Phase,long Actor,long Seat)
{
    internal const string Prepare="@oldprep:castElites",Execute="@oldexec:castElites";
    private const string Prefix="@kh:wave/";
    internal static bool Handles(string key) =>
        key is Prepare or Execute || key.StartsWith(Prefix,StringComparison.Ordinal);
    internal string Edge(bool leaving) =>
        FormattableString.Invariant($"{Prefix}{(leaving?1:0)}/{Actor}/{Seat}");
    internal int Code=>Phase+1;
    internal bool Valid=>Phase is 0 or 1 && Actor>0 && Seat>0;

    internal static bool Read(string edge,int? code,bool area,int target,long seq,long actor,CombatSeat group,
        int local,out ThroneWave cue,out int stage)
    {
        cue=default;stage=-1;
        if(area || code is not (1 or 2) || seq is <=0 or >int.MaxValue || !group.World.IsValid ||
           !group.Contains(local) || !group.Contains(group.Owner) || local==group.Owner ||
           !group.Contains(target) || actor<=0 || group.Epoch<=0)return false;
        cue=new(code.Value-1,actor,group.Epoch);
        if(edge==Prepare)stage=1;
        else if(edge==Execute)stage=2;
        else if(target==group.Owner)
        {
            if(edge==cue.Edge(false))stage=0;
            if(edge==cue.Edge(true))stage=3;
        }
        return stage>=0;
    }

    internal bool Allows(ThroneWave incoming,int current,int edge,int localPhase,long prior,long seq) =>
        this==incoming && Valid && seq>prior && seq<=int.MaxValue && current is >=0 and <=2 &&
        edge==current+1 && (localPhase==Phase || edge==3 && localPhase==Phase+1);
}
