namespace DeadCellsMultiplayerMod;

// TCP never loses a written frame. Congestion may skip a replaceable
// update *before* writing it. Steam reliability is a separate decision.
internal static class DeliveryPolicy
{
    internal static bool IsRealtimeSteamLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (trimmed.StartsWith("CT1|sfx|",StringComparison.Ordinal) || CombatWire.Replaceable(trimmed) || IsPositionLine(trimmed))
            return true;

        return trimmed.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("HP|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDroppableTcpRealtimeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
            return false;

        if (trimmed.StartsWith("CT1|sfx|",StringComparison.Ordinal) || CombatWire.Replaceable(trimmed) || IsPositionLine(trimmed))
            return true;

        // A keep-alive whose predecessor is still in flight carries no information: the write that
        // is already queued proves the same thing. Queuing another behind a wedged socket would
        // just accumulate tasks on the send semaphore.
        if (trimmed.AsSpan().TrimEnd("\r\n").Equals("PING",StringComparison.OrdinalIgnoreCase))
            return true;

        // Only packets that are superseded by a newer frame may be dropped when TCP is
        // congested. Full MOBSTATE bootstrap/resync chunks, HP, hits, deaths and control
        // messages must remain reliable and ordered.
        return trimmed.StartsWith("ANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("HEADANIM|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBMOVE|", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("MOBDRAW|", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsPositionLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var separatorIndex = line.IndexOf('|');
        if (separatorIndex <= 0)
            return false;

        for (var i = 0; i < separatorIndex; i++)
        {
            if (!char.IsDigit(line[i]))
                return false;
        }

        return true;
    }

    internal static bool SteamUnreliable(string line)
    {
        // Full mob tables are split into multiple chunks and form the authoritative bootstrap for
        // a level. Sending those chunks unreliably can leave the client permanently missing a
        // subset of enemies even though ordinary movement packets continue to arrive.
        if (line.StartsWith("MOBEVENT|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBSTATE|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBSTATE2|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBREG|", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("MOBDIE|", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // The realtime budget includes the forwarding header, any UTF-8
        // arguments and the final newline, on both direct and relayed routes.
        const int realtimeBytes = CombatWire.RealtimeBytes;
        if (!IsRealtimeSteamLine(line) || line.Length > realtimeBytes ||
            line.Length > realtimeBytes / 3 && System.Text.Encoding.UTF8.GetByteCount(line) > realtimeBytes)
            return false;
        return true;
    }
}
