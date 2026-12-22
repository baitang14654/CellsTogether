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
    private static string WithSpeech(int id,string name) =>
        speech.TryGetValue(id,out var b) && Environment.TickCount64 < b.Until
            ? b.Message + "\n" + name : name;

    private void ShowChat(NetNode net,int sender,string message)
    {
        if (message.Length == 0 || sender is < 1 or > 4) return;
        string name = sender == net.id ? LobbySession.Username :
            net.TryGetRemoteUsername(sender, out var username) ? username ?? "玩家" : $"玩家{sender}";
        MultiplayerUI.PushSystemMessage($"{TogetherRules.Clean(name,22)}：{message}", 14, 1);
        speech[sender] = (message,Environment.TickCount64+5200);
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

    private bool ChatInput(Event e)
    {
        var net = _net;
        if (me == null || net?.IsAlive != true || net.id < 1 || HUD.Class.ME?.root == null) return false;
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
            localSpeech = false;
            if (me != null) _ghost?.SetLabel(me,LobbySession.Username);
        }
        if (!typing) { if (inputLine != null) inputLine.visible = false; return; }
        if (!_localFakeDead) me?.lockControlsF(2);
        var root = HUD.Class.ME?.root;
        if (root == null) return;
        if (inputLine?.parent != root)
        {
            inputLine = dc.Assets.Class.makeText("".AsHaxeString(),0xFFE870,false,root);
            inputLine.x = 14; inputLine.y = 70;
        }
        inputLine.visible = true;
        inputLine.set_text(("队伍  "+TogetherRules.Clean(draft)+"▏").AsHaxeString());
    }
}
