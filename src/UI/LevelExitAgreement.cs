using System.Diagnostics;
using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;

public partial class LevelExitSync
{
    private Entity? _pressedDoor;
    // A native exit can change its destination while the group is deciding.
    // Bind the token to what was selected, including the tile sent in EXITREADY.
    private (int X,int Y,string Kind,string To) _pressSite;
    private static (int X,int Y,string Kind,string To) ExitSite(Entity target) =>
        (target.cx,target.cy,target.GetType().Name,ResolveExitDestinationLevelId(target));

    private bool SameSelection(Entity? target) =>
        target is {destroyed:false} && SameNativeProxy(_pressedDoor,target) && _pressSite==ExitSite(target);

    private long _pressToken, _pressRoom, _pressSeat, _readyOrder;
    private long _pressAt;
    private (Entity Door,double X,double Y,long Until,int Inviter,long Anchor)? _shortcut;
    private CombatSeat? _lastSharedGrid;

#if TOGETHER_QA
    internal bool QaBoatPress(dc.en.inter.exit.FisherBarqueExit target,bool local) =>
        local ? _localPressed && SameNativeProxy(_pressedDoor,target) :
        _playerStates.TryGetValue(2,out var other) && other.Pressed && other.InsideCircle &&
        other.DoorCx==target.cx && other.DoorCy==target.cy &&
        other.Consent.Kind==target.GetType().Name && other.Consent.To==ResolveExitDestinationLevelId(target) &&
        other.Consent.Token>0;

    internal bool QaBoatCancelled(bool local) => local ? !_localPressed && _pressToken==0 :
        _playerStates.TryGetValue(2,out var other) && !other.Pressed && other.Consent.Valid && other.Consent.Token==0;

    internal string QaBoatState(dc.en.inter.exit.FisherBarqueExit target) =>
        $"tracked={_exitTargetCandidates.Any(t=>SameNativeProxy(t,target))} available={IsAvailableExitTarget(target)} " +
        $"nearest={_lastNearestExit?.GetType().Name} inside={_localInsideCircle} pressed={_localPressed} " +
        $"target={target.cx},{target.cy} remote={(_playerStates.TryGetValue(2,out var s)?s.Pressed:false)}";
#endif

    private void ClearPress()
    {
        _localPressed=false;
        _shortcut=null;
        _pressedDoor=null;
        _pressSite=default;
        _pendingSpecialExit=null;
        _pressToken=_pressRoom=_pressSeat=_pressAt=0;
        _clientAwaitingCommitSinceTicks=0;
    }

    private bool RecordPress(NetNode n,Entity target,PlayerExitState? invitation=null)
    {
        bool shortcut=invitation!=null;
        if(ModEntry.Instance is not {} mod || !mod.CanAnswerDoor(n) || IsTransitionInProgress ||
           ModEntry.IsLocalPlayerDowned() || IsInBossFight())return false;
        bool changed=!_localPressed || !SameSelection(target) || shortcut!=_shortcut.HasValue;
        if(changed)
        {
            ClearPress();
            _pressedDoor=target;
            _pressSite=ExitSite(target);
            _pressAt=Environment.TickCount64;
            _pressToken=System.Random.Shared.NextInt64(1,long.MaxValue);
            if(shortcut && ModEntry.me is {} hero)
                _shortcut=(target,hero.cx+hero.xr,hero.cy+hero.yr,_pressAt+20000,invitation!.UserId,invitation.Consent.Token);
        }
        _localPressed=true;
        _localDoorKey=BuildDoorKey(target.cx,target.cy);
        _localDoorCx=target.cx;
        _localDoorCy=target.cy;
        _localDoorOutOfGame=SafeRead(()=>target.isOutOfGame,false);
        _localDoorOnScreen=SafeRead(()=>target.isOnScreen,false);
        _localInsideCircle=true;
        UpdateLocalPlayerState(n,forceSend:changed);
        if(changed && n.HasRemote)
        {
            string name=ResolveExitDestinationName(target);
            if(!string.IsNullOrWhiteSpace(name))
                MultiplayerUI.PushSystemMessage(shortcut?$"已同意前往{name}，移动可取消。":$"准备前往{name}，离开光圈可取消。",4,1);
        }
        return true;
    }

