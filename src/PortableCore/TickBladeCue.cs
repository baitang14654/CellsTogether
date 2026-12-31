namespace DeadCellsMultiplayerMod;

internal static class TickBladeCue
{
    internal const string Skill="diagonal slash",Prepare="@oldprep:diagonal slash",
        Finish="@oldcc:diagonal slash",Aim="@tick:bladeAim",Cancel="@tick:bladeCancel";
    private const int Mask=(1<<19)-1;

    internal static int Opening(int phase,long seq) =>
        phase is 3 or 5 && seq is >0 and <=int.MaxValue ? 0x27000000|(phase<<16)|((int)seq&65535) : 0;

    internal static bool ReadOpening(int? key,long seq,int observed,out int phase)
    {
        phase=(key.GetValueOrDefault()>>16)&255;
        return key is >0 && phase>=observed && key==Opening(phase,seq);
    }

    // @29838 clamps the left arm to four cells outside either side of
    // the arena. Keep that coordinate to 1/32 pixel and an 11-bit stamp
    // of the live opening. The full seq window never spans a stamp wrap.
    internal static int Pack(int phase,long opened,int left,int right,double rx)
    {
        if(Opening(phase,opened)==0 || left<4 || right<=left || right>65530 || right-left>512 ||
           !double.IsFinite(rx) || rx<(left-4)*24.0 || rx>(right+4)*24.0)return 0;
        int offset=(int)Math.Round((rx-(left-4)*24.0)*32.0)+1;
        return (phase==5?1<<30:0)|(((int)opened&2047)<<19)|offset;
    }

    internal static bool Read(int? key,int phase,long opened,long last,long seq,
        int left,int right,out double rx)
    {
        int value=key.GetValueOrDefault();
        rx=(left-4.0)*24.0+((value&Mask)-1)/32.0;
        return value>0 && last>=opened && seq>last && seq<=int.MaxValue && seq-opened<2048 &&
            Pack(phase,opened,left,right,rx)==value;
    }

    // #4962 snapshots chargeArea before executing. A forced native
    // prepare with no intersecting target can deliberately leave it null.
    internal const int Strike=0x29000001,Miss=0x29000002;
    internal static bool Area(string wire,int? key) =>
        key is Strike or Miss && wire is ("@oldcc:slash 1" or "@oldcc:slash 2" or "@oldcc:slash 3");

    internal static bool Slash(string? skill) => skill is "slash 1" or "slash 2" or "slash 3";

    // @29822 increments on each non-final strike. A rush fury may
    // interrupt the queued follow-up before it can reset slashHit.
    internal static int Swing(string wire,int phase,int hit)
    {
        if(phase is not (3 or 5) || hit is <0 or >65535 ||
           wire is not ("@oldprep:slash 1" or "@oldprep:slash 2" or "@oldprep:slash 3") ||
           phase==3 && wire=="@oldprep:slash 2")return 0;
        return 0x28000000|(phase<<16)|hit;
    }

    internal static bool ReadSwing(string wire,int? key,int observed,out int phase,out int hit)
    {
        phase=(key.GetValueOrDefault()>>16)&255;
        hit=key.GetValueOrDefault()&65535;
        return key is >0 && phase>=observed && key==Swing(wire,phase,hit);
    }

    internal static int SideInput(int facing,int left,int right,int cx,bool onSide) =>
        facing is not (-1 or 1) || left>=right || onSide && cx==(facing<0?right:left) ? 0 : -facing;
}
