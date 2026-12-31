using dc.en.mob.boss;
using ModCore.Utilities;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static GardenerBoss? diggingGardener;

    private static bool GardenDigLive(GardenerBoss b,NetNode? net)=>
        EarlyBossLive(b,net) && b.initDone && b.phase is >=1 and <=4 &&
        // #9378 PCs 0..5 keeps the owner in its watering and angry
        // intros even before the room movie exists. A replica does not
        // run that AI branch. Emit its initial exposure only in combat.
        (net?.DrivesCombat!=true || !b.isWateringIntroAnim && !b.isAngryIntroAnim) &&
        b._level.game.curCine is not {destroyed:false};

    private static void InstallGardenDig()
    {
        Hook_GardenerBoss.shovel+=(orig,b,count,speed)=>
            ObserveGardenDig(b,()=>orig(b,count,speed));
        Hook_GardenerBoss.shovelDisappear+=(orig,b)=>ObserveGardenDig(b,()=>orig(b));
        Hook_GardenerBoss.unBuried+=(orig,b)=>ObserveGardenDig(b,()=>orig(b));
        Hook_GardenerBoss.fixedUpdate+=(orig,b)=>
        {
            orig(b);
            // #9375 and #9420 also write isBuried without the #9368 setter.
            if(!b.destroyed && LobbySession.NetRef is {DrivesCombat:true} n && GardenDigLive(b,n))
                SendGardenDig(b,n,GardenDig.State);
        };
        Hook_GardenerBoss.set_isHittable+=(orig,b,allow)=>
        {
            bool result=orig(b,allow);
            if(LobbySession.NetRef is {DrivesCombat:true} n && GardenDigLive(b,n))
                SendGardenDig(b,n,GardenDig.State);
            return result;
        };
        dc.Hook_Fx.stoneExplosion+=(orig,fx,x,y,scale,color,burst,amount)=>
        {
            orig(fx,x,y,scale,color,burst,amount);
            if(diggingGardener is not {} b || scale!=1 || color!=5388842 || burst==true || amount!=null ||
               !SameNativeMobLevel(fx.level,b._level) || LobbySession.NetRef is not {DrivesCombat:true} n ||
               !GardenDigLive(b,n) || Math.Abs(x-GetWorldX(b))>.1 || Math.Abs(y-GetWorldY(b))>.1)return;
            // #9414 & #9416 pass false. #9418 uses the original default.
            SendGardenDig(b,n,burst==null ? GardenDig.Rise : GardenDig.Stones);
        };
#if TOGETHER_QA
        InstallGardenDigEvidence();
#endif
    }

    private static void ObserveGardenDig(GardenerBoss b,Action run)
    {
        if(LobbySession.NetRef is not {DrivesCombat:true} n || !GardenDigLive(b,n)){run();return;}
        var prior=diggingGardener;
        var before=GetTopAnimInstance(GetMobAnimManager(b));
        string? old=before?.group?.ToString();
        diggingGardener=b;
        try{run();}
        finally{diggingGardener=prior;}
        if(!GardenDigLive(b,n))return;
        var after=GetTopAnimInstance(GetMobAnimManager(b));
        string? name=after?.group?.ToString();
        if(after==null || name==old && ModEntry.SameNativeProxy(before,after))return;
        var evt=name switch
        {
            "shovelBurry"=>GardenDig.Bury,"shovelAppear"=>GardenDig.Appear,
            "shovelDisappear"=>GardenDig.Disappear,"shovelEndAppear"=>GardenDig.End,_=>GardenDig.State
        };
        if(evt!=GardenDig.State)SendGardenDig(b,n,evt);
    }

    private static void SendGardenDig(GardenerBoss b,NetNode n,GardenDig evt)
    {
        var book=GardenState(b,n);
        int mask=(b.isBuried?2:0)|(b.isHittable?1:0);
        if(evt==GardenDig.State && mask==book.LastExposure)return;
        double speed=b.currentSpeed;
        if(evt==GardenDig.State && speed<=0)speed=1;
        var body=new GardenDigCue(b.phase,b.bossRushModifiers?.enabled==true,b.isBuried,b.isHittable,evt,speed);
        int key=body.Pack(1);
        double x=GetWorldX(b),y=GetWorldY(b);
        if(key<=0 || !ImpactPosition(b,x,y) || !TryGetMobSyncId(b,out _) ||
           !TryGetCurrentLevelIdentityToken(out _))return;
        PublishEarlyBody(b,GardenDigCue.Wire,key,x,y);
        book.LastExposure=mask;
    }

    private static int StampGardenDig(GardenerBoss b,int raw,long seq)
    {
        if(!GardenDigCue.Read(raw,b.bossRushModifiers?.enabled==true,1,0,out var cue))return 0;
        int key=cue.Pack(seq);
#if TOGETHER_QA
        QaGardenDig("sent",b,cue,seq,key,GetWorldX(b),GetWorldY(b));
#endif
        return key;
    }

    private static void ReceiveGardenDig(GardenerBoss b,GardenBook book,int? key,long seq,double x,double y)
    {
        if(!GardenDigLive(b,book.Net) ||
           !GardenDigCue.Read(key,b.bossRushModifiers?.enabled==true,seq,book.Last,out var cue))return;
        book.Last=seq;
        try
        {
            // #9429 uses isHittable, while #9376 checks isBuried. Do not
            // infer one from the other. #9368 updates targetability too.
            b.isBuried=cue.Buried;
            if(b.isHittable!=cue.Hittable)b.set_isHittable(cue.Hittable);
            if(cue.Dust)
                b._level.fx.stoneExplosion(x,y,1,5388842,cue.Event==GardenDig.Rise?null:false,null);
            if(cue.Animation is {} group && GetMobAnimManager(b) is {} manager && SpriteHasAnimGroup(b.spr,group))
            {
                // The regular pose stream can already have reached this
                // group. Keep that frame. No new AI timer or onEnd callback.
                if(GetTopAnimInstance(manager)?.group?.ToString()!=group)
                    manager.play(group.AsHaxeString(),null,null);
                if(GetTopAnimInstance(manager) is {} top && top.group?.ToString()==group)
                    top.speed=cue.Playback;
            }
#if TOGETHER_QA
            QaGardenDig("applied",b,cue,seq,key.GetValueOrDefault(),x,y);
#endif
        }
        catch(Exception error){Log.Warning(error,"[MobsSync] Gardener burrow failed seq={Seq}",seq);}
    }
}
