using System.Globalization;

namespace DeadCellsMultiplayerMod;

// The wire carries five signed integers, optionally prefixed by a seat. Normalize once so
// a live update, a relay and the next initial-state replay all publish exactly the same HP.
internal readonly record struct PlayerHealthFrame(int Life, int MaxLife, int Lif, int BonusLife, int Recover)
{
    internal static bool TrySample(double life, double maxLife, double lif, double bonus, double recover,
        out PlayerHealthFrame frame)
    {
        static bool Round(double value, out int result)
        {
            var rounded = Math.Round(value, MidpointRounding.AwayFromZero);
            result = 0;
            if (!(rounded >= int.MinValue && rounded <= int.MaxValue)) return false;
            result = (int)rounded;
            return true;
        }

        frame = default;
        if (!Round(life, out var hp) || !Round(maxLife, out var max) || !Round(lif, out var current) ||
            !Round(bonus, out var additional) || !Round(recover, out var recovery)) return false;
        frame = new(hp, max, current, additional, recovery);
        return true;
    }

    internal string Encode(int seat) => seat > 0
        ? string.Create(CultureInfo.InvariantCulture, $"HP|{seat}|{Life}|{MaxLife}|{Lif}|{BonusLife}|{Recover}\n")
        : string.Create(CultureInfo.InvariantCulture, $"HP|{Life}|{MaxLife}|{Lif}|{BonusLife}|{Recover}\n");

    internal static bool TryParse(ReadOnlySpan<char> payload, out int? seat, out PlayerHealthFrame frame)
    {
        seat = null;
        frame = default;
        // One spare slot detects extra fields without allocating for a long malformed message.
        Span<Range> fields = stackalloc Range[7];
        var count = payload.Split(fields, '|');
        if (count is not (5 or 6)) return false;
        Span<int> values = stackalloc int[6];
        for (int i = 0; i < count; i++)
            if (!int.TryParse(payload[fields[i]], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                return false;
        if (count == 6)
        {
            if (values[0] is < 1 or > PartyLimits.MaxPlayers) return false;
            seat = values[0];
            values = values[1..];
        }
        frame = new(values[0], values[1], values[2], values[3], values[4]);
        return true;
    }
}
