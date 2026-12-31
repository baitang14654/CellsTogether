namespace DeadCellsMultiplayerMod;

// #30190 reads the local hero's Y and Death's speed multiplier *at release*.
// X is the signed arena boundary. Use the already sequenced @oldcc slot,
// reserving bit 30. Y in sixteenths of a pixel, speed in 1/1024.
internal readonly record struct ScytheFlight(double Y,double Speed)
{
    private const int Tag=1<<30;
    private const int Mask=(1<<18)-1;
    internal static int? Encode(double y,double speed)
    {
        if(!(y is >=0 and <16384 && speed is >=.125 and <4))return null;
        int h=(int)Math.Round(y*16),s=(int)Math.Round(speed*1024);
        return h<=Mask && s<4096?Tag | (s<<18) | h:null;
    }

    internal static ScytheFlight? Read(int? data,int rows)
    {
        if(data is not {} bits || bits<Tag || rows<=0)return null;
        double y=(bits & Mask)/16d, speed=((bits^Tag)>>18)/1024d;
        return y<24d*rows && speed>=.125?new(y,speed):null;
    }
}