    private DoorConsent CurrentConsent(NetNode n)
    {
        if(ModEntry.Instance is not {} entry)return default;
        var group=entry.DoorGroup(n);
        if(group!=null)_lastSharedGrid=group;
        if(_localPressed && _pressedDoor is {destroyed:false} target && _localInsideCircle)
        {
            if(!SameSelection(target))return default;
            if(_pressSeat==0 && group!=null)
            {
                _pressRoom=entry.PassageRoom;
                _pressSeat=group.Epoch;
            }
            if(_pressRoom==entry.PassageRoom && _pressSeat>0)
                return new(_pressRoom,_pressSeat,++_readyOrder,_pressToken,_shortcut.HasValue,
                    _pressSite.Kind,_pressSite.To,_shortcut?.Anchor??0);
            return default;
        }
        return group==null ? default : new(entry.PassageRoom,group.Epoch,++_readyOrder,0,false,"","");
    }

    private static bool SupportsShortcut(Entity? target) =>
        target is Exit and not (dc.en.inter.exit.FisherBarqueExit or dc.en.inter.exit.RichterCastleExit or
            dc.en.inter.exit.RockDoorWithCultistStatues) && IsAvailableExitTarget(target) &&
        ResolveExitDestinationLevelId(target) is not ("" or "PrisonStart" or "Challenge");

    private static bool ValidForShortcut(Hero hero,NetNode n) =>
        ModEntry.Instance is {FreeRoutes:false} entry && entry.CanAnswerDoor(n) && !ModEntry.IsLocalPlayerDowned() &&
        !IsInBossFight() && !hero.inCombat() && !hero.inDanger();

