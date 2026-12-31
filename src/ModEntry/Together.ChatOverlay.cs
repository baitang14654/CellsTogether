using dc.h2d;
using dc.ui;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly ChatLog history = new();
    private int shownRevision = -1;
    private double historyWidth = 384;
    private double historyScale = 1;
    private const int HistoryTop = 49;
    private int HistoryHeight => ChatEmotes.Count>0 ? 211 : 172;
    internal static double ChatHistoryBottom =>
        Instance is {typing:true,historyRoot.parent:not null} menu
            ? (HistoryTop + menu.HistoryHeight) * menu.historyScale : 0;
    private DisplayStamp chatDisplay;
    private string? visibleDraft;
    private dc.h2d.Object? historyRoot, wheel;
    private long wheelUntil, wheelKeyAfter;
    private bool wheelRequested;

    private bool HandleSignalKey(int key)
    {
        if (typing && key is 33 or 34)
        {
            history.Page(key == 33 ? 1 : -1);
            return true;
        }
        if (typing || !LobbySession._inActualRun) return false;
        if (key == 116) return AcceptCollectorFinale() || RequestArenaJoin(false) || AcceptGathering() || AcceptArenaInvite() ||
            MultiplayerModUI.LevelExit.LevelExitSync.Active?.AcceptExit()==true;
        if (key == 119) return AcceptWatch();
        if (key == 118) return HoldForLater();
        if (key == 117)
        {
            if (Environment.TickCount64 < wheelKeyAfter) return true;
            if (LocalMenuOpen || choice != null || IsCameraCycleTextInputBlocked() ||
                !TravelReady && !DownedWorldReady) return false;
            wheelKeyAfter = Environment.TickCount64 + 350;
            if (wheelRequested || wheel != null) CloseSignalWheel();
            else
            {
                wheelRequested = true;
                wheelUntil = Environment.TickCount64 + 5500;
            }
            return true;
        }
        if (!wheelRequested && wheel == null) return false;
        if (key is >=49 and <=54)
        {
            ChooseSignal((QuickSignal)(key-48));
            return true;
        }
        if (key != 27) return false;
        CloseSignalWheel();
        return true;
    }

    private void ChooseSignal(QuickSignal signal)
    {
        if (wheel == null && !wheelRequested) return;
        CloseSignalWheel();
        SendRallySignal(signal);
    }

    private void CloseSignalWheel()
    {
        wheelRequested = false;
        if (wheel != null)
        {
            try { wheel.remove(); } catch { }
            wheel = null;
        }
    }

    private void CloseHistory()
    {
        if (historyRoot == null) return;
        try { historyRoot.remove(); } catch { }
        historyRoot = null;
        shownRevision = -1;
    }

    private void ClearChatOverlay()
    {
        CloseSignalWheel();
        CloseHistory();
        ClearChatImages();
        ClearSignalMarkers();
        heldCoopKeys=0;
        history.Clear();
        draft = "";
        if (typing)
        {
            typing = false;
            try { MultiplayerModUI.Connection.ConnectionUI.SetHxdTextInput(false); } catch { }
        }
        try { inputLine?.remove(); } catch { }
        inputLine = null;
        localSpeech = false;
        localCaption = "";
    }

    private static void OverlayText(dc.h2d.Object parent, string label, double x, double y,
        int color, double scale, double width, bool centered = false)
    {
        var text = dc.Assets.Class.makeText(label.AsHaxeString(),color,false,parent);
        HudLayout.Fit(text,width,scale*35);
        text.x = x - (centered ? SafeTextWidth(text,label)*.5 : 0);
        text.y = y;
    }

    private void UpdateChatOverlay()
    {
        if (!typing) CloseHistory();
        if (wheel == null && !wheelRequested && !typing) return;
        var hud = HUD.Class.ME?.root;
        if (hud?.getScene() is not {} scene) { CloseSignalWheel(); CloseHistory(); return; }
        var display=DisplayStamp.Read(scene);
        if(!display.Valid)return;
        if(display!=chatDisplay)
        {
            chatDisplay=display;
            if(wheel!=null){CloseSignalWheel();wheelRequested=true;}
            CloseHistory();
        }
        double scale=display.View.Fit(320,typing?278:225);
        if (!typing)
        {
            if (LocalMenuOpen || choice != null || Environment.TickCount64 >= wheelUntil ||
                !TravelReady && !DownedWorldReady || wheel != null && wheel.parent != hud)
            {
                CloseSignalWheel();
                return;
            }
            if (wheel != null) return;
            wheelRequested = false;
            var panel=wheel=HudLayout.Place(hud,display.Width*.5,display.Height*.5,scale);
            var background = new Graphics(panel);
            FillRect(background,-45,-22,90,44,0x070A12,.94);
            DrawDiamond(background,0,-10,4,0xF6D78C);
            OverlayText(panel,"F6  关闭",0,-4,0xF6D78C,.48,74,true);
            string? route = !_localFakeDead && me!=null ? NearbyRoute(me._level,me.cx,me.cy) : null;
            for (int i=0; i<6; i++)
            {
                var signal = (QuickSignal)(i+1);
                double angle = Math.PI*i/3-Math.PI/2;
                double x = Math.Cos(angle)*118;
                double y = Math.Sin(angle)*84;
                int accent = SignalMarker.Tint(signal);
                var label = signal.WheelLabel(_localFakeDead,route!=null);
                AddInteractivePillButton(panel,x-46,y-18,92,36,$"{i+1}  {label}",
                    0x171F32,0x394B73,accent,accent,.57,()=>ChooseSignal(signal));
            }
            return;
        }
        CloseSignalWheel();
        double width=Math.Clamp(display.Width/scale*.57,300,496);
        if (historyRoot?.parent == hud && shownRevision == history.Revision && historyWidth == width && historyScale == scale) return;
        CloseHistory();
        historyScale=scale;
        var root=historyRoot=HudLayout.Place(hud,12*scale,HistoryTop*scale,scale);
        historyWidth = width;
        var box = new Graphics(root);
        double height=HistoryHeight;
        FillRect(box,0,0,width,height,0x0C1423,.92);
        FillRect(box,0,0,2,height,0xCEA258,1);
        if(ChatEmotes.Count>0)DrawEmotePicker(root,width);
        FillRect(box,8,141,width-16,1,0x505970,.92);
        string header = history.Offset>0 ? $"历史 · 早 {history.Offset} 行" : "队伍记录";
        OverlayText(root,header+"     PgUp / PgDn 翻页",10,5,0xF5D276,.49,width-20);
        int row = 0;
        foreach(var message in history.Visible())
        {
            bool image=EmotePack.Suffix(message) is {} key && ChatEmotes.TryGetValue(key,out var item) &&
                DrawChatEmote(root,item,width-20,38+19*row,18);
            OverlayText(root,message,10,25+19*row++,0xDDE9FB,.50,width-(image?44:20));
        }
        if (row==0) OverlayText(root,"输入消息后按回车发送",10,25,0xA5B5C9,.5,width-20);
        // Keep the text cursor in front of the newly rebuilt history panel.
        if (inputLine != null) { inputLine.remove(); inputLine = null; }
        shownRevision = history.Revision;
    }
}
