using dc;
using dc.en;
using dc.en.inter;
using dc.pr;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private void CancelManualTeammateTravel(TeammateTravelState why)
    {
        if(manualTeammateIntent==null)return;
        following=0;manualTeammateIntent=null;
        travelUntil=0;loadingMap="";graphRequested=0;savedMaps=null;expectedFollowSeed=null;
        TravelStatus(TeammateTravelPolicy.Text(why)+"，没有强制传送。");
    }

    private static IEnumerable<ZDoor> EnumerateTeammateDoors(Level here,int desiredBranch)
    {
        var entities=here.entities;var subLevels=here.game?.subLevels;
        if(entities==null || subLevels==null)yield break;
        for(int i=0;i<entities.length;i++)
        {
            if(entities.getDyn(i) is not ZDoor {destroyed:false,lockZDoor:false,destMap:{}} door)continue;
            for(int j=0;j<subLevels.length;j++)
                if(subLevels.getDyn(j) is Level candidate && SameNativeProxy(candidate.map,door.destMap) &&
                   (desiredBranch==0?!candidate.isSubLevel:candidate.isSubLevel && ComputeCanonicalBranchToken(candidate)==desiredBranch))
                {yield return door;break;}
        }
    }

    private bool TryUseNativeTeammateDoor(ZDoor door)
    {
        if(me is not {destroyed:false,life:>0} local || local._level is not {destroyed:false} here ||
           door.destroyed || !SameNativeProxy(door._level,here) || door.destMap==null || door.lockZDoor)return false;
        // Move only the initiating player's Hero. Never use activateSubLevel as a
        // substitute for a native rejection; plot/rune locks must still apply.
        int fromX=local.cx,fromY=local.cy;
        double fromXr=local.xr,fromYr=local.yr;
        replayDoor=true;
        try
        {
            local.setPosCase(door.cx,door.cy,null,null);
            if(!door.canBeActivated(local))
            {
                local.setPosCase(fromX,fromY,fromXr,fromYr);
                return false;
            }
            door.onActivate(local,false);
            nextBeacon=0;
            return true;
        }
        catch
        {
            if(!local.destroyed && SameNativeProxy(local._level,here))
                local.setPosCase(fromX,fromY,fromXr,fromYr);
            return false;
        }
        finally { replayDoor=false; }
    }

    // Materialize only the small set of hazards, never native proxy references.
    // A downing can check up to 96 different samples against this one snapshot.
    private readonly record struct StandBlock(int Left,int Top,int Right,int Bottom)
    {
        internal bool Contains(int x,int y)=>x>=Left && y>=Top && x<=Right && y<=Bottom;
    }

    private static IEnumerable<StandBlock> StandBlocks(Level level)=>CollectStandBlocks(level,null);

    private static IEnumerable<StandBlock> CollectStandBlocks(Level level,Func<FloatingPlatform,bool>? verified)
    {
        var es=level.entities;
        if(es==null || es.length>8000)
        {
            yield return new(int.MinValue,int.MinValue,int.MaxValue,int.MaxValue);
            yield break;
        }
        for(int i=0;i<es.length;i++)
        {
            if(es.getDyn(i) is not Entity e || e.destroyed)continue;
            if(e is FloatingPlatform f)
            {
                // #9112-14, #9116. A stationary floating floor can move under
                // a corpse even when the hero reports zero vertical speed.
                if(verified?.Invoke(f)==true)continue;
                int floor=f.get_floorY();
                yield return new(f.get_leftX(),floor-1,f.get_rightX()-1,floor);
            }
            else if(e is Elevator lift)
            {
                int left=lift.cx-lift.cWid/2;
                yield return new(left,lift.cy-1,left+lift.cWid-1,lift.cy+1);
            }
            else if(e is dc.en.ltrap.Lava or dc.en.ltrap.LavaGiant)
            {
                int radius=(int)Math.Max(2,e.radius/24.0);
                yield return new(e.cx-radius,e.cy-2,e.cx+radius,int.MaxValue);
            }
            else if(e is LevelTrap or FireWall)
                yield return new(e.cx-2,e.cy-2,e.cx+2,e.cy+2);
        }
    }

    internal static bool IsNativeTeammateStand(Level level,int x,int y,int? anchorRoom)=>
        IsNativeTeammateStand(level,x,y,anchorRoom,null);

    private static bool IsNativeTeammateStand(Level level,int x,int y,int? anchorRoom,StandBlock[]? blocks)
    {
        if(level.map is not {} map || !TeammateTravelPolicy.InInterior(x,y,map.wid,map.hei) ||
           map.getRoomAt(x,y) is not {} room ||
           anchorRoom is int same && room.id!=same)return false;
        int floor=map.getGroundY(x,y);
        int ceiling=map.getCeilY(x,y,true,true);
        if(!TeammateTravelPolicy.HasGroundAndHeadroom(y,floor,ceiling) ||
           !map.checkCollRect(x,y-1,1,2,false))return false;
        if(blocks!=null)
        {
            foreach(var b in blocks)if(b.Contains(x,y))return false;
        }
        else foreach(var b in StandBlocks(level))if(b.Contains(x,y))return false;
        return true;
    }

    private static bool TryChooseNativeTeammateArrival(Level level,Location target,out int x,out int y)
    {
        x=y=0;
        var map=level.map;
        if(map==null || map.getRoomAt(target.X,target.Y) is not {} r ||
           !IsNativeTeammateStand(level,target.X,target.Y,r.id))return false;
        foreach(int dx in TeammateTravelPolicy.AdjacentOrder)
        {
            int candidate=target.X+dx;
            if(!IsNativeTeammateStand(level,candidate,target.Y,r.id))continue;
            // Do not select a nearby coordinate through a separating wall even
            // if both coordinates share the same room label.
            bool corridor=true;
            for(int k=1;k<Math.Abs(dx);k++)
                corridor&=IsNativeTeammateStand(level,target.X+Math.Sign(dx)*k,target.Y,r.id);
            if(!corridor)continue;
            x=candidate;y=target.Y;return true;
        }
        return false;
    }
}
