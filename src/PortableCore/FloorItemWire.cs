namespace DeadCellsMultiplayerMod;

internal readonly record struct FloorReport(string Type,string Kind,int X,int Y,bool Moving);
internal readonly record struct DropReport(int Token,string Kind,bool Blueprint,int X,int Y,int Source);

internal static class FloorItemWire
{
    public static string Survey(long run,long seat,string type,string kind,int x,int y,bool moving)=>
        FormattableString.Invariant($"floorItem|{run}|{seat}|{type}|{kind}|{x}|{y}|{(moving?1:0)}");

    public static bool FromOwner(string[] p,int peer,long room,CombatSeat seat,long lease,long observed,
        out FloorReport report)
    {
        report=default;
        if(!seat.MapDelegated || seat.MapOwner!=peer || peer is <2 or >PartyLimits.MaxPlayers || room<=0 || lease<=0 || lease!=observed ||
           p.Length!=8 || p[0]!="floorItem" || !long.TryParse(p[1],out long actor) || actor!=room ||
           !long.TryParse(p[2],out long epoch) || epoch<=0 || !seat.Accepts(peer,epoch) ||
           !int.TryParse(p[5],out int x) || !int.TryParse(p[6],out int y) ||
           !JoinReturnPoint.ValidCell(x,y) || p[7] is not ("0" or "1"))return false;
        bool ok=p[3] switch
        {
            "scroll"=>TogetherRules.Scroll(p[4]),
            "rune"=>TogetherRules.SharedRune(p[4]),
            "door"=>p[7]=="0" && TogetherRules.Keys.Contains(p[4]),
            "key"=>TogetherRules.Keys.Contains(p[4]),
            _=>false
        };
        if(ok)report=new(p[3],p[4],x,y,p[7]=="1");
        return ok;
    }

    public static bool Near(int px,int py,int x,int y)=>
        Math.Abs((long)px-x)<=14 && Math.Abs((long)py-y)<=9;

    public static bool Shareable(string kind)=>TogetherRules.Scroll(kind) || TogetherRules.Keys.Contains(kind);

    public static string Drop(long room,string scope,int token,bool blueprint,string kind,int x,int y,int source)
    {
        string line=FormattableString.Invariant($"dropAt|{room}|{scope}|{token}|{(blueprint?"bp":"item")}|{kind}|{x}|{y}");
        return source>0?FormattableString.Invariant($"{line}|{source}"):line;
    }

    public static bool FromHost(string[] p,bool host,int peer,long room,string scope,int width,int height,
        IReadOnlySet<int> retired,IReadOnlyDictionary<string,int> projects,out DropReport report)
    {
        report=default;
        if(host || peer!=1 || room<=0 || p.Length is not (8 or 9) || p[0]!="dropAt" ||
           !long.TryParse(p[1],out long epoch) || epoch!=room || scope.Length==0 || p[2]!=scope ||
           !int.TryParse(p[3],out int token) || token is <1 or >4096 || retired.Contains(token) ||
           p[4] is not ("bp" or "item") || !int.TryParse(p[6],out int x) || !int.TryParse(p[7],out int y) ||
           x<=0 || y<=0 || x>=width || y>=height)return false;
        bool blueprint=p[4]=="bp";
        string kind=p[5];
        if(blueprint?!projects.ContainsKey(kind):!Shareable(kind))return false;
        int source=0;
        if(p.Length==9 && (blueprint || !TogetherRules.Scroll(kind) || !int.TryParse(p[8],out source) ||
           source<=0 || scope.StartsWith("Challenge@",StringComparison.Ordinal)))return false;
        report=new(token,kind,blueprint,x,y,source);
        return true;
    }
}
