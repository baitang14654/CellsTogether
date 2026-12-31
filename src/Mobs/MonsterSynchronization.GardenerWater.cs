using dc.en.mob.boss;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class GardenWater(GardenerBoss b,long seq=0)
    {
        internal readonly GardenerBoss Owner=b;
        internal readonly long Seq=seq;
        internal bool Shower,Fired;
        internal double Spray,X,Y;
        internal int Dir;
    }
    [ThreadStatic] private static GardenWater? gardenWater;

    private static void InstallGardenWater()
    {
        Hook_GardenerBoss.wateringCan+=(orig,b,loops,speed)=>
        {
            if(LobbySession.NetRef is not {DrivesCombat:true} n || !EarlyBossLive(b,n))
            {orig(b,loops,speed);return;}
            var prior=gardenWater;
            var water=new GardenWater(b);
            gardenWater=water;
            try{orig(b,loops,speed);}
            finally{gardenWater=prior;}
            // #9402 includes a few spray-only ticks without the attack.
            if(water.Shower && !water.Fired && EarlyBossLive(b,n) && TryGetMobSyncId(b,out int id) &&
               TryGetCurrentLevelIdentityToken(out int token))
                PublishHostMobAttack(n,b,GardenerCue.Mist,false,1,id,token,n.id,water.X,water.Y,water.Dir);
        };
        dc.Hook_Fx.waterShower+=(orig,fx,x,y,width,height,color)=>
        {
            orig(fx,x,y,width,height,color);
            if(gardenWater is not {} pulse || !SameNativeMobLevel(fx.level,pulse.Owner._level) ||
               color!=pulse.Owner.waterPoisonColorLight || width!=30 || height!=10)return;
            pulse.Shower=true;
            pulse.Dir=NormalizeDir(pulse.Owner.dir);
            pulse.X=x-pulse.Dir*20;
            pulse.Y=y+pulse.Owner.hei*.5-55;
#if TOGETHER_QA
            QaGarden("shower",pulse.Owner,"wateringCan",pulse.Seq,0,
                new {x,y,width,height,color,pulse.Owner.hei});
#endif
        };
        dc.Hook_Fx.mushSpores+=(orig,fx,x,y,drift,index,scale)=>
        {
            orig(fx,x,y,drift,index,scale);
            if(gardenWater is not {} pulse || !SameNativeMobLevel(fx.level,pulse.Owner._level) ||
               index!=0 || scale!=.2 || drift is <(-.5) or >.5)return;
            pulse.Spray=drift;
#if TOGETHER_QA
            QaGarden("spray",pulse.Owner,"wateringCan",pulse.Seq,0,new {x,y,drift,index,scale});
#endif
        };
    }

    // #9402 PCs 318..425 + 485..519. Only the local presentation is
    // repeated. The damage area is built separately and remains native.
    private static void RenderGardenWater(GardenerBoss b,double x,double y,int dir,double? spray,long seq)
    {
        if(b._level.fx is not {} fx || b._level.map is not {} map)return;
        var prior=gardenWater;
        gardenWater=new(b,seq);
        try
        {
            double cy=y-b.hei*.5;
            int color=b.waterPoisonColorLight;
            b.dir=dir;
            fx.waterShower(x+dir*20,cy+55,30,10,color);
            fx.waterSpout(x+dir*15+25,cy+65,1,color);
            fx.waterSpout(x+dir*15-15,cy+65,-1,color);
            if(spray is {} drift)
            {
                double ground=(map.getGroundY(b.cx,b.cy)+1)*24.0;
                fx.mushSpores(x,ground,drift,0,.2);
            }
        }
        catch(Exception ex){Log.Warning(ex,"[MobsSync] Gardener shower failed seq={Seq}",seq);}
        finally{gardenWater=prior;}
    }

    // PC567..580 belongs to the damage branch alone and follows #4962.
    private static void AnimateGardenWater(GardenerBoss b)
    {
        if(b.spr!=null && b.getOldSkillInfos("wateringCan".AsHaxeString())?.execAnim is {} anim)
            b.spr.get_anim()?.play(anim,null,null)?.loop(null);
    }
}
