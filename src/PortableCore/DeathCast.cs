using System.Globalization;

namespace DeadCellsMultiplayerMod;

// In v35 the Death ultimate has three distinct moments: catch, skill
// execution, and cleanup without execution (e.g. a cancelled attack).
internal enum DeathSignal { Catch=1, Execute=2, Release=3 }
internal readonly record struct DeathCast(long Run,long Seat,long Turn,int Boss,int Target)
{
    internal string Encode(DeathSignal signal) =>
        FormattableString.Invariant($"choke|{Run}|{Seat}|{Turn}|{Boss}|{Target}|{(int)signal}");

    // NetNode authenticates FM and maps the elected simulator to sender 1.
    // Never take an identity from the payload or act across a seat change.
    internal static bool Read(string[] p, long run, CombatSeat seat, int local, int sender, bool drives,
        out DeathCast cast, out DeathSignal signal)
    {
        cast=default;
        signal=default;
        if(drives || sender!=1 || local==seat.Owner || !seat.Contains(local) || !seat.Contains(seat.Owner) ||
           !seat.World.IsValid || seat.World.Map!="DeathArena" || run<=0 || seat.Epoch<=0 ||
           p.Length!=7 || p[0]!="choke" || !Number(p[1],out long actor) || actor!=run ||
           !Number(p[2],out long epoch) || epoch!=seat.Epoch || !Number(p[3],out long turn) ||
           !Number(p[4],out long mob) || mob>int.MaxValue || !Number(p[5],out long target) ||
           target>PartyLimits.MaxPlayers || !seat.Contains((int)target) || !Number(p[6],out long step) || step>3)return false;
        cast=new(actor,epoch,turn,(int)mob,(int)target);
        signal=(DeathSignal)step;
        return true;
    }
    private static bool Number(string s,out long n) =>
        long.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out n) && n>0 && s[0]!='0';
}

internal enum DeathEffect { Ignore, Hold, Finish, Free }

// One native Death per arena. Duplicate catches refresh the lease, not
// the control lock. A missing catch must never turn into a delayed hit.
internal sealed class DeathReceipt
{
    internal const int HeartbeatMs=450;
    internal const int TimeoutMs=3200;
    internal DeathCast Last {get;private set;}
    internal bool Holding {get;private set;}
    private long seen,started;

    internal bool Stale(long now)=>Holding && (now-seen is <0 or >TimeoutMs || now-started>32000);
    internal void Close()=>Holding=false;

    internal DeathEffect Accept(DeathCast cast,DeathSignal signal,long now)
    {
        if(cast.Turn<=0 || signal is <DeathSignal.Catch or >DeathSignal.Release)return DeathEffect.Ignore;
        if(Last.Run==cast.Run && Last.Seat==cast.Seat)
        {
            if(cast.Turn<Last.Turn)return DeathEffect.Ignore;
            if(cast.Turn==Last.Turn)
            {
                if(cast!=Last || !Holding)return DeathEffect.Ignore;
                if(Stale(now)){Close();return DeathEffect.Free;}
                if(signal==DeathSignal.Catch){seen=now;return DeathEffect.Ignore;}
                Close();
                return signal==DeathSignal.Execute ? DeathEffect.Finish : DeathEffect.Free;
            }
        }
        bool old=Holding;
        Last=cast;
        seen=started=now;
        Holding=signal==DeathSignal.Catch;
        return Holding ? DeathEffect.Hold : old?DeathEffect.Free:DeathEffect.Ignore;
    }
}