    private bool ShortcutLocked(Hero? hero) =>
        _shortcut.HasValue && (hero==null || hero.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null));

    private bool FreshRemotePress(PlayerExitState s,NetNode n,CombatSeat group,ModEntry entry) =>
        s.UserId!=n.id && s.Pressed && s.InsideCircle && !IsPlayerDownedForExit(s.UserId,n.id) &&
        s.Consent.Room==entry.PassageRoom && s.Consent.Seat==group.Epoch && s.Consent.Token>0 &&
        s.LevelId==group.World.Map && entry.DoorParticipant(n,group,s.UserId) &&
        DoorConsent.Fresh(Environment.TickCount64-s.Received);

    private bool InvitationWithdrawn(NetNode n,int inviter,long anchor)
    {
        // During a real transition the host ceases to announce the source
        // door. Silence is not a cancellation. A new decision still needs
        // both original tokens, and moving or opening a menu revokes ours.
        var entry=ModEntry.Instance;
        if(entry==null || entry.PassageRoom!=_pressRoom || !n.HasRemote)return true;
        if(!_playerStates.TryGetValue(inviter,out var state))return n.IsHost;
        if(state.Consent.Room!=_pressRoom || state.Consent.Seat!=_pressSeat ||
           state.Consent.Token!=anchor || state.Consent.Shortcut)return true;
        return n.IsHost && (entry.DoorGroup(n) is not {} g || !FreshRemotePress(state,n,g,entry));
    }

    internal bool AcceptExit()
    {
        if(LobbySession.NetRef is not {IsAlive:true} n || IsTransitionInProgress ||
           ModEntry.me is not {destroyed:false,_level:{destroyed:false} level} hero ||
           ModEntry.Instance is not {} entry || entry.DoorGroup(n) is not {} group || _localPressed ||
           !ValidForShortcut(hero,n) || hero.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null))return false;
        Entity? offer=null;
        PlayerExitState? invitation=null;
        foreach(var state in _playerStates.Values)
        {
            if(state.Consent.Shortcut || !FreshRemotePress(state,n,group,entry))continue;
            var target=FindExitTargetByCoordinates(level,state.DoorCx,state.DoorCy,state.Consent.To);
            if(target==null || !SupportsShortcut(target) || target.GetType().Name!=state.Consent.Kind ||
               ResolveExitDestinationLevelId(target)!=state.Consent.To)continue;
            if(offer!=null && !SameNativeProxy(offer,target))
            {
                MultiplayerUI.PushSystemMessage("队友选择了不同的出口，请到想走的门前确认。",4,1);
                return true;
            }
            offer=target;
            if(invitation==null || state.UserId<invitation.UserId)invitation=state;
        }
        return offer!=null && invitation!=null && RecordPress(n,offer,invitation);
    }

    private bool KeepShortcut(NetNode n,Hero hero,Level? level,out Entity? target)
    {
        target=null;
        if(_shortcut is not {} a)return false;
        // The guest checks this before reading the host receipt for this frame.
        // A temporary input lock can delay application but isn't a withdrawal.
        bool committed=_pendingNativeSeedExit is {} wait && wait.Net==n && MatchesPress(n,wait.Commit);
        if(!_localPressed || level==null || !IsTrackedExitTargetCandidate(level,a.Door) ||
           !SupportsShortcut(a.Door) || !ValidForShortcut(hero,n) ||
           System.Math.Abs(hero.cx+hero.xr-a.X)>1.5 || System.Math.Abs(hero.cy+hero.yr-a.Y)>1.5 ||
           !committed && (Environment.TickCount64>a.Until ||
             InvitationWithdrawn(n,a.Inviter,a.Anchor)))
        {
            ClearPress();
            if(!IsTransitionInProgress)MultiplayerUI.PushSystemMessage("已取消出口集合。",3,1);
            return false;
        }
        target=a.Door;
        return true;
    }

    private void MaintainPress(NetNode net,Entity? nearest,bool inside)
    {
        if(!_localPressed || IsTransitionInProgress)return;
        var entry=ModEntry.Instance;
        if(entry==null || !entry.CanAnswerDoor(net) || ModEntry.IsLocalPlayerDowned() || !inside ||
           !SameSelection(nearest) || !IsSupportedExitTarget(nearest) ||
           _pressSeat>0 && (_pressRoom!=entry.PassageRoom ||
               entry.DoorGroup(net) is {} group && _pressSeat!=group.Epoch))
        {
            ClearPress();
            MarkExitUiStateDirty();
        }
    }

    private void ExpireDoorRequests(NetNode net)
    {
        foreach(var state in _playerStates.Values)
        {
            if(state.UserId==net.id || !state.Pressed ||
               DoorConsent.Fresh(Environment.TickCount64-state.Received))continue;
            state.Pressed=false;
            state.InsideCircle=false;
            MarkExitUiStateDirty();
        }
    }

    private bool CanCommit(NetNode n,Entity target,out DoorReceipt result)
    {
        result=default;
        if(ModEntry.Instance is not {} mod || !mod.CanAnswerDoor(n) || IsInBossFight() ||
           ShortcutLocked(ModEntry.me))return false;
        bool down=ModEntry.IsLocalPlayerDowned();
        if(!down && (!_localPressed || !_localInsideCircle || !SameSelection(target)))return false;
        if(!n.HasRemote)return !down;
        if(mod.DoorGroup(n) is not {} g)return false;
        if(!down && (_pressSeat!=g.Epoch || _pressRoom!=mod.PassageRoom || _pressToken<=0))return false;
        Span<long> tokens=stackalloc long[PartyLimits.Slots];
        tokens.Clear();
        tokens[1]=down?-1:_pressToken;
        Span<long> anchors=stackalloc long[PartyLimits.Slots];
        anchors.Clear();
        anchors[1]=down?0:_shortcut?.Anchor??0;
        string kind=target.GetType().Name;
        string dest=ResolveExitDestinationLevelId(target);
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(n.CombatPlayerLease(id)==0)continue;
            if(!g.Contains(id) && mod.FreeRoutes && target is not (BossRushDoor or HomonFountain or TopLighthouseGetAway))continue;
            if(!mod.DoorParticipant(n,g,id))return false;
            if(IsPlayerDownedForExit(id,n.id)){tokens[id]=-1;continue;}
            if(!_playerStates.TryGetValue(id,out var s) || !FreshRemotePress(s,n,g,mod) ||
               s.DoorCx!=target.cx || s.DoorCy!=target.cy || !s.Consent.Matches(mod.PassageRoom,g.Epoch,kind,dest) ||
               s.Consent.Shortcut && !SupportsShortcut(target))return false;
            tokens[id]=s.Consent.Token;
            anchors[id]=s.Consent.Anchor;
        }
        result=DoorReceipt.Create(mod.PassageRoom,g.Epoch,kind,tokens);
        return result.Valid && DoorConsent.Endorsed(tokens,anchors);
    }

    private bool MatchesPress(NetNode n,NetNode.ExitTransitionCommit c)
    {
        if(ModEntry.Instance is not {} entry || IsTransitionInProgress)return false;
        bool down=ModEntry.IsLocalPlayerDowned();
        if(!c.Receipt.Agrees(n.id,entry.PassageRoom,down?_lastSharedGrid?.Epoch??0:_pressSeat,_pressToken,down))return false;
        if(down)return _lastSharedGrid?.World.SameGrid(c.Source)==true;
        if(_shortcut is {} a && c.Receipt.Token(a.Inviter)!=a.Anchor)return false;
        return entry.CanAnswerDoor(n) && _pressRoom==entry.PassageRoom && _localPressed && _localInsideCircle &&
            _localDoorCx==c.DoorCx && _localDoorCy==c.DoorCy && _pressedDoor is {destroyed:false} target &&
            SameSelection(target) && c.Receipt.Kind==_pressSite.Kind && _pressSite.To==c.DestinationLevelId;
    }
}
