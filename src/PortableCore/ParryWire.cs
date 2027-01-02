using System.Globalization;
namespace DeadCellsMultiplayerMod;

// Lives with the native Shield. Each process generates its own request numbers.
// The delivery queue already verified that the sender still owns this lease.
internal sealed class ParryLedger
{
    private readonly Dictionary<int,(long Lease,long At,int Serial)> peers=[];
    public bool Accepted {get;private set;}
    public void Contact(int peer,long lease,long now)
    {
        if(peer is <2 or >PartyLimits.MaxPlayers || lease<=0 || now<=0)return;
        var old=peers.GetValueOrDefault(peer);
        peers[peer]=(lease,now,old.Lease==lease?old.Serial:0);
    }

    public bool Witnessed(int peer,long lease,long now)=>
        peers.TryGetValue(peer,out var row) && row.Lease==lease &&
        row.At>0 && now-row.At is >=0 and <=950;

    public bool Commit(int peer,long lease,int serial,long now,bool targeted,bool dashing)
    {
        if(peer is <2 or >PartyLimits.MaxPlayers || lease<=0 || serial<=0 || now<=0 ||
           !targeted && !dashing && !Witnessed(peer,lease,now))return false;
        if(peers.TryGetValue(peer,out var row) && row.Lease==lease && serial<=row.Serial)return false;
        peers[peer]=(lease,0,serial);
        Accepted=true;
        return true;
    }
}

internal readonly record struct GuardPose(int Mob,int Face,int Block,bool Winding,string Group,int Frame,
    string Type,int X,int Y);

internal static class ParryWire
{
    internal static string Request(string scope,int mob,int serial)=>
        FormattableString.Invariant($"shieldParried|{scope}|{mob}|{serial}");
    internal static string Open(string scope,int mob)=>
        FormattableString.Invariant($"shieldOpen|{scope}|{mob}");
    internal static string Stop(string scope,int mob,int ticket,double hit)=>
        FormattableString.Invariant($"shieldStop|{scope}|{mob}|{ticket}|{hit:R}");
    internal static bool Read(string[] p,bool owner,int sender,string scope,out int id,out int serial,out double hit)
    {
        id=serial=0;hit=0;
        if(p.Length<3 || !CoopWorldScope.Matches(scope,p[1]) ||
           !int.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out id) || id<=0)return false;
        if(!owner)return sender==1 && p.Length==3 && p[0]=="shieldOpen";
        if(sender is <2 or >PartyLimits.MaxPlayers || p.Length<4 ||
           !int.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out serial) || serial<=0)return false;
        if(p[0]=="shieldParried")return p.Length==4;
        return p[0]=="shieldStop" && p.Length==5 &&
            double.TryParse(p[4],NumberStyles.Float,CultureInfo.InvariantCulture,out hit) && double.IsFinite(hit);
    }

    internal static string Guard(string area,int generation,in GuardPose g)=>
        FormattableString.Invariant($"guard|{area}|{generation}|{g.Mob}|{g.Face}|{g.Block}|{(g.Winding?1:0)}|{g.Group}|{g.Frame}|{g.Type.Replace('|','~')}|{g.X}|{g.Y}");

    internal static bool ReadGuard(string[] p,bool owner,int sender,string area,int generation,out GuardPose guard)
    {
        guard=default;
        if(owner || sender!=1 || p.Length!=12 || p[0]!="guard" || area.Length==0 || p[1]!=area ||
           !int.TryParse(p[2],out int gen) || gen<=0 || gen!=generation ||
           !int.TryParse(p[3],out int id) || id<=0 || !int.TryParse(p[4],out int face) || face is <-1 or >1 ||
           !int.TryParse(p[5],out int block) || block is <-1 or >1 || p[6] is not ("0" or "1") ||
           p[7].Length>120 || p[7].Any(char.IsControl) || !int.TryParse(p[8],out int frame) || frame is <0 or >4095 ||
           p[9].Length>120 || !int.TryParse(p[10],out int x) || !int.TryParse(p[11],out int y) ||
           x is <-50000 or >1000000 || y is <-50000 or >1000000)return false;
        guard=new(id,face,block,p[6]=="1",p[7],frame,p[9].Replace('~','|'),x,y);
        return true;
    }
}
