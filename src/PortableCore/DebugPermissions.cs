using System.Globalization;

namespace DeadCellsMultiplayerMod;

// DEBUG capability is attached to a live room connection and the current run.
// The guest UI only caches a short lease. The host approves each command again.
internal sealed class DebugPermissions
{
    internal const int Pulse=1500, Expiry=5200;
    private sealed record Grant(long Run,long Connection,long Revision,bool Enabled,long Issued,long Seen,long LastAction=0,long LastAt=0);
    private readonly Grant?[] grants=new Grant?[PartyLimits.Slots];
    private long sequence,worldOrder;
    internal long NextWorldOrder()=>++worldOrder;
    internal bool AcceptWorldOrder(long value)
    {
        if(value<=worldOrder)return false;
        worldOrder=value;
        return true;
    }

    internal bool Allowed(bool host,int peer,long run,long connection,long now) =>
        peer is >=2 and <=PartyLimits.MaxPlayers && run>0 && connection>0 && grants[peer] is {Enabled:true} grant &&
        grant.Run==run && grant.Connection==connection && (host || now-grant.Seen is >=0 and <Expiry);

    internal string? Change(bool host,int peer,long run,long connection,long current,bool enabled,long now)
    {
        if(!host || peer is <2 or >PartyLimits.MaxPlayers || run<=0 || connection<=0 || connection!=current || now<=0)return null;
        var grant=new Grant(run,connection,++sequence,enabled,now,now);
        grants[peer]=grant;
        return Encode(peer,grant);
    }

    private static string Encode(int peer,Grant grant)=>FormattableString.Invariant(
        $"debuggrant|{grant.Run}|{peer}|{grant.Revision}|{(grant.Enabled?1:0)}|{grant.Issued}");

    internal string? Refresh(int peer,long run,long connection,long now)
    {
        if(peer is <2 or >PartyLimits.MaxPlayers || grants[peer] is not {} grant)return null;
        if(grant.Connection!=connection || grant.Run!=run){grants[peer]=null;return null;}
        if(now-grant.Issued<Pulse || !grant.Enabled && now-grant.Seen>Expiry)return null;
        grants[peer]=grant=grant with {Issued=now};
        return Encode(peer,grant);
    }

    internal bool Receive(string[] p,bool host,int sender,int local,long run,long connection,long now)
    {
        if(host || sender!=1 || connection<=0 || local is <2 or >PartyLimits.MaxPlayers || run<=0 ||
           p.Length!=6 || p[0]!="debuggrant" || !Number(p[1],out long epoch) || epoch!=run ||
           !Number(p[2],out long target) || target!=local || !Number(p[3],out long revision) ||
           p[4] is not ("0" or "1") || !Number(p[5],out long stamp))return false;
        bool enabled=p[4]=="1";
        if(grants[local] is {} prior && prior.Run==run && prior.Connection==connection &&
           (revision<prior.Revision || revision==prior.Revision &&
            (prior.Enabled!=enabled || stamp<=prior.Issued)))return false;
        grants[local]=new(run,connection,revision,enabled,stamp,now);
        return true;
    }

    internal long Revision(int peer)=>peer is >=2 and <=PartyLimits.MaxPlayers?grants[peer]?.Revision??0:0;

    internal bool Approve(int peer,long run,long connection,long revision,long serial,long now)
    {
        if(!Allowed(true,peer,run,connection,now) || grants[peer] is not {} grant ||
           grant.Revision!=revision || serial<=grant.LastAction || grant.LastAt>0 && now-grant.LastAt<340)return false;
        grants[peer]=grant with {LastAction=serial,LastAt=now};
        return true;
    }

    internal static bool Number(string text,out long n)=>
        long.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out n) && n>0;
}
