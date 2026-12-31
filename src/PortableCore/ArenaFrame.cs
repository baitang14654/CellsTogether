using System.Globalization;

namespace DeadCellsMultiplayerMod;

internal readonly record struct ArenaField(int X,int Y,bool Closed)
{
    internal string Wire=>FormattableString.Invariant($"{X}:{Y}:{(Closed?1:0)}");
}

// Extra data travels in the small boss checkpoint. Never feed unrelated mob
// payloads to a local encounter or interpret an unbounded phase/action.
internal readonly record struct ArenaFrame(ArenaField[] Fields,ArenaField[] Doors,double? Fraction,int? Flames,
    int? Phase, ArenaPlatforms? Platforms)
{
    // Gardener, Collector and King's Hand have a behavioural phase in
    // addition to the native skill-table index. Do not confuse the two.
    internal int? NativeLevel {get;init;}
    internal static bool SeparateLevel(string kind)=>kind is "GardenerBoss" or "Collector" or "KingsHand";
    internal int Gates=>Fields.Length+Doors.Length;
    internal int Locked=>Fields.Count(w=>w.Closed)+Doors.Count(w=>w.Closed);
    internal const long Precision=1_000_000_000_000;
    internal static string? Biome(string kind)=>kind switch
    {
        "Behemoth"=>"Bridge", "Beholder"=>"BeholderPit", "TimeKeeper"=>"TopClockTower",
        "GardenerBoss"=>"GardenerStage", "Death"=>"DeathArena", "KingsHand"=>"Throne",
        "MamaTick"=>"SwampHeart", "Giant"=>"Giant", "Queen"=>"QueenArena",
        "Collector"=>"Observatory", "Dooku" or "DookuBeast"=>"DookuArena",
        "Medusa"=>"DookuCastleHard", "AmazonSurvival" or "AmazonTactic" or "AmazonBrutal"=>"Lighthouse",
        _=>null
    };

    private static bool Number(string value,out int n)=>
        int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out n);

    private static ArenaField[]? ReadFields(string s)
    {
        var entries=s.Split(',');
        if(entries.Length is <1 or >4)return null;
        var result=new ArenaField[entries.Length];
        for(int i=0;i<entries.Length;i++)
        {
            var p=entries[i].Split(':');
            if(p.Length!=3 || !Number(p[0],out int x) || !Number(p[1],out int y) ||
                !JoinReturnPoint.ValidCell(x,y) || p[2] is not ("0" or "1"))return null;
            for(int k=0;k<i;k++)if(result[k].X==x && result[k].Y==y)return null;
            result[i]=new(x,y,p[2]=="1");
        }
        return result;
    }

    internal static ArenaFrame? Parse(ArenaHealth h)
    {
        if(h.State is not {Length:>=4 and <=246} || Biome(h.Kind)==null)return null;
        var tokens=h.State.Split('.');
        if(tokens[0]!="bb:1")return null;
        var keys=new HashSet<string>(StringComparer.Ordinal);
        ArenaField[] fields=[],doors=[];
        ArenaPlatforms? platforms=null;
        double? fraction=null;
        int? flames=null,phase=null,level=null;
        for(int i=1;i<tokens.Length;i++)
        {
            int split=tokens[i].IndexOf(':');
            if(split<=0)return null;
            string key=tokens[i][..split],value=tokens[i][(split+1)..];
            if(!keys.Add(key))return null;
            switch(key)
            {
                case "bp":
                case "ba":
                    if(!Number(value,out int index) || index>255)return null;
                    if(key=="bp")phase=index;
                    break;
                case "bl" when SeparateLevel(h.Kind):
                    if(!Number(value,out int native) || native is <1 or >32)return null;
                    level=native;
                    break;
                case "bhit" when value=="1":break;
                case "bemg" or "bside" when h.Kind=="MamaTick" && value is "0" or "1":break;
                case "bvul" or "bhide" or "bplat" when h.Kind=="Beholder" && value is "0" or "1":break;
                case "bwave" when h.Kind=="Beholder":
                    var wave=TentacleWave.Read(value);
                    if(!wave.Valid || wave.Wire!=value)return null;
                    break;
                case "bf":
                    if(ReadFields(value) is not {} ff)return null;
                    fields=ff;
                    break;
                case "bd":
                    if(ReadFields(value) is not {} dd)return null;
                    doors=dd;
                    break;
                case "bfloor":
                    if(h.Kind!="DookuBeast" || ArenaPlatforms.Read(value) is not {} ground)return null;
                    platforms=ground;
                    break;
                case "bt":
                    if(Biome(h.Kind)!="Lighthouse" || !Number(value,out int pixels) ||
                        pixels is <1 or >1_000_000)return null;
                    flames=pixels;
                    break;
                case "br":
                    if(!long.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out long raw) ||
                        raw>Precision)return null;
                    fraction=raw/(double)Precision;
                    // One point may be forced for a living actor close to zero.
                    if(Math.Abs(fraction.Value*h.Max-h.Life)>(h.Life==1?1.002:.502))return null;
                    break;
                default:return null;
            }
        }
        if(!SeparateLevel(h.Kind) && phase is >=1 and <=32)level=phase;
        return new(fields,doors,fraction,flames,phase,platforms){NativeLevel=level};
    }
}
