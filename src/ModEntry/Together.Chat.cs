using dc.hxd;
using dc.ui;
using ModCore.Utilities;
using HaxeProxy.Runtime;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.UI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static readonly Dictionary<int,(string Message,long Until)> speech = [];
    private readonly Dictionary<int,long> lastChat = [];
    private string draft = "";
    private bool typing;
    private Text? inputLine;
    private bool localSpeech;
    private string localCaption="";
    private static string WithSpeech(int id,string name) =>
        speech.TryGetValue(id,out var b) && Environment.TickCount64 < b.Until
            ? b.Message + "\n" + name : name;

    private void ShowChat(NetNode net,int sender,string message)
    {
        if (message.Length == 0 || sender is < 1 or > PartyLimits.MaxPlayers) return;
        string name = sender == net.id ? LobbySession.Username :
            net.TryGetRemoteUsername(sender, out var username) ? username ?? "玩家" : $"玩家{sender}";
        name=net.PartyLabel(sender,name);
        string row = $"{TogetherRules.Clean(name,22)}：{message}";
        history.Append(row);
        ShowEmote(sender,name,message);
        MultiplayerUI.PushChatMessage(row);
        speech[sender] = (PlayerLabelBounds.Preview(message),Environment.TickCount64+5200);
#if TOGETHER_QA
        BurstShown(sender,message);
#endif
        if (sender == net.id && me != null)
        {
            localSpeech = true;
            _ghost?.SetLabel(me,WithSpeech(sender,name));
        }
    }

    private void RelayChat(NetNode net,int sender,string message)
    {
        message = TogetherRules.Clean(message);
        if (message == "" || (lastChat.TryGetValue(sender,out long t) && Environment.TickCount64-t < 400)) return;
        lastChat[sender] = Environment.TickCount64;
        net.SendTogether($"say|{sender}|{message}");
        ShowChat(net,sender,message);
    }

    // A long key press must not consent to a new invitation, skip a
    // second scene, or defer a different scroll due to keyboard repeat.
    private int heldCoopKeys;

    private bool ChatInput(Event e)
    {
        var net = _net;
        if(e.kind.Index==EventKind.Indexes.EFocusLost)heldCoopKeys=0;
        int bit=e.keyCode is >=116 and <=119 ? 1<<(e.keyCode-116) : 0;
        if(e.kind.Index==EventKind.Indexes.EKeyUp)heldCoopKeys&=~bit;
        if (me == null || net?.IsAlive != true || net.id < 1 || HUD.Class.ME?.root == null) return false;
        if(bit!=0 && e.kind.Index==EventKind.Indexes.EKeyDown)
        {
            if((heldCoopKeys&bit)!=0)return false;
            heldCoopKeys|=bit;
        }
        if (e.kind.Index == EventKind.Indexes.EKeyDown && HandleSignalKey(e.keyCode))
        {
            e.cancel = true;
            return true;
        }
        if (e.kind.Index == EventKind.Indexes.EKeyDown && e.keyCode == 13)
        {
            if (!typing && (choice != null || IsCameraCycleTextInputBlocked())) return false;
            if (typing)
            {
                var message = TogetherRules.Clean(draft);
                if (message != "")
                {
                    if (net.IsHost) RelayChat(net,net.id,message);
                    else net.SendTogether("chat|"+message);
                }
            }
            CloseSignalWheel();
            history.Latest();
            typing = !typing;
            MultiplayerModUI.Connection.ConnectionUI.SetHxdTextInput(typing);
            draft = "";
            e.cancel = true;
            return true;
        }
        if (!typing) return false;
        if (e.kind.Index == EventKind.Indexes.ETextInput)
        {
            int c = e.charCode;
            if (c >= 32 && System.Text.Rune.IsValid(c) && draft.Length < 80)
                draft += char.ConvertFromUtf32(c);
        }
        else if (e.kind.Index == EventKind.Indexes.EKeyDown)
        {
            if (e.keyCode == 27) { MultiplayerModUI.Connection.ConnectionUI.SetHxdTextInput(false); typing = false; draft = ""; }
            if (e.keyCode == 8 && draft.Length > 0)
                draft = draft[..^(char.IsLowSurrogate(draft[^1]) && draft.Length > 1 ? 2 : 1)];
            if (e.keyCode == 86 && Key.Class.isDown(17))
                draft = TogetherRules.Clean(draft + ClipboardHelper.TryGetClipboardText());
        }
        else return false;
        e.cancel = true;
        return true;
    }

    private void TickChat(NetNode net)
    {
        EnsureCameraSpectateTextInputHook();
        if (localSpeech && (!speech.TryGetValue(net.id,out var b) || Environment.TickCount64 >= b.Until))
        {
            localSpeech=false;
            localCaption="";
        }
        if(!localSpeech && me!=null && _ghost!=null)
        {
            var caption=net.PartyLabel(net.id,LobbySession.Username);
            if(localCaption!=caption)_ghost.SetLabel(me,localCaption=caption);
        }
        TickChatReactions();
        UpdateChatOverlay();
        TickSignalMarkers(net);
        if (!typing) { if (inputLine != null) inputLine.visible = false; return; }
        if (!_localFakeDead) me?.lockControlsF(2);
        var root = historyRoot;
        if (root == null) return;
        if (inputLine?.parent != root)
        {
            inputLine = dc.Assets.Class.makeText("".AsHaxeString(),0xFFE870,false,root);
            inputLine.x = 10; inputLine.y = 144;
            visibleDraft=null;
        }
        inputLine.visible=true;
        if(visibleDraft==draft)return;
        visibleDraft=draft;
        string text="队伍  "+TogetherRules.Clean(draft)+"_";
        inputLine.set_text(text.AsHaxeString());
        HudLayout.Fit(inputLine,historyWidth-20,21);
        // Keep the cursor visible without turning a long draft into tiny
        // text. Only the preview scrolls. Sending still uses the full draft.
        if(inputLine.textHeight*inputLine.scaleY<16)
        {
            int[] starts=System.Globalization.StringInfo.ParseCombiningCharacters(text);
            if(starts.Length<=1)return;
            int first=1,last=starts.Length-1;
            while(first<last)
            {
                int middle=(first+last)/2;
                inputLine.set_text(("…"+text[starts[middle]..]).AsHaxeString());
                if(HudLayout.Fit(inputLine,historyWidth-20,19)>=17)last=middle;
                else first=middle+1;
            }
            inputLine.set_text(("…"+text[starts[first]..]).AsHaxeString());
            HudLayout.Fit(inputLine,historyWidth-20,19);
        }
    }
}
