using dc.en;
using dc.en.inter;
using dc.level;
using dc.pr;
using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record DownedRoomMove(Level From,LevelMap To,int? Flasks,long Started);
    private DownedRoomMove? downedRoomMove;
    private const long DownedRoomMoveMs=12000;

    private bool DownedWorldReady => _localFakeDead && downedRoomMove==null && !_allDownedRestartQueued &&
        !AwaitingScroll && !ChoosingPerk && !UsingCollector && !IsRemoteKingTransitionActive &&
        me?._level?.game is {paused:false} g &&
        (g.curCine==null || g.curCine.destroyed || IsModFakeDeathCine(g.curCine));

    private void ReplayTravelDoor(ZDoor z)
    {
        if(z.destMap==null || me?._level is not {} origin || z.lockZDoor) return;
        bool wasDown=_localFakeDead;
        if(wasDown)
        {
            if(!DownedWorldReady || _net?.IsAlive!=true) return;
            downedRoomMove=new(origin,z.destMap,_flasksAtDeath,Environment.TickCount64);
            ResetFakeDeathState(true,false,clearRemoteDownedTracking:false,clearDownedAnnouncements:false);
            me._targetable=false;
        }
        replayDoor=true;
        try
        {
            me.stopClimbing();
            me.setPosCase(z.cx,z.cy,null,null);
            if(z.canBeActivated(me)) z.onActivate(me,false);
            else origin.game.activateSubLevel(z.destMap,z.linkId,Ref<bool>.Null,Ref<bool>.Null);
            nextBeacon=0;
        }
        catch
        {
            if(wasDown) FinishDownedRoomMove(me,false);
            throw;
        }
        finally {replayDoor=false;}
    }

    private bool FinishDownedRoomMove(Hero hero,bool requireDestination)
    {
        if(downedRoomMove is not {} move || hero?._level is not {} live || _net is not {IsAlive:true} n ||
           (requireDestination && (live==move.From || live.map!=move.To)))
            return false;
        downedRoomMove=null;
        EnterLocalFakeDeath(hero,n);
        _flasksAtDeath=move.Flasks;
        Logger.Information("[Together][Spectate] Downed player followed a room without reviving; map={Map} destinationReached={Reached}",
            Area,live.map==move.To);
        return true;
    }

    private void TickDownedRoomMove()
    {
        if(downedRoomMove is not {} move || me==null) return;
        if(FinishDownedRoomMove(me,true)) return;
        if(Environment.TickCount64-move.Started>DownedRoomMoveMs)
            FinishDownedRoomMove(me,false);
    }
}
