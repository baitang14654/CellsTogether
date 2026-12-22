using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private NetNode? rallyNet;
    private long nextLocalRally;
    private readonly long[] nextPeerRally=new long[5];
    private const int RallyCooldownMs=4200;

    private void ResetRallySessionIfNeeded(NetNode n)
    {
        if(rallyNet==n)return;
        rallyNet=n;
        nextLocalRally=0;
        System.Array.Clear(nextPeerRally);
    }

    // One deliberately optional rally notice; never opens a dialog on a
    // teammate's screen, changes anyone's position, or exposes new location data.
    private bool SendRallySignal()
    {
        if(_net is not {IsAlive:true,id:>0} n || !LobbySession._inActualRun || !n.HasRemote ||
            !TryGetCurrentVisibilityContext(out var map,out var branch))
        {MultiplayerUI.PushSystemMessage("目前没有可集合的队友。",4,1);return false;}
        if(IsRecoveryBarrierBlocking(n) || !MayMergeNativeWorld(n))
        {MultiplayerUI.PushSystemMessage("等世界恢复后再发集合信号。",4,1);return false;}
        ResetRallySessionIfNeeded(n);
        long now=Environment.TickCount64;
        if(now<nextLocalRally)return false;
        nextLocalRally=now+RallyCooldownMs;
        if(n.IsHost)
        {
            PublishRallySignal(n,n.id,map,branch);
        }
        else
        {
            SendCurrentTravelLocation(n,map,branch);
            n.SendTogether("rallyAsk|1");
        }
        return true;
    }

    private void PublishRallySignal(NetNode n,int player,string map,int branch)
    {
        if(!n.IsHost || player is <1 or >4 || !NativeWorldRecipe.Name(map,64) || branch<0)return;
        n.SendTogether($"rally|{player}|{map}|{branch}");
        ShowRallySignal(n,player,map,branch);
    }

    private bool ReceiveRallySignal(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("rallyAsk" or "rally"))return false;
        if(!LobbySession._inActualRun || IsRecoveryBarrierBlocking(n))return true;
        ResetRallySessionIfNeeded(n);
        if(n.IsHost)
        {
            long now=Environment.TickCount64;
            if(p[0]!="rallyAsk" || p.Length!=2 || p[1]!="1" || sender is <2 or >4 ||
                n.CombatPlayerLease(sender)==0 || now<nextPeerRally[sender] ||
                IsKnownPeerWorldDivergent(n,sender) ||
                !locations.TryGetValue(sender,out var place) || !place.Ready || now-place.Seen>2700)return true;
            nextPeerRally[sender]=now+RallyCooldownMs;
            PublishRallySignal(n,sender,place.Map,place.Branch);
            return true;
        }
        if(p[0]=="rally" && sender==1 && p.Length==4 && int.TryParse(p[1],out int id) && id is >=1 and <=4 &&
            NativeWorldRecipe.Name(p[2],64) && int.TryParse(p[3],out int remoteBranch) && remoteBranch>=0)
            ShowRallySignal(n,id,p[2],remoteBranch);
        return true;
    }

    private void ShowRallySignal(NetNode n,int player,string map,int branch)
    {
        string label;
        if(player==n.id)label=$"集合信号已发出：{TravelName(map)}";
        else
        {
            var name=n.TryGetRemoteUsername(player,out var raw)&&!string.IsNullOrWhiteSpace(raw)?
                TogetherRules.Clean(raw,14):player==1?"房主":$"队友 {player}";
            string where=TravelName(map);
            if(me!=null && TryGetCurrentVisibilityContext(out var localMap,out int localBranch) &&
                localMap==map && localBranch==branch && locations.TryGetValue(player,out var place) &&
                place.Map==map && place.Branch==branch && Environment.TickCount64-place.Seen<1900)
            {
                var dx=place.X-me.cx;
                var dy=place.Y-me.cy;
                string horizontal=dx<-4?"左":dx>4?"右":"";
                string vertical=dy<-3?"上":dy>3?"下":"";
                where+=horizontal.Length+vertical.Length==0?"，就在附近":$"，大致在你的{horizontal}{vertical}方";
            }
            label=$"{name} 发出集合信号（{where}）";
        }
        MultiplayerUI.PushSystemMessage(label,5.5,1);
#if TOGETHER_QA
        Qa6412RallyNotice(n,player,map,branch,label);
#endif
    }
}
