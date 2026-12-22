using System;
using System.Globalization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long _nextGameTimeSyncSendMs;
    private bool _forceNextGameTimeSnap;
    private const long GameTimeSyncIntervalMs = 1000;

    internal void ForceNextGameTimeSnap()
    {
        _forceNextGameTimeSnap = true;
    }

    internal void BroadcastHostGameTime(NetNode? n, bool force = false)
    {
        if (n == null || !n.IsAlive || !n.IsHost || !LobbySession._inActualRun)
            return;

        var now = Environment.TickCount64;
        if (!force && now < _nextGameTimeSyncSendMs)
            return;

        var g = me?._level?.game ?? game ?? dc.pr.Game.Class.ME;
        if (g?.data == null)
            return;

        double hostTimeS;
        bool running;
        try
        {
            hostTimeS = g.data.gameTimeS;
            running = g.isGameTimeRunning();
        }
        catch
        {
            return;
        }

        if (!double.IsFinite(hostTimeS) || hostTimeS < 0.0)
            return;

        _nextGameTimeSyncSendMs = now + GameTimeSyncIntervalMs;
        var area = Area;
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"gtime|{hostTimeS:F3}|{(running ? 1 : 0)}|{area}|{(force ? 1 : 0)}");
        n.SendTogether(payload);
    }

    private void TickGameTimeSync(NetNode n)
    {
        if (n.IsHost)
            BroadcastHostGameTime(n, force: false);
    }

    private bool ReceiveGameTimeSync(NetNode n, int sender, string[] p)
    {
        if (p.Length < 3 || p[0] != "gtime")
            return false;
        if (n.IsHost || sender != 1)
            return true;

        if (!double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var hostTimeS) ||
            !double.IsFinite(hostTimeS) || hostTimeS < 0.0)
            return true;

        var forceFromHost = p.Length >= 5 && p[4] == "1";
        var forceSnap = _forceNextGameTimeSnap || forceFromHost;

        var g = me?._level?.game ?? game ?? dc.pr.Game.Class.ME;
        if (g?.data == null)
            return true;

        try
        {
            var localTimeS = g.data.gameTimeS;
            if (!TogetherRules.ResolveSyncedGameTime(localTimeS, hostTimeS, forceSnap, out var nextTimeS, out var deltaS))
            {
                _forceNextGameTimeSnap = false;
                return true;
            }

            g.data.gameTimeS = nextTimeS;
            _forceNextGameTimeSnap = false;

            // Keep saved item cooldown timestamps aligned with the shifted gameTimeS so a backward
            // snap never extends an active skill's remaining cooldown.
            if (Math.Abs(deltaS) >= 0.05)
                ShiftSavedSkillCooldownsByDelta(deltaS);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "[Together] Game time sync apply skipped");
        }

        return true;
    }

    private void ShiftSavedSkillCooldownsByDelta(double deltaS)
    {
        try
        {
            var saved = me?.activeSkillsManager?.savedCooldowns;
            if (saved == null)
                return;

            var keys = saved.keys();
            if (keys == null)
                return;

            var updates = new List<(int Key, double Value)>();
            while (keys.hasNext())
            {
                var k = keys.next();
                var raw = saved.get(k);
                if (raw is double d && double.IsFinite(d))
                {
                    updates.Add((k, Math.Max(0.0, d + deltaS)));
                }
                else if (raw != null)
                {
                    try
                    {
                        var parsed = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                        if (double.IsFinite(parsed))
                            updates.Add((k, Math.Max(0.0, parsed + deltaS)));
                    }
                    catch
                    {
                    }
                }
            }

            for (var i = 0; i < updates.Count; i++)
                saved.set(updates[i].Key, updates[i].Value);
        }
        catch
        {
        }
    }
}
