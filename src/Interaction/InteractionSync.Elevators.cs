using dc.en.inter;
using dc.pr;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    // A car moves, but its shaft does not. Vanilla targets are pixel coordinates
    // at the bottom edge of each stop. Polling also catches calls from switches.
    private void PollElevators(NetNode net)
    {
        if (ModEntry.me?._level is not {} level || !net.HasRemote) return;
        var cars=GetInteractionCandidates<Elevator>(level);
        if (cars==null || cars.Count==0) return;
        long now=Environment.TickCount64;
        foreach (var car in cars)
        {
            if (car==null || car.destroyed) continue;
            double y=(car.cy+car.yr)*TileSizePx;
            bool moving=Math.Abs(y-car.ty)>0.5;
            bool known=elevatorTracks.TryGetValue(car,out var prev);
            bool changed=known && Math.Abs(prev.Target-car.ty)>0.5;
            if (net.IsHost)
            {
                if (known && !changed && moving==prev.Moving && now-prev.Sent<(moving?125:1800)) continue;
            }
            else if (!changed)
            {
                if (!known) elevatorTracks[car]=(car.ty,0,moving);
                continue;
            }
            elevatorTracks[car]=(car.ty,now,moving);
            net.SendInterElevatorState(net.id,car.xLeft,car.yTop,++_nextElevatorSequence,
                car.ty,y,moving,GetCurrentInteractionLevelId());
        }
    }

    private void ApplyRemoteElevatorStateEvents(List<InterElevatorStateEvent> events)
    {
        if (ModEntry.me?._level is not {} level || LobbySession.NetRef is not {} net) return;
        var cars=GetInteractionCandidates<Elevator>(level);
        if (cars==null) return;
        foreach (var ev in events)
        {
            if (ev.Sequence<=0 || ev.UserId==net.id || (!net.IsHost && ev.UserId!=1) ||
                ev.LevelId!=GetCurrentInteractionLevelId()) continue;
            foreach (var car in cars)
            {
                if (car==null || car.destroyed || car.xLeft!=ev.AnchorX || car.yTop!=ev.AnchorY) continue;
                var key=(car,ev.UserId);
                if (_elevatorLastAppliedSequence.TryGetValue(key,out var last) && last>=ev.Sequence) break;
                var top=(car.yTop+1)*TileSizePx;
                var bottom=(car.yBottom+1)*TileSizePx;
                if (!double.IsFinite(ev.TargetY) || !double.IsFinite(ev.PlatformY) ||
                    ev.TargetY<top-1 || ev.TargetY>bottom+1 || ev.PlatformY<top-1 || ev.PlatformY>bottom+1) break;
                _elevatorLastAppliedSequence[key]=ev.Sequence;
                double y=(car.cy+car.yr)*TileSizePx;
                if (net.IsHost)
                {
                    // Accept native guest calls on an idle two-stop lift OR multi-floor elevator
                    // (ClockTower/Bank) when the guest requests a valid in-shaft target stop.
                    if (car is dc.en.inter.elevator.SimpleElevator simple && Math.Abs(y-car.ty)<1 &&
                        Math.Abs(ev.TargetY-car.ty)>1 && (Math.Abs(ev.TargetY-top)<1 || Math.Abs(ev.TargetY-bottom)<1))
                    {
                        simple.onActivate(ModEntry.me,false);
                    }
                    else if (car is dc.en.inter.elevator.MultiFloorElevator && Math.Abs(y-car.ty)<1 &&
                             Math.Abs(ev.TargetY-car.ty)>1)
                    {
                        car.ty = ev.TargetY;
                        car.moveDir = Math.Sign(ev.TargetY - y);
                    }
                    elevatorTracks.Remove(car);
                    break;
                }
                if (Math.Abs(car.ty-ev.TargetY)>0.5)
                {
                    if (car is dc.en.inter.elevator.SimpleElevator simple && Math.Abs(y-car.ty)<1)
                        simple.onActivate(ModEntry.me,false);
                    car.ty=ev.TargetY;
                    car.moveDir=Math.Sign(ev.TargetY-y);
                }
                // Let native physics carry riders. Correct drift without zeroing
                // 'speed', which is a permanent car parameter, even at rest.
                var delta=ev.PlatformY-y;
                if (Math.Abs(delta)>(ev.Moving?12:0.5))
                {
                    var hero=ModEntry.me;
                    bool riding=hero.cx>=car.xLeft && hero.cx<=car.xRight && Math.Abs((hero.cy+hero.yr)*TileSizePx-y)<3;
                    var tile=ev.PlatformY/TileSizePx;
                    car.cy=(int)Math.Floor(tile);
                    car.yr=tile-car.cy;
                    if(riding) hero.setPosPixel((hero.cx+hero.xr)*TileSizePx,(hero.cy+hero.yr)*TileSizePx+delta);
                }
                elevatorTracks[car]=(ev.TargetY,Environment.TickCount64,ev.Moving);
                break;
            }
        }
    }
    private static VineLadder? FindVineLadderByPos(Level level, double x, double y)
    {
        return FindInteractByPos<VineLadder>(level, x, y, PlatePosTolerance);
    }
}
