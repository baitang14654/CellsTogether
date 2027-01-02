using dc.en.inter;
using dc.en.inter.elevator;
using dc.pr;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    // Body poses otherwise leave X/Y and Icon empty. Carry the native shaft
    // anchor in that existing visual frame, never in a combat position.
    internal static CoopVisual MarkLiftRider(dc.en.Hero hero, CoopVisual pose)
    {
        if (CachedInteractionLevelData.Elevators.Count == 0 ||
            !ModEntry.SameNativeProxy(_cachedInteractionLevel, hero._level)) return pose;
        foreach (var car in CachedInteractionLevelData.Elevators)
        {
            if (car == null || car.destroyed || hero.cx < car.xLeft || hero.cx > car.xRight ||
                !ModEntry.SameNativeProxy(car._level, hero._level)) continue;
            double y = (car.cy + car.yr) * TileSizePx;
            // Native #8051 snaps within two pixels, and clears snappeds at rest.
            if (Math.Abs((hero.cy + hero.yr) * TileSizePx - y) <= 2 &&
                (Math.Abs(car.ty - y) <= 0.5 || car.isSnapping(hero)))
                return pose with { Icon = "lift", X = car.xLeft, Y = car.yTop };
        }
        return pose;
    }

    internal static double RiderDisplayY(dc.en.Hero hero, int left, int top, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) ||
            !ModEntry.SameNativeProxy(_cachedInteractionLevel, hero._level)) return y;
        foreach (var car in CachedInteractionLevelData.Elevators)
        {
            if (car == null || car.destroyed || car.xLeft != left || car.yTop != top ||
                !ModEntry.SameNativeProxy(car._level, hero._level)) continue;
            double platform = (car.cy + car.yr) * TileSizePx;
            // Only bridge a short network backlog inside this shaft. A stale
            // marker cannot pull a teammate in from another floor or passage.
            if (x < left * TileSizePx || x >= (car.xRight + 1d) * TileSizePx ||
                y < top * TileSizePx || y > (car.yBottom + 2d) * TileSizePx ||
                !double.IsFinite(platform) || Math.Abs(platform - y) > 16 * TileSizePx) return y;
            // For two riders render against the same interpolated local frame.
            if (hero.cx >= left && hero.cx <= car.xRight &&
                Math.Abs((hero.cy + hero.yr) * TileSizePx - platform) <= 2 &&
                hero.spr is { destroyed: false } sprite && Math.Abs(sprite.y - platform) <= 2 * TileSizePx)
                return sprite.y;
            return platform;
        }
        return y;
    }

    // A car moves, but its shaft does not. Vanilla targets are pixel coordinates
    // at the bottom edge of each stop. Polling also catches calls from switches.
    private void PollElevators(NetNode net)
    {
        if (ModEntry.me?._level is not {} level || !net.HasRemote) return;
        var cars=GetInteractionCandidates<Elevator>(level);
        if (cars==null || cars.Count==0) return;
        long now=Environment.TickCount64;
        bool stale=false;
        foreach (var car in cars)
        {
            if (car==null) continue;
            if (car.destroyed)
            {
                if (elevatorTracks.Remove(car))
                {
                    for (int player=1;player<=PartyLimits.MaxPlayers;player++) _elevatorLastAppliedSequence.Remove((car,player));
                    stale=true;
                }
                continue;
            }
            double y=(car.cy+car.yr)*TileSizePx;
            bool moving=Math.Abs(y-car.ty)>0.5;
            bool known=elevatorTracks.TryGetValue(car,out var prev);
            bool changed=known && Math.Abs(prev.Target-car.ty)>0.5;
            if (net.DrivesCombat)
            {
                if (known && !changed && moving==prev.Moving && now-prev.Sent<(moving?125:1800)) continue;
            }
            else if (!changed)
            {
                if (!known) elevatorTracks[car]=(car.ty,0,moving);
                continue;
            }
            elevatorTracks[car]=(car.ty,now,moving);
#if TOGETHER_QA
            ModEntry.InspectLift(car,net.id,_nextElevatorSequence+1,car.ty,y,GetCurrentInteractionLevelId());
#endif
            net.SendInterElevatorState(net.id,car.xLeft,car.yTop,++_nextElevatorSequence,
                car.ty,y,moving,GetCurrentInteractionLevelId());
        }
        // A replacement may keep the same entity count. Refresh only once for
        // a previously live car, outside the cached list's enumeration.
        if (stale) RebuildInteractionCache(level);
    }

    private static bool TryLiftStop(Elevator car,double target,out int index)
    {
        index=-1;
        if (car is not MultiFloorElevator multi) return true;
        // Native #23329 and #23330 address a floor by its door array index.
        // #23331 reads that index again on arrival, including for sound and light.
        if (!multi.doorsInitDone || multi.elevatorDoors is not {} doors) return false;
        for (int i=0;i<doors.length;i++)
        {
            if (doors.getDyn(i) is not dc.en.inter.door.ElevatorDoor {destroyed:false} door ||
                (door.cy+1)*TileSizePx!=target || !ModEntry.SameNativeProxy(door.elevator,car) ||
                !ModEntry.SameNativeProxy(door._level,car._level)) continue;
            if (index>=0) return false;
            index=i;
        }
        return index>=0;
    }

    private void ApplyRemoteElevatorStateEvents(List<InterElevatorStateEvent> events)
    {
        if (ModEntry.me?._level is not {} level || LobbySession.NetRef is not {} net) return;
        var cars=GetInteractionCandidates<Elevator>(level);
        if (cars==null) return;
        foreach (var ev in events)
        {
            if (ev.Sequence<=0 || ev.UserId==net.id || (!net.DrivesCombat && ev.UserId!=(net.LocalSeat?.Owner??1)) ||
                ev.LevelId!=GetCurrentInteractionLevelId()) continue;
            foreach (var car in cars)
            {
                if (car==null || car.destroyed || car.xLeft!=ev.AnchorX || car.yTop!=ev.AnchorY) continue;
#if TOGETHER_QA
                ModEntry.InspectLift(car,ev.UserId,ev.Sequence,ev.TargetY,ev.PlatformY,ev.LevelId);
#endif
                var key=(car,ev.UserId);
                var serial=new InteractionSequence(ev.Connection,ev.Sequence);
                if(!serial.Follows(net.InteractionLease(ev.UserId),_elevatorLastAppliedSequence.GetValueOrDefault(key)))break;
                var top=(car.yTop+1)*TileSizePx;
                var bottom=(car.yBottom+1)*TileSizePx;
                if (!LiftMotion.Valid(top,bottom,ev.TargetY,ev.PlatformY,
                    car is SimpleElevator) || !TryLiftStop(car,ev.TargetY,out int floor)) break;
                _elevatorLastAppliedSequence[key]=serial;
                double y=(car.cy+car.yr)*TileSizePx;
                if (net.DrivesCombat)
                {
                    // Accept native guest calls on an idle two-stop lift OR multi-floor elevator
                    // (ClockTower/Bank) when the guest requests a valid in-shaft target stop.
                    if (car is dc.en.inter.elevator.SimpleElevator simple && Math.Abs(y-car.ty)<1 &&
                        Math.Abs(ev.TargetY-car.ty)>1 && (Math.Abs(ev.TargetY-top)<1 || Math.Abs(ev.TargetY-bottom)<1))
                    {
                        simple.onActivate(ModEntry.me,false);
                    }
                    else if (car is MultiFloorElevator owner && Math.Abs(y-car.ty)<1)
                    {
                        owner.currentFloor=floor;
                        car.ty = ev.TargetY;
                        car.moveDir = Math.Sign(ev.TargetY - y);
                    }
                    elevatorTracks.Remove(car);
                    break;
                }
                if (car is MultiFloorElevator replica) replica.currentFloor=floor;
                if (Math.Abs(car.ty-ev.TargetY)>0.5)
                {
                    if (car is dc.en.inter.elevator.SimpleElevator simple && Math.Abs(y-car.ty)<1)
                        simple.onActivate(ModEntry.me,false);
                    car.ty=ev.TargetY;
                    car.moveDir=Math.Sign(ev.TargetY-y);
                }
                // Let native physics carry riders. Correct drift without zeroing
                // 'speed', which is a permanent car parameter, even at rest.
                if (LiftMotion.Correction(y,ev.TargetY,ev.PlatformY,ev.Moving) is double corrected)
                {
                    var hero=ModEntry.me;
                    bool riding=hero.cx>=car.xLeft && hero.cx<=car.xRight && Math.Abs((hero.cy+hero.yr)*TileSizePx-y)<3;
                    (car.cy,car.yr)=LiftMotion.Height(Math.Clamp(corrected,top,bottom));
                    car.moveDir=Math.Sign(ev.TargetY-corrected);
                    if(riding)hero.setPosCase(hero.cx,car.cy,hero.xr,car.yr);
                }
                elevatorTracks[car]=(ev.TargetY,Environment.TickCount64,ev.Moving);
                break;
            }
        }
    }
    private static VineLadder? FindVineLadderByPos(Level level, double x, double y)
    {
        return FindClosestInteraction<VineLadder>(level, x, y, PlatePosTolerance, square: true);
    }
}
