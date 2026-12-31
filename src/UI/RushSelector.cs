using dc.en.inter.door;
using dc.ui.sel;
using DeadCellsMultiplayerMod.PortableCore;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using Hashlink.Virtuals;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

public partial class LevelExitSync
{
    private sealed class PartySelector(NetNode net,BossSelector menu,RunLaunchDescriptor launch)
    {
        internal readonly NetNode Net=net;
        internal readonly BossSelector Menu=menu;
        internal readonly RushVotes Votes=new();
        internal readonly RushDraft Opening=new(launch.SessionId,launch.RunId,launch.Sequence,'X',"");
        internal RushDraft? Proposal;
        internal dc.ui.Confirmation? Dialog;
        internal Action? Release;
        internal long Until;
        internal bool Presenting;
        internal bool Host=>Net.IsHost;
        internal bool Current=>ReferenceEquals(Net,LobbySession.NetRef) && Net.IsAlive &&
            Opening.Matches(Host?RunLaunchCoordinator.GetCurrentHostDescriptor():
                RunLaunchCoordinator.GetCurrentRemoteDescriptor());
    }
    private (NetNode Net,DoorReceipt Receipt)? rushDoor;
    private PartySelector? rushPicker;

    private static string? RushBossName(object? raw)=>raw switch
    {
        virtual_boss_level_props_ v=>v.boss?.ToString(),
        HaxeProxyBase p=>p.ToVirtual<virtual_boss_level_props_>()?.boss?.ToString(),
        _=>null
    };

    private static bool ReadRushChoice(BossSelector sel,out string data)
    {
        data="";
        if(sel.pickedBoss is not {length:>0 and <=24} list || sel.bossEntry is not {} table)return false;
        var rows=new RushRow[list.length];
        for(int i=0;i<rows.Length;i++)
        {
            var raw=list.getDyn(i);
            var item=raw as virtual_idx_kind_state_ ?? (raw as HaxeProxyBase)?.ToVirtual<virtual_idx_kind_state_>();
            if(item==null)return false;
            var row=new RushRow(item.idx,item.kind?.ToString()??"",item.state);
            if(!row.Valid || row.Kind!=RushBossName(table.get(row.Index)) ||
               sel.isEntryLocked(row.Index) || sel.getSelectedState(row.Index)!=row.State)return false;
            rows[i]=row;
        }
        data=string.Join(",",rows);
        return RushDraft.TryRows(data,out _);
    }

    private static bool ApplyRushChoice(BossSelector sel,string data)
    {
        if(!RushDraft.TryRows(data,out var rows) || sel.bossEntry is not {} table ||
           sel.pickedBoss is not {length:0})return false;
        // Resolve every row locally before touching the native ordering list.
        // Never force unlock a DLC or a row absent from this installation.
        foreach(var row in rows)
            if(row.Kind!=RushBossName(table.get(row.Index)) || sel.isEntryLocked(row.Index))return false;
        foreach(var row in rows)sel.pickBoss(row.Index,row.State);
        return ReadRushChoice(sel,out var check) && check==data;
    }

    private void BeginRushChoice(BossSelector sel,BossRushDoor door)
    {
        if(door.bossRushType?.ToString()!="custom" ||
           LobbySession.NetRef is not {IsAlive:true,HasRemote:true} net)return;
        var launch=net.IsHost?RunLaunchCoordinator.GetCurrentHostDescriptor():RunLaunchCoordinator.GetCurrentRemoteDescriptor();
        if(launch is not {BossRush:true,Route:"custom"})return;
        var picker=rushPicker=new PartySelector(net,sel,launch);
        if(net.IsHost && (rushDoor is not {} gate || gate.Net!=net ||
           !RunLaunchCoordinator.AllRushPeersQueued(launch.Sequence,gate.Receipt,net) ||
           !picker.Votes.Capture(gate.Receipt,net.CombatPlayerLease)))
        {
            EndRushChoice(picker,"door receipt expired");
            return;
        }
        rushDoor=null;
        MultiplayerUI.PushSystemMessage(net.IsHost?"选择挑战顺序和强化状态，确认后交给队友核对。":
            "等待房主选择挑战阵容。收到后可确认或取消。",5,1);
    }

    private void EndRushChoice(PartySelector row,string reason,bool close=true,bool send=true)
    {
        if(rushPicker!=row)return;
        rushPicker=null;
        row.Release=null;
        if(send && row.Current)row.Net.SendRushDraft(row.Opening with {Step=row.Host?'X':'N'});
        if(row.Host && row.Current)LobbySession.CancelBossRushLaunchGate(reason);
        if(close && row.Dialog is {destroyed:false,closing:false} dialog)dialog.close();
        if(close && !row.Menu.destroyed)row.Menu.close();
        _log.Information("[RushSelector] Cancelled seq={Seq}: {Why}",row.Opening.Sequence,reason);
        MultiplayerUI.PushSystemMessage("本次挑战未开始。请确认阵容均已解锁，队友到齐后重新进门。",5,1);
    }

