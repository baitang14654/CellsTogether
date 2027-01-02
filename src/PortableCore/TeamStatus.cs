using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Team indicators. A teammate cannot use a status packet to affect another
// player's health or change combat ownership. The down stamp belongs to one
// specific fall, including consecutive falls within the same room.
internal readonly record struct TeamStatus(int Player, int Run, PlayerActivity Activity,
    long Down, int Curse, int Flasks, int Rescues, long Damage, int Gifts = 0)
{
    internal string Encode() => FormattableString.Invariant(
        $"team|{Player}|{Run}|{(int)Activity}|{Down}|{Curse}|{Flasks}|{Rescues}|{Damage}|{Gifts}");

    internal static TeamStatus? Parse(string[] p, bool host, int sender, int run)
    {
        if (p.Length != 10 || p[0] != "team" || !int.TryParse(p[1], out int peer) || peer is <1 or >PartyLimits.MaxPlayers ||
            (host ? sender != peer || peer == 1 : sender != 1) ||
            !int.TryParse(p[2], out int seed) || seed <= 0 || seed != run ||
            !PartyRules.TryActivity(p[3], peer, out var flags) ||
            !long.TryParse(p[4], NumberStyles.None, CultureInfo.InvariantCulture, out long down) ||
            flags.HasFlag(PlayerActivity.Downed) != (down > 0) ||
            !int.TryParse(p[5], out int curse) || curse is <0 or >9999 ||
            !int.TryParse(p[6], out int flasks) || flasks is <-1 or >99 ||
            !int.TryParse(p[7], out int rescues) || rescues is <0 or >9999 ||
            !long.TryParse(p[8], NumberStyles.None, CultureInfo.InvariantCulture, out long damage) ||
            damage > MaxDamage || !int.TryParse(p[9], out int gifts) || gifts is <0 or >9999) return null;
        return new(peer, run, flags, down, curse, flasks, rescues, damage, gifts);
    }

    internal const long MaxDamage = 999_999_999_999;
    internal static long AddDamage(long current, int before, int after)
        => Math.Min(MaxDamage, current + Math.Max(0L, (long)before - Math.Max(0, after)));
}

internal enum RescueStep { Ask, Up, Cancel }

internal readonly record struct RescueTicket(int Helper, int Target, int Run, long Epoch,
    long Down, long Request)
{
    internal string Encode(RescueStep step) => FormattableString.Invariant(
        $"aid|{(int)step}|{Helper}|{Target}|{Run}|{Epoch}|{Down}|{Request}");

    internal bool InGroup(CombatSeat? group) => group != null && group.Epoch == Epoch &&
        group.World.Run == Run && group.Contains(Helper) && group.Contains(Target);

    internal static bool TryRead(string[] p, bool host, int sender, int local,
        out RescueStep step, out RescueTicket ticket)
    {
        ticket = default;
        step = default;
        if (p.Length != 8 || p[0] != "aid" || p[1] is not ("0" or "1" or "2") ||
            !int.TryParse(p[2], out int helper) || !int.TryParse(p[3], out int target) ||
            target is <1 or >PartyLimits.MaxPlayers || helper is <1 or >PartyLimits.MaxPlayers || helper == target ||
            !int.TryParse(p[4], out int run) || run < 1 ||
            !long.TryParse(p[5], out long epoch) || epoch < 1 ||
            !long.TryParse(p[6], out long down) || down < 1 ||
            !long.TryParse(p[7], out long serial) || serial < 1) return false;
        step = (RescueStep)(p[1][0] - '0');
        int source = step == RescueStep.Ask ? helper : target;
        int recipient = step == RescueStep.Ask ? target : helper;
        if (host ? sender < 2 || sender != source : sender != 1 || local != recipient) return false;
        ticket = new(helper, target, run, epoch, down, serial);
        return true;
    }
}

