using System.Runtime.CompilerServices;
using dc.en.mob.boss.giant;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // @30314 merely arms the falling cooldown. A secondary hand may already
    // be idle. #7777 can next enter #7772 seconds later, or not at all.
    // Restarting startAction here would also pick a new local tracking target.
    private const int SideWaiting=0x2a000001,SideReady=0x2a000002;
    private const string SideDrop="@gs:drop",SideFloor="@gs:floor";
    private sealed class SideFall(SecondaryHand h,NetNode n,long room,long seq)
    {
        internal readonly NetNode Net=n;
        internal readonly int Open=(int)seq,Id=ApiTryGetSyncId(h),Uid=h.__uid;
        internal readonly bool Host=n.DrivesCombat;
        internal readonly CombatSeat? Seat=n.LocalSeat;
        internal readonly long Lease=n.MobLease(n.LocalSeat?.Owner??1);
        internal readonly double Born=h._level.ftime;
        internal long Last=seq;
        internal bool Dropping,Landing,Done;
        internal bool Live(SecondaryHand b)=>!Done && Net==LobbySession.NetRef && Net.IsAlive &&
            Host==Net.DrivesCombat && (Host || Seat!=null && Seat==Net.LocalSeat && Lease>0 &&
            Lease==Net.MobLease(Seat.Owner)) && room==ModEntry.Instance?.PassageRoom && !b.destroyed &&
            b.life>0 && b.__uid==Uid && Id>0 && IsSameNativeEntity(ApiTryGetMobBySyncId(Id),b) &&
            b.curAction is {} act && (int)act.Index is 0 or 2 && b.giant!=null &&
            b._level.ftime-Born is >=0 and <=1500 && b.delayer!=null &&
            HasMobCooldownKey(b,FallingFist) && InGiantBattle(b.giant,Net);
    }

    private static readonly ConditionalWeakTable<HandBase,SideFall> sideFalls=new();

    private static int ArmSideFall(SecondaryHand h,long seq,bool host)
    {
        var key=GridKey(h);
        sideFalls.Remove(key);
        if(seq is <=0 or >int.MaxValue || h.destroyed || ModEntry.Instance is not {PassageRoom:>0} mod ||
           LobbySession.NetRef is not {} n || n.DrivesCombat!=host || !HasMobCooldownKey(h,FallingFist))return 0;
        var run=new SideFall(h,n,mod.PassageRoom,seq);
        if(!run.Live(h))return 0;
        sideFalls.Add(key,run);
        return (int)h.curAction.Index==2?SideReady:SideWaiting;
    }

    private static void SideReceipt(SecondaryHand h,SideFall run,bool landing,double x,double y,int scheduled=0)
    {
        if(run.Host && TryGetCurrentLevelIdentityToken(out int token))
            PublishHostMobAttack(run.Net,h,landing?SideFloor:SideDrop,false,run.Open,run.Id,token,
                run.Net.id,x,y,NormalizeDir(h.dir));
#if TOGETHER_QA
        if(towerWitness)TowerRecord(h,landing?"sideFloor":"sideDrop","stomp",run.Open,new {x,y,h.cx,scheduled});
#endif
    }

    private static void InstallSideFalls()
    {
        // #7743 cancels FallingFist on interruption. A later unrelated
        // cooldown with this ID must not satisfy an earlier drop marker.
        Hook_HandBase.interruptSkills+=(orig,h)=>
        {
            SideFall? pending=null;
            if(h is SecondaryHand side && sideFalls.TryGetValue(GridKey(h),out var run) &&
               !run.Done && run.Uid==side.__uid && HasMobCooldownKey(h,FallingFist))
                pending=run;
            orig(h);
            // The delegate can re-enter interruptSkills while clearing
            // the old skill. Only the innermost confirmed removal wins.
            if(pending==null || pending.Done || h.destroyed || HasMobCooldownKey(h,FallingFist))return;
            pending.Done=true;
#if TOGETHER_QA
            if(towerWitness && !pending.Dropping)
                TowerRecord(h,"sideStop","stomp",pending.Open,new {cleared=true,once=true,
                    phaseReset=towerChangingLevel!=null && IsSameNativeEntity(h.giant,towerChangingLevel)});
#endif
        };
        Hook_HandBase.updateStomp+=(orig,hand)=>
        {
            if(hand is not SecondaryHand h || !sideFalls.TryGetValue(GridKey(h),out var run) || !run.Live(h))
            {orig(hand);return;}
            double x=GetWorldX(h),y=GetWorldY(h);
            if(!run.Dropping)
            {
                if(!run.Host)return;
                run.Dropping=true;
                SideReceipt(h,run,false,x,y);
            }
            bool floor=y>=h.giant.combatZoneCYMax*24.0;
            if(floor && !run.Host && !run.Landing)
            {
                h.cancelVelocities();
                return;
            }
            int before=floor?h.delayer.delays.length:0;
            orig(hand);
            if(floor && !HasMobCooldownKey(h,FallingFist))
            {
                run.Done=true;
                // #7772 schedules one task per shock and one resetAction.
                SideReceipt(h,run,true,x,y,h.delayer.delays.length-before-1);
            }
        };
    }

    private static void ReceiveSideFall(SecondaryHand h,string step,int? tag,long seq,bool area,int sender,double x,double y)
    {
        if(area || !sideFalls.TryGetValue(GridKey(h),out var run) || run.Host || tag!=run.Open ||
           sender!=run.Seat?.Owner || seq<=run.Last || !run.Live(h) || IsMobCulledLocally(h) ||
           !double.IsFinite(x) || !double.IsFinite(y) || h._level?.map is not {} map ||
           x<0 || y<0 || x>=map.wid*24.0 || y>=map.hei*24.0)return;
        var g=h.giant;
        double floor=g.combatZoneCYMax*24.0;
        bool land=step==SideFloor;
        if(land!=run.Dropping || y>floor+96 || land && y<floor ||
           GiantAction(g,2) is not {} plunge)return;
        run.Last=seq;
        WithReplicaNativeEffectTransaction(h,()=>
        {
            h.stopMove();
            h.curAction=plunge;
            h.setPosPixel(x,y);
            if(!land)
            {
                run.Dropping=true;
                SideReceipt(h,run,false,x,y);
                return;
            }
            // Only the original callback can consume FallingFist and queue
            // waves. Its terrain scan starts at cx, including wall cells.
            run.Landing=true;
            try {h.updateStomp();}
            finally {run.Landing=false;}
        });
    }
}
