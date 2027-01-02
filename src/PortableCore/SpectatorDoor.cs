namespace DeadCellsMultiplayerMod;

// This permission is valid for one fall and the person being watched.
// It must not outlive a revival, another fall, or the network identity.
internal readonly record struct SpectatorDoor(string Door,long Room,long Fall,int Target,long Lease,long Until)
{
    public static string Key(string map,int branch,int x,int y,string destination,string kind,
        NativeWorldWitness source,int seed,ulong layout)=>
        FormattableString.Invariant($"{map}|{branch}|{x}|{y}|{destination}|{kind}|{source.Run}|{source.Seed}|{source.Generation}|{source.Layout}|{seed}|{layout}");

    public static string Send(string key)=>"door|"+key;

    // The replay is matched to the exact local DescribeDoor() result again
    // immediately before activation. A notice never requests a map repair.
    public static bool Notice(string[] p,bool host,int sender,NativeWorldWitness current,out string key)
    {
        key="";
        if(!current.IsValid || p.Length!=13 || p[0]!="door" || (host?sender is <2 or >PartyLimits.MaxPlayers:sender!=1) ||
            p[1]!=current.Map || !int.TryParse(p[2],out int branch) ||
            !int.TryParse(p[3],out _) || !int.TryParse(p[4],out _) ||
            p[5].Length==0 || p[6].Length==0 ||
            !int.TryParse(p[7],out int run) || !int.TryParse(p[8],out int seed) ||
            !int.TryParse(p[9],out int gen) || !ulong.TryParse(p[10],out ulong layout) ||
            !int.TryParse(p[11],out _) || !ulong.TryParse(p[12],out var dest) || dest==0 ||
            !current.SameGrid(new(run,p[1],seed,branch,gen,layout)))return false;
        key=string.Join('|',p,1,12);
        return true;
    }

    public static bool MayFollow(string key,string prior,long used,long now)=>
        now-used>=(key==prior?4000:2500);

    internal bool Applies(long room,long fall,int watched,long lease,long now)=>
        Room>0 && Room==room && Fall>0 && Fall==fall && Target is >=1 and <=PartyLimits.MaxPlayers &&
        Target==watched && Lease>0 && Lease==lease && now<Until && now>=Until-10000;
}

// Only announce the owner's choice. Following still requires a fresh ready
// location, graph and native seed from the same live session.
internal static class DebugTravel
{
    public static string Choice(string target)=>"debugwarp|"+target;
    public static bool Selected(string[] p,bool host,int sender,string area,Func<string,bool> known,out string target)
    {
        target="";
        if(host || sender!=1 || p.Length!=2 || p[0]!="debugwarp")return false;
        string name=p[1].Trim();
        if(string.IsNullOrEmpty(name) || name==area || !known(name))return false;
        target=name;
        return true;
    }
}
