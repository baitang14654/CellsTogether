namespace DeadCellsMultiplayerMod;

// A pylon owns its own life, never an independent affect of its parent.
internal static class PylonWire
{
    public static string Spawn(string scope,int id,int cx,int cy,int life,int target)=>
        FormattableString.Invariant($"pylon|spawn|{scope}|{id}|{cx}|{cy}|{life}|{target}");
    public static string End(string scope,int id,int cx,int cy)=>
        FormattableString.Invariant($"pylon|die|{scope}|{id}|{cx}|{cy}");

    public static bool Parse(string[] p,out string action,out string area,out int id,
        out int x,out int y,out int life,out int target)
    {
        action=area=string.Empty;
        id=x=y=life=target=0;
        if(p==null || p.Length<6 || p[0]!="pylon")return false;
        action=p[1];area=p[2];
        if(string.IsNullOrEmpty(area) || area.Length>80 ||
            !int.TryParse(p[3],out id) || id is <=0 or >10000000 ||
            !int.TryParse(p[4],out x) || x is <0 or >50000 ||
            !int.TryParse(p[5],out y) || y is <0 or >50000)return false;
        if(action=="die")return p.Length==6;
        return action=="spawn" && p.Length==8 &&
            int.TryParse(p[6],out life) && life is >=1 and <=100000000 &&
            int.TryParse(p[7],out target) && target>0;
    }

    public static bool Allowed(bool authority,int sender,string action)=>
        authority ? sender is >=2 and <=PartyLimits.MaxPlayers && action=="die" : sender==1 && action is "die" or "spawn";
}

// Reliable traffic is already ordered. Remember the last 256 confirmed deaths
// (twice the pending mailbox) as an additional fence against replayed snapshots.
internal sealed class PylonHistory
{
    private readonly Queue<int> retired=[];
    private readonly HashSet<int> dead=[];
    private long seat;
    private string area="";
    public void Clear()
    {
        dead.Clear();
        retired.Clear();
        area="";
        seat=0;
    }

    public bool Admit(long epoch,string scope,int id,string action)
    {
        if(epoch!=seat || area!=scope)
        {
            Clear();
            seat=epoch;
            area=scope;
        }
        if(dead.Contains(id))return false;
        if(action=="spawn")return true;
        if(action!="die")return false;
        dead.Add(id);
        retired.Enqueue(id);
        if(retired.Count>256)dead.Remove(retired.Dequeue());
        return true;
    }
}
