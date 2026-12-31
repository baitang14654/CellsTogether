using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Only native, unique and ordinary initial spawns have a transferable identity.
// A runtime entity id, a moving position and a map name alone are insufficient.
internal readonly record struct FloorSpawn(string Type,string Class,int X,int Y)
{
    internal bool Valid => NativeWorldRecipe.Name(Type,72) && NativeWorldRecipe.Name(Class,96) &&
        X is >=0 and <5000 && Y is >=0 and <5000;

    internal string Encode(long run,long seat,int hp)=>
        FormattableString.Invariant($"floorHP|{run}|{seat}|{Type}|{Class}|{X}|{Y}|{hp}");

    internal static bool Read(string[] p,CombatSeat? group,long actorEpoch,int sender,
        out FloorSpawn spawn,out int hp)
    {
        spawn=default;
        hp=-1;
        if(group is not {Delegated:true,World.Branch:0} || actorEpoch<=0 || p.Length!=8 ||
           p[0]!="floorHP" || !long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var actor) ||
           actor!=actorEpoch || !long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out var seat) ||
           seat!=group.Epoch || sender!=1 && sender!=group.Owner ||
           !int.TryParse(p[5],out var x) || !int.TryParse(p[6],out var y) ||
           !int.TryParse(p[7],out hp) || hp is <0 or >=FloorProgress.Full)return false;
        spawn=new(p[3],p[4],x,y);
        return spawn.Valid;
    }
}

internal sealed class FloorProgress
{
    internal const int Full=10000;
    private readonly Dictionary<NativeWorldWitness,Dictionary<FloorSpawn,int>> grids=[];
    internal void Reset()=>grids.Clear();

    internal readonly record struct Scar(FloorSpawn Spawn,int Health);
    internal sealed record MapSave(NativeWorldWitness Grid,Scar[] Scars);

    internal MapSave[] Capture()
    {
        int budget=3072;
        var maps=new List<MapSave>();
        foreach(var (grid,rows) in grids.Reverse())
        {
            var scars=rows.OrderBy(x=>x.Value).Take(budget).Select(x=>new Scar(x.Key,x.Value)).ToArray();
            maps.Add(new(grid,scars));
            if((budget-=scars.Length)==0)break;
        }
        return maps.ToArray();
    }

    internal void Restore(int seed,MapSave[]? saved)
    {
        if(saved is not {Length:<=64})return;
        int seen=0;
        foreach(var map in saved)
        {
            if(map is not {Scars:{Length:<=512}} || map.Grid.Run!=seed)continue;
            foreach(var row in map.Scars)
            {
                if(++seen>3072)return;
                Put(map.Grid,row.Spawn,row.Health);
            }
        }
    }

    internal int Get(NativeWorldWitness w,FloorSpawn key)=>
        grids.TryGetValue(w,out var row)?row.GetValueOrDefault(key,Full):Full;

    internal IEnumerable<KeyValuePair<FloorSpawn,int>> Entries(NativeWorldWitness w)=>
        grids.TryGetValue(w,out var row)?row:[];

    // Late hits cannot resurrect an enemy or raise its health. The record
    // carries a fraction so an old participant multiplier is never reused.
    internal bool Put(NativeWorldWitness w,FloorSpawn key,int hp)
    {
        if(!w.IsValid || w.Branch!=0 || !key.Valid || hp is <0 or >=Full)return false;
        if(!grids.TryGetValue(w,out var row))
        {
            if(grids.Count>=64)return false;
            grids[w]=row=[];
        }
        if(row.TryGetValue(key,out int old)?old<=hp:row.Count>=512)return false;
        row[key]=hp;
        return true;
    }

    internal static int Fraction(int life,int max)=>max<=0 || life>=max ? Full :
        life<=0 ? 0 : (int)(((long)life*Full+max-1)/max);
    internal static int Restore(int life,int max,int hp)=>life<=0 || max<=0 || hp is <0 or >=Full ? life :
        hp==0 ? 0 : Math.Clamp((int)(((long)max*hp+Full/2)/Full),1,life);
}
