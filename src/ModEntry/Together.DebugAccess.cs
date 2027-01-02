using dc.ui.pause;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record PendingDebug(NetNode Room,long Until,long Number,long Grant,int Tab,string Value,string Scope);
    private PendingDebug? pendingDebug;
    private long nextDebugGrantPulse,debugSerial;
    private bool debugWasVisible;

    private bool SetDebugAccess(NetNode n,int peer,long lease,bool allowed)
    {
        if(_net!=n || !n.IsAlive || !n.IsHost || !LobbySession._inActualRun ||
           n.DebugAccess.Change(true,peer,actorEpoch,lease,n.CombatPlayerLease(peer),allowed,
               Environment.TickCount64) is not {} line)return false;
        n.SendTogetherTo(peer,line);
        pauseUiRebuildRequested=true;
        Logger.Information("[Together][Debug] peer={Peer} enabled={Enabled}",peer,allowed);
        return true;
    }

    private void TickDebugAccess(NetNode n,long now)
    {
        if(n.IsHost && now>=nextDebugGrantPulse)
        {
            nextDebugGrantPulse=now+450;
            for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                if(n.DebugAccess.Refresh(peer,actorEpoch,n.CombatPlayerLease(peer),now) is {} line)
                    n.SendTogetherTo(peer,line);
        }
        if(pendingDebug is {} a && (a.Room!=n || now>=a.Until || a.Scope!=CurrentWorldScope || !CanOpenDebugControls(n)))
            pendingDebug=null;
        bool visible=CanOpenDebugControls(n);
        if(visible==debugWasVisible)return;
        debugWasVisible=visible;
        if(!visible){debugPanelExpanded=false;debugConfirmMap=null;debugActionTab=0;}
        pauseUiRebuildRequested=true;
    }

    private void BuildDebugAccess(dc.h2d.Object drawer,DefaultPause ui,NetNode n)
    {
        var bg=new dc.h2d.Graphics(drawer);
        DrawGothicPanel(bg,372,75+PartyLimits.MaxGuests*38,30,accentColor:0xE3B254);
        void Caption(string text,double x,double y,double w,int color)
        {
            var label=dc.Assets.Class.makeText(text.AsHaxeString(),color,false,drawer);
            HudLayout.CenterLine(label,x,y,w,28,20,0,false);
        }
        Caption("DEBUG · 本局管理员",12,1,213,0xFFE494);
        AddPauseButton(drawer,246,4,114,22,"返回地图",0x253048,0x364868,0x6D8199,0xE2EBFF,.53,
            ()=>{debugActionTab=0;pauseUiRebuildRequested=true;});
        Caption("仅本次连接有效，房主可以随时撤销",10,36,352,0xC4D9F2);
        for(int i=2;i<=PartyLimits.MaxPlayers;i++)
        {
            int peer=i;
            long lease=n.CombatPlayerLease(peer);
            bool allowed=n.DebugAccess.Allowed(true,peer,actorEpoch,lease,Environment.TickCount64);
            string name=lease<=0?$"P{peer} · 未连接":n.PartyLabel(peer,"队友",showSeat:true);
            double y=69+(peer-2)*38;
            Caption(name,14,y,206,lease>0?0xF6E3BB:0x8FA2C2);
            if(lease<=0)continue;
            var control=AddPauseButton(drawer,224,y,136,28,allowed?"撤销 DEBUG":"授予 DEBUG",
                allowed?0x492331:0x163B3B,0x364868,allowed?0xD58878:0x629E93,0xFCEECF,.55,()=>
                {
                    if(ui!=travelMenu || ui.destroyed || ui.shouldClose || debugActionTab!=4)return;
                    SetDebugAccess(n,peer,lease,!allowed);
                });
#if TOGETHER_QA
            Qa651UiControl("debug-admin-"+peer,control);
#endif
        }
    }

    private static bool ValidDebugAction(int tab,string value)=>
        tab==0 ? IsValidDebugWarpTarget(value) : tab is >=1 and <=3 && DebugActions[tab-1].Any(row=>row.Id==value);

    private bool RequestDebugAction(NetNode n,int tab,string value)
    {
        long now=Environment.TickCount64;
        if(n!=_net || n.IsHost || !CanExecuteDebugWarp(n) || !ValidDebugAction(tab,value) ||
           pendingDebug is {Until:var until} && now<until || CurrentWorldScope is not {Length:>0} scope)return false;
        long grant=n.DebugAccess.Revision(n.id);
        var a=pendingDebug=new(n,now+4200,++debugSerial,grant,tab,value,scope);
        n.SendTogether(FormattableString.Invariant($"debugask|{actorEpoch}|{n.id}|{grant}|{a.Number}|{tab}|{value}|{scope}"));
        return true;
    }

    private static bool SharedDebugSpawn(int tab,string id)=>tab==1 ||
        tab==2 && id is not ("brutality" or "tactics" or "survival");

    private bool ReceiveDebugAccess(NetNode n,int sender,string[] p)
    {
        long now=Environment.TickCount64;
        if(p[0]=="debuggrant")
        {
            var prior=CanOpenDebugControls(n);
            if(n.DebugAccess.Receive(p,n.IsHost,sender,n.id,actorEpoch,n.CombatPlayerLease(1),now) &&
               CanOpenDebugControls(n)!=prior)
            {
                bool enabled=!prior;
                if(!enabled){debugPanelExpanded=false;debugConfirmMap=null;pendingDebug=null;}
                pauseUiRebuildRequested=true;
                if(ModCore.Modules.GetText.Instance!=null)
                    MultiplayerUI.PushSystemMessage(enabled?"房主已授予你 DEBUG 权限，可从暂停菜单打开。":"房主已撤销你的 DEBUG 权限。",4);
            }
            return true;
        }
        if(p[0] is not ("debugask" or "debugok" or "debugworld"))return false;
        if(p.Length!=8 || !DebugPermissions.Number(p[1],out long run) || actorEpoch!=run ||
           !int.TryParse(p[2],out int peer) || peer is <2 or >PartyLimits.MaxPlayers ||
           !DebugPermissions.Number(p[3],out long revision) || !DebugPermissions.Number(p[4],out long serial) ||
           !int.TryParse(p[5],out int tab) || tab is <0 or >3 || p[6].Length is <1 or >64 ||
           !MayMergeNativeWorld(n) || IsRemoteKingTransitionActive || !LobbySession._inActualRun)return true;
        string value=p[6],scope=p[7];
        if(n.IsHost)
        {
            if(p[0]!="debugask" || sender!=peer || !n.DebugAccess.Allowed(true,peer,run,n.CombatPlayerLease(peer),now) ||
               !ValidDebugAction(tab,value) || !TryGetAuthorityPeer(n,peer,out var world,out int x,out int y,false) ||
               !CoopWorldScope.Matches(FingerprintScope(world),scope) || IsKnownPeerWorldDivergent(n,peer) ||
               !n.DebugAccess.Approve(peer,run,n.CombatPlayerLease(peer),revision,serial,now))return true;
            if(tab==0 && !FreeRoutes)
            {
                if(CanExecuteDebugWarp(n))
                {
                    SendApproval();
                    ExecuteDebugWarp(value);
                }
                return true;
            }
            if(SharedDebugSpawn(tab,value))
            {
                if(assignments[peer] is not {} seat || !ConfirmedSeatMember(n,seat,peer) || !seat.World.SameGrid(world))return true;
                if(seat.Owner==1)
                {
                    if(scope!=CurrentWorldScope || !PerformDebugNativeAction(tab,value,(x,y)))return true;
                }
                else if(ConfirmedSeatMember(n,seat,seat.Owner))
                {
                    long order=n.DebugAccess.NextWorldOrder();
                    n.SendTogetherTo(seat.Owner,FormattableString.Invariant(
                        $"debugworld|{run}|{peer}|{seat.Epoch}|{order}|{tab}|{value}|{scope}"));
                }
                else return true;
                SendApproval();
                return true;
            }
            SendApproval();
            void SendApproval()=>n.SendTogetherTo(peer,FormattableString.Invariant($"debugok|{run}|{peer}|{revision}|{serial}|{tab}|{value}|{scope}"));
            return true;
        }
        if(sender!=1 || !CoopWorldScope.Matches(CurrentWorldScope,scope) || !ValidDebugAction(tab,value))return true;
        if(p[0]=="debugworld")
        {
            if(!SharedDebugSpawn(tab,value) || !n.DrivesCombat || n.LocalSeat is not {Delegated:true} seat ||
               seat.Owner!=n.id || seat.Epoch!=revision || !seat.Contains(peer) ||
               me==null || !seat.World.SameGrid(CurrentNativeWorld(me._level)) || now-lastSeatAt>3200)return true;
            int x,y;
            if(n.id==peer){x=me.cx;y=me.cy;}
            else if(!TryGetAuthorityPeer(n,peer,out _,out x,out y,false))return true;
            if(n.DebugAccess.AcceptWorldOrder(serial))PerformDebugNativeAction(tab,value,(x,y));
            return true;
        }
        if(p[0]!="debugok" || peer!=n.id || pendingDebug is not {} a || a.Room!=n || a.Number!=serial ||
           a.Grant!=revision || a.Scope!=scope || a.Tab!=tab || a.Value!=value || now>=a.Until ||
           n.DebugAccess.Revision(peer)!=revision || !CanExecuteDebugWarp(n))return true;
        pendingDebug=null;
        if(tab==0)
        {
            if(FreeRoutes)PerformDebugWarp(value);
        }
        else if(!SharedDebugSpawn(tab,value))PerformDebugNativeAction(tab,value);
        return true;
    }
}
