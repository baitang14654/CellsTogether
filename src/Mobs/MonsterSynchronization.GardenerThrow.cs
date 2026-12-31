using dc.en.mob.boss;
using dc.en.mob.boss.gardener;
using dc.tool.skill;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class GardenThrow(GardenerBoss boss,GardenWindup cast,Mushroom body,int key,int aim)
    {
        internal readonly GardenerBoss Boss=boss;
        internal readonly GardenWindup Cast=cast;
        internal readonly Mushroom Body=body;
        internal readonly int Key=key,Aim=aim;
#if TOGETHER_QA
        internal int Bumps;
        internal double X,Y;
#endif
    }

    [ThreadStatic] private static GardenThrow? gardenThrow;

    private static bool SameGardenMushroom(GardenerBoss b,Mushroom m) =>
        m is {destroyed:false,sideOfTheRoom:0,thrown:false} && IsSameNativeEntity(b,m.coll) &&
        SameNativeMobLevel(b._level,m._level);

    // The animation in #1527 runs three frames before #4961. Hold this
    // one callback until its own receipt, not until the damage packet.
    private static bool HoldGardenThrow(OldMobSkill skill) =>
        !skill.attackAnimDone && skill.owner is GardenerBoss b && skill.id?.ToString()==GardenThrowCue.Skill &&
        LobbySession.NetRef is {DrivesCombat:false} n && EarlyBossLive(b,n) &&
        GardenState(b,n).Active.TryGetValue(GardenThrowCue.Skill,out var active) &&
        ModEntry.SameNativeProxy(skill,active.Skill);

    private static void InstallGardenThrow()
    {
#if TOGETHER_QA
        InstallGardenThrowEvidence();
#endif
        // Only caller in v35: @29539 PC130. #9482 plays the actual sound
        // and animation, configures gravity, bumps and arms this same body.
        Hook_Mushroom.popUp+=(orig,m,cell)=>
        {
            if(gardenThrow is {} replay && !replay.Cast.Thrown && IsSameNativeEntity(m,replay.Body) &&
               SameGardenMushroom(replay.Boss,m))
            {
                replay.Cast.Thrown=true;
                orig(m,replay.Aim);
                return;
            }
            if(m.coll is not {} b || LobbySession.NetRef is not {DrivesCombat:true} n ||
               !SameGardenMushroom(b,m) || !EarlyBossLive(b,n) ||
               !GardenState(b,n).Active.TryGetValue(GardenThrowCue.Skill,out var cast) || cast.Thrown ||
               !GardenOwns(b,cast.Skill,GardenThrowCue.Skill) || b.mushes is not {length:>0} list ||
               list.getDyn(0) is not Mushroom first || !IsSameNativeEntity(m,first) ||
               cast.Phase!=b.phase || cast.Rush!=(b.bossRushModifiers?.enabled==true) ||
               GetCurrentFrame(b)-cast.Frame is <0 or >300)
            {
                orig(m,cell);
#if TOGETHER_QA
                QaUnboundGardenThrow(m,cell);
#endif
                return;
            }
            double x=GetWorldX(m),y=GetWorldY(m);
            int key=GardenThrowCue.Pack(cast.Phase,cast.Rush,cast.Open,x,cell);
            if(key==0 || cell>=b._level.map.wid || !ImpactPosition(b,x,y))
            {
                orig(m,cell);
#if TOGETHER_QA
                QaUnboundGardenThrow(m,cell);
#endif
                return;
            }
            var prior=gardenThrow;
            var shot=gardenThrow=new(b,cast,m,key,(int)cell);
            try
            {
                orig(m,cell);
                if(!m.thrown || m.destroyed)return;
                cast.Thrown=true;
#if TOGETHER_QA
                QaGardenThrow("launch",shot,0);
#endif
                PublishEarlyBody(b,GardenThrowCue.Wire,key,x,y);
            }
            finally{gardenThrow=prior;}
        };
    }

    private static void ReceiveGardenThrow(GardenerBoss b,GardenBook book,int? key,long seq,double x,double y)
    {
        if(!book.Active.TryGetValue(GardenThrowCue.Skill,out var cast) || cast.Thrown ||
           !GardenOwns(b,cast.Skill,GardenThrowCue.Skill) || cast.Skill.attackAnimDone ||
           cast.Phase!=b.phase || cast.Rush!=(b.bossRushModifiers?.enabled==true) ||
           b.mushes is not {length:>0} list)return;

        // Seeds can hit the ground in a different order on the two machines.
        // Select the same planted body. Never synthesize a second explosion
        // if that mushroom has already been consumed by a local player.
        Mushroom? chosen=null;
        int index=-1;
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is not Mushroom m || !SameGardenMushroom(b,m) ||
               !GardenThrowCue.AtOrigin(x,y,GetWorldX(m),GetWorldY(m)))continue;
            if(chosen!=null)return;
            chosen=m;
            index=i;
        }
        if(chosen==null || !GardenThrowCue.Read(key,cast.Phase,cast.Rush,cast.Open,book.Last,seq,
           GetCurrentFrame(b)-cast.Frame,x,b._level.map.wid,out int cell))return;
        book.Last=seq;
        var prior=gardenThrow;
        var shot=gardenThrow=new(b,cast,chosen,key.GetValueOrDefault(),cell);
        try
        {
            WithClientNetworkAttackReplayContext(b,()=>
            {
                var skill=cast.Skill;
                if(index>0)
                {
                    // Preserve the order of the remaining native list.
                    list.splice(index,1);
                    list.insert(0,chosen);
                }
                // Keep the original planted object. Restore the owner's
                // authentic fractional coordinate before #9482 picks its
                // launch direction and #9492 begins local collision tests.
                chosen.xr=x/24.0-chosen.cx;
                chosen.updateLastSprPos();
                chosen.willBeThrown=true; // #9414 PC479
                // @29539 PC84..106 writes cx,xr,cy but keeps the previous
                // yr. A replica standing on the same edge can be represented
                // as (cy+1,0) rather than (cy,1). Preserve this body's feet.
                b.yr=chosen.yr;
                skill.attackAnimDone=true;
                skill.dynOnAttackAnim?.Invoke();
                skill.fxAnimStartF=Math.Clamp(skill.chargeMaxF-skill.chargeF,0,skill.chargeMaxF);
#if TOGETHER_QA
                QaGardenThrow("launch",shot,seq);
#endif
            });
        }
        catch(Exception ex){Log.Warning(ex,"[MobsSync] Gardener shovelUp failed seq={Seq}",seq);}
        finally{gardenThrow=prior;}
    }
}
