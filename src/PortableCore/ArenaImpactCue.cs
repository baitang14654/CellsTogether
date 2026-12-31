namespace DeadCellsMultiplayerMod;

// The two native barks share an Fx method. They have different collision
// times, radii and phase rules. Never infer gameplay from an Fx packet.
internal static class ArenaImpactCue
{
    internal const string Roar="@arena:scream",Stage="@arena:eyePhase",Wave="@oldprep:tentacles";
    private const int Bridge=0x26010000,Eye=0x26020000,Transition=0x26030000,
        Tentacles=0x26040000,Rush=0x8000;

    internal static bool BridgeSkill(string? id) =>
        id is "cc" or "blazeArmor" or "jump" or "shockWave";

    internal static bool Shield(int phase,bool rush) => rush ? phase==4 : phase is 2 or 4 or 6;

    // #7546 reads and destroys these arrays even in modified Boss Rush.
    // A replacement actor book must not replay a break against a null array.
    internal static bool CanEnterEye(int local,int phase,bool left,bool right,bool top) =>
        phase is >=2 and <=7 && phase>=local && phase switch
        {
            2=>left,
            4=>right,
            6=>top,
            _=>true
        };

    // #7554 chooses which chain arrays to iterate by bossLevel alone.
    // Roars and waves borrow a phase. A stage changes the native model permanently.
    internal static int EyeAfterCallback(int local,int stage)=>System.Math.Max(local,stage);

    // #7536 normal combat adds one tentacle at a time only with the Rush
    // modifier. #7546 hidden waves are 3/4/5, with only 4 retained in Rush.
    internal static int Encode(string wire,bool eye,bool rush,int phase,int count=0)
    {
        if(phase<1 || phase>(eye?7:6))return 0;
        int tag=wire switch
        {
            Roar when !eye && !rush && phase>=2 && count==0=>Bridge,
            Roar when eye && phase>=2 && count==0=>Eye,
            Stage when eye && phase>=2 && count==0=>Transition,
            Wave when eye && Shield(phase,rush) && count==phase/2+2=>Tentacles,
            Wave when eye && rush && !Shield(phase,rush) && count==1=>Tentacles,
            _=>0
        };
        return tag==0 ? 0 : tag|(rush?Rush:0)|(phase<<8)|count;
    }

    internal static bool Decode(string wire,int? key,bool eye,bool rush,int observed,
        out int phase,out int count)
    {
        int value=key.GetValueOrDefault();
        phase=(value>>8)&127;
        count=value&255;
        return value>0 && phase>=observed && value==Encode(wire,eye,rush,phase,count);
    }

    internal static bool Accept(string wire,long seq,long last,int phase,int seenPhase,int lastStage)
    {
        if(seq<=last || seq>int.MaxValue || last<0 || phase<seenPhase)return false;
        // Death of a tentacle calls #7516 again without a phase change.
        return wire==Roar || wire==Wave || wire==Stage && phase>lastStage;
    }

    internal static bool LiveTimer(long seq,long last,int phase,int observed,double opened,double now) =>
        seq>0 && seq==last && phase>=observed && double.IsFinite(opened) &&
        double.IsFinite(now) && now>=opened && now-opened<=180;
}
