using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly ArenaInvite?[] forwardedEntry = new ArenaInvite?[PartyLimits.Slots];
    private ArenaInvite? lastEntry, pendingEntry;
    private long entryUntil;
    private bool entryRequested;

    private void ResetArenaInvites()
    {
        Array.Clear(forwardedEntry);
        lastEntry = pendingEntry = null;
        entryRequested = false;
        entryUntil = nextApproach = approachSeat = 0;
    }

    // A proximity signal does not reserve a player, move a hero, begin an
    // intro or assign a simulator. The native local contact does that.
    private long nextApproach,approachSeat;
    private void OfferNearbyArena(NetNode n,Level level,long now)
    {
        if(now<nextApproach || _localFakeDead || !CanAnswerGathering())return;
        nextApproach=now+350;
        if(WatchGroup(n) is not {Arena:0,Count:>=2} seat || !seat.Contains(n.id) ||
           !seat.World.SameGrid(arenaWorld) || approachSeat==seat.Epoch || !n.IsHost && now-lastSeatAt>3200 ||
           level.entities is not {length:<=8000} all)return;
        for(int i=0;i<all.length;i++)
        {
            if(all.getDyn(i) is not HiddenTrigger {destroyed:false,used:false} trigger ||
               trigger.genericEventId?.ToString() is not {} kind ||
               !new ArenaGate(kind,trigger.cx,trigger.cy).Matches(seat.World.Map) ||
               seat.World.Map=="Lighthouse" && ArenaGate.TowerStep(kind)!=1)continue;
            var call=new ArenaInvite(actorEpoch,seat.Epoch,n.id,trigger.cx,trigger.cy);
            if(!call.Matches(seat,actorEpoch) || !call.Near(me.cx,me.cy))continue;
            approachSeat=seat.Epoch;
            SendCurrentTravelLocation(n,seat.World.Map,0);
            if(n.IsHost)
            {
                for(int id=2;id<=PartyLimits.MaxPlayers;id++)
                    if(seat.Contains(id) && ConfirmedSeatMember(n,seat,id))n.SendTogetherTo(id,call.Encode());
            }
            else n.SendTogether(call.Encode());
            return;
        }
    }

    private void ReceiveArenaInvite(NetNode n, int sender, string[] p)
    {
        if (!FreeRoutes || !LobbySession._inActualRun || sender is <1 or >PartyLimits.MaxPlayers) return;
        var seat = n.IsHost ? assignments[sender] : n.LocalSeat;
        if (seat == null || ArenaInvite.Read(p, seat, actorEpoch, sender, n.id) is not {} call) return;
        if (n.IsHost)
        {
            if (forwardedEntry[sender] is {} old && old.Run == call.Run && old.Seat == call.Seat ||
                !ConfirmedSeatMember(n,seat,sender) ||
                !TryGetAuthorityPeer(n,sender,out var world,out int x,out int y,false) ||
                !seat.World.SameGrid(world) || !call.Near(x,y)) return;
            forwardedEntry[sender] = call;
            for (int i = 2; i <= PartyLimits.MaxPlayers; i++)
                if (i != sender && seat.Contains(i) && ConfirmedSeatMember(n,seat,i))
                    n.SendTogetherTo(i, call.Encode());
            if (!seat.Contains(1)) return;
        }
        if (lastEntry is {} seen && seen.Run == call.Run && seen.Seat == call.Seat ||
            !CanOfferEntry(n,call) || FindLocalEntrance(me._level,call) == null) return;
        lastEntry = pendingEntry = call;
        entryRequested = false;
        entryUntil = Environment.TickCount64 + ArenaInvite.LifetimeMs;
        MultiplayerUI.PushSystemMessage($"P{call.From} 已接近{ArenaName(Area)}入口。15 秒内按 F5 会合。", 15, 1);
        Logger.Information("[Relay] Arena invite map={Map} from={From} seat={Seat}", Area, call.From, call.Seat);
    }

    private bool CanOfferEntry(NetNode n, ArenaInvite call) =>
        WatchGroup(n) is {} group && call.Matches(group,actorEpoch) && group.Contains(n.id) &&
        (n.IsHost || Environment.TickCount64-lastSeatAt<=3200) && FreeArena(me?._level) &&
        group.World.SameGrid(CurrentNativeWorld(me?._level)) && arenaView==null && localArenaGate==null &&
        !_localFakeDead && !IsRemotePlayerDowned(call.From) && !IsBossCineCompleted(Area) &&
        me is { destroyed:false, life:>0, _level:{destroyed:false,isSubLevel:false} };

    private static HiddenTrigger? FindLocalEntrance(Level level, ArenaInvite call)
    {
        if (level.entities is not {} all || all.length > 8000 ||
            level.map?.id?.ToString() is not {} map) return null;
        HiddenTrigger? result = null;
        for (int i = 0; i < all.length; i++)
        {
            if (all.getDyn(i) is not HiddenTrigger { destroyed:false, used:false } t ||
                t.cx != call.X || t.cy != call.Y || t.genericEventId?.ToString() is not {} kind ||
                !new ArenaGate(kind,t.cx,t.cy).Matches(map)) continue;
            if (result != null) return null;
            result = t;
        }
        return result;
    }

    private bool AcceptArenaInvite()
    {
        if (pendingEntry == null || Environment.TickCount64 >= entryUntil || !CanAnswerGathering()) return false;
        if(me.inCombat() || me.inDanger() || me.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null))
        {
            MultiplayerUI.PushSystemMessage("请先脱离战斗，或沿原路走到首领入口。",3.5,1);
            return true;
        }
        entryRequested = true;
        return true;
    }

    private void TickArenaInvite(NetNode n, long now)
    {
        if (pendingEntry is not {} call) return;
        bool requested = entryRequested;
        entryRequested = false;
        if (now >= entryUntil || !CanOfferEntry(n,call))
        {
            pendingEntry = null;
            return;
        }
        if (!requested || !CanAnswerGathering() || me.inCombat() || me.inDanger() ||
            me.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null)) return;

        var level = me._level;
        var gate = FindLocalEntrance(level,call);
        if (gate == null || !locations.TryGetValue(call.From, out var mate) ||
            mate.Map != Area || mate.Branch != 0 || now - mate.Seen > 3200 ||
            !TryGetSafeJoinCell(level,out _) ||
            !FindArenaArrival(level,gate,out int x,out int y))
        {
            MultiplayerUI.PushSystemMessage("入口暂时无法确认。请在地面重试，或沿原路进场。",4,1);
            return;
        }

        // Use the verified local entrance. Never dispatch an event by text,
        // force a barrier open, or replay a cinematic on an occupied trigger.
        pendingEntry = null;
        MoveToArena(x,y);
        if (!gate.destroyed && !gate.used && TravelReady) gate.trigger(me);
    }

    private static bool FindArenaArrival(Level level, HiddenTrigger gate, out int x, out int y)
    {
        x = y = 0;
        if (level.boss is {destroyed:true} or {life:<=0} ||
            level.map?.getRoomAt(gate.cx,gate.cy) is not {} room || level.entities is not {} all) return false;
        var left = Math.Min(me.cx,gate.cx);
        var right = Math.Max(me.cx,gate.cx);
        for (int i = 0; i < all.length; i++)
        {
            if (all.getDyn(i) is ForceField {destroyed:false,closed:true} barrier &&
                barrier.cx >= left && barrier.cx <= right) return false;
        }
        if (gate.r is not {} box || me is not {destroyed:false}) return false;
        // Some tall trigger bounds begin above the ledge. Keep all
        // room/force-field checks and refuse a floor below the trigger.
        foreach (int dy in new[] {0,1,2,3,4,-1,-2,-3,-4,-5,-6})
        {
            if (!Meeting.LandsInside(gate.cx,gate.cy+dy,me.hei,box.x,box.y,box.w,box.h) ||
                !IsNativeTeammateStand(level,gate.cx,gate.cy+dy,room.id)) continue;
            x = gate.cx;
            y = gate.cy + dy;
            return true;
        }
        return false;
    }
}
