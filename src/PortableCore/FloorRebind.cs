namespace DeadCellsMultiplayerMod;

// FloorSpawn is the persistence key. Preserve original MOBREG pixels for
// non-default placements and for the normal spatial fallback.
internal readonly record struct FloorPlacement(FloorSpawn Site,double X,double Y);

// Only for initial natives when a previously delegated floor changes owner.
// Neither a moving state snapshot nor a shrine request supplies a birth point.
// Both sides must have exactly one candidate before a network id is reserved.
internal sealed class FloorRebind<T>(int generation) where T:class
{
    private readonly record struct Point(string Type,double X,double Y,bool Native=false);
    private readonly Dictionary<Point,(int Id,T? Actor)> claims=[];
    private const int Cell=24;

    // $Entity.__constructor__ #963:50-52 calls setPosCase #859:0-15
    // with null xr/yr. Each process rolls xr=.3+random()*.4; yr=1
    // belongs to the bottom of the original cell, not the next row.
    // Collapse only this native band. Never round arbitrary live positions.
    private static Point Origin(string type,double x,double y,FloorSpawn? local=null)
    {
        var cx=Math.Floor(x/Cell);
        if(y<=0 || x<(cx+.30)*Cell || x>(cx+.70)*Cell)return new(type,x,y);
        double cy;
        if(y%Cell==0)cy=y/Cell-1;
        else
        {
            // v35 $Bat #19617:4–5 calls #859 with a fresh xr, then
            // 140–144 sets yr=.4 or .75. Preserve that exact height.
            // Inspect the runtime class, not the customizable mob id.
            cy=Math.Floor(y/Cell);
            if((y!=(cy+.4)*Cell && y!=(cy+.75)*Cell) ||
               type.AsSpan(type.LastIndexOf('|')+1) is not
                   ("Bat" or "BatDasher" or "BatDasherPurple" or "BatKamikazeTemplate"
                    or "BatKamikaze" or "GoldenBatKamikaze"))
                return new(type,x,y);
        }
        if(local is {} s && (s.X!=cx || s.Y!=cy))return new(type,x,y);
        return new(type,(cx+.5)*Cell,y,true);
    }

    internal void Claim(int grid,int id,string signature,double x,double y,bool shrine)
    {
        if(grid!=generation || grid<=0 || id<=0 || shrine || string.IsNullOrEmpty(signature) ||
           !double.IsFinite(x) || !double.IsFinite(y))return;
        var key=Origin(signature,x,y);
        if(!claims.TryAdd(key,(id,null)))claims[key]=default;
    }

    internal void Candidate(FloorPlacement placement,T actor)
    {
        var site=placement.Site;
        if(!site.Valid)return;
        var key=Origin(site.Type+"|"+site.Class,placement.X,placement.Y,site);
        if(!claims.TryGetValue(key,out var offer) || offer.Id==0)return;
        claims[key]=offer.Actor==null ? (offer.Id,actor) : default;
    }

    internal IEnumerable<(int Id,T Actor)> Matches()
    {
        foreach(var (id,actor) in claims.Values)
            if(id>0 && actor!=null)yield return (id,actor);
    }
}
