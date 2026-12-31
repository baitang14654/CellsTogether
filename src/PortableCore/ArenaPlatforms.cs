using System.Globalization;

namespace DeadCellsMultiplayerMod;

// One bit per native platform slot. #9145 can remove the collision
// later than the warning, so an unsafe bit also includes the wind-up.
internal readonly record struct ArenaPlatforms(int Count,ulong Unsafe)
{
    internal string Wire=>FormattableString.Invariant($"{Count}:{Unsafe:x}");
    internal bool Allows(int index,int localCount)=>Count==localCount && index>=0 && index<Count &&
        (Unsafe&(1UL<<index))==0;

    internal static ArenaPlatforms? Read(string text)
    {
        var p=text.Split(':');
        if(p.Length!=2 || !int.TryParse(p[0],NumberStyles.None,CultureInfo.InvariantCulture,out int size) ||
            size is <1 or >64 || p[1].Length>16 ||
            !ulong.TryParse(p[1],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ulong bits) ||
            size<64 && bits>>size!=0)return null;
        return new(size,bits);
    }
}
