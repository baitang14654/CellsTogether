using dc.en;
using dc.en.inter;
using dc.en.mob;
using dc.en.inter.door;
using dc.en.mob.boss;
using dc.pr;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static dc.level.Room? ArenaRoom(Level level,int x,int y)=>
        level.map is {} map && TeammateTravelPolicy.InInterior(x,y,map.wid,map.hei)
            ? map.getRoomAt(x,y):null;

    // A physical barrier belongs to a room, never to the entire floor.
    // On the castle floor this matters for passages unrelated to Medusa.
    private static IEnumerable<dc.Entity> ArenaFields(Level level,dc.level.Room room)
    {
        if(level.entities is not {length:<=8000} all)yield break;
        for(int i=0;i<all.length;i++)
            if(all.getDyn(i) is dc.Entity {destroyed:false} f && f is ForceField or BossDoor &&
                SameNativeProxy(f._level,level) && ArenaRoom(level,f.cx,f.cy)?.id==room.id)yield return f;
    }

    private static bool Locked(dc.Entity e)=>e switch
    {
        ForceField f=>f.closed, BossDoor d=>d.locked, _=>false
    };

    // A "safe" floor somewhere on the map may be unreachable from the
    // current fight. Apply the same boundary to saved cells and helpers.
    private bool ArenaReviveFloor(Level level,int x,int y)
    {
        if(!FreeRoutes || localArenaGate==null || arenaView is not {Done:false,Health:{} h})return true;
        if(!arenaWorld.SameGrid(_safeReviveScope.World) || ArenaFrame.Parse(h) is not {} frame)return false;
        int tx=h.HasLanding?h.LandingX:h.X,ty=h.HasLanding?h.LandingY:h.Y;
        if(ArenaRoom(level,tx,ty) is not {} room || ArenaRoom(level,x,y)?.id!=room.id ||
            frame.Flames is {} fire && (y+3)*24>=fire)return false;
        bool Between(int cx)=>cx>=Math.Min(tx,x) && cx<=Math.Max(tx,x);
        return !frame.Fields.Any(f=>f.Closed && Between(f.X)) &&
            !frame.Doors.Any(f=>f.Closed && Between(f.X)) &&
            !ArenaFields(level,room).Any(w=>Locked(w) && Between(w.cx));
    }

    private static string CheckpointFields(Level level,Mob boss)
    {
        if(ArenaRoom(level,boss.cx,boss.cy) is not {} room)return "";
        var local=ArenaFields(level,room).ToArray();
        string Pack<T>(string prefix)
        {
            var fields=local.Where(f=>f is T).Select(f=>new ArenaField(f.cx,f.cy,Locked(f)).Wire).ToArray();
            return fields.Length is >0 and <=4 ? prefix+string.Join(',',fields):"";
        }
        return Pack<ForceField>(".bf:")+Pack<BossDoor>(".bd:");
    }

    private static bool ResolveFields(Level level,ArenaHealth h,ArenaFrame parsed,
        out List<(dc.Entity Wall,bool Closed)> changes)
    {
        var pending=changes=new();
        if(parsed.Gates==0)return true;
        if(ArenaRoom(level,h.X,h.Y) is not {} room)return false;
        var local=ArenaFields(level,room).ToArray();
        bool Match<T>(ArenaField[] fields)
        {
            if(fields.Length==0)return true;
            if(local.Count(f=>f is T)!=fields.Length)return false;
            foreach(var item in fields)
            {
                var matches=local.Where(f=>f is T && f.cx==item.X && f.cy==item.Y).ToArray();
                if(matches.Length!=1)return false;
                if(Locked(matches[0])!=item.Closed)pending.Add((matches[0],item.Closed));
            }
            return true;
        }
        return Match<ForceField>(parsed.Fields) && Match<BossDoor>(parsed.Doors);
    }

    private static void ApplyFields(List<(dc.Entity Wall,bool Closed)> changes,bool finished=false)
    {
        foreach(var (wall,closed) in changes)
        {
            if(wall.destroyed || Locked(wall)==closed || !closed && !finished)continue;
            if(wall is ForceField field)
            {
                if(closed)field.close(false);
                else field.open();
            }
            else if(wall is BossDoor seal)
            {
                if(closed)seal.closeAndLock(null);
                else seal.openAndUnlock(HaxeProxy.Runtime.Ref<int>.Null);
            }
        }
    }

    private static ArenaPlatforms? CapturePlatforms(DookuBeast beast)
    {
        if(beast.floatingPlatforms is not {length:>0 and <=64} floors)return null;
        ulong unsafeSlots=0;
        for(int i=0;i<floors.length;i++)
            if(floors.getDyn(i) is not DookuBreakableFloor {destroyed:false,enabled:true} pad ||
                !SameNativeProxy(pad._level,beast._level) || pad.targetedOrBroken())unsafeSlots|=1UL<<i;
        return new(floors.length,unsafeSlots);
    }

    private static bool VerifiedBeastFloor(DookuBeast boss,FloatingPlatform floor,ArenaPlatforms state)
    {
        if(floor is not DookuBreakableFloor {destroyed:false,enabled:true} pad ||
            !SameNativeProxy(pad._level,boss._level) ||
            boss.floatingPlatforms is not {length:>0 and <=64} floors)return false;
        for(int i=0;i<floors.length;i++)
            if(floors.getDyn(i) is DookuBreakableFloor item && SameNativeProxy(item,pad))
                return state.Allows(i,floors.length) && !pad.targetedOrBroken();
        return false;
    }

    private static bool BeastLanding(Level level,Mob boss,int x,int y,ArenaPlatforms? owner)
    {
        if(boss is not DookuBeast beast)return true;
        if(beast.floatingPlatforms is not {length:>0 and <=64} floors)return false;
        if(owner is {} authority && authority.Count!=floors.length)return false;
        for(int i=0;i<floors.length;i++)
        {
            if(floors.getDyn(i) is not DookuBreakableFloor {destroyed:false} pad ||
                !SameNativeProxy(pad._level,level))return false;
            if(x<pad.get_leftX() || x>=pad.get_rightX() || Math.Abs(y+1-pad.get_floorY())>1)continue;
            if(!pad.enabled || pad.targetedOrBroken() || owner?.Allows(i,floors.length)==false)return false;
        }
        return true;
    }

    // #7163 uses pixel Y and moves upwards. Never move a follower down
    // through the fire just because an older snapshot was lower in the tower.
    private static bool SafeArenaTowerLanding(Level level,Mob boss,int x,int y,int? flames)
    {
        if(boss is not AmazonBase servant)return true;
        if(servant.manager is not {destroyed:false} manager ||
            !SameNativeProxy(manager._level,level) || !SameNativeProxy(manager.hero,me) ||
            ArenaRoom(level,x,y) is not {} room)return false;
        if(room.rType?.ToString()=="Boss" && !MobSync.HasServantFireStop(room))return false;
        if(manager.fireInitDone && (y+3)*24>=manager.fireTargetY)return false;
        return flames==null || flames<=(level.map.hei+16)*24 && (y+3)*24<flames;
    }

    private static void RestoreTower(AmazonBase servant,int? flames)
    {
        var manager=servant.manager;
        if(manager is not {destroyed:false} || !SameNativeProxy(manager.hero,me))return;
        manager.updateCurrentRoom();
        if(manager.fireInitDone && flames is >0 && flames.Value<manager.fireTargetY)
            manager.fireTargetY=flames.Value;
    }
}
