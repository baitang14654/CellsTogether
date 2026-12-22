namespace DeadCellsMultiplayerMod;

internal static class TogetherRules
{
    internal static bool ReadLocation(string[] p,int self,int sender,bool host,out int id,out int branch,out int x,out int y)
    {
        id=branch=x=y=0;
        return p.Length is (7 or 8 or 9 or 10) &&
            p[0]=="loc" && int.TryParse(p[1],out id) && id is >=1 and <=4 && id!=self &&
            (p.Length is 7 or 8 || !host && id==1 && sender==1 &&
                int.TryParse(p[7],out _) && int.TryParse(p[8],out var run) && run>0) &&
            (p.Length is 7 or 9 || p[^1] is "0" or "1") &&
            (host ? id==sender && sender>=2 : sender==1) && p[2].Length is >=1 and <=80 &&
            p[2].All(c=>char.IsAsciiLetterOrDigit(c) || c=='_') &&
            int.TryParse(p[3],out branch) && branch>=0 && int.TryParse(p[4],out x) && int.TryParse(p[5],out y) &&
            x is >=0 and <=50000 && y is >=0 and <=50000 && p[6] is "0" or "1";
    }

    // Only retain a real win lost to an unmodified guest slot reload.
    internal static bool MayCarryGuestVictory(bool host, bool sameRoom, long now, long until, int earned, int loaded) =>
        !host && sameRoom && now<=until && earned>0 && loaded>=0 && earned>loaded;

    internal static bool MayRecoverPassage(string from,string peerMap,long started,long lastSeen,long now) =>
        from==peerMap && lastSeen>started && now-lastSeen is >=0 and <3000 && now-started is >=6000 and <=45000;

    internal static bool IsFreshHostHealthFrame(double current,double incoming) =>
        double.IsFinite(incoming) && (incoming>0 ? incoming>=current : current==0 && incoming==0);

    internal static (double X,double Y) ProjectileSamplePoint(int x,int y,double dx,double dy,long sampleAgeMs)
    {
        double elapsed=Math.Clamp(sampleAgeMs,0,38)*60.0/1000.0;
        return (x+dx*24.0*elapsed,y+dy*24.0*elapsed);
    }

    internal static bool ShouldApplyGuestHitReceipt(int current,int acknowledged,int serial,int previous) =>
        serial>previous && current>0 && acknowledged>0 && acknowledged<current;

    public static int ReviveHp(int max, int cells)
    {
        ReadOnlySpan<int> percent = [100, 80, 60, 40, 20, 10];
        return (int)Math.Max(1L, ((long)max * percent[Math.Clamp(cells,0,5)] + 99) / 100);
    }

    public static int PersonalSeed(int itemId,int player) =>
        unchecked((itemId * 1664525 + player * 1013904223) & int.MaxValue);

    public static bool Scroll(string kind) => kind is "AllUp" or "AnyUp" or "BTUp" or "BSUp" or "TSUp" or
        "TwitchAnyUp" or "TwitchBTUp" or "TwitchBSUp" or "TwitchTSUp";

    // First four bits match older room traversal cache files.
    internal static readonly string[] RoomRuneIds=["LadderKey","TeleportKey","WallJumpKey","BreakableGroundKey",
        "CustomKey","ExploKey","HomKey","ScoringKey","RichterUppercutKey","RichterDashKey"];
    internal const int RoomRuneMaskLimit=(1<<10)-1;
    internal static int RoomRuneBit(string? id)
    {
        int group=Array.IndexOf(RoomRuneIds,id);
        return group<0?0:1<<group;
    }
    public static bool SharedRune(string id) => RoomRuneBit(id)!=0;

    // Group 8 only. LadderKey, WallJumpKey etc. are permanent runes.
    public static readonly HashSet<string> Keys = new(
        "GenericKey,CellMapKey,CorruptedKey,CemeteryKey,CryptKey,CemSecretKey,VillageKey,TowerKey,TowerSecretKey,CourtyardKey,ChristmasKey,CastleKey,AstrolabKeyA,AstrolabKeyB,AstrolabKeyC,AstrolabKeyBoss,ConvertedKey,ChristmasSkinKey,PrisonDepthsKey1,PrisonDepthsKey2,SewerDepthsKey,CavernKey,GreenhouseKey,DistilleryKey,LighthouseKey,StiltStaphyKey,TridentKey,ShipwreckKey,PetrifiedKey,TridentMapQuarter,TridentMap,BankFloor1Keycard,BankFloor2Keycard,BankFloor3Keycard,STSMerchantKey,STSEliteKey,STSAltarKey,MariaCatKey".Split(','),
        StringComparer.Ordinal);

