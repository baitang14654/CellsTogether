using System.Globalization;
using System.Numerics;

namespace DeadCellsMultiplayerMod;

// Optional presentation only. An award cannot cause damage, move a player,
// change inventory or revive a body. The active simulator alone measures hits.
internal readonly record struct TeamStrike(long Run, long Seat, long Serial, int Members, int Focus, int Finisher)
{
    internal bool Includes(int id) => id is >=1 and <=PartyLimits.MaxPlayers && (Members & (1 << id)) != 0;
    internal bool FirstFocus(int id) => Includes(id) && (Focus & (1 << id)) != 0;
    internal string Encode() => FormattableString.Invariant(
        $"teamStrike|{Run}|{Seat}|{Serial}|{Members}|{Focus}|{Finisher}");

    internal static TeamStrike? Read(string[] p, long run, CombatSeat group, int local, int sender, bool drives)
    {
        // On a delegated link the CT1 envelope is authenticated and mapped to 1
        // by NetNode, exactly like a mob hit receipt.
        if (drives || sender != 1 || local == group.Owner || !group.Contains(local) || run <= 0 ||
            p.Length != 7 || p[0] != "teamStrike" || !Number(p[1], out long actor) || actor != run ||
            !Number(p[2], out long seat) || seat != group.Epoch || !Number(p[3], out long seq) ||
            !int.TryParse(p[4], out int fighters) || (fighters & ~group.Mask) != 0 ||
            BitOperations.PopCount((uint)fighters) < 2 || (fighters & (1 << local)) == 0 ||
            !int.TryParse(p[5], out int focus) || (focus & ~fighters) != 0 ||
            !int.TryParse(p[6], out int finisher) || finisher is <0 or >PartyLimits.MaxPlayers ||
            (finisher == 0 ? (focus & (1 << local)) == 0 : (fighters & (1 << finisher)) == 0)) return null;
        return new(actor, seat, seq, fighters, focus, finisher);
    }

    private static bool Number(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
}

// A small sliding bitmap accepts out-of-order delivery without accepting the same
// confirmation twice. Every legitimate strike in a combo gets a separate serial.
internal struct StrikeSerials
{
    private long top;
    private ulong seen;

    internal bool Accept(long serial)
    {
        if (serial <= 0) return false;
        if (serial > top)
        {
            long step = serial - top;
            seen = step >= 64 ? 1 : (seen << (int)step) | 1;
            top = serial;
            return true;
        }
        long offset = top - serial;
        if (offset >= 64) return false;
        ulong bit = 1UL << (int)offset;
        if ((seen & bit) != 0) return false;
        seen |= bit;
        return true;
    }
}

internal sealed class TeamStrikeLedger
{
    internal const int AssistMs = 4000;
    private sealed class Target(int uid)
    {
        internal readonly int NativeId = uid;
        internal readonly long[] Until = new long[PartyLimits.Slots];
        internal int Announced;
        internal bool Ended;
        internal long Expires;
    }

    private readonly Dictionary<int, Target> targets = new();
    private readonly StrikeSerials[] hits = new StrikeSerials[PartyLimits.Slots];
    private CombatSeat? seat;
    private long run, serial;

    internal void Reset()
    {
        targets.Clear();
        Array.Clear(hits);
        seat = null;
        run = serial = 0;
    }

    // Read the *actual* health before and after each applied hit. Proposals,
    // shields with no loss, healing, synchronization and stale corpses give no credit.
    internal TeamStrike? Observe(CombatSeat group, long actor, int simulator, int source, int mob,
        int uid, int before, int after, int inputSerial, long now)
    {
        if (actor <= 0 || group.Epoch <= 0 || group.Count < 2 || simulator != group.Owner ||
            !group.Contains(simulator) || !group.Contains(source) || mob <= 0 || uid < 0 ||
            before <= 0 || after >= before || now < 0) return null;
        if (run != actor || seat != group)
        {
            if (run == actor && seat != null && group.Epoch <= seat.Epoch) return null;
            Reset();
            run = actor;
            seat = group;
        }
        if (source != simulator && !hits[source].Accept(inputSerial)) return null;
        if (!targets.TryGetValue(mob, out var target) || target.NativeId != uid)
        {
            if (targets.Count >= 512)
            {
                foreach (var row in targets)
                    if (row.Value.Expires < now) targets.Remove(row.Key);
                if (targets.Count >= 512) return null;
            }
            targets[mob] = target = new(uid);
        }
        if (target.Ended) return null;
        target.Ended = after <= 0;
        target.Until[source] = target.Expires = now + AssistMs;
        int mask = 0;
        for (int i = 1; i <= PartyLimits.MaxPlayers; i++)
            if (target.Until[i] > now) mask |= 1 << i;
        if (BitOperations.PopCount((uint)mask) < 2) return null;
        int first = mask & ~target.Announced;
        if (first == 0 && !target.Ended) return null;
        target.Announced |= first;
        return new(run, group.Epoch, ++serial, mask, first, target.Ended ? source : 0);
    }
}
