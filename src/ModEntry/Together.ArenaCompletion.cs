using dc.en;
using dc.pr;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private long arenaRetireAfter,arenaFinishCheck;
    private bool arenaNeedsCleanup;

    private void ObserveFinishedArena(long now)
    {
        arenaWantsJoin=arenaPendingRecovery=false;
        arenaProtectionEnd=0;
        if(arenaView?.Done!=true)
        {
            // Participating replicas normally consume MOBDIE and their
            // native outro. A returning spectator has no death to replay.
            arenaRetireAfter=now+(localArenaGate==null?0:3000);
            arenaFinishCheck=0;
            arenaNeedsCleanup=!arenaEnding;
            if(Area!="Lighthouse")MarkBossCineCompleted(Area);
        }
    }

    private void TickFinishedArena(NetNode n,Level level,ArenaView view,long now)
    {
        if(now<arenaFinishCheck || now-arenaSeen>3500 ||
            !n.IsHost && (n.LocalSeat is not {} seat || seat.Arena!=view.Id || seat.Epoch!=view.Seat) ||
            level.game?.curCine is {destroyed:false} cine && !IsModFakeDeathCine(cine))return;
        arenaFinishCheck=now+650;
        if(view.Health is {} h && ArenaFrame.Parse(h) is {Gates:>0} frame &&
            ResolveFields(level,h,frame,out var changes))
        {
            // A verified terminal result by itself is not proof that any
            // particular barrier opened. Wait for the native driver.
            if(arenaEnding && n.DrivesCombat && frame.Locked>0 &&
                changes.Count==frame.Locked && changes.All(f=>f.Closed))
                ReportArena(n,"open");
            else if(!arenaEnding && frame.Locked==0)ApplyFields(changes,true);
        }
        if(!arenaNeedsCleanup || now<arenaRetireAfter)return;
        if(FindArenaDoor(level,view.Gate) is {} door)door.used=true;
        if(level.entities is not {length:<=8000} all)return;
        // Use the existing no-credit despawn path only on the exact
        // encounter. Do not run onDie twice on a newly loaded level.
        var remnants=new List<Mob>();
        for(int i=0;i<all.length;i++)
        {
            if(all.getDyn(i) is not Mob {destroyed:false,life:>0} actor ||
                !SameNativeProxy(actor._level,level) || ArenaFrame.Biome(actor.GetType().Name)!=arenaWorld.Map)continue;
            if(!actor.initDone)return;
            remnants.Add(actor);
        }
        foreach(var actor in remnants)MobSync.RetireArenaCopy(actor);
        arenaNeedsCleanup=false;
    }
}