    public static string Clean(string value, int max = 80)
    {
        var s = new string(value.Where(c => !char.IsControl(c) && c is not ('|' or '<' or '>' or '\u2028' or '\u2029')).Take(max).ToArray());
        if (s.Length > 0 && char.IsHighSurrogate(s[^1])) s = s[..^1];
        return s.Trim();
    }

    /// <summary>
    /// Computes the HP sacrifice required to revive a downed teammate: costs 50% of the reviver's
    /// maximum HP (rounded up, minimum 1). Returns false if the reviver does not have strictly more
    /// current HP than the cost (so a player without half max HP available cannot revive and never
    /// self-kills by reviving).
    /// </summary>
    public static bool TryComputeBloodRevive(
        int reviverLife,
        int reviverMaxLife,
        out int hpCost,
        out int newReviverLife)
    {
        hpCost = 0;
        newReviverLife = reviverLife;
        if (reviverMaxLife < 2 || reviverLife <= 0)
            return false;

        hpCost = (reviverMaxLife + 1) / 2;
        if (hpCost <= 0 || reviverLife <= hpCost)
            return false;

        newReviverLife = reviverLife - hpCost;
        return newReviverLife >= 1;
    }

    /// <summary>
    /// Determines whether a client-side newly dropped item may have its ordinary misc affixes
    /// re-rolled with a personal seed. Never re-roll legendary items, items carrying special
    /// story/boss affixes such as IgnoreGlobalShield (Symmetrical Lance), or items in Throne /
    /// Observatory boss-ending arenas.
    /// </summary>
    public static bool ShouldRerollClientItemAffixes(
        bool isNew,
        int group,
        bool canBeForged,
        int miscAffixCount,
        int totalAffixCount,
        bool hasPairedOrAlt,
        bool isLegendary,
        bool hasIgnoreGlobalShield,
        string? area,
        string? itemId)
    {
        if (!isNew || group < 0 || group > 6 || !canBeForged)
            return false;
        if (miscAffixCount <= 0 || totalAffixCount != miscAffixCount || hasPairedOrAlt)
            return false;
        if (isLegendary || hasIgnoreGlobalShield)
            return false;
        if (string.Equals(area, "Throne", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(area, "Observatory", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IsKingsLance(itemId))
            return false;
        return true;
    }

    // v35 exposes the Symmetrical Lance drop as KingsSpear. Keep the old
    // descriptive ID for compatibility with pre-v35/custom item definitions.
    public static bool IsKingsLance(string? kind) =>
        string.Equals(kind, "KingsSpear", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(kind, "SymmetricalLance", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Computes the next client in-game timer value from the host's authoritative gameTimeS.
    /// Large drifts or boundary events (level load, continue, teleport) snap directly; small
    /// drifts converge smoothly without HUD jitter.
    /// </summary>
    public static bool ResolveSyncedGameTime(
        double localTimeS,
        double hostTimeS,
        bool forceSnap,
        out double nextTimeS,
        out double deltaS)
    {
        nextTimeS = localTimeS;
        deltaS = 0.0;
        if (!double.IsFinite(hostTimeS) || hostTimeS < 0.0)
            return false;
        if (!double.IsFinite(localTimeS) || localTimeS < 0.0)
        {
            nextTimeS = hostTimeS;
            deltaS = 0.0;
            return true;
        }

        var diff = hostTimeS - localTimeS;
        var absDiff = Math.Abs(diff);
        if (forceSnap || absDiff >= 0.75)
        {
            if (absDiff < 0.001)
                return false;
            nextTimeS = hostTimeS;
            deltaS = nextTimeS - localTimeS;
            return true;
        }

        if (absDiff >= 0.15)
        {
            nextTimeS = localTimeS + diff * 0.5;
            deltaS = nextTimeS - localTimeS;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Computes a deterministic, visit-order-independent branch token for a level/sublevel from
    /// its canonical map geometry and room signatures. Returns 0 for main levels and a stable
    /// positive 31-bit FNV-1a token for sublevels so host and guest always agree on which ZDoor
    /// interior they occupy even if they visited interiors in opposite order.
    /// </summary>
    public static int ComputeCanonicalSubLevelBranchToken(
        string? mapId,
        bool isSubLevel,
        int wid,
        int hei,
        IReadOnlyList<string>? roomSignatures)
    {
        if (!isSubLevel)
            return 0;

        unchecked
        {
            uint hash = 2166136261u;
            static void MixStr(ref uint h, string? s)
            {
                if (string.IsNullOrEmpty(s)) return;
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= 16777619u;
                }
                h ^= '|';
                h *= 16777619u;
            }
            static void MixInt(ref uint h, int v)
            {
                h ^= (uint)v;
                h *= 16777619u;
            }

            MixStr(ref hash, "SUB");
            MixStr(ref hash, mapId);
            MixInt(ref hash, wid);
            MixInt(ref hash, hei);

            if (roomSignatures != null && roomSignatures.Count > 0)
            {
                var sorted = new string[roomSignatures.Count];
                for (int i = 0; i < roomSignatures.Count; i++)
                    sorted[i] = roomSignatures[i] ?? string.Empty;
                Array.Sort(sorted, StringComparer.Ordinal);
                MixInt(ref hash, sorted.Length);
                for (int i = 0; i < sorted.Length; i++)
                    MixStr(ref hash, sorted[i]);
            }

            var token = (int)(hash & 0x7FFFFFFF);
            return token == 0 ? 1 : token;
        }
    }

    // Never bypass a host's interactive title menu or a local solo launch.
    public static bool DirectClientLaunch(bool client, bool custom, bool hasHostExecute) =>
        client && (custom || hasHostExecute);

    // Wire Y is the hero's feet (cy + yr) * 24. On the ground yr == 1;
    // setPosPixel would interpret that seam as the solid row below the hero.
    // The native collision recovery then sends them back to the map entrance.
    public static double BossLandingY(double feetY) =>
        feetY >= 24 && Math.Abs(feetY - Math.Round(feetY / 24.0) * 24.0) < 0.051
            ? feetY - 6.0 : feetY;

    /// <summary>
    /// Decides whether a guest on a boss level should be pulled into the host's active boss arena.
    /// </summary>
    public static bool ShouldPullGuestIntoBossArena(
        string? hostBossLevelId,
        string? guestLevelId,
        bool isBossLevel,
        bool guestAlreadyEnteredArena,
        double guestX,
        double guestY,
        double entryX,
        double entryY)
    {
        if (!isBossLevel || guestAlreadyEnteredArena)
            return false;
        if (string.IsNullOrWhiteSpace(hostBossLevelId) || string.IsNullOrWhiteSpace(guestLevelId))
            return false;
        if (!string.Equals(hostBossLevelId.Trim(), guestLevelId.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        if (!double.IsFinite(entryX) || !double.IsFinite(entryY) || entryX <= 0 || entryY <= 0)
            return false;
        if (!double.IsFinite(guestX) || !double.IsFinite(guestY))
            return true;

        var dx = guestX - entryX;
        var dy = guestY - entryY;
        return dx * dx + dy * dy > 110.0 * 110.0;
    }

    /// <summary>
    /// Decides whether client-side Mob.tryToPreventDeath should bypass vanilla's anonymous death
    /// GameCinematic. On clients, most bosses spawn an anonymous GameCinematic whose animation
    /// wait never finishes under paused client AI and causes permanent control lock (and a null
    /// spr.get_anim() crash after authoritative MOBDIE). Phase-1 Dracula (Dooku) and Collector
    /// keep their mid-fight phase/panacea hooks until authoritative death.
    /// </summary>
    public static bool ShouldSuppressClientBossTryToPreventDeath(
        string? bossTypeName,
        bool isAuthoritativeHostDeath,
        out bool returnPrevented)
    {
        returnPrevented = false;
        if (isAuthoritativeHostDeath)
        {
            // Host confirmed death: return false from tryToPreventDeath so vanilla onDie executes
            // directly without creating an orphaned anonymous GameCinematic.
            returnPrevented = false;
            return true;
        }

        // Before host confirms death, let Dracula Phase 1 (Dooku, not DookuBeast) and Collector
        // handle their phase-change / panacea transitions natively.
        if (string.Equals(bossTypeName, "Dooku", StringComparison.Ordinal) ||
            string.Equals(bossTypeName, "Collector", StringComparison.Ordinal))
        {
            return false;
        }

        // For all other bosses on client, prevent local premature death without creating an
        // anonymous GameCinematic; hold boss at life>=1 until host's authoritative MOBDIE arrives.
        returnPrevented = true;
        return true;
    }
}

internal sealed class ChoiceRound(int number, IEnumerable<int> participants)
{
    public readonly int Number = number;
    private readonly HashSet<int> expected = new(participants);
    private readonly HashSet<int> done = [];
    public int Total => expected.Count;
    public int Selected => done.Count;
    public bool Complete => Total > 0 && Selected == Total;
    public bool Vote(int player, int number) =>
        Number == number && expected.Contains(player) && done.Add(player);
    public void Prune(IEnumerable<int> online)
    {
        expected.IntersectWith(online);
        done.IntersectWith(expected);
    }
}

internal static class DynamicDrop
{
    internal static bool WithinReach(int px,int py,int x,int y)=>Math.Abs((long)px-x)<=5 && Math.Abs((long)py-y)<=4;
    internal static bool InRange(int x,int y,int otherX,int otherY)=>
        Math.Abs((long)x-otherX)<=24 && Math.Abs((long)y-otherY)<=12;
}
