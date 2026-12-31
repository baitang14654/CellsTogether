using dc.en;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static long guestControlSequence;
    private sealed class LastControl {public int Effect; public double Seconds; public long At;}
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Mob,LastControl> recentControls=new();
    private static readonly Dictionary<int,(long Lease,long Sequence)> controlSerials=[];
    private static readonly Dictionary<(Mob Target,int Effect),long> sleepingControls=[];

    private static void ReportGuestControl(Mob m,int effect,double seconds)
    {
        if(suppressClientAffectDirtyDepth!=0 || suppressMobHitSendDepth!=0 || !TimedControl.Valid(effect,seconds) ||
           LobbySession.NetRef is not {DrivesCombat:false,IsAlive:true} n || !ModEntry.MayMergeNativeWorld(n) ||
           !MultiplayerSettingsStorage.EnableMobsSync || m.destroyed || m.life<=0 || !SameNativeMobLevel(m._level,currentLevel) ||
           !IsMobHostileToPlayers(m) || !m.hasAffect(effect) || IsSyncQuiescedForTransition() ||
           !TryGetMobSyncId(m,out int id) || id<=0 || ModEntry.me is not {} hero ||
           !IsWithinRangeBox(m,hero,15*24,8*24))return;
        var w=ModEntry.CurrentNativeWorld(m._level);
        if(!w.IsValid)return;
        // A single native thaw can raise the same stun repeatedly in one update.
        var last=recentControls.GetOrCreateValue(m);
        long now=Environment.TickCount64;
        if(last.Effect==effect && last.Seconds==seconds && now-last.At<50)return;
        last.Effect=effect;last.Seconds=seconds;last.At=now;
        n.SendTogether(MobIntent.Control(w,++guestControlSequence,id,effect,seconds,GetWorldX(m),GetWorldY(m)));
    }

    private static bool ReceiveGuestControl(NetNode n,int sender,string[] p)
    {
        if(!MultiplayerSettingsStorage.EnableMobsSync || !MobIntent.Read(p,n.DrivesCombat,sender,true,out var cmd) ||
           ModEntry.Instance is not {} mod ||
           !mod.TryGetHostResidentCombatBranch(n,sender,out var level,out var w,out int px,out int py,requireReady:false,allowActive:true) ||
           !cmd.Matches(w))return true;
        long lease=n.MobLease(sender);
        if(!cmd.NewControl(lease,controlSerials.GetValueOrDefault(sender)))return true;
        var (gen,_,id,x,y,seq,effect,sec)=cmd;
        var active=SameNativeMobLevel(level,currentLevel);
        Mob? m=null;
        double ox=0,oy=0;
        if(active)
        {
            m=ApiTryGetMobBySyncId(id);
            if(m==null || m.destroyed || gen!=s_levelIdentityToken)return true;
            ox=GetWorldX(m);oy=GetWorldY(m);
        }
        else if(GetResidentScope(level,n,gen) is {} scope && level.entities is {length:<=6000} actors)
        {
            for(int i=0;i<actors.length;i++)
                if(actors.getDyn(i) is Mob {destroyed:false} candidate && CanSimulateLocalBranchMob(candidate) &&
                   scope.Identities.TryGetValue(ResidentKey(candidate),out var witness) && witness.Id==id)
                {m=candidate;ox=witness.LastX;oy=witness.LastY;break;}
        }
        if(m is not {destroyed:false,life:>0} || !SameNativeMobLevel(m._level,level) ||
           !IsMobHostileToPlayers(m) || IsNativeMobDamageBlockedByConcealment(m) ||
           !TimedControl.InReach(x,y,ox,oy,px,py))return true;
        controlSerials[sender]=(lease,seq);
        // Don't copy the predicted affect list. Re-run vanilla resistance and boss immunity.
        m.setAffectS(effect,sec,HaxeProxy.Runtime.Ref<double>.Null,true);
        if(m.destroyed || !m.hasAffect(effect))return true;
        if(active)TryMarkMobAffectDirty(m);
        else
        {
            double duration=m.getHighestAffectDurationS(effect);
            if(TimedControl.Valid(effect,duration))
                sleepingControls[(m,effect)]=Environment.TickCount64+(long)Math.Ceiling(duration*1000);
            residentNextWire=0;
        }
#if TOGETHER_QA
        Log.Information("[QA655] host control peer={Peer} actor={Id} affect={Effect} active={Active} secs={Time}",sender,id,effect,active,m.getHighestAffectDurationS(effect));
#endif
        return true;
    }

    private static readonly int[] parkedEffects=[5,8,15,23,46];

    // Capture finite controls already running when a level was parked, including
    // EliteShrine's short spawn protection. Script-owned permanent locks stay intact.
    private static void RememberParkedDurations(Mob m,long now)
    {
        foreach(int id in parkedEffects)
        {
            if(sleepingControls.ContainsKey((m,id)) || !m.hasAffect(id))continue;
            double seconds=m.getHighestAffectDurationS(id);
            if(seconds>0 && seconds<=(id==5?2:12))
                sleepingControls[(m,id)]=now+(long)Math.Ceiling(seconds*1000);
        }
    }

    // A parked sublevel does not tick its native durations. Don't keep a frozen enemy there forever.
    private static void ExpireSleepingControls(long now)
    {
        if(sleepingControls.Count==0)return;
        foreach(var (key,until) in sleepingControls.ToArray())
        {
            var (mob,id)=key;
            if(mob.destroyed || mob.life<=0 || mob._level is not {destroyed:false} || !mob.hasAffect(id))
            { sleepingControls.Remove(key);continue; }
            if(now<until && !SameNativeMobLevel(mob._level,currentLevel))continue;
            sleepingControls.Remove(key);
            double factor=TimedControl.ResumeFactor(id,mob.getHighestAffectDurationS(id),until-now);
            if(factor==0)mob.removeAllAffects(id);
            else if(factor<1)
            {
                mob.multiplyAffect(id,factor);
#if TOGETHER_QA
                Log.Information("[QA660] resumed effect={Effect} factor={Factor} remaining={Remaining} actual={Actual}",
                    id,factor,(until-now)/1000.0,mob.getHighestAffectDurationS(id));
#endif
            }
            residentNextWire=0;
        }
    }
}
