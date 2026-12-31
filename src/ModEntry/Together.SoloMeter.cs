namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private dc.h2d.Object? soloPanel;
    private dc.h2d.Graphics? soloProgress;
    private DisplayStamp soloDisplay;
    private SoloNotice soloPainted,soloLimit;

    private void CloseSoloMeter()
    {
        try { soloPanel?.remove(); } catch { }
        soloPanel=null;
        soloProgress=null;
        soloPainted=default;
    }

    private void UpdateSoloMeter(long now)
    {
        if(!_localFakeDead || !FreeRoutes || LocalMenuOpen || typing || wheel!=null ||
           soloPrompt==null && soloLimit.Kind==SoloNoticeKind.Hidden ||
           dc.ui.HUD.Class.ME?.root is not {} hud || hud.getScene() is not {} scene)
        {
            if(soloPanel!=null)CloseSoloMeter();
            return;
        }
        var ticket=soloRequest?.Grant.Ticket ?? soloPrompt;
        var note=ticket is {} live ? SoloNotice.Describe(live,false,soloRequest!=null,soloReleased) : soloLimit;
        var display=DisplayStamp.Read(scene);
        if(!display.Valid || note.Kind==SoloNoticeKind.Hidden){CloseSoloMeter();return;}
        if(soloPanel?.parent!=hud || soloProgress==null || note!=soloPainted || display!=soloDisplay)
        {
            CloseSoloMeter();
            soloPainted=note;
            soloDisplay=display;
            double scale=display.View.Fit(320,58);
            double y=Math.Min(display.Height*.31,Math.Max(76*scale,display.Height*.17));
            var panel=soloPanel=HudLayout.Place(hud,display.Width*.5,y,scale);
            var bg=new dc.h2d.Graphics(panel);
            FillRect(bg,-151,-25,302,50,0x10182A,.94);
            FillRect(bg,-151,-25,3,50,note.Accent,1);
            DrawDiamond(bg,-136,-11,4,note.Accent);
            OverlayText(panel,note.Action,-124,-22,0xFFF5DF,.65,note.Cost>0?162:258);
            if(note.Cost>0)
                OverlayText(panel,$"{note.Cost} 金币",92,-22,note.Accent,.61,105,true);
            OverlayText(panel,note.Note,-124,-1,0xC4D1E6,.53,264);
            FillRect(bg,-137,17,274,4,0x344661,1);
            soloProgress=new dc.h2d.Graphics(panel){x=-137,y=17};
            FillRect(soloProgress,0,0,274,4,note.Accent,1);
        }
        double progress=note.Fraction(soloHoldAt,now);
        soloProgress.visible=progress>0;
        // h2d.Object.sync (#1389) reuses the old absolute transform unless
        // posChanged is set. A proxy field write alone leaves the bar full.
        double width=progress>0?progress:1;
        if(soloProgress.scaleX!=width)
        {
            soloProgress.scaleX=width;
            soloProgress.posChanged=true;
        }
    }
}
