namespace DeadCellsMultiplayerMod;

// @30079 writes stayDuration * (.8 + .4 * random()) to circleShuriken,
// floored to a thousandth of a native frame. Carry the elapsed range
// above that minimum. Y is the verified walkY of this platform.
internal readonly record struct KeeperSmokeCue(int Cell,double Frames,double Xr,double Yr)
{
    private const int Tag=0x30000000;
    private static int Minimum(double fps)=>(int)Math.Floor(.8*fps*1000);

    internal static int Pack(int x,double frames,double fps)
    {
        if(x is <=0 or >=4096 || fps is not (>=1 and <=120) || !double.IsFinite(frames) ||
           frames<Minimum(fps)/1000d || frames>1.2*fps+.000001)return 0;
        int raw=(int)Math.Round(frames*1000);
        if(Math.Abs(frames-raw/1000d)>1e-7)return 0;
        return Tag|x<<16|(raw-Minimum(fps));
    }

    internal static bool Read(int? key,double fps,int floor,int left,int width,double x,double y,out KeeperSmokeCue cue)
    {
        cue=default;
        if(fps is not (>=1 and <=120) || !double.IsFinite(x) || !double.IsFinite(y) ||
           floor is <=0 or >=4096 || width is <=0 or >4096)return false;
        int raw=key.GetValueOrDefault();
        int cx=(raw>>16)&4095;
        double frames=((raw&65535)+Minimum(fps))/1000d;
        double xr=x/24-cx,yr=y/24-floor;
        if(raw<=0 || raw!=Pack(cx,frames,fps) || cx<left || cx>=(long)left+width ||
           xr is <.2999 or >.7001 || Math.Abs(yr-1)>1e-5)return false;
        cue=new(EarlyBossCue.Cell(EarlyBossCue.Smoke,cx,floor),frames,xr,1);
        return true;
    }
}