    private void ReleaseRushChoice(PartySelector row)
    {
        if(rushPicker!=row || row.Release is not {} release || row.Proposal is not {} proposal ||
           !row.Current || row.Menu.destroyed || !ReadRushChoice(row.Menu,out var data) || proposal.List!=data ||
           row.Host && !row.Votes.Live(row.Net.CombatPlayerLease))
        {EndRushChoice(row,"selection changed before launch");return;}
        rushPicker=null;
        row.Release=null;
        if(row.Host)row.Net.SendRushDraft(proposal with {Step='G'});
        _log.Information("[RushSelector] Release seq={Seq} route={Route}",proposal.Sequence,proposal.List);
        release(); // original #37935 closes this menu and launches the native door cinematic
    }

    private void AcceptRushChoice(PartySelector row,string data,Action native)
    {
        if(row!=rushPicker || row.Release!=null)return;
        if(!row.Current || row.Menu.destroyed || !ReadRushChoice(row.Menu,out var now) || now!=data ||
           !row.Host && row.Proposal?.List!=data)
        {EndRushChoice(row,"choice changed in confirmation");return;}
        row.Dialog=null;
        row.Release=native;
        row.Until=Environment.TickCount64+60000;
        var choice=row.Opening with {Step='P',List=data};
        row.Proposal=choice;
        row.Net.SendRushDraft(row.Host?choice:choice with {Step='Y'});
        MultiplayerUI.PushSystemMessage("等待全队确认挑战阵容…",5,1);
    }

    private void PollRushChoice(PartySelector row)
    {
        if(row!=rushPicker)return;
        if(!row.Current || row.Menu.destroyed || row.Host && !row.Votes.Live(row.Net.CombatPlayerLease) ||
           row.Until>0 && Environment.TickCount64>row.Until)
        {EndRushChoice(row,"selector expired or party changed");return;}
        while(row.Net.PollRushDraft(out var mail))
        {
            var packet=mail.Draft;
            if(packet.Room!=row.Opening.Room || packet.Run!=row.Opening.Run || packet.Sequence!=row.Opening.Sequence)continue;
            if(row.Host)
            {
                if(!row.Votes.Member(mail.Peer,mail.Lease))continue;
                if(packet.Step=='N'){EndRushChoice(row,"guest declined");return;}
                if(row.Proposal is {} offer && row.Votes.Accept(mail.Peer,mail.Lease,offer,packet))
                {ReleaseRushChoice(row);return;}
                continue;
            }
            if(packet.Step=='X'){EndRushChoice(row,"host cancelled",send:false);return;}
            if(packet.Step=='G' && row.Proposal is {} active && active.SameChoice(packet))
            {ReleaseRushChoice(row);return;}
            if(packet.Step!='P' || row.Proposal!=null)continue;
            if(!ApplyRushChoice(row.Menu,packet.List))
            {EndRushChoice(row,"unavailable or inconsistent rows");return;}
            row.Proposal=packet;
            row.Until=Environment.TickCount64+60000;
            row.Presenting=true;
            try{row.Menu.confirm();}
            finally{row.Presenting=false;}
            if(row.Dialog==null && row.Release==null)EndRushChoice(row,"confirmation not shown");
            return;
        }
    }

    private bool RushReadOnly(BossSelector sel)=>rushPicker is {} row && SameNativeProxy(sel,row.Menu) &&
        (!row.Host || row.Release!=null || row.Dialog is {destroyed:false,closing:false});

    private void InstallRushSelector()
    {
        Hook__BossSelector.__constructor__+=(orig,sel,door)=>
        {
            orig(sel,door);
            BeginRushChoice(sel,door);
        };
        Hook_BossSelector.postUpdate+=(orig,sel)=>
        {
            orig(sel);
            if(rushPicker is {} row && SameNativeProxy(sel,row.Menu))PollRushChoice(row);
        };
        Hook_BossSelector.onValidate+=(orig,sel)=>{if(!RushReadOnly(sel))orig(sel);};
        Hook_BossSelector.toggleAll+=(orig,sel)=>{if(!RushReadOnly(sel))orig(sel);};
        Hook_BossSelector.confirm+=(orig,sel)=>
        {
            if(!RushReadOnly(sel) || rushPicker?.Presenting==true)orig(sel);
        };
        Hook_GridSelector.close+=(orig,sel)=>
        {
            if(rushPicker is {} row && SameNativeProxy(sel,row.Menu))EndRushChoice(row,"back",close:false);
            orig(sel);
        };
        dc.ui.Hook__Confirmation.__constructor__+=(orig,dialog,from,msg,yes,no,a,b,sound)=>
        {
            if(rushPicker is not {} row || !SameNativeProxy(from,row.Menu))
            {orig(dialog,from,msg,yes,no,a,b,sound);return;}
            var sel=row.Menu;
            ReadRushChoice(sel,out var choice);
            row.Dialog=dialog;
            orig(dialog,from,msg,new HlAction(()=>AcceptRushChoice(row,choice,()=>yes.Invoke())),
                new HlAction(()=>
                {
                    row.Dialog=null;
                    no?.Invoke();
                    if(!row.Host)EndRushChoice(row,"declined");
                }),a,b,sound);
        };
        dc.ui.Hook_Confirmation.update+=(orig,dialog)=>
        {
            orig(dialog);
            if(rushPicker is {} row && SameNativeProxy(row.Dialog,dialog))PollRushChoice(row);
        };
    }
}
