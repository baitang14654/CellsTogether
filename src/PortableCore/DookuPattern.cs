namespace DeadCellsMultiplayerMod;

// Only a selector. The receiving Dooku resolves a full pattern in its own
// shuffled deck. No textures, arbitrary paths or grid writes from the wire.
internal static class DookuPattern
{
    internal const string Stop="@dooku:gridEnd";
    internal static string? Timer(string skill)=>skill switch
    {
        "@oldcc:shootGrid"=>"shootBall",
        "@oldcc:magmaBall"=>"shootMagmaBall",
        _=>null
    };
    internal static bool MatchesStop(int prior,long seq,int? data,int peer,int owner,bool requiresTarget)=>
        prior>0 && prior==data && seq>prior && seq<=int.MaxValue && peer==owner &&
        owner is >=1 and <=PartyLimits.MaxPlayers && !requiresTarget;
    internal static bool IsGrid(string key)=>key is "shootGrid" or "magmaBall";
    internal static bool HasCue(string key)=>key is "@oldprep:shootGrid" or "@oldcc:shootGrid"
        or "@oldprep:magmaBall" or "@oldcc:magmaBall";
    internal static bool Dimensions(int w,int h,int length)=>
        w is >0 and <=64 && h is >0 and <=32 && w*h==length;

    internal static int Tag(bool magma,int w,int h,ReadOnlySpan<byte> cells)
    {
        if(!Dimensions(w,h,cells.Length))return 0;
        uint value=(uint)(w*64+h);
        bool any=false;
        foreach(byte bit in cells)
        {
            if(bit>1)return 0;
            value=unchecked(value*16777619u^bit);
            any|=bit==1;
        }
        return any?((int)(value&0x3fffffff) | (magma?0x40000000:0) | 1):0;
    }

    internal static int Flame(long sequence,int cx,int cy)
    {
        // Both native variants use the same anchor and scale.
        uint key=unchecked((uint)sequence*2654435761u^(uint)cx*1597334677u^(uint)cy*3812015801u);
        return (int)((key^(key>>16))&1);
    }

    internal static bool Fits(bool magma,int tag)=>tag>0 && (tag&1)==1 && (tag>=0x40000000)==magma;
}
