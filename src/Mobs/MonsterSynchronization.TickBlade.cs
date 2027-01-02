using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class TickBlade(NetNode net,MamaTick b,OldMobSkill skill,int phase,long seq)
    {
        internal readonly NetNode Net=net;
        internal readonly dc.pr.Level Floor=b._level;
        internal readonly OldMobSkill Skill=skill;
        internal readonly int Phase=phase;
        internal readonly long Opened=seq;
        internal readonly double Frame=GetCurrentFrame(b);
        internal long Last=seq;
        internal int Key;
        internal bool Announced,Authorizing;
        internal double Rx;
        internal int Facing;

        internal bool Active(MamaTick tick)
        {
            double age=GetCurrentFrame(tick)-Frame;
            return Net==LobbySession.NetRef && SameNativeMobLevel(Floor,tick._level) &&
                age is >=0 and <=300 && EarlyArenaLive(tick,Net) &&
                (Net.DrivesCombat ? tick.bossLevel==Phase :
                    !BossStateSync.TryGetLastSyncedBossPhase(tick,out int observed) || observed<=Phase) &&
                ModEntry.SameNativeProxy(Skill,CurrentBlade(tick));
        }
    }

    private static readonly ConditionalWeakTable<MamaTick,TickBlade> tickBlades=new();
    [ThreadStatic] private static TickBlade? releasingBlade;

    private static OldMobSkill? CurrentBlade(MamaTick b)
    {
        var id=TickBladeCue.Skill.AsHaxeString();
        return b.leftArm!=null && b.hasOldSkill(id) && b.getOldSkill(id) is OldMobSkill skill &&
            IsSameNativeEntity(skill.owner,b) ? skill : null;
    }

    private static TickBlade? ActiveBlade(MamaTick b,OldSkill? skill=null) =>
        tickBlades.TryGetValue(TickActor(b),out var cast) &&
        (skill==null || ModEntry.SameNativeProxy(cast.Skill,skill)) && cast.Active(b) ? cast : null;

    private static int HostTickBlade(MamaTick b,string wire,long seq,int original)
    {
        if(LobbySession.NetRef is not {DrivesCombat:true} n || !EarlyArenaLive(b,n) ||
           seq<=0 || b.bossLevel is not (3 or 5))return original;
        if(wire==TickBladeCue.Prepare)
        {
            if(CurrentBlade(b) is not {chargeF:>0} native)return original;
            tickBlades.Remove(TickActor(b));
            tickBlades.Add(TickActor(b),new(n,b,native,b.bossLevel,seq));
            return TickBladeCue.Opening(b.bossLevel,seq);
        }
        if(ActiveBlade(b) is not {} cast)return original;
        tickBlades.Remove(TickActor(b));
        return TickBladeCue.Pack(cast.Phase,cast.Opened,b.leftSide,b.rightSide,b.leftArm.rx);
    }

    private static void SendBladeMark(MamaTick b,TickBlade cast,string wire,int key)
    {
        if(key<=0 || !cast.Net.DrivesCombat || !cast.Active(b) ||
           !TryGetMobSyncId(b,out int id) || !TryGetCurrentLevelIdentityToken(out int token))return;
        PublishHostMobAttack(cast.Net,b,wire,false,key,id,token,cast.Net.id,
            GetWorldX(b),GetWorldY(b),NormalizeDir(b.dir));
    }

    private static void AnnounceBlade(MamaTick b,TickBlade cast,int dir,double rx)
    {
        cast.Facing=b.dir=dir;
        cast.Rx=b.leftArm.rx=rx;
        if(cast.Announced)return;
        cast.Authorizing=true;
        try{cast.Skill.announce();}
        finally{cast.Authorizing=false;}
    }

    private static void ReceiveBladeMark(MamaTick b,string wire,int? key,long seq,bool area,int peer,int dir)
    {
        if(area || dir is not (-1 or 1) || ActiveBlade(b) is not {} cast || cast.Net.DrivesCombat ||
           peer!=(cast.Net.LocalSeat?.Owner??1) || seq<=cast.Last || IsMobCulledLocally(b))return;
        if(wire==TickBladeCue.Cancel)
        {
            if(key!=cast.Opened)return;
            tickBlades.Remove(TickActor(b));
            if(cast.Skill.chargeF>0)cast.Skill.interrupt();
            return;
        }
        if(cast.Announced || cast.Skill.chargeF<=0 ||
           !TickBladeCue.Read(key,cast.Phase,cast.Opened,cast.Last,seq,b.leftSide,b.rightSide,out double rx))return;
        cast.Last=seq;
        cast.Key=key.GetValueOrDefault();
        AnnounceBlade(b,cast,dir,rx);
    }

    private static void ReplayTickBlade(MamaTick b,ClientMobAttackIntent i,long seq,Action<ClientMobAttackIntent> run)
    {
        if(!EarlyArenaLive(b,LobbySession.NetRef) || LobbySession.NetRef is not {DrivesCombat:false} n ||
           seq<=0 || i.RequiresTargetInArea || i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1) ||
           IsMobCulledLocally(b))return;
        int phase;
        var actor=TickActor(b);
        bool start=i.SkillId==TickBladeCue.Prepare;
        TickBlade? cast;
        if(start)
        {
            BossStateSync.TryGetLastSyncedBossPhase(b,out int observed);
            if(!TickBladeCue.ReadOpening(i.Data,seq,observed,out phase))return;
            EnsureDynamicBossSkill(b,TickBladeCue.Skill);
            if(CurrentBlade(b) is not {} native)return;
            tickBlades.Remove(actor);
            tickBlades.Add(actor,cast=new(n,b,native,phase,seq));
        }
        else
        {
            cast=ActiveBlade(b);
            if(cast==null || !TickBladeCue.Read(i.Data,cast.Phase,cast.Opened,cast.Last,
               seq,b.leftSide,b.rightSide,out double rx))return;
            phase=cast.Phase;
            cast.Rx=rx;
            cast.Facing=i.AttackDir;
            cast.Last=seq;
            cast.Key=i.Data.GetValueOrDefault();
        }
        var previous=releasingBlade;
        int old=b.bossLevel;
        try
        {
            b.bossLevel=phase;
            if(!start)releasingBlade=cast;
            run(new(i.SkillId,false,null,i.TargetUserId,i.AttackDir));
        }
        finally
        {
            releasingBlade=previous;
            if(!b.destroyed)b.bossLevel=old;
            if(!start && tickBlades.TryGetValue(actor,out var pending) && ReferenceEquals(pending,cast))
                tickBlades.Remove(actor);
        }
    }

    private static bool PrepareTickSwing(MamaTick b,ClientMobAttackIntent i,long seq)
    {
        if(seq<1 || !EarlyArenaLive(b,LobbySession.NetRef) || !IsClient(LobbySession.NetRef) ||
           i.RequiresTargetInArea || i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1) ||
           IsMobCulledLocally(b) || b.leftArm==null || b.rightArm==null)return false;
        BossStateSync.TryGetLastSyncedBossPhase(b,out int observed);
        if(!TickBladeCue.ReadSwing(i.SkillId,i.Data,observed,out int phase,out int hit))return false;
        // #20523 binds different @29822 closures for the same "slash 1".
        // Pick the native table at the wire phase before the windup.
        string skill=RootAttackSkill(i.SkillId);
        EnsureDynamicBossSkill(b,skill,phase);
        if(!b.hasOldSkill(skill.AsHaxeString()) || !b.isOnSide ||
           b.getOldSkill(skill.AsHaxeString()) is not OldMobSkill slash || !IsSameNativeEntity(slash.owner,b))return false;
        var book=TickState(b);
        book.Swipe=slash;
        book.SwipeDir=i.AttackDir;
        book.SwipeUntil=GetCurrentFrame(b)+180;
        b.dir=i.AttackDir;
        b.slashHit=hit;
        return true;
    }

    // #4959 can re-face the owner at the nearby replica. @29822's
    // warning line must face the same side as the absolute damage area.
    private static void FaceTickSwipe(OldMobSkill skill)
    {
        if(skill.owner is not MamaTick b || !TickBladeCue.Slash(skill.id?.ToString()??"") ||
           !IsClient(LobbySession.NetRef) || !EarlyArenaLive(b,LobbySession.NetRef))return;
        var book=TickState(b);
        if(book.SwipeUntil>=GetCurrentFrame(b) && book.SwipeDir is (-1 or 1) &&
           ModEntry.SameNativeProxy(book.Swipe,skill))b.dir=book.SwipeDir;
    }

    // #29820 schedules one @29821 per cell at i * .01 seconds. Each
    // callback re-reads live dir. A later #4959 or interpolation can turn
    // the replica between cells. Scope the original slash facing to
    // #1112 -> #907 (the native delayer), never to aiming or collisions.
    private static void RememberTickWake(MamaTick b,int dir,double width)
    {
        if(dir is not (-1 or 1) || width is <24 or >24576 || !double.IsFinite(width) ||
           LobbySession.NetRef is not {DrivesCombat:false,LocalSeat:{} seat} n)return;
        var book=TickState(b);
        book.WakeDir=dir;
        book.WakeSince=GetCurrentFrame(b);
        book.WakeUntil=book.WakeSince+(Math.Floor(width/24)-1)*.6+3;
        book.WakeSession=n;
        book.WakeSeat=seat.Epoch;
    }

    private static void TickWakeUpdate(MamaTick b,NetNode? n,Hook_Mob.orig_preUpdate orig)
    {
        if(n is not {DrivesCombat:false,LocalSeat:{} seat} || !b.isOnSide ||
           !tickSkills.TryGetValue(TickActor(b),out var book) || book.WakeSession!=n ||
           book.WakeSeat!=seat.Epoch || book.WakeDir==b.dir ||
           GetCurrentFrame(b)<book.WakeSince || GetCurrentFrame(b)>book.WakeUntil ||
           !EarlyArenaLive(b,n)){orig(b);return;}
        int prior=b.dir;
        b.dir=book.WakeDir;
        try{orig(b);}
        finally{if(!b.destroyed && b.isOnSide && b.dir==book.WakeDir)b.dir=prior;}
    }

    private static bool HoldBladeAnimation(OldMobSkill skill) =>
        !skill.attackAnimDone && skill.owner is MamaTick b && skill.id?.ToString()==TickBladeCue.Skill &&
        ActiveBlade(b,skill) is {Net.DrivesCombat:false};

    private static bool BindEarlyRelease(Mob mob,OldMobSkill skill,string name,int dir)
    {
        if(dir is not (-1 or 1) || mob is not (MamaTick or Behemoth) ||
           !EarlyArenaLive(mob,LobbySession.NetRef))return true;
        if(mob is MamaTick b)
        {
            if(name=="change side")
            {
                // #20525 takes the departure facing, flips it, then places
                // both arms. @oldcc carries the resulting facing. A state
                // snapshot can already have restored this exact side.
                int input=TickBladeCue.SideInput(dir,b.leftSide,b.rightSide,b.cx,b.isOnSide);
                b.dir=input==0 ? dir : input;
#if TOGETHER_QA
                if(input==0)QaImpact("sideRestored",b,new {b.cx,b.isOnSide,left=b.leftSide,right=b.rightSide},name);
#endif
                return input!=0;
            }
            if(name==TickBladeCue.Skill && releasingBlade is {} cast && cast.Active(b) &&
               ModEntry.SameNativeProxy(skill,cast.Skill))
                AnnounceBlade(b,cast,cast.Facing,cast.Rx);
            if(name=="harvest" || TickBladeCue.Slash(name) || name==TickBladeCue.Skill)b.dir=dir;
            if(name!=TickBladeCue.Skill && !TickBladeCue.Slash(name))return true;
            // #4976 can miss the native warning if the committed finish
            // arrived between the last two local charge updates.
            if(TickBladeCue.Slash(name) && !skill.announced)skill.announce();
        }
        else
        {
            if(!ArenaImpactCue.BridgeSkill(name))return true;
            mob.dir=dir;
            if(name=="jump")return true;
        }
        // #1527 sets this latch before dynOnAttackAnim. If the receipt
        // beat the final local update, retain exactly one native animation.
        if(!skill.attackAnimDone)
        {
            skill.attackAnimDone=true;
            skill.dynOnAttackAnim?.Invoke();
            skill.fxAnimStartF=skill.chargeMaxF;
        }
        return true;
    }

    private static void InstallTickBlade()
    {
        Hook_OldMobSkill.announce+=(orig,skill)=>
        {
            if(skill.owner is not MamaTick b || skill.id?.ToString()!=TickBladeCue.Skill ||
               ActiveBlade(b,skill) is not {} cast){orig(skill);return;}
            // #4976 normally announces at 0.32s remaining. @29840 freezes
            // @29838's tracking and starts the native arm warning.
            if(!cast.Net.DrivesCombat && (!cast.Authorizing || cast.Announced))return;
            orig(skill);
            cast.Announced=true;
            if(cast.Net.DrivesCombat)
            {
                cast.Key=TickBladeCue.Pack(cast.Phase,cast.Opened,b.leftSide,b.rightSide,b.leftArm.rx);
                SendBladeMark(b,cast,TickBladeCue.Aim,cast.Key);
            }
#if TOGETHER_QA
            QaTickBlade("warning",b,cast);
#endif
        };
        Hook_OldSkill.interrupt+=(orig,skill)=>
        {
            if(skill.owner is not MamaTick b || skill.chargeF<=0 || ActiveBlade(b,skill) is not {} cast)
            {orig(skill);return;}
            orig(skill);
            if(skill.chargeF>0 || !tickBlades.TryGetValue(TickActor(b),out var active) ||
               !ReferenceEquals(active,cast))return;
            tickBlades.Remove(TickActor(b));
            if(cast.Net.DrivesCombat)SendBladeMark(b,cast,TickBladeCue.Cancel,(int)cast.Opened);
        };
    }
}
