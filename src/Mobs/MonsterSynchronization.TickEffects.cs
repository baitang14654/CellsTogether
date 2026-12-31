using dc.en.mob.boss;
using dc.en.mob.boss.mamaTick;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Timers in @29812 and @29831 outlive their OldMobSkill.execute.
    // Only one live instance of each is allowed to arm a native callback.
    private sealed class TickEffect(NetNode session,MamaTick b,OldMobSkill skill,long seq,int key,int phase,int n,
        int frames=900)
    {
        internal readonly NetNode Session=session;
        internal readonly dc.pr.Level Level=b._level;
        internal readonly OldMobSkill Skill=skill;
        internal readonly int Key=key,Phase=phase,Count=n;
        internal readonly long Seq=seq;
        internal readonly double Expiry=GetCurrentFrame(b)+frames;
        internal int Left=n;
        internal readonly HashSet<int> Used=new();

        internal bool Current(MamaTick owner) =>
            Session==LobbySession.NetRef && Left>0 && GetCurrentFrame(owner)<=Expiry &&
            SameNativeMobLevel(owner._level,Level) && Skill.owner is MamaTick actual &&
            IsSameNativeEntity(actual,owner);
    }

    private static void ArmTickEffects(MamaTick b,OldMobSkill? skill,string wire,int key,long seq)
    {
        if(seq<=0 || skill==null || LobbySession.NetRef is not {} session ||
           wire is not ("@oldprep:impale" or "@oldcc:impale" or "@oldcc:spit") ||
           !EarlyArenaCue.Read(wire,key,b.bossLevel,out int kind,out int phase,out _))return;
        var book=TickState(b);
        if(wire=="@oldprep:impale")
        {
            book.Windup=new(session,b,skill,seq,key,phase,1,180);
            book.Interrupted=false;
            return;
        }
        if(wire=="@oldcc:impale")book.Windup=null;
        if(kind==EarlyArenaCue.Spit)
            book.Salvo=new(session,b,skill,seq,key,phase,phase==5 ? 4 : 3);
        else if(kind!=EarlyArenaCue.Aim && b.furyArms is {length:>0 and <=514} arms)
            book.Fury=new(session,b,skill,seq,key,phase,arms.length);
    }

    private static void ArmHostTickEffects(MamaTick b,string wire,int key,long seq)
    {
        if(wire is not ("@oldprep:impale" or "@oldcc:impale" or "@oldcc:spit") ||
           !EarlyArenaLive(b,LobbySession.NetRef))return;
        var skill=wire!="@oldcc:spit" ? TickState(b).Prepared :
            b.hasOldSkill("spit".AsHaxeString()) ? b.getOldSkill("spit".AsHaxeString()) as OldMobSkill : null;
        ArmTickEffects(b,skill,wire,key,seq);
    }

    private static long LatestTickEffect(MamaTick b,TickBook book) =>
        Math.Max(book.Windup is {} w && w.Current(b) ? w.Seq : 0,
            Math.Max(book.Fury is {} f && f.Current(b) ? f.Seq : 0,
                book.Salvo is {} s && s.Current(b) ? s.Seq : 0));

    private static bool ReadyTickEffect(MamaTick b,TickEffect? pending,bool spit)
    {
        if(pending==null || !pending.Current(b) ||
           BossStateSync.TryGetLastSyncedBossPhase(b,out int phase) && phase>pending.Phase)return false;
        if(spit)
        {
            var id="spit".AsHaxeString();
            return b.hasOldSkill(id) && ModEntry.SameNativeProxy(b.getOldSkill(id),pending.Skill);
        }
        return EarlyArenaCue.Read("@oldcc:impale",pending.Key,pending.Phase,out int kind,out _,out int value) &&
            ModEntry.SameNativeProxy(SelectedImpale(b,kind,value),pending.Skill);
    }

    // #20513 translates the entire live array while harvesting.
    // @29814 passes arm.rx at firing time, not its original tile.
    // Only #20528 on the owner commits this slot. The native charge
    // warnings on the replica still use #20530's live delayed callbacks.
    private static void SendTickArm(MamaTick b,TickEffect cast,int index,double x)
    {
        int key=EarlyArenaCue.ArmKey(cast.Seq,cast.Count,index,b.leftSide,b.rightSide,x);
        if(key==0 || !cast.Session.DrivesCombat || !cast.Current(b) || !cast.Used.Add(index) ||
           !TryGetMobSyncId(b,out int id) || !TryGetCurrentLevelIdentityToken(out int token))return;
        PublishHostMobAttack(cast.Session,b,EarlyArenaCue.Arm,false,key,id,token,cast.Session.id,
            x,GetWorldY(b),NormalizeDir(b.dir));
    }

    [ThreadStatic] private static TickArm? releasingTickArm;
    [ThreadStatic] private static MamaTick? cancellingTick;

    private static void ReceiveTickArm(MamaTick b,int? key,long seq,bool area,int sender,double x)
    {
        var n=LobbySession.NetRef;
        if(area || !IsClient(n) || !EarlyArenaLive(b,n) || sender!=(n?.LocalSeat?.Owner??1) ||
           key is not >0 || IsMobCulledLocally(b) || TickState(b).Fury is not {} cast ||
           !cast.Current(b) || seq<=cast.Seq || b.furyArms is not {} arms || arms.length!=cast.Count)return;
        int slot=key.Value&1023;
        if(EarlyArenaCue.ArmKey(cast.Seq,arms.length,slot,b.leftSide,b.rightSide,x)!=key.Value ||
           arms.getDyn(slot) is not TickArm arm || arm.anim==null || cast.Used.Contains(slot))return;
        var previous=releasingTickArm;
        releasingTickArm=arm;
        try{WithReplicaNativeEffectTransaction(b,()=>b.impale(arm,x));}
        finally{releasingTickArm=previous;}
    }

    [ThreadStatic] private static TickEffect? releasingDrop;

    private static void SendTickDrop(MamaTick b,TickEffect effect,int tx,int ty)
    {
        double x=GetWorldX(b);
        var n=effect.Session;
        if(!n.DrivesCombat || !effect.Current(b) || ty!=b.cy || b.battleground==null ||
           !TryGetMobSyncId(b,out int id) || !TryGetCurrentLevelIdentityToken(out int token))return;
        int key=EarlyArenaCue.SpitDrop(effect.Seq,effect.Count,effect.Count-effect.Left,
            b.leftSide,b.rightSide,b._level.map.wid,x,b.dir,b.battleground.length,out int landing);
        if(key==0 || landing!=tx)return;
        PublishHostMobAttack(n,b,EarlyArenaCue.Drop,false,key,id,token,n.id,x,(ty+.5)*24,b.dir);
    }

    private static void ReceiveTickDrop(MamaTick b,int? word,long seq,bool area,int peer,int dir,double x,double y)
    {
        var n=LobbySession.NetRef;
        if(area || !IsClient(n) || !EarlyArenaLive(b,n) || peer!=(n?.LocalSeat?.Owner??1) ||
           word is not >0 || IsMobCulledLocally(b) || TickState(b).Salvo is not {} effect ||
           !ReadyTickEffect(b,effect,true) || seq<=effect.Seq || b.battleground==null ||
           y!=(b.cy+.5)*24 || b.cy<0 || b.cy>=b._level.map.hei)return;
        int key=EarlyArenaCue.SpitDrop(effect.Seq,effect.Count,effect.Count-effect.Left,
            b.leftSide,b.rightSide,b._level.map.wid,x,dir,b.battleground.length,out int landing);
        if(key!=word)return;
        int cell=(int)(x/24);
        b.setPosCase(cell,b.cy,x/24-cell,b.yr);
        b.dir=dir;
        var prior=releasingDrop;
        releasingDrop=effect;
        try{WithReplicaNativeEffectTransaction(b,()=>b.spit(landing,b.cy));}
        finally{releasingDrop=prior;}
    }

    private static void ReceiveTickCancel(MamaTick b,int? key,long seq,bool area,int sender)
    {
        var n=LobbySession.NetRef;
        if(!IsClient(n) || !EarlyArenaLive(b,n) || sender!=(n?.LocalSeat?.Owner??1) ||
           key is not >0 || seq<=key.Value || area || b.delayer==null || IsMobCulledLocally(b) ||
           LatestTickEffect(b,TickState(b))!=key.Value)return;
        var previous=cancellingTick;
        cancellingTick=b;
        try{b.cancelDelayers();}
        finally{cancellingTick=previous;}
    }

    private static int TickArmIndex(MamaTick b,TickArm arm)
    {
        if(b.furyArms is {length:>0 and <=514} arms)
            for(int i=0;i<arms.length;i++)
                if(arms.getDyn(i) is TickArm a && ModEntry.SameNativeProxy(a,arm))return i;
        return -1;
    }

    private static void InstallTickEffects()
    {
        Hook_MamaTick.impale+=(orig,b,arm,x)=>
        {
            var n=LobbySession.NetRef;
            if(!EarlyArenaLive(b,n))
            {
                if(!RecentlyRemoteArena(TickActor(b)))orig(b,arm,x);
                return;
            }
            bool normal=ModEntry.SameNativeProxy(b.leftArm,arm);
            var book=TickState(b);
            int index=normal ? -1 : TickArmIndex(b,arm);
            var effect=normal ? null : book.Fury;
            if(IsClient(n))
            {
                if(normal)
                {
                    if(playingTick is not {Kind:EarlyArenaCue.Aim} aim || !IsSameNativeEntity(b,aim.Boss))return;
                    x=(aim.Value+.5)*24;
                }
                else
                {
                    if(index<0 || releasingTickArm==null || !ModEntry.SameNativeProxy(arm,releasingTickArm) ||
                       effect==null || !effect.Current(b) || !effect.Used.Add(index))return;
                    releasingTickArm=null;
                }
            }
            orig(b,arm,x);
            if(effect!=null && n is {DrivesCombat:true})SendTickArm(b,effect,index,x);
            if(effect is {Left:>0})effect.Left--;
#if TOGETHER_QA
            QaNativeArena("impaleStrike",b,arm.rx==x && arm.anim?.visible==true && (normal || index>=0),
                new {index,normal,rx=arm.rx,left=b.leftSide,right=b.rightSide,stamped=!normal},effect?.Key??playingTick?.Key??book.Key,
                effect?.Seq??playingTick?.Seq??0);
#endif
        };
        Hook_MamaTick.spit+=(orig,b,x,y)=>
        {
            var n=LobbySession.NetRef;
            if(!EarlyArenaLive(b,n))
            {
                if(!RecentlyRemoteArena(TickActor(b)))orig(b,x,y);
                return;
            }
            var effect=TickState(b).Salvo;
            if(IsClient(n))
            {
                // The local delayed closure may race the stamped release.
                if(effect==null || effect!=releasingDrop || !effect.Current(b))return;
                releasingDrop=null;
            }
            orig(b,x,y);
            if(effect!=null && n is {DrivesCombat:true})SendTickDrop(b,effect,x,y);
            if(effect is {Left:>0})effect.Left--;
        };
        Hook_MamaTick.cancelDelayers+=(orig,b)=>
        {
            var n=LobbySession.NetRef;
            if(!EarlyArenaLive(b,n)){orig(b);return;}
            var book=TickState(b);
            long latest=LatestTickEffect(b,book);
            // A local transition can race the final authorized slots.
            // Only the matching #20518 receipt retires a live remote wave.
            if(IsClient(n) && latest>0 && (cancellingTick==null || !IsSameNativeEntity(b,cancellingTick)))return;
            var charging=book.Windup;
            book.Windup=book.Fury=book.Salvo=null;
            orig(b);
            if(IsClient(n) && charging!=null && charging.Current(b) &&
               ModEntry.SameNativeProxy(book.Prepared,charging.Skill))
            {
                book.Interrupted=true;
                if(charging.Skill.isCharging())charging.Skill.interrupt();
            }
            if(latest<=0 || latest>int.MaxValue)return;
#if TOGETHER_QA
            QaNativeArena("tickCancel",b,true,new {latest},seq:latest);
#endif
            // Native #20518 cancels this boss's delayer. A delayed cancel
            // is inert if a newer cast or a different actor now owns it.
            if(n is {DrivesCombat:true} && TryGetMobSyncId(b,out int id) &&
               TryGetCurrentLevelIdentityToken(out int token))
                PublishHostMobAttack(n,b,"@tick:cancel",false,(int)latest,id,token,n.id,
                    GetWorldX(b),GetWorldY(b),NormalizeDir(b.dir));
        };
    }
}
