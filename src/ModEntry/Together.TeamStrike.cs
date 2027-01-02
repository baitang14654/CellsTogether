namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly TeamStrikeLedger strikeLedger = new();
    private StrikeSerials strikeSeen;
    private long strikeRun, strikeSeat, strikeUntil, strikeShown;
    private TeamStrike latestStrike;
    private int focusAwards, assistAwards, finishAwards;
    private dc.h2d.Object? strikePanel;
    private DisplayStamp strikeDisplay;
    private bool strikeWithBoss;

    private void CloseStrikePanel()
    {
        try { strikePanel?.remove(); } catch { }
        strikePanel = null;
    }

    private void ResetTeamStrikes()
    {
        CloseStrikePanel();
        strikeRun = strikeSeat = strikeUntil = strikeShown = 0;
        strikeSeen = default;
        latestStrike = default;
        focusAwards = assistAwards = finishAwards = 0;
        strikeLedger.Reset();
    }

    // Damage hooks are synchronous. Keep native scene creation out of them.
    internal void RecordTeamHit(NetNode n, int source, int mob, int uid, int before, int after, int serial)
    {
        if (before <= 0 || after >= before || !n.DrivesCombat || n.CombatPartySize < 2 || uid < 0) return;
        try
        {
            long now = Environment.TickCount64;
            if (ListeningGroup(n, now) is not {} group || group.Owner != n.id ||
                n.IsHost && source != n.id && !ConfirmedSeatMember(n,group,source) ||
                strikeLedger.Observe(group,actorEpoch,n.id,source,mob,uid,before,after,serial,now) is not {} award)
                return;
            for (int id = 1; id <= PartyLimits.MaxPlayers; id++)
            {
                if (!award.Includes(id) || award.Finisher == 0 && !award.FirstFocus(id)) continue;
                if (id == n.id) ApplyTeamStrike(n,award,now);
                else if (!n.IsHost || ConfirmedSeatMember(n,group,id)) n.SendTogetherTo(id,award.Encode());
            }
        }
        catch (Exception ex) { Logger.Warning(ex,"[Relay] Team strike feedback unavailable"); }
    }

    private void ReceiveTeamStrike(NetNode n, int sender, string[] p)
    {
        long now = Environment.TickCount64;
        if (ListeningGroup(n,now) is {} group &&
            TeamStrike.Read(p,actorEpoch,group,n.id,sender,n.DrivesCombat) is {} award)
            ApplyTeamStrike(n,award,now);
    }

    private void ApplyTeamStrike(NetNode n, TeamStrike award, long now)
    {
        if (strikeRun != award.Run || strikeSeat != award.Seat)
        {
            strikeRun = award.Run;
            strikeSeat = award.Seat;
            strikeSeen = default;
            strikeUntil = strikeShown = 0;
            latestStrike = default;
        }
        if (!strikeSeen.Accept(award.Serial)) return;
        if (award.FirstFocus(n.id)) focusAwards++;
        if (award.Finisher == n.id) finishAwards++;
        else if (award.Finisher > 0) assistAwards++;
#if TOGETHER_QA
        Logger.Information("[StrikeQA] award peer={Peer} serial={Seq} members={Mask} focus={Focus} finisher={Finisher} totals={F}/{A}/{K}",
            n.id,award.Serial,award.Members,award.Focus,award.Finisher,focusAwards,assistAwards,finishAwards);
#endif
        // Late packets can award a point. They cannot replace a more recent finish.
        if (award.Serial <= latestStrike.Serial ||
            award.Finisher == 0 && latestStrike.Finisher != 0 && strikeUntil - now > 650) return;
        latestStrike = award;
        strikeUntil = now + (award.Finisher == 0 ? 1350 : 2200);
    }

    private void TickTeamStrike(NetNode n, long now)
    {
        if (now >= strikeUntil)
        {
            if (strikePanel != null) CloseStrikePanel();
            return;
        }
        if (LocalMenuOpen || typing || wheel != null || _localFakeDead ||
            me?._level?.game?.curCine != null || strikeRun != actorEpoch ||
            ListeningGroup(n, now)?.Epoch != strikeSeat || dc.ui.HUD.Class.ME?.root is not {} hud ||
            hud.getScene() is not {} scene)
        {
            CloseStrikePanel();
            return;
        }
        var display = DisplayStamp.Read(scene);
        bool boss = focusPanel?.parent == hud;
        if (!display.Valid) { CloseStrikePanel(); return; }
        var award = latestStrike;
        if (strikePanel?.parent != hud || strikeDisplay != display || strikeShown != award.Serial || strikeWithBoss != boss)
        {
            CloseStrikePanel();
            strikeDisplay = display;
            strikeWithBoss = boss;
            strikeShown = award.Serial;
            bool assist = award.Finisher != 0 && award.Finisher != n.id;
            string title = award.Finisher == 0 ? "集火" : assist ? "助攻" : "联手击破";
            string partners = string.Join(" · ",Enumerable.Range(1,PartyLimits.MaxPlayers)
                .Where(id => award.Includes(id) && id != n.id).Select(id => "P" + id));
            string note = assist ? $"P{award.Finisher} 完成击杀" : award.Finisher == 0 ? $"与 {partners}" : partners + " 助攻";
            int accent = award.Finisher == 0 ? 0x83E7E0 : assist ? 0xA4D2FF : 0xFFDA86;
            double width = title.Length * 13 + Math.Max(82, note.Length * 10) + 38;
            double scale = display.View.Fit(width + 8,30);
            double y = Math.Max(54,display.Height*.077+17*scale) + (boss ? 29*scale : 0);
            var panel = strikePanel = HudLayout.Place(hud,display.Width*.5,y,scale);
            var bg = new dc.h2d.Graphics(panel);
            FillRect(bg,-width/2,-11,width,22,0x10182A,.92);
            FillRect(bg,-width/2,-11,2,22,accent,1);
            DrawDiamond(bg,-width/2+11,0,3,accent);
            double split = -width/2 + title.Length*13 + 25;
            FillRect(bg,split,-6,1,12,accent,.5);
            OverlayText(panel,title,(-width/2+15+split)*.5,-9.5,accent,.54,split+width/2-16,true);
            OverlayText(panel,note,(width/2+split)*.5,-9.5,0xF4F2E7,.51,width/2-split-8,true);
        }
        strikePanel!.alpha = Math.Clamp((strikeUntil-now)/300d,0,1);
    }
}
