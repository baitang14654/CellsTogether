using System.Globalization;

namespace DeadCellsMultiplayerMod;

// The transport can still parse old formats for identification. Only
// complete, finite, ordered samples are allowed to update a remote shell.
internal static class PositionWire
{
    internal static bool Valid(double x,double y,string? map,long sequence) =>
        double.IsFinite(x) && double.IsFinite(y) && !string.IsNullOrWhiteSpace(map) && sequence>0;

    internal static bool Newer(long sequence,long previous) => sequence>0 && sequence>previous;

    internal static string Encode(int id, double cx, double cy, int dir, string? levelId = null, long positionSequence = 0)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{id}|{cx}|{cy}|{dir}|{SanitizeWireToken(levelId)}|{positionSequence}\n");
    }

    /// <summary>
    /// Level ids never contain | \r \n in practice, but the protocol needs the guarantee. Checking
    /// for the characters first keeps the position path (frequent updates for each hero) allocation
    /// free for the normal case instead of paying three Replace scans per packet.
    /// </summary>
    private static string SanitizeWireToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        if (value.IndexOf('|') < 0 && value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0)
            return value;

        return value
            .Replace("|", "/", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
    }

    internal static bool Parse(
        string line,
        int? senderId,
        out int remoteId,
        out double rx,
        out double ry,
        out int dir,
        out bool hasDir,
        out string? levelId,
        out long positionSequence)
    {
        remoteId = 0;
        rx = 0;
        ry = 0;
        dir = 0;
        hasDir = false;
        levelId = null;
        positionSequence = 0;

        var parts = line.Split('|');
        if (parts.Length >= 4 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRemoteIdWithDir) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cxWithDir) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var cyWithDir) &&
            int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDir))
        {
            remoteId = parsedRemoteIdWithDir;
            rx = cxWithDir;
            ry = cyWithDir;
            dir = parsedDir < 0 ? -1 : parsedDir > 0 ? 1 : 0;
            hasDir = true;
            if (parts.Length >= 5 && !string.IsNullOrWhiteSpace(parts[4]))
                levelId = parts[4].Trim();
            if (parts.Length >= 6)
                long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out positionSequence);
            return true;
        }

        if (parts.Length >= 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRemoteId) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cx) &&
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var cy))
        {
            remoteId = parsedRemoteId;
            rx = cx;
            ry = cy;
            return true;
        }

        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var cxFallback) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cyFallback) &&
            senderId.HasValue)
        {
            remoteId = senderId.Value;
            rx = cxFallback;
            ry = cyFallback;
            return true;
        }

        return false;
    }
}
