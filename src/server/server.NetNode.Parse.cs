using System.Globalization;
using System.Text;
using DeadCellsMultiplayerMod;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public sealed partial class NetNode
{
    private static void ParseAnimPayload(string payload, out int? parsedId, out string animName, out int? queue, out bool? gFlag)
    {
        parsedId = null;
        animName = string.Empty;
        queue = null;
        gFlag = null;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            animName = parts[startIndex];

        if (parts.Length > startIndex + 1 &&
            int.TryParse(parts[startIndex + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedQ))
            queue = parsedQ;

        if (parts.Length > startIndex + 2 && TryParseBool(parts[startIndex + 2], out var parsedBool))
            gFlag = parsedBool;
    }

    private static bool TryParseRoomPayload(string payload, out int? parsedId, out string levelId, out int roomId)
    {
        parsedId = null;
        levelId = string.Empty;
        roomId = -1;
        var parts = payload.Split('|', 4);
        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seat) ||
                seat is < 1 or > PartyLimits.MaxPlayers) return false;
            parsedId = seat;
        }
        else if (parts.Length != 2) return false;

        levelId = parts[^2];
        return !string.IsNullOrWhiteSpace(levelId) && levelId.Length <= MaxIdentityFieldChars &&
               int.TryParse(parts[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out roomId) && roomId >= 0;
    }

    private static void ParseHeadAnimPayload(string payload, out int? parsedId, out string animName)
    {
        parsedId = null;
        animName = string.Empty;

        var parts = payload.Split('|');
        var startIndex = 0;
        if (parts.Length >= 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idValue))
        {
            parsedId = idValue;
            startIndex = 1;
        }

        if (parts.Length > startIndex)
            animName = parts[startIndex];
    }

    // INV and ATK share the same item prefix. An untagged item is still supported, as
    // are actions without ammunition and older attacks without an explicit action.
    private static bool TryParseWeaponPayload(string payload, bool attack, out int? parsedId, out string kind,
        out int slot, out int permanentId, out int? ammo, out RemoteAttackAction action)
    {
        parsedId = null;
        kind = string.Empty;
        slot = permanentId = 0;
        ammo = null;
        action = RemoteAttackAction.Attack;
        var parts = payload.Split('|', 7);
        int i = 0;
        if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            if (id is < 1 or > PartyLimits.MaxPlayers) return false;
            parsedId = id;
            i++;
        }

        if (parts.Length - i < 3 || string.IsNullOrWhiteSpace(parts[i])) return false;
        kind = parts[i++];
        if (!int.TryParse(parts[i++], NumberStyles.Integer, CultureInfo.InvariantCulture, out slot) ||
            !int.TryParse(parts[i++], NumberStyles.Integer, CultureInfo.InvariantCulture, out permanentId)) return false;

        if (i < parts.Length && int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
        {
            ammo = count;
            i++;
        }
        if (i == parts.Length) return true;
        if (!attack || i != parts.Length - 1) return false;
        var token = parts[i].Trim();
        if (token.Equals("INT", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("INTERRUPT", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("I", StringComparison.OrdinalIgnoreCase) || token == "1")
        {
            action = RemoteAttackAction.Interrupt;
            return true;
        }
        return token.Equals("ATK", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("ATTACK", StringComparison.OrdinalIgnoreCase) ||
               token.Equals("A", StringComparison.OrdinalIgnoreCase) || token == "0";
    }

    private static void ParseCoopStatePayload(string payload, out string coopId, out bool hasContinueSave)
    {
        coopId = string.Empty;
        hasContinueSave = false;
        if (string.IsNullOrWhiteSpace(payload))
            return;

        var parts = payload.Split(new[] { '|' }, 2);
        coopId = SanitizeProtocolToken(parts[0], 128);
        if (parts.Length >= 2)
            hasContinueSave = string.Equals(parts[1], "1", StringComparison.Ordinal) ||
                              string.Equals(parts[1], "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// MOBREG payload: generation|netId,escapedType,x,y;...
    /// </summary>
    private static bool TryParseMobRegistryPayload(string payload, out List<MobRegistryEntry> entries)
    {
        entries = new List<MobRegistryEntry>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var genSep = payload.IndexOf('|');
        if (genSep <= 0)
            return false;

        if (!int.TryParse(payload.AsSpan(0, genSep), NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
            return false;

        var table = payload[(genSep + 1)..];
        if (string.IsNullOrWhiteSpace(table))
            return true;

        var chunks = table.Split(';', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < chunks.Length; i++)
        {
            var parts = chunks[i].Split(',');
            if (parts.Length < 4)
                continue;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var netId))
                continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
                continue;
            if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                continue;

            if (!double.IsFinite(x) || !double.IsFinite(y))continue;
            string type;
            try
            {
                type = Uri.UnescapeDataString(parts[1] ?? string.Empty);
            }
            catch
            {
                type = parts[1] ?? string.Empty;
            }

            int sx=-1,sy=-1;
            if(parts.Length!=4 && (parts.Length!=6 ||
                !int.TryParse(parts[4],NumberStyles.None,CultureInfo.InvariantCulture,out sx) ||
                !int.TryParse(parts[5],NumberStyles.None,CultureInfo.InvariantCulture,out sy) ||
                sx is <0 or >50000 || sy is <0 or >50000)) continue;
            entries.Add(new MobRegistryEntry(netId, generation, type, x, y,sx,sy));
        }

        return true;
    }

    private static List<MobStateSnapshot> ParseMobStatesPayload(string payload)
    {
        var states = new List<MobStateSnapshot>();
        if (string.IsNullOrWhiteSpace(payload))
            return states;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length < 10)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
                continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                continue;
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var life))
                continue;
            if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxLife))
                continue;
            if (!int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
                continue;

            var animPayload = parts[7];
            var type = parts.Length > 8 ? parts[8] : string.Empty;
            var statePayload = parts.Length > 9 ? parts[9] : string.Empty;
            var time = parts.Length > 10 && double.TryParse(parts[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) ? pt : 0.0;
            var dx = parts.Length > 11 && double.TryParse(parts[11], NumberStyles.Float, CultureInfo.InvariantCulture, out var pdx) ? pdx : 0.0;
            var dy = parts.Length > 12 && double.TryParse(parts[12], NumberStyles.Float, CultureInfo.InvariantCulture, out var pdy) ? pdy : 0.0;

            if (MobWireCodec.FiniteMotion(x,y,time,dx,dy))
                states.Add(new MobStateSnapshot(index, x, y, dir, life, maxLife, animPayload, type, statePayload, generation, time, dx, dy));
        }

        return states;
    }

    private static List<MobMoveSnapshot> ParseMobMovesPayload(string payload)
    {
        var moves = new List<MobMoveSnapshot>();
        if (string.IsNullOrWhiteSpace(payload))
            return moves;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries)
        {
            var parts = entry.Split(',');
            if (parts.Length < 6)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
                continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                continue;
            if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
                continue;

            var animPayload = parts[5];
            var time = parts.Length > 6 && double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt) ? pt : 0.0;
            var dx = parts.Length > 7 && double.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var pdx) ? pdx : 0.0;
            var dy = parts.Length > 8 && double.TryParse(parts[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var pdy) ? pdy : 0.0;

            if (index < 0 || !MobWireCodec.FiniteMotion(x,y,time,dx,dy))
                continue;
            int focus = parts.Length == 10 && PartyLimits.GuestDigit(parts[9]) ? parts[9][0] - '0' : 0;
            moves.Add(new MobMoveSnapshot(index, x, y, dir, animPayload, generation, time, dx, dy, focus));
        }

        return moves;
    }

    private static bool TryParseMobHitPayload(string payload, int? senderId, bool forceSenderId, out MobHit hit)
    {
        hit = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hp))
            return false;
        if (!TryCoordinate(parts[3], out var x) || !TryCoordinate(parts[4], out var y))
            return false;

        var generation = 0;
        var typeIndex = 5;
        if (parts.Length > 5 &&
            int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGeneration))
        {
            generation = parsedGeneration;
            typeIndex = 6;
        }

        var type = parts.Length > typeIndex ? parts[typeIndex] : string.Empty;
        hit = new MobHit(parsedUserId, mobIndex, hp, x, y, type, generation);
        return true;
    }

    private static bool TryParseMobDiePayload(string payload, int? senderId, bool forceSenderId, out MobDie die, CombatSeat? seat=null)
    {
        die = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!TryCoordinate(parts[2], out var x) || !TryCoordinate(parts[3], out var y))
            return false;

        var generation = 0;
        if (parts.Length > 4)
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        var type = string.Empty;
        if (parts.Length > 5 && !string.IsNullOrWhiteSpace(parts[5]))
        {
            try
            {
                type = Encoding.UTF8.GetString(Convert.FromBase64String(parts[5]));
            }
            catch
            {
                type = string.Empty;
            }
        }

        int killer=0;
        // A delegated simulator is authenticated by the room and the current
        // envelope. Keep its identity, never credit an actor on another floor.
        if(seat!=null && (!seat.Delegated || !forceSenderId || senderId!=seat.Owner ||
            !seat.Contains(seat.Owner) || generation!=seat.World.Generation || mobIndex<=0))return false;
        if(parts.Length==7 && int.TryParse(parts[6],NumberStyles.None,CultureInfo.InvariantCulture,out int credit) &&
           credit is >=1 and <=PartyLimits.MaxPlayers && (seat==null ? parsedUserId==1 : seat.Contains(credit)))killer=credit;
        die = new MobDie(parsedUserId, mobIndex, x, y, generation, type,killer);
        return true;
    }

    private static bool TryReadMobSkill(string encoded, out string skill)
    {
        try { skill = Uri.UnescapeDataString(encoded); }
        catch (UriFormatException) { skill = string.Empty; return false; }
        return !string.IsNullOrWhiteSpace(skill) && skill.AsSpan().IndexOfAny('\r', '\n', '\0') < 0;
    }

    internal static bool TryParseMobAttackPayload(string payload, out MobAttack attack, bool strict=false)
    {
        attack = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split(',');
        if (parts.Length is < 7 or > 10 || parts[2] is not ("0" or "1") || parts[3] is not ("0" or "1"))
            return false;
        if (strict && (parts.Length != 10 ||
            parts[7] != "0" && !PartyLimits.GuestDigit(parts[7]) || parts[8] is not ("-1" or "0" or "1")))
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;

        if (!TryReadMobSkill(parts[1], out var skillId) || skillId.Length > 440) return false;

        var requiresTargetInArea = parts[2] == "1";
        var hasData = parts[3] == "1";

        int? data = null;
        if (hasData)
        {
            if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedData))
                return false;
            data = parsedData;
        }

        if (!TryCoordinate(parts[5], out var x) || !TryCoordinate(parts[6], out var y)) return false;

        int targetUserId = 0, dir = 0, generation = 0;
        if (parts.Length > 7 && !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out targetUserId) ||
            parts.Length > 8 && !int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out dir) ||
            parts.Length > 9 && !int.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation))
            return false;

        attack = new MobAttack(mobIndex, skillId, requiresTargetInArea, data, x, y, targetUserId, dir, generation: generation);
        return true;
    }

    /// <summary>Parse attack event: attack|skillId|blockSec|forcedDirSec|reqTarget|data|targetUid|dir[|attackSeq] (8-9 parts)</summary>
    private static bool TryParseMobAttackEvent(string ev, int index, double x, double y, int dir, string type, int generation, out MobAttack attack)
    {
        attack = default;
        if (string.IsNullOrEmpty(ev) || !ev.StartsWith("attack|", StringComparison.Ordinal))
            return false;

        var parts = ev.Split('|');
        int attackSeq = 0;
        if (parts.Length is < 8 or > 9 || !TryReadMobSkill(parts[1], out var skillId) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var blockSec) ||
            !double.IsFinite(blockSec) ||
            !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var forcedDirSec) ||
            !double.IsFinite(forcedDirSec) || parts[4] is not ("0" or "1") ||
            !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dataVal) ||
            !int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetUserId) ||
            !int.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out var attackDir) ||
            parts.Length == 9 && !int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out attackSeq))
            return false;
        var requiresTargetInArea = parts[4] == "1";
        int? data = dataVal != 0 ? dataVal : null;

        attack = new MobAttack(index, skillId, requiresTargetInArea, data, x, y, targetUserId, attackDir != 0 ? attackDir : dir, blockSec, forcedDirSec, type ?? string.Empty, generation, attackSeq);
        return true;
    }

    // The sender identity comes from the connection. The fifth field is the host
    // frame on receipts and the resolved hit amount on guest intents (35029).
    internal static bool TryParseMobHitEvent(string ev, int index, double x, double y, int userId, string? mobType, int generation, out MobHit hit)
    {
        hit = default;
        if (string.IsNullOrEmpty(ev) || !ev.StartsWith("hit|", StringComparison.Ordinal))
            return false;

        var parts = ev.Split('|');
        if (parts.Length < 2)
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var life))
            return false;

        var damageHint = 0.0;
        if (parts.Length > 2)
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out damageHint);

        int hitSerial=0;
        if(parts.Length>3 && (!int.TryParse(parts[3],NumberStyles.None,CultureInfo.InvariantCulture,out hitSerial) || hitSerial<0)) return false;
        double hostFrame=0;
        int resolvedDamage=-1;
        if(userId>1 && parts.Length>4 && (!int.TryParse(parts[4],NumberStyles.None,CultureInfo.InvariantCulture,out resolvedDamage) ||
           resolvedDamage<0))return false;
        if(userId==1 && parts.Length>4)
            double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out hostFrame);
        // An old peer ignores the optional #8753 source classification.
        var queenTag=parts.Length==6 && hitSerial>0 && parts[5].Length is >=9 and <=45 &&
            parts[5].StartsWith("q.",StringComparison.Ordinal)?parts[5]:null;
        hit = new MobHit(userId, index, life, x, y, mobType ?? string.Empty, generation, damageHint,hitSerial,hostFrame,resolvedDamage,queenTag);
        return true;
    }

    /// <summary>Parse MOBEVENT payload. Format: idx,x,y,dir[,type]§event1§event2;idx2,x2,y2,dir2[,type2]§event1. Events use § separator (they contain |).</summary>
    private static List<MobEventUpdate> ParseMobEventsPayload(string payload)
    {
        const char EventSep = '\u00A7';
        var result = new List<MobEventUpdate>();
        if (string.IsNullOrWhiteSpace(payload))
            return result;

        var mobEntries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in mobEntries)
        {
            var sepIndex = entry.IndexOf(EventSep);
            var basePart = sepIndex >= 0 ? entry[..sepIndex] : entry;
            var eventsPart = sepIndex >= 0 && sepIndex + 1 < entry.Length ? entry[(sepIndex + 1)..] : string.Empty;

            var baseParts = basePart.Split(',');
            if (baseParts.Length < 4)
                continue;

            if (!int.TryParse(baseParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!TryCoordinate(baseParts[1], out var x) || !TryCoordinate(baseParts[2], out var y))
                continue;
            if (!int.TryParse(baseParts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dir))
                continue;

            var generation = 0;
            var typeStart = 4;
            if (baseParts.Length >= 5 &&
                int.TryParse(baseParts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedGeneration))
            {
                generation = parsedGeneration;
                typeStart = 5;
            }

            var type = baseParts.Length > typeStart ? string.Join(",", baseParts.Skip(typeStart)) : string.Empty;

            var events = new List<string>();
            foreach (var ev in eventsPart.Split(EventSep, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrEmpty(ev))
                    events.Add(ev);
            }

            result.Add(new MobEventUpdate(index, x, y, dir, events, type, generation));
        }

        return result;
    }

    private static bool TryParseMobDrawPayload(string payload, int? senderId, bool forceSenderId, out List<MobDraw> draws)
    {
        draws = new List<MobDraw>();
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var entries = payload.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length == 0)
            entries = new[] { payload };

        for (int i = 0; i < entries.Length; i++)
        {
            if (!TryParseSingleMobDrawPayload(entries[i], senderId, forceSenderId, out var draw))
                continue;

            draws.Add(draw);
        }

        return draws.Count > 0;
    }

    private static bool TryParseSingleMobDrawPayload(string payload, int? senderId, bool forceSenderId, out MobDraw draw)
    {
        draw = default;
        var parts = payload.Split('|');
        if (parts.Length < 4)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mobIndex))
            return false;
        if (!TryParseBool(parts[2], out var isOutOfGame))
            return false;
        if (!TryParseBool(parts[3], out var isOnScreen))
            return false;

        var generation = 0;
        if (parts.Length > 4)
            int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out generation);

        draw = new MobDraw(parsedUserId, mobIndex, isOutOfGame, isOnScreen, generation);
        return true;
    }

    internal static bool TryParseExitCommitPayload(string payload, out ExitTransitionCommit commit)
    {
        commit = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length !=14 || !DoorReceipt.Parse(parts[13],out var receipt))
            return false;

        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) || sequence <= 0)
            return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCx))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCy))
            return false;

        if(doorCx is <0 or >50000 || doorCy is <0 or >50000 ||
           !NativeWorldRecipe.Name(parts[3],64) ||
           (parts[4].Length>0 && !NativeWorldRecipe.Name(parts[4],64)) ||
           !int.TryParse(parts[5],out var run) || !int.TryParse(parts[6],out var seed) ||
           !int.TryParse(parts[7],out var branch) || !int.TryParse(parts[8],out var generation) ||
           !ulong.TryParse(parts[9],out var layout) || !long.TryParse(parts[10],out var after) || after< -1 ||
           !ulong.TryParse(parts[12],out var destLayout))return false;
        int? destSeed=null;
        if(parts[11]!="-")
        {
            if(!int.TryParse(parts[11],out var known) || destLayout==0 || after!=-1)return false;
            destSeed=known;
        }
        else if(destLayout!=0)return false;
        var source=new NativeWorldWitness(run,parts[3],seed,branch,generation,layout);
        if(!source.IsValid || after>=0 && parts[4].Length==0)return false;
        commit=new ExitTransitionCommit(sequence,doorCx,doorCy,parts[3],parts[4],source,after,destSeed,destLayout,receipt);
        return true;
    }

    internal static bool TryParseExitReadyPayload(string payload, int? senderId, bool forceSenderId, out ExitReadyState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length != 9)
            return false;

        int parsedUserId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;

        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;
        if (parsedUserId <= 0)
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCx))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var doorCy))
            return false;
        if (!TryParseBool(parts[3], out var pressed))
            return false;
        if (!TryParseBool(parts[4], out var insideCircle))
            return false;
        if (!TryParseBool(parts[5], out var isOutOfGame))
            return false;
        if (!TryParseBool(parts[6], out var isOnScreen))
            return false;

        if (parsedUserId>PartyLimits.MaxPlayers || doorCx is <0 or >50000 || doorCy is <0 or >50000 ||
            !NativeWorldRecipe.Name(parts[7],64) || !DoorConsent.Parse(parts[8],out var consent) ||
            pressed!=(consent.Token>0) || pressed && !insideCircle)return false;
        state = new ExitReadyState(parsedUserId, doorCx, doorCy, pressed, insideCircle, isOutOfGame, isOnScreen, parts[7],consent);
        return true;
    }

    // Invariant parsing also succeeds for NaN and overflowing exponents.
    // Reject them before queueing or relaying any spatial interaction.
    private static bool TryCoordinate(string field, out double value) =>
        double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);

    private static bool TryParsePlayerDownPayload(string payload, int? senderId, bool forceSenderId, out PlayerDownState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int parsedUserId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUserId))
            parsedUserId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            parsedUserId = senderId.Value;
        if (parsedUserId <= 0)
            return false;

        if (!TryParseBool(parts[1], out var isDowned))
            return false;
        if (!TryCoordinate(parts[2], out var x))
            return false;
        if (!TryCoordinate(parts[3], out var y))
            return false;

        var levelId = parts[4] ?? string.Empty;
        levelId = levelId.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
        if (levelId.Length == 0)
            levelId = string.Empty;

        var hasHeadPosition = false;
        var headX = 0d;
        var headY = 0d;
        var hasHeadAnim = false;
        string? headAnim = null;
        if (parts.Length >= 7)
        {
            if (!TryCoordinate(parts[5], out var parsedHeadX) ||
                !TryCoordinate(parts[6], out var parsedHeadY))
                return false;
            hasHeadPosition = true;
            headX = parsedHeadX;
            headY = parsedHeadY;

            if (parts.Length >= 8)
            {
                var parsedAnim = (parts[7] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(parsedAnim))
                {
                    hasHeadAnim = true;
                    headAnim = parsedAnim;
                }
            }
        }

        state = new PlayerDownState(parsedUserId, isDowned, x, y, levelId, hasHeadPosition, headX, headY, hasHeadAnim, headAnim);
        return true;
    }

    private static bool TryParsePlayerRevivePayload(string payload, int? senderId, bool forceSenderId, out PlayerReviveRequest request)
    {
        request = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        int reviverId;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out reviverId))
            reviverId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            reviverId = senderId.Value;
        if (reviverId <= 0)
            return false;

        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetId))
            return false;
        if (targetId <= 0)
            return false;

        request = new PlayerReviveRequest(reviverId, targetId);
        return true;
    }

    private static bool TryParseInterDoorPayload(string payload, int? senderId, bool forceSenderId, out InterDoorEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 5)
            return false;

        int userId = 0;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryCoordinate(parts[1], out var x))
            return false;
        if (!TryCoordinate(parts[2], out var y))
            return false;

        var action = (parts[3] ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(action))
            return false;

        if (!TryParseBool(parts[4], out var broken))
            return false;

        var levelId = parts.Length >= 6
            ? (parts[5] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        ev = new InterDoorEvent(userId, x, y, action, broken, levelId);
        return true;
    }

    private static bool TryParseInterElevatorPayload(
        string payload,
        int? senderId,
        bool forceSenderId,
        out InterElevatorEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        // Backwards compatibility: old packets were simply X|Y.
        if (parts.Length == 2)
        {
            if (!TryCoordinate(parts[0], out var legacyX) ||
                !TryCoordinate(parts[1], out var legacyY))
            {
                return false;
            }

            ev = new InterElevatorEvent(senderId ?? 0, legacyX, legacyY, 0, string.Empty);
            return true;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryCoordinate(parts[1], out var x) ||
            !TryCoordinate(parts[2], out var y))
        {
            return false;
        }

        long sequence = 0;
        if (parts.Length >= 4)
            long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence);

        var levelId = parts.Length >= 5
            ? (parts[4] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        ev = new InterElevatorEvent(userId, x, y, sequence, levelId);
        return true;
    }

    private static bool TryParseInterElevatorStatePayload(
        string payload,
        int? senderId,
        bool forceSenderId,
        out InterElevatorStateEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 7)
            return false;

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryCoordinate(parts[1], out var anchorX) ||
            !TryCoordinate(parts[2], out var anchorY) ||
            !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence) ||
            !TryCoordinate(parts[4], out var targetY) ||
            !TryCoordinate(parts[5], out var platformY) ||
            !TryParseBool(parts[6], out var moving))
        {
            return false;
        }

        var levelId = parts.Length >= 8
            ? (parts[7] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        if (sequence<=0 || levelId.Length==0) return false;
        ev = new InterElevatorStateEvent(userId, anchorX, anchorY, sequence, targetY, platformY, moving, levelId);
        return true;
    }

    internal static bool TryParseInterPressurePlatePayload(
        string payload,
        int? senderId,
        bool forceSenderId,
        out InterPressurePlateEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length is <2 or >6)
            return false;

        // Backwards compatibility: old packets were simply X|Y.
        if (parts.Length == 2)
        {
            if (!TryCoordinate(parts[0], out var legacyX) ||
                !TryCoordinate(parts[1], out var legacyY))
            {
                return false;
            }

            if(!double.IsFinite(legacyX) || !double.IsFinite(legacyY))return false;
            ev = new InterPressurePlateEvent(senderId ?? 0, legacyX, legacyY, 0, string.Empty);
            return true;
        }

        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
            userId = senderId ?? 0;
        if (forceSenderId && senderId.HasValue)
            userId = senderId.Value;
        if (userId <= 0)
            return false;

        if (!TryCoordinate(parts[1], out var x) ||
            !TryCoordinate(parts[2], out var y))
        {
            return false;
        }

        long sequence = 0;
        if (parts.Length >= 4)
            long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence);

        var levelId = parts.Length >= 5
            ? (parts[4] ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty).Trim()
            : string.Empty;

        var kind=InterActivatorKind.Legacy;
        var tier=string.Empty;
        if(parts.Length==6 && (sequence<=0 || levelId.Length==0 ||
            !InterActivatorAddress.Decode(parts[5],out kind,out tier))) return false;
        ev = new InterPressurePlateEvent(userId,x,y,sequence,levelId,kind,tier);
        return true;
    }

    private static bool TryParseInterTreasureChestPayload(string payload, out InterTreasureChestEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryCoordinate(parts[0], out var x))
            return false;
        if (!TryCoordinate(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterTreasureChestEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseInterVineLadderPayload(string payload, out InterVineLadderEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryCoordinate(parts[0], out var x))
            return false;
        if (!TryCoordinate(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterVineLadderEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseInterTeleportPayload(string payload, out InterTeleportEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryCoordinate(parts[0], out var x))
            return false;
        if (!TryCoordinate(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterTeleportEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseInterBreakableGroundPayload(string payload, out InterBreakableGroundEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 2)
            return false;

        if (!TryCoordinate(parts[0], out var x))
            return false;
        if (!TryCoordinate(parts[1], out var y))
            return false;

        var levelId = parts.Length >= 3 ? (parts[2] ?? string.Empty) : string.Empty;
        ev = new InterBreakableGroundEvent(x, y, levelId);
        return true;
    }

    private static bool TryParseInterPortalPayload(string payload, out InterPortalEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 3)
            return false;

        var action = parts[0]?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(action) || (action != "show" && action != "close"))
            return false;

        if (!TryCoordinate(parts[1], out var x))
            return false;
        if (!TryCoordinate(parts[2], out var y))
            return false;

        var levelId = parts.Length >= 4 ? (parts[3] ?? string.Empty) : string.Empty;
        ev = new InterPortalEvent(x, y, action, levelId);
        return true;
    }

    private static bool TryParseInterBossRuneUpdateCellsPayload(string payload, out InterBossRuneUpdateCellsEvent ev)
    {
        ev = default;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var parts = payload.Split('|');
        if (parts.Length < 3)
            return false;

        if (!TryCoordinate(parts[0], out var x))
            return false;
        if (!TryCoordinate(parts[1], out var y))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var addInt))
            return false;

        var levelId = parts.Length >= 4 ? (parts[3] ?? string.Empty) : string.Empty;
        ev = new InterBossRuneUpdateCellsEvent(x, y, addInt != 0, levelId);
        return true;
    }

    private static bool TryParsePositionLine(
        string line,
        int? senderId,
        out int remoteId,
        out double rx,
        out double ry,
        out int dir,
        out bool hasDir,
        out string? levelId,
        out long positionSequence)
        => PositionWire.Parse(line,senderId,out remoteId,out rx,out ry,out dir,out hasDir,out levelId,out positionSequence);

    private static bool TryParseBool(string text, out bool value)
    {
        if (string.Equals(text, "1", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }
        if (string.Equals(text, "0", StringComparison.OrdinalIgnoreCase) || string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }
}
