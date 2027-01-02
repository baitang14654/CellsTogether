using HaxeProxy.Runtime;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private BossFocus bossFocus, shownFocus;
    private dc.h2d.Object? focusPanel;
    private string focusScope = "", shownArena = "";
    private long focusCheckAt, focusPublishAt, focusExpires;
    private DisplayStamp focusDisplay;

    private void CloseFocusPanel()
    {
        if (focusPanel == null) return;
        try { focusPanel.remove(); } catch { }
        focusPanel = null;
    }

    private void ResetBossFocus()
    {
        CloseFocusPanel();
        bossFocus = shownFocus = default;
        focusScope = "";
        focusCheckAt = focusPublishAt = focusExpires = 0;
    }

    private void ReceiveBossFocus(NetNode n, int sender, string[] p)
    {
        if (n.LocalSeat is not {} seat || !seat.World.SameGrid(CurrentNativeWorld(me?._level)) ||
            BossFocus.Receive(p, CurrentWorldScope, sender, n.DrivesCombat, seat.Mask) is not {} focus)
            return;
        bossFocus = focus;
        focusScope = CurrentWorldScope;
        focusExpires = Environment.TickCount64 + 1800;
        focusCheckAt = 0;
    }

    private void TickBossFocus(NetNode n, long now)
    {
        if (now < focusCheckAt) return;
        focusCheckAt = now + 140;
        bool showParty=CanDisplayArena(now) && arenaView is {} participant && participant.Includes(n.id);
        if (!showParty && (n.CombatPartySize < 2 || !n.HasRemote) || me?._level is not {destroyed:false} level ||
            level.game is not {} game || !SameNativeProxy(game.curLevel,level) || IsRemoteKingTransitionActive || IsRecoveryBarrierBlocking(n))
        {
            if (focusScope.Length != 0) ResetBossFocus();
            return;
        }

        string scope = CurrentWorldScope;
        if (focusScope != scope)
        {
            ResetBossFocus();
            focusScope = scope;
        }
        if (n.DrivesCombat)
        {
            var focus = new BossFocus(MobSync.BossTargets(level, n));
            if (focus != bossFocus || focus.Mask != 0 && now >= focusPublishAt)
            {
                bossFocus = focus;
                focusPublishAt = now + 650;
                n.SendTogether(focus.Encode(scope));
            }
        }
        else if (now >= focusExpires || n.LocalSeat is not {} seat || (bossFocus.Mask & ~seat.Mask) != 0)
            bossFocus = default;

        if (bossFocus.Mask == 0 && !showParty || LocalMenuOpen || game.curCine != null ||
            dc.ui.HUD.Class.ME?.root is not {} hud || hud.getScene() is not {} scene)
        {
            CloseFocusPanel();
            return;
        }

        var display=DisplayStamp.Read(scene);
        string status="";
        if(showParty && arenaView is {} party)
            status=party.Held?"等待救援":party.Players==0?"正在入场":
                $"参战 {party.Players} 人  血量 ×{n.CombatRules.Factor(LifeClass.Boss,party.Players):0.00}";
        if(!display.Valid || SameNativeProxy(focusPanel?.parent,hud) && shownFocus==bossFocus && focusDisplay==display && shownArena==status)return;
        shownArena=status;
        CloseFocusPanel();
        shownFocus=bossFocus;
        focusDisplay=display;
        bool local = shownFocus.Includes(n.id);
        var names = new List<string>();
        for (int id = 1; id <= PartyLimits.MaxPlayers; id++)
        {
            if (!shownFocus.Includes(id)) continue;
            if (id == n.id) names.Add("你");
            else names.Add(TogetherRules.Clean(ResolveRemotePlayerDisplayName(n,id),12));
        }
        string text = status + (names.Count==0?"":(showParty?"  目标 ":"首领目标   ") + string.Join(" · ",names));
        double width = Math.Clamp(34 + text.Length * 11, 126, showParty?410:292);
        double scale=display.View.Fit(width,30);
        var panel=focusPanel=HudLayout.Place(hud,display.Width*.5,
            Math.Max(54,display.Height*.077+17*scale),scale);
        int accent = local ? 0xFF9184 : 0xFFDB91;
        var bg = new dc.h2d.Graphics(panel);
        FillRect(bg,-width/2,-12,width,24,local ? 0x381319 : 0x151622,.90);
        FillRect(bg,-width/2,-12,2,24,accent,.95);
        DrawDiamond(bg,-width/2+11,0,3,accent);
        OverlayText(panel,text,5,-9.5,accent,.54,width-26,true);
    }
}
