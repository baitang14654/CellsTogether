using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class Rally(Meeting key,HiddenTrigger door,int first)
    {
        internal readonly Meeting Key=key;
        internal readonly HiddenTrigger Door=door;
        internal readonly Attendance People=new();
        internal readonly int First=first;
        internal long Touched, Heard, Next, Hint;
        internal int Ready, Needed;
        internal bool Requested;
    }
    private Rally? gathering;
    private HiddenTrigger? enteringGate;

    private void ResetGathering()
    {
        gathering=null;
        enteringGate=null;
        openingArena=null;
    }

    private CombatSeat? SharedBossGroup(NetNode n)
    {
        if(n!=_net || !n.IsAlive || !n.HasRemote || !LobbySession._inActualRun || actorEpoch<=0 ||
           WatchGroup(n) is not {Owner:1,Count:>=2,World.Branch:0} group ||
           !group.Contains(1) || !group.Contains(n.id) || !group.World.SameGrid(CurrentNativeWorld(me?._level)) ||
           !n.IsHost && Environment.TickCount64-lastSeatAt>3200)return null;
        return group;
    }

    // The stand-alone Dracula Beast row has no HiddenTrigger. #8929
    // can draw an attack immediately while other players are still in
    // the hub's exit. Hold just this first draw. #8942 retries from Idle.
    private (NetNode? Net,long Run,int Uid,long Start,long Poll,bool Done) rushFirstDraw;

    internal bool WaitForRushBeast(dc.en.mob.boss.DookuBeast beast)
    {
        if(_net is not {IsAlive:true} n || !LobbySession._inActualRun || beast.destroyed || beast.life<=0 ||
           beast._level is not {destroyed:false,game:{} game} level)return false;
        long now=Environment.TickCount64;
        ref var gate=ref rushFirstDraw;
        if(gate.Net!=n || gate.Run!=actorEpoch || gate.Uid!=beast.__uid)
        {
            bool shared=n.HasRemote && actorEpoch>0 && game.isBossRush() &&
                game.bossRush?.currentBossRushData?.bossData?.boss?.ToString()=="DookuBeast";
            gate=(n,actorEpoch,beast.__uid,now,now,!shared);
        }
        if(gate.Done)return false;
        if(now<gate.Poll)return true;
        gate.Poll=now+65;
        // A delegated explorer or a player who starts fighting need
        // not wait. A missing seat cannot block the boss indefinitely.
        if(n.HasRemote && now-gate.Start<24000 && !OnDetachedFloor(n) &&
           beast.life>=beast.maxLife && !RushPartyReady(n,level))return true;
        gate.Done=true;
        Logger.Information("[RushParty] Beast first draw after {Ms}ms, members={Count}",
            now-gate.Start,n.CombatPartySize);
        return false;
    }

    private bool RushPartyReady(NetNode n,Level level)
    {
        if(IsRemoteKingTransitionActive || IsRecoveryBarrierBlocking(n) ||
           !SameNativeProxy(me?._level,level) || !TravelReady || level.game.curCine is {destroyed:false} ||
           SharedBossGroup(n) is not {} group)return false;
        if(!n.IsHost)return n.MobLease(group.Owner)>0;
        for(int p=2;p<=PartyLimits.MaxPlayers;p++)
            if(n.CombatPlayerLease(p)>0 && !IsRemotePlayerDowned(p) &&
               (!group.Contains(p) || !ConfirmedSeatMember(n,group,p) ||
                !TryGetAuthorityPeer(n,p,out var world,out _,out _) || !world.SameGrid(group.World)))return false;
        return true;
    }

    private bool CanAnswerGathering() =>
        _net is {IsAlive:true} net && TravelReady && !LocalMenuOpen && !typing && !wheelRequested && wheel==null &&
        following==0 && !TradeSealed && !UsingCollector && !IsJoinPlacementPending(net) && !IsRemoteKingTransitionActive &&
        !IsCameraCycleTextInputBlocked() && MayMergeNativeWorld(net) && !IsRecoveryBarrierBlocking(net) &&
        me is {destroyed:false,life:>0,_level:{destroyed:false,isSubLevel:false}};

    private static bool AtEntrance(HiddenTrigger gate)=>
        !gate.destroyed && gate.r is {} r && me is {destroyed:false} h && SameNativeProxy(gate._level,h._level) &&
        Meeting.Inside((h.cx+h.xr)*24,(h.cy+h.yr)*24-h.hei*.5,r.x,r.y,r.w,r.h);

    private static HiddenTrigger? FindMeeting(Level level,Meeting key)
    {
        if(!BossRoomGenericEventIds.Contains(key.Event) || level.entities is not {length:<=8000} all)return null;
        HiddenTrigger? result=null;
        for(int i=0;i<all.length;i++)
        {
            if(all.getDyn(i) is not HiddenTrigger {destroyed:false} gate ||
               gate.cx!=key.X || gate.cy!=key.Y || gate.genericEventId?.ToString()!=key.Event ||
               !SameNativeProxy(gate._level,level))continue;
            if(result!=null)return null;
            result=gate;
        }
        return result;
    }

    // Called on each native contact with this trigger. Let detached groups
    // retain their native entry and opt-in invitation. No one on a different
    // floor participates in the host map's ready check.
    private bool WaitForArenaGroup(NetNode n,HiddenTrigger gate,string kind)
    {
        if(SameNativeProxy(enteringGate,gate) || Area=="BossRushZone" || !LobbySession._inActualRun ||
           me?._level is not {isSubLevel:false} || !IsBossLevel(Area) || gate.r==null)return false;
        if(SharedBossGroup(n) is not {} group)
        {
            if(OnDetachedFloor(n))return false;
            // During a level change do not start against a stale membership.
            return IsRemoteKingTransitionActive || IsRecoveryBarrierBlocking(n) || !n.IsHost &&
                (n.LocalSeat==null || n.LocalSeat.Contains(1)) || n.IsHost && n.CombatPartySize>1;
        }
        if(!AtEntrance(gate) || !CanAnswerGathering())return true;
        if(gathering is not {} r || !SameNativeProxy(r.Door,gate) || !r.Key.Matches(group,actorEpoch))
        {
            var key=new Meeting(actorEpoch,group.Epoch,kind,gate.cx,gate.cy);
            if(!key.Matches(group,actorEpoch))return false;
            gathering=r=new(key,gate,n.id);
        }
        long now=Environment.TickCount64;
        r.Touched=now;
        if(!n.IsHost && now>=r.Next)
        {
            r.Next=now+390;
            SendCurrentTravelLocation(n,Area,0);
            n.SendTogether(r.Key.Encode("here",1<<n.id,group.Mask));
        }
        return true;
    }

    private bool AttendingPeer(NetNode n,CombatSeat group,HiddenTrigger door,int peer) =>
        ConfirmedSeatMember(n,group,peer) && !IsInMenu(peer) && door.r is {} rect &&
        TryGetAuthorityPeer(n,peer,out var grid,out var x,out var y,false) && grid.SameGrid(group.World) &&
        Meeting.Inside(x*24+12,y*24+12,rect.x,rect.y,rect.w,rect.h,66);

    private void ReceiveGathering(NetNode n,int sender,string[] parts)
    {
        if(FreeArena(me?._level) || SharedBossGroup(n) is not {} group || Meeting.Parse(parts,group,actorEpoch,sender,n.id) is not {} key ||
           !IsBossLevel(Area) || Area=="BossRushZone" || IsRemoteKingTransitionActive ||
           me?._level is not {destroyed:false,isSubLevel:false} level)return;
        var old=gathering;
        var door=old!=null && old.Key==key && !old.Door.destroyed && SameNativeProxy(old.Door._level,level)
            ?old.Door:FindMeeting(level,key);
        if(door==null)return;
        long now=Environment.TickCount64;
        if(n.IsHost)
        {
            // A withdrawal must work *after* leaving the contact rectangle.
            // Consume just this sender's attendance, never another's.
            if(parts[6]=="away")
            {
                if(old!=null && old.Key==key && ConfirmedSeatMember(n,group,sender))
                {
                    old.People.Leave(sender,n.CombatPlayerLease(sender),now);
                    old.Ready&=~(1<<sender);
                    if(old.Ready==0)old.Requested=false;
                    old.Next=0;
                }
                return;
            }
            if(!AttendingPeer(n,group,door,sender))return;
            if(door.used || IsBossCineCompleted(Area))
            {
                // A delayed participant can start only if they contacted the
                // same door again locally. No opening can initiate travel.
                if(door.used && IsBossCineCompleted(Area) && level.boss is {destroyed:false,life:>0})
                    n.SendTogetherTo(sender,key.Encode("open",group.Mask,group.Mask));
                return;
            }
            if(old!=null && old.Key!=key && now-old.Heard<Meeting.FreshMs)return;
            if(old==null || old.Key!=key)gathering=old=new(key,door,sender);
            old.People.Arrive(sender,n.CombatPlayerLease(sender),now);
            old.Heard=now;
            return;
        }

        if(door.used || IsBossCineCompleted(Area))return;
        if(parts[6]=="clear")
        {
            if(old!=null && old.Key==key)
            {
                old.Ready=0;old.Heard=0;old.Requested=false;
                if(!AtEntrance(door))
                {
                    gathering=null;
                    MultiplayerUI.PushSystemMessage("队友已离开首领入口，集合已取消。",3,1);
                }
            }
            return;
        }
        if(parts[6]=="open")
        {
            if(old!=null && old.Key==key && LocalContact(old,now))StartLocalEntrance(n,old);
            return;
        }
        if(old==null || old.Key!=key)gathering=old=new(key,door,sender);
        old.Heard=now;
        DescribeGathering(old,int.Parse(parts[7]),int.Parse(parts[8]),now);
    }

    private bool LocalContact(Rally r,long now) =>
        r.Touched>0 && now-r.Touched<Meeting.FreshMs && AtEntrance(r.Door) && CanAnswerGathering();

    private void DescribeGathering(Rally r,int ready,int needed,long now)
    {
        bool near=AtEntrance(r.Door);
        if(now>=r.Hint || r.Ready!=ready || r.Needed!=needed)
        {
            int count=System.Numerics.BitOperations.PopCount((uint)ready);
            int total=System.Numerics.BitOperations.PopCount((uint)needed);
            string action=near?"等队友到齐，离开入口可取消":
                Meeting.AllowShortcut(Area,r.Key.Event)?"走到入口或按 F5 前往":"请沿原路到达入口";
            MultiplayerUI.PushSystemMessage($"首领集合  {count}/{total}    {action}",4.5,1);
            r.Hint=now+9000;
        }
        r.Ready=ready;
        r.Needed=needed;
    }

    private bool AcceptGathering()
    {
        if(gathering is not {} r || r.Door.destroyed || r.Door.used || !CanAnswerGathering() || AtEntrance(r.Door) ||
            (r.Ready&~(1<<_net!.id))==0 ||
           !Meeting.AllowShortcut(Area,r.Key.Event) || Environment.TickCount64-r.Heard>=Meeting.FreshMs)return false;
        if(me.inCombat() || me.inDanger() || me.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null))
        {
            MultiplayerUI.PushSystemMessage("请先脱离战斗，或沿原路走到首领入口。",3.5,1);
            return true;
        }
        r.Requested=true;
        return true;
    }

    private void TickGathering(NetNode n,long now)
    {
        if(gathering is not {} r)return;
        bool pressed=r.Requested;
        r.Requested=false;
        if(SharedBossGroup(n) is not {} group || !r.Key.Matches(group,actorEpoch) ||
           r.Door.destroyed || r.Door.used || !SameNativeProxy(me._level,r.Door._level) ||
           IsBossCineCompleted(Area) || me._level.boss is {destroyed:true} or {life:<=0} ||
           now-Math.Max(r.Touched,r.Heard)>Meeting.FreshMs)
        {
            gathering=null;
            return;
        }
        if(r.Touched!=0 && !AtEntrance(r.Door))
        {
            r.Touched=0;
            r.Ready&=~(1<<n.id);
            if(!n.IsHost)n.SendTogether(r.Key.Encode("away",1<<n.id,group.Mask));
            r.Next=0;
        }
        if(pressed && !AtEntrance(r.Door))
        {
            var level=me._level;
            if(!CanAnswerGathering() || me.inCombat() || me.inDanger() || me.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null) ||
               !Meeting.AllowShortcut(Area,r.Key.Event) ||
               !Meeting.MayJoin(pressed,now,r.Heard,TryGetSafeJoinCell(level,out _),LocalMenuOpen,r.Door.used) ||
               !FindArenaArrival(level,r.Door,out int x,out int y) || r.Door.r is not {} box ||
               !Meeting.LandsInside(x,y,me.hei,box.x,box.y,box.w,box.h))
            {
                MultiplayerUI.PushSystemMessage("入口或落脚点暂时不安全，请沿原路集合。",4,1);
                return;
            }
            me.stopClimbing();
            me.cancelVelocities();
            ResetFatalFall(me);
            me.setPosCase(x,y,null,null);
            me.lastStablePt=new dc.tool.CPoint(x,y);
            MarkDiveNetGuardAfterSpawnOrRoomChange();
            SendCurrentRoomTarget(force:true);
            nextBeacon=0;
            Logger.Information("[Relay] F5 accepted local entrance {Kind} at {X},{Y}",r.Key.Event,x,y);
            r.Door.trigger(me);
        }
        if(!n.IsHost || now<r.Next)return;
        r.Next=now+330;
        int ready=LocalContact(r,now)?2:0, needed=2;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(!group.Contains(id) || IsRemotePlayerDowned(id))continue;
            needed|=1<<id;
            if(r.People.Present(id,n.CombatPlayerLease(id),now) && AttendingPeer(n,group,r.Door,id))ready|=1<<id;
        }
        if(ready==0)
        {
            if(r.Needed!=0)
            {
                // Do not leave another player's F5 prompt actionable for the
                // entire heartbeat timeout when the last contact is gone.
                var withdrawn=r.Key.Encode("clear",0,group.Mask);
                for(int id=2;id<=PartyLimits.MaxPlayers;id++)
                    if(group.Contains(id) && ConfirmedSeatMember(n,group,id))n.SendTogetherTo(id,withdrawn);
                if(!AtEntrance(r.Door))
                    MultiplayerUI.PushSystemMessage("首领入口已无人等待，集合已取消。",3,1);
                r.Needed=0;
            }
            r.Ready=0;
            if(!AtEntrance(r.Door) && now-r.Heard>Meeting.FreshMs)gathering=null;
            return;
        }
        bool open=ready==needed;
        if(open)
        {
            if(!StartLocalEntrance(n,r))return;
            if(r.First!=1 && (ready&(1<<r.First))!=0)
                openingArena=(me._level,r.First,n.CombatPlayerLease(r.First),now+18500);
        }
        else DescribeGathering(r,ready,needed,now);
        var line=r.Key.Encode(open?"open":"wait",ready,needed);
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if((needed&(1<<id))!=0 && ConfirmedSeatMember(n,group,id))n.SendTogetherTo(id,line);
    }

    private bool StartLocalEntrance(NetNode n,Rally r)
    {
        if(!LocalContact(r,Environment.TickCount64) || r.Door.destroyed || r.Door.used ||
           !SameNativeProxy(r.Door._level,me._level) || me._level.boss is {destroyed:true} or {life:<=0})return false;
        enteringGate=r.Door;
        try{r.Door.trigger(me);}
        finally{enteringGate=null;}
        if(!DidBossTriggerStart(me._level.game,r.Door))return false;
        gathering=null;
        Logger.Information("[Relay] Local entry confirmed member={Id} door={Door} at {X},{Y}",n.id,r.Key.Event,me.cx,me.cy);
        return true;
    }
}
