using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class SweepRoute(BeholderTtcl t,NetNode net,int id,int key,long opened,int level,
        int left,int width)
    {
        internal readonly NetNode Net=net;
        internal readonly CombatSeat? Seat=net.LocalSeat;
        internal readonly bool Authority=net.DrivesCombat;
        internal readonly BeholderTtcl Actor=t;
        internal readonly Beholder Parent=t.bldr;
        internal readonly dc.pr.Level Floor=t._level;
        internal readonly dc.tool.skill.OldMobSkill Skill=t.sweepAtk;
        internal readonly int Id=id,Key=key,Begin=t.sweepBeginX,Level=level,Left=left,Width=width;
        internal readonly long Open=opened,At=Environment.TickCount64;
        internal readonly double Frame=GetCurrentFrame(t);
        internal long Last=opened;
        internal double? EdgeX;
        internal bool Crossed,Announcing;

        internal bool Bound(BeholderTtcl arm) =>
            !arm.destroyed && arm.life>0 && IsSameNativeEntity(Actor,arm) &&
            SameNativeMobLevel(arm._level,Floor) && ModEntry.SameNativeProxy(Skill,arm.sweepAtk) &&
            IsSameNativeEntity(arm.bldr,Parent) && arm.sweepBeginX==Begin;

        internal bool Live(BeholderTtcl arm) =>
            Net==LobbySession.NetRef && Net.DrivesCombat==Authority && Net.LocalSeat==Seat &&
            Bound(arm) && EarlyArenaLive(arm,Net) && arm.sweepEnable &&
            Parent is {destroyed:false,isDying:false} && SameNativeMobLevel(Parent._level,Floor) &&
            IsSameNativeEntity(arm,ApiTryGetMobBySyncId(Id)) &&
            EyeSweepCue.Live(At,Environment.TickCount64,GetCurrentFrame(arm)-Frame);
    }

    private static readonly ConditionalWeakTable<BeholderTtcl,SweepRoute> sweepRoutes=new();

    private static BeholderTtcl SweepActor(BeholderTtcl t) =>
        ApiTryGetMobBySyncId(ApiTryGetSyncId(t)) is BeholderTtcl live && IsSameNativeEntity(live,t) ? live : t;

    private static SweepRoute? TryEyeSweep(BeholderTtcl t) =>
        sweepRoutes.TryGetValue(t,out var route) || sweepRoutes.TryGetValue(SweepActor(t),out route) ? route : null;

    private static void ArmEyeSweep(BeholderTtcl t,NetNode net,long seq,int key)
    {
        if(seq is <=0 or >int.MaxValue || !EarlyArenaLive(t,net) || !t.isSweepingAttk ||
           !t.sweepEnable || t.sweepArea==null || t.bldr==null || t.sweepAtk is not {} skill ||
           !IsSameNativeEntity(skill.owner,t) || !TryGetMobSyncId(t,out int id) || id<=0 ||
           !EarlyArenaCue.Read(EyeSweepCue.Start,key,0,out _,out int level,out int begin) ||
           level<1 || begin!=t.sweepBeginX || t.get_pf() is not {} pf ||
           !EarlyArenaCue.SweepEdge(begin,pf.left,pf.wid))return;
        var actor=SweepActor(t);
        sweepRoutes.Remove(actor);
        var route=new SweepRoute(actor,net,id,key,seq,level,pf.left,pf.wid);
        sweepRoutes.Add(actor,route);
#if TOGETHER_QA
        QaEyeSweep("sweepStart",t,route);
#endif
    }

    private static void PublishEyeSweep(BeholderTtcl t,SweepRoute route,string wire)
    {
        if(!route.Authority || !route.Live(t) || !TryGetCurrentLevelIdentityToken(out int token))return;
        PublishHostMobAttack(route.Net,t,wire,false,(int)route.Open,route.Id,token,route.Net.id,
            GetWorldX(t),GetWorldY(t),NormalizeDir(t.dir));
    }

    private static void CloseEyeSweep(BeholderTtcl t,SweepRoute route,bool cancel)
    {
        if(!sweepRoutes.Remove(route.Actor))return;
        if(route.Authority)
        {
            if(!cancel)PublishEyeSweep(t,route,EyeSweepCue.Close);
        }
        else if(cancel && t.isSweepingAttk && route.Bound(t) && !route.Floor.destroyed)
        {
            // #19673 PCs 29..130 undo the native hitbox, resistances,
            // visual state and cooldown exactly as the local sweep ends.
            t.onCooldownEnd("endSweeping".AsHaxeString(),0);
        }
#if TOGETHER_QA
        if(!t.destroyed && EarlyArenaLive(t,route.Net))QaEyeSweep("sweepEnd",t,route);
#endif
    }

    private static void ReceiveEyeSweep(BeholderTtcl t,string wire,int? key,bool area,int peer,int dir,
        long seq,double x,double y)
    {
        if(TryEyeSweep(t) is not {Authority:false} route || !route.Live(t) || !t.isSweepingAttk ||
           !EyeSweepCue.Accept(wire,key,route.Open,route.Last,seq,peer,route.Net.LocalSeat?.Owner??1,
               area,dir,x,y,GetWorldY(t),route.Begin,route.Left,route.Width))return;
        route.Last=seq;
        if(wire==EyeSweepCue.Close){CloseEyeSweep(t,route,true);return;}
        if(route.Crossed)return;
        route.EdgeX=Math.Clamp(x/24.0-route.Begin,0,.999999);
        // A kill can follow the wire within a single physics step. Consume
        // the confirmed transition while this exact arm is alive. This
        // never compensates for movement or rolls an additional hit.
        route.Announcing=true;
        try { t.updateSweepingAttk(); }
        finally { route.Announcing=false; }
    }

    private static void InstallEyeSweeps()
    {
        // #19685 multiplies both buried and exposed travel by the local
        // tentacle level. A remote kill may have promoted the host first.
        Hook_BeholderTtcl.getMoveSpeedMul+=(orig,t)=>
        {
            double speed=orig(t);
            return t.isSweepingAttk && TryEyeSweep(t) is {Authority:false} route && route.Live(t)
                ? EyeSweepCue.Speed(speed,t.bLevel,route.Level) : speed;
        };
        Hook_BeholderTtcl.hitSweep+=(orig,t,target)=>
        {
            // #19689 enters the native emerge branch and checks the attack
            // area in one method. Only a physics step can spend that hit.
            if(TryEyeSweep(t) is {Announcing:true})return;
#if TOGETHER_QA
            bool watch=IsSameNativeEntity(target,ModEntry.me) && EarlyArenaLive(t,LobbySession.NetRef);
#endif
            orig(t,target);
#if TOGETHER_QA
            if(watch && TryEyeSweep(t) is {} route)QaEyeSweep("sweepContact",t,route);
#endif
        };
        Hook_BeholderTtcl.updateSweepingAttk+=(orig,t)=>
        {
            if(TryEyeSweep(t) is not {} route){orig(t);return;}
            if(!route.Live(t))
            {
                CloseEyeSweep(t,route,true);
                if(t.isSweepingAttk)orig(t);
                return;
            }
            if(!route.Authority)
            {
                // A concealment snapshot can precede the actual callback.
                // #19689 PCs 0..13 require BOTH the chosen cell and the
                // buried flag. Let that exact native branch raise the arm.
                t._isInGround=!route.Crossed;
                if(!route.Crossed)
                {
                    if(route.EdgeX is {} edge)
                    {
                        if(t.get_pf() is not {} pf || pf.left!=route.Left || pf.wid!=route.Width)
                        {CloseEyeSweep(t,route,true);return;}
                        t.cx=route.Begin;
                        t.xr=edge;
                        route.EdgeX=null;
                    }
                    else if(t.cx==route.Begin)return;
                }
            }
            orig(t);
            if(!route.Crossed && t.isSweepingAttk && t.shouldCheckSweep && !t._isInGround)
            {
                route.Crossed=true;
#if TOGETHER_QA
                QaEyeSweep("sweepCross",t,route);
#endif
                if(route.Authority)PublishEyeSweep(t,route,EyeSweepCue.Cross);
            }
        };
        Hook_BeholderTtcl.fixedUpdate+=(orig,t)=>
        {
            bool active=t.isSweepingAttk;
            orig(t);
            if(!t.destroyed && !t.isSweepingAttk && (active || sweepRoutes.TryGetValue(t,out _)) &&
               TryEyeSweep(t) is {} route)
                CloseEyeSweep(t,route,false);
        };
    }
}
