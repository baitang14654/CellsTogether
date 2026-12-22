using System;
using System.Collections.Generic;

namespace DeadCellsMultiplayerMod;

internal readonly record struct ExitCandidateInfo(
    int Index,
    string DestinationLevelId,
    bool IsAvailable,
    bool IsInteractive,
    bool IsPortal,
    int? PortalSeed,
    ulong PortalLayout);

internal static class ExitCandidateSelection
{
    internal static int SelectIndex(
        IReadOnlyList<ExitCandidateInfo> candidates,
        string? requiredDestination = null,
        int? expectedPortalSeed = null,
        ulong expectedPortalLayout = 0)
    {
        if (candidates == null || candidates.Count == 0)
            return -1;

        var hasDest = !string.IsNullOrEmpty(requiredDestination);
        int bestIndex = -1;
        int bestScore = -1;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (hasDest && !string.Equals(c.DestinationLevelId, requiredDestination, StringComparison.Ordinal))
                continue;
            if (expectedPortalSeed is int seed && (!c.IsPortal || c.PortalSeed != seed || c.PortalLayout != expectedPortalLayout))
                continue;

            int score = 0;
            if (c.IsAvailable) score += 4;
            if (c.IsInteractive) score += 2;
            if (!string.IsNullOrEmpty(c.DestinationLevelId)) score += 1;
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = c.Index;
            }
        }

        return bestIndex;
    }
}
