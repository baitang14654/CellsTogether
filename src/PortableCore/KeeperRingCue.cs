namespace DeadCellsMultiplayerMod;

// #30052 and #30079 both expose the twelve blades. Only #30052 opens
// the damaging level-up field and requires the rest of #7455 at release.
internal static class KeeperRingCue
{
    internal const string Rise="@oldexec:levelUpRadius", Live="@timeKeeper:radiusLive", Release="@timeKeeper:circle";
    private const int Tag=0x31000000,Mask=0xfffff;

    internal static int Key(bool rise,bool rush,int phase,long opened) =>
        opened is >0 and <=int.MaxValue && phase is >=1 and <=3 && (!rise || phase>=2)
            ? Tag | (rise?1<<23:0) | (rush?1<<22:0) | phase<<20 | ((int)opened&Mask) : 0;

    internal static bool Read(int? data,bool rise,bool rush,long opened,int minimum,out int phase)
    {
        phase=(data.GetValueOrDefault()>>20)&3;
        return data>0 && phase>=minimum && data==Key(rise,rush,phase,opened);
    }

    internal static bool CanRelease(int? data,bool rise,bool rush,int phase,long opened,long seq,
        double frames,long age,out int next)
    {
        next=0;
        return seq>opened && seq<=int.MaxValue && seq-opened<=512 && InTime(rise,frames,age) &&
               Read(data,rise,rush,opened,phase,out next) &&
               (next==phase || !rise && next==phase+1);
    }

    internal static bool SmokeHandoff(bool rise,int before,int current) =>
        !rise && before is 1 or 2 && current==before+1;

    internal static bool InTime(bool rise,double frames,long age) =>
        frames>=0 && age>=0 && frames<=(rise?480:240) && age<=(rise?10000:5000);
}
