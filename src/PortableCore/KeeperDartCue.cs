namespace DeadCellsMultiplayerMod;

// #30048 clamps atan2 to +/- .785 (right) or outside +/- 2.355
// (left). The left-facing exact zero is a real branch in PCs 166,209.
internal readonly record struct KeeperDartCue(int Chain,int Direction,int Height,double Angle)
{
    internal const string Wire="@oldexec:shuriken";
    private const int Tag=0x2f000000;
    private const int ChainMask=511;
    internal const double Tolerance=.000097;

    internal static int Pack(int chain,int dir,double height,double angle)
    {
        if(!EarlyBossCue.ReadChain("shuriken",chain,out var current,out var count,out bool nested) ||
           nested!=(current<count) || dir is not (-1 or 1) || !double.IsFinite(angle) ||
           !double.IsFinite(height) || Math.Min(Math.Abs(height-40),Math.Abs(height-33))>1e-6)return 0;
        double mag=Math.Abs(angle);
        if(dir==1 ? mag>.785 : mag!=0 && (mag<2.355 || mag>Math.PI))return 0;
        int code=dir==1 ? (int)Math.Round(mag*(4095/.785)) :
            mag==0 ? 0 : 1+(int)Math.Round((mag-2.355)*(4094/(Math.PI-2.355)));
        return Tag|(height<36?1<<23:0)|(dir<0?1<<22:0)|
            (angle<0 && code!=0?1<<21:0)|(code<<9)|(chain&ChainMask);
    }

    internal static bool Read(int? key,out KeeperDartCue cue)
    {
        int raw=key.GetValueOrDefault();
        int chain=0x1f000000|(raw&ChainMask);
        int dir=(raw&(1<<22))==0 ? 1 : -1;
        int height=(raw&(1<<23))==0 ? 40 : 33;
        int code=raw>>9&4095;
        double mag=dir>0 ? code*.785/4095 :
            code==0 ? 0 : 2.355+(code-1)*(Math.PI-2.355)/4094;
        double angle=(raw&(1<<21))==0 ? mag : -mag;
        cue=new(chain,dir,height,angle);
        return raw>0 && raw==Pack(chain,dir,height,angle);
    }
}
