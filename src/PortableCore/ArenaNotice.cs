namespace DeadCellsMultiplayerMod;

// A room-wide status deliberately has no coordinates, map seed, combat
// authority, or ability to move another hero. Only a pit on the exact
// native grid may authorize joining the fight.
internal readonly record struct ArenaNotice(long Run,long Id,long Revision,string Map,
    int Entered,int Down,bool Held,int Percent)
{
    internal bool Includes(int peer)=>peer is >=1 and <=PartyLimits.MaxPlayers && (Entered&(1<<peer))!=0;
    internal string Encode()=>FormattableString.Invariant(
        $"pitStatus|{Run}|{Id}|{Revision}|{Map}|{Entered}|{Down}|{(Held?1:0)}|{Percent}");
    internal static ArenaNotice? Read(string[] p,int sender,long run)
    {
        if(sender!=1 || p.Length!=9 || p[0]!="pitStatus" || run<=0 ||
           !long.TryParse(p[1],out long actor) || actor!=run ||
           !long.TryParse(p[2],out long id) || id<=0 || !long.TryParse(p[3],out long revision) || revision<=0 ||
           ArenaGate.Entrance(p[4])==null || !int.TryParse(p[5],out int inside) || (inside&~PartyLimits.MemberMask)!=0 ||
           !int.TryParse(p[6],out int down) || (down&~inside)!=0 || p[7] is not ("0" or "1") ||
           !int.TryParse(p[8],out int percent) || percent is <0 or >100)return null;
        return new(actor,id,revision,p[4],inside,down,p[7]=="1",percent);
    }
}