// One live helper ticket, published before Ask. The transport only observes
// the original decoded line. It cannot approve, charge or retain native objects.
internal sealed class RescueReceipt(object session, RescueTicket ticket, long started, long lease,
    long actor, CombatSeat seat, nint hero, nint level)
{
    private sealed record Arrival(string Line, long At);
    private readonly string expected = "CT1|" + ticket.Encode(RescueStep.Up);
    private Arrival? first;
    private string? admitted;
    private bool helperFell;
    internal RescueTicket Ticket { get; } = ticket;
    internal int Source => Ticket.Helper == 1 ? Ticket.Target : 1;
    internal bool Confirmed { get; private set; }
    internal long At { get; private set; }

    // Only allow time for one existing seat-freshness window after the
    // network deadline. This does not extend the deadline for a new Up.
    internal bool Active(long now) => now >= started && now - started < RescuePayment.WindowMs + 3200;

    // Socket thread, before the TCP ordered channel / Steam callback.
    internal void Observe(int sender, string line, long now)
    {
        if (sender != Source || now < started || now - started >= RescuePayment.WindowMs ||
            line != expected || System.Threading.Volatile.Read(ref first) != null) return;
        System.Threading.Interlocked.CompareExchange(ref first, new Arrival(line, now), null);
    }

    // Only the original callback can bind its timestamp to a queue entry.
    // Equal text from a retry must never inherit the discarded line's time.
    internal void Admit(string line, string body)
    {
        if (ReferenceEquals(System.Threading.Volatile.Read(ref first)?.Line, line)) admitted = body;
    }

    // Game thread, only after ReadTogether and RescueTicket.TryRead. A normal
    // on-time reply does not need any extra transport evidence.
    internal bool Confirm(RescueTicket reply, int sender, string body, long now)
    {
        if (Confirmed || Ticket != reply || sender != Source || !Active(now) ||
            !expected.AsSpan(4).SequenceEqual(body)) return false;
        long at = now;
        bool original=ReferenceEquals(admitted, body);
        // After a roster change an equal retransmission must not inherit
        // either the first arrival or the right to settle that receipt.
        if (replacement!=null && !original) return false;
        if (original && System.Threading.Volatile.Read(ref first) is {} frame)
            at = frame.At;
        if (at > now || at < started || at - started >= RescuePayment.WindowMs) return false;
        At = at;
        confirmedOriginal=original;
        Confirmed = true;
        return true;
    }

    // This is only a reason to run the existing settlement early. The
    // receipt still needs its original seat by reference, lease, actor,
    // native hero, level, arrival deadline and an active rescue group.
    internal bool BeforeRosterChange(CombatSeat? current,CombatSeat next) =>
        Confirmed && ReferenceEquals(current,seat) && Ticket.InGroup(seat) &&
        next.Epoch>seat.Epoch && next.Mask!=seat.Mask && next.World.SameGrid(seat.World) &&
        next.Contains(Ticket.Helper) && next.Contains(Ticket.Target);

    // A per-drain snapshot. Taking it before RefreshTravelLeases rejects
    // an Up first observed after the change, even in the same clock tick.
    internal readonly record struct HostSnapshot(RescueReceipt? Receipt, CombatSeat? Group);
    private CombatSeat? replacement;
    private bool confirmedOriginal;

    internal HostSnapshot BeforeHostRefresh(CombatSeat? group) =>
        Ticket.Helper==1 && System.Threading.Volatile.Read(ref first)!=null ? new(this,group) : default;

    internal CombatSeat? HostReceiptSeat(HostSnapshot before,CombatSeat? current,long now)
    {
        if(Ticket.Helper!=1 || current==null || !Active(now))return null;
        if(replacement==null && ReferenceEquals(current,seat))return seat;
        if(!ReferenceEquals(before.Receipt,this) || Confirmed && !confirmedOriginal)return null;
        if(replacement!=null)
            return ReferenceEquals(before.Group,replacement) && ReferenceEquals(current,replacement) ? seat : null;
        if(!ReferenceEquals(before.Group,seat) || !Ticket.InGroup(seat) ||
           seat is not {Owner:1,MotionOwner:0} || current is not {Owner:1,MotionOwner:0} ||
           current.Epoch<=seat.Epoch || current.Mask==seat.Mask || !current.World.SameGrid(seat.World) ||
           !current.Contains(Ticket.Helper) || !current.Contains(Ticket.Target) ||
           System.Threading.Volatile.Read(ref first) is not {} frame || frame.At>now)return null;
        replacement=current;
        return seat;
    }

    internal bool SameWorld(NativeWorldWitness world) => seat.World.SameGrid(world);
    internal void HelperFell() => helperFell = true;

    internal bool SameScope(object link, int helper, long connection, long attempt, CombatSeat? group,
        nint currentHero, nint currentLevel, bool down) =>
        ReferenceEquals(session, link) && helper == Ticket.Helper &&
        lease > 0 && lease == connection && actor > 0 && actor == attempt &&
        ReferenceEquals(seat, group) && Ticket.InGroup(group) &&
        hero != 0 && hero == currentHero && level != 0 && level == currentLevel && (!helperFell || down);
}

internal sealed class RescuePayment
{
    internal const int WindowMs = 6000;
    private RescueTicket? pending;
    private long until;
    private int cost;
    internal bool Busy(long now) => pending != null && now < until;
    internal void Reset() => pending = null;

    internal bool Begin(RescueTicket ticket, int amount, long now)
    {
        if (Busy(now) || amount <= 0) return false;
        pending = ticket;
        until = now + WindowMs;
        cost = amount;
        return true;
    }

    // The responder may have sent the same reliable acknowledgement twice.
    // Consume the matching ticket before touching the hero or calling game code.
    internal bool Complete(RescueTicket ticket, RescueStep step, long now, out int due)
    {
        due = 0;
        if (step == RescueStep.Ask || !Busy(now) || pending != ticket) return false;
        Reset();
        if (step == RescueStep.Up) due = cost;
        return true;
    }
}
