using dc.en;
using dc.en.mob;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // A moving target can cross a distance threshold between the release
    // and its replay. Only carry the native #28126 speed or #21741 angle.
    // Damage, spin, gravity and projectile identity remain native.
    private sealed class AddLaunch(Mob owner,double? confirmed,int direction,long sequence)
    {
        internal readonly Mob Owner=owner;
        internal readonly double? Confirmed=confirmed;
        internal readonly int Facing=direction;
        internal readonly long Sequence=sequence;
        internal int? Value;
    }

    [ThreadStatic] private static AddLaunch? addLaunch;

    private static int? WithAddLaunch(Mob owner,double? confirmed,Action execute,int direction=0,long sequence=0)
    {
        var previous=addLaunch;
        var current=new AddLaunch(owner,confirmed,direction,sequence);
        addLaunch=current;
        try {execute();return current.Value;}
        finally {addLaunch=previous;}
    }

    private static void InstallBeastLaunches()
    {
        // Merman keeps Archer's attack animation (#20626/#19507). It calls
        // lookAt (#27411:24) *after* the wire facing was applied but before
        // #28347:19 chooses the ray. Only that committed replica is pinned.
        Hook_Mob.lookAt+=(orig,m,target)=>
        {
#if TOGETHER_QA
            using var cross=addLaunch is {Owner:Merman gunner} setup && IsSameNativeEntity(m,gunner)
                ? ModEntry.Instance?.QaCrossPackAim(gunner,target,setup.Facing,setup.Sequence) : null;
#endif
            if(addLaunch is not {Owner:Merman fish,Facing:1 or -1,Sequence:>0} cast ||
               !IsSameNativeEntity(m,fish) || target==null || !IsSameNativeEntity(target,m.aTarget) ||
               clientCommittedFinish is not {owner:Mob source} skill ||
               !IsSameNativeEntity(source,fish) || skill.id?.ToString()!="shoot")
            {orig(m,target);return;}
            m.dir=cast.Facing;
#if TOGETHER_QA
            Serilog.Log.Information("[PackFaceQA] id={Id} seq={Seq} dir={Dir} x={X} target={Target} at={At}",
                ApiTryGetSyncId(m),cast.Sequence,m.dir,GetWorldX(m),GetWorldX(target),Environment.TickCount64);
#endif
        };
        dc.en.bu.Hook__BoneThrowerBullet.__constructor__+=(orig,bone,owner,attack,angle,speed)=>
        {
            var cast=addLaunch;
            bool bound=cast is {Owner:BoneThrower,Value:null} && IsSameNativeEntity(cast.Owner,owner);
            double actual=bound && cast!.Confirmed is {} confirmed?confirmed:angle;
            if(bound)cast!.Value=BeastBoneArc.Encode(actual);
            orig(bone,owner,attack,actual,speed);
#if TOGETHER_QA
            if(bound)ModEntry.Instance?.QaPackShot(cast!.Owner,bone,angle);
#endif
        };
        Hook__HauntedArmorAxe.__constructor__+=(orig,axe,owner,angle,speed,power,tick,spin)=>
        {
            var cast=addLaunch;
            bool bound=cast is {Owner:HauntedArmor,Value:null} && IsSameNativeEntity(cast.Owner,owner);
            double actual=bound && cast!.Confirmed is {} confirmed?confirmed:speed;
            if(bound)cast!.Value=BeastAxeSpeed.Encode(actual);
            orig(axe,owner,angle,actual,power,tick,spin);
#if TOGETHER_QA
            if(bound)ModEntry.Instance?.QaPackShot(owner,axe,speed);
#endif
        };
#if TOGETHER_QA
        dc.Hook_Fx.mermanFireBall+=(orig,fx,x,y,dir,size,entity)=>
        {
            orig(fx,x,y,dir,size,entity);
            if(entity is dc.en.bu.FireBall {atk.source:Merman fish} ball && BeastArenaAdd(fish))
                ModEntry.Instance?.QaPackShot(fish,ball,null);
        };
#endif
    }
}
