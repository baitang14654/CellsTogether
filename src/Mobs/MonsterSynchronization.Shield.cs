using dc.en.mob;
using Math=System.Math;
using dc.tool.atk;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using System.Runtime.CompilerServices;
namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const int ShieldDashKey=1170210816;
    [ThreadStatic] private static Shield? activeShield;
    private sealed class ShieldParryState
    {
        internal long ProtectedUntil,DashAt;
        internal int LastDash,PendingDash,DashPeer,DashDir;
        internal double DashStart;
        internal readonly ParryLedger Parries=new();
    }
    private static readonly ConditionalWeakTable<Shield,ShieldParryState> shieldParries=new();
    private static int shieldParrySerial,shieldDashSerial;
    [ThreadStatic] private static Shield? steppingDash;
    [ThreadStatic] private static bool dashTouchedHero;

    private static int BeginShieldDash(Shield shield,int peer,int dir,double x)
    {
        var state=shieldParries.GetOrCreateValue(shield);
        state.DashAt=Environment.TickCount64;
        state.DashPeer=peer;
        state.DashDir=dir;
        state.DashStart=x;
        return state.PendingDash=Interlocked.Increment(ref shieldDashSerial);
    }

    internal static bool ValidDashStop(int dir,double origin,double current,double hit,double hero,double dy)=>
        // Two simulation clocks may differ by one native step (~23 px in the
        // Courtyard). Accept up to 1.5 cells ahead but never move the host forward.
        dir is -1 or 1 && (hit-origin)*dir>=-6 && (current-hit)*dir is >=-36 and <=84 &&
        Math.Abs(hero-hit)<=84 && Math.Abs(dy)<=52;

    // The guest only reports where vanilla consumed the dash, never damage or a new target.
    private static void ReceiveDashStop(NetNode n,int sender,string[] p,Shield shield,int ticket,double hit)
    {
#if TOGETHER_QA
        if(n.DrivesCombat && shieldParries.TryGetValue(shield,out var state) && ResolveHostPlayerCombatEntity(sender) is {} actor)
            Serilog.Log.Information("[QA656] stop request {Msg} age={Age} origin={Start} x={X} hero={H} dy={Y} dir={D} cd={CD}",
                string.Join("/",p),Environment.TickCount64-state.DashAt,state.DashStart,GetWorldX(shield),GetWorldX(actor),
                GetWorldY(actor)-GetWorldY(shield),shield.dir,HasMobCooldownKey(shield,ShieldDashKey));
#endif
        if(!shieldParries.TryGetValue(shield,out var s) || s.PendingDash!=ticket || s.DashPeer!=sender ||
           Environment.TickCount64-s.DashAt is <0 or >750 || shield.dir!=s.DashDir || shield.life<=0 ||
           !HasMobCooldownKey(shield,ShieldDashKey) || ModEntry.Instance?.IsActiveCombatPeerOnCurrentGrid(n,sender)!=true ||
           ResolveHostPlayerCombatEntity(sender) is not {destroyed:false,life:>0} hero ||
           !SameNativeMobLevel(hero._level,shield._level) || ModEntry.IsEntityDownedForCombat(hero) ||
           !ValidDashStop(s.DashDir,s.DashStart,GetWorldX(shield),hit,GetWorldX(hero),GetWorldY(hero)-GetWorldY(shield)))
            return;
        s.PendingDash=0;
        shield.get_mvWalk()?.cancelJump();
        RemoveMobCooldownKey(shield,ShieldDashKey);
        shield.dx=shield.bdx=0;
        if((GetWorldX(shield)-hit)*s.DashDir>0 && shield._level is {} level &&
           ReplicaFloor(level,(int)(hit/PixelsPerCase),shield.cy+1,GetWorldY(shield)))
            SetWorldXKeepingY(shield,hit);
        if(!ShieldOpenFromParry(shield))shield.bump(-s.DashDir*0.1,-0.2,null);
        QueueHostMobDirty(shield,HostMobDirtyFlags.State|HostMobDirtyFlags.ForceState);
#if TOGETHER_QA
        Serilog.Log.Information("[QA656] host stopped ticket={T} x={X} hero={Hero}",ticket,GetWorldX(shield),GetWorldX(hero));
#endif
    }

    private static void InstallShieldParry()
    {
#if TOGETHER_QA
        dc.tool.weap.Hook_BaseShield.startParry+=(orig,weapon)=>{
            orig(weapon);
            if(weapon.owner==ModEntry.me)Serilog.Log.Information("[QA656] parry start dir={D}",ModEntry.me?.dir);
        };
#endif
        Hook_Shield.onStep+=(orig,mob)=>
        {
            if(LobbySession.NetRef is not {DrivesCombat:false,IsAlive:true} n ||
               !shieldParries.TryGetValue(mob,out var state) || state.PendingDash<=0 ||
               !HasMobCooldownKey(mob,ShieldDashKey) || ModEntry.me is not {} hero || !SameNativeMobLevel(mob._level,hero._level) ||
               HasResidentBranchPresentation(mob)){orig(mob);return;}
            double x=GetWorldX(mob);
            int before=hero.life;
            var previous=steppingDash;
            bool touched=dashTouchedHero,contact;
            steppingDash=mob;
            dashTouchedHero=false;
            try {orig(mob);contact=dashTouchedHero;}
            finally {steppingDash=previous;dashTouchedHero=touched;}
            if(mob.destroyed || HasMobCooldownKey(mob,ShieldDashKey))return;
            int ticket=state.PendingDash;
            state.PendingDash=0;
#if TOGETHER_QA
            Serilog.Log.Information("[QA656] consumed ticket={T} x={X} contact={Hit} hp={A}->{B} parry={P}",ticket,x,contact,before,hero.life,ShieldOpenFromParry(mob));
#endif
            if((contact || hero.life<before || ShieldOpenFromParry(mob)) && TryGetMobSyncId(mob,out int id) &&
               ModEntry.Instance?.WorldScopeForShieldParry is {Length:>0} scope)
                n.SendTogether(ParryWire.Stop(scope,id,ticket,x));
        };
        Hook_Shield.contactAttack+=(orig,mob,target)=>
        {
            var net=LobbySession.NetRef;
            int peer=net?.DrivesCombat==true && target!=null?ResolveHostTargetUserId(target,net.id):0;
            if(peer is >=2 and <=PartyLimits.MaxPlayers)
            {
                var s=shieldParries.GetOrCreateValue(mob);
                s.Parries.Contact(peer,net!.MobLease(peer),Environment.TickCount64);
            }
            orig(mob,target);
        };
        Hook_Shield.fixedUpdate+=(orig,mob)=>
        {
            orig(mob);
            if(ShieldOpenFromParry(mob)) mob.shieldDir=0;
        };
        dc.tool.weap.Hook_BaseShield.applyStunAndBumpFromParry+=(orig,weapon,attack)=>
        {
            orig(weapon,attack);
            if(weapon.owner!=ModEntry.me || attack?.source is not Shield shield ||
                attack.carrier is dc.en.Bullet or dc.en.Grenade || LobbySession.NetRef is not {IsAlive:true} n ||
                shield.destroyed || !SameNativeMobLevel(shield._level,ModEntry.me?._level) || !TryGetMobSyncId(shield,out int id) ||
                ModEntry.Instance?.WorldScopeForShieldParry is not {Length:>0} scope) return;

            var lease=shieldParries.GetOrCreateValue(shield);
            lease.ProtectedUntil=Environment.TickCount64+(n.DrivesCombat?820:520);
            shield.shieldDir=0;
            if(n.DrivesCombat) BroadcastShieldParry(shield,n,scope,id);
            else n.SendTogether(ParryWire.Request(scope,id,Interlocked.Increment(ref shieldParrySerial)));
#if TOGETHER_QA
            if(!n.DrivesCombat)ModEntry.Instance?.ParryObserved(shield,"native",n.id,shieldParrySerial);
#endif
        };
    }

#if TOGETHER_QA
    internal static bool Qa647HostShieldParried(Shield shield) =>
        shieldParries.TryGetValue(shield,out var state) && state.Parries.Accepted && ShieldOpenFromParry(shield);
#endif
    private static bool ShieldOpenFromParry(Shield shield) =>
        shieldParries.TryGetValue(shield,out var state) && Environment.TickCount64<state.ProtectedUntil;

    private static void BroadcastShieldParry(Shield shield,NetNode n,string scope,int id)
    {
        QueueHostMobDirty(shield,HostMobDirtyFlags.State|HostMobDirtyFlags.ForceState);
        n.SendTogether(ParryWire.Open(scope,id));
        PublishGuard(shield,n);
    }

    internal static bool ReceiveShieldParry(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("shieldParried" or "shieldOpen" or "shieldStop")) return false;
        if(!ParryWire.Read(p,n.DrivesCombat,sender,ModEntry.Instance?.WorldScopeForShieldParry??"",
            out int id,out int serial,out double hit) || ApiTryGetMobBySyncId(id) is not Shield shield || shield.destroyed ||
            !SameNativeMobLevel(shield._level,ModEntry.me?._level)) return true;
        if(p[0]=="shieldStop"){ReceiveDashStop(n,sender,p,shield,serial,hit);return true;}
        if(p[0]=="shieldParried" &&
            ResolveHostPlayerCombatEntity(sender) is {} attacker && SameNativeMobLevel(attacker._level,shield._level) &&
            Math.Abs(GetWorldX(attacker)-GetWorldX(shield))<=132 &&
            Math.Abs(GetWorldY(attacker)-GetWorldY(shield))<=76)
        {
            var s=shieldParries.GetOrCreateValue(shield);
            long now=Environment.TickCount64;
            long lease=n.MobLease(sender);
            // A queued native attack also qualifies while this exact player is its target:
            // the replica may resolve contact before the host reaches the same swing frame.
            bool targeted=ResolveHostTargetUserId(ResolveCurrentHostPlayerCombatTarget(shield),n.id)==sender &&
                HasLocalQueuedOrChargingSkill(shield);
            bool dashing=s.PendingDash>0 && s.DashPeer==sender && Environment.TickCount64-s.DashAt is >=0 and <=750 &&
                HasMobCooldownKey(shield,ShieldDashKey) && ModEntry.Instance?.IsActiveCombatPeerOnCurrentGrid(n,sender)==true;
#if TOGETHER_QA
            ModEntry.Instance?.ParryObserved(shield,"receive",sender,serial,s.Parries.Witnessed(sender,lease,now));
#endif
            if(!s.Parries.Commit(sender,lease,serial,now,targeted,dashing)) return true;
            s.ProtectedUntil=now+820;
            shield.ccRepel(attacker);
            shield.shieldDir=0;
            BroadcastShieldParry(shield,n,p[1],id);
#if TOGETHER_QA
            ModEntry.Instance?.ParryObserved(shield,"stagger",sender,serial);
            Serilog.Log.Information("[QA647][SHIELD] host native stagger id={Id} peer={Peer} guard={Guard}",id,sender,shield.shieldDir);
#endif
        }
        else if(p[0]=="shieldOpen")
        {
            shieldParries.GetOrCreateValue(shield).ProtectedUntil=Environment.TickCount64+740;
            shield.shieldDir=0;
#if TOGETHER_QA
            ModEntry.Instance?.ParryObserved(shield,"open",sender,0);
#endif
        }
        return true;
    }

    // The Mob.onDamage callback can run after life was changed or while it is
    // still unchanged. Sample around the entire native shield resolution instead.
    private static void ResolveShieldHit(Hook_Shield.orig_applyAttackResult orig,Shield mob,AttackData atk)
    {
        var n=LobbySession.NetRef;
        if (n==null || !IsClient(n) || !IsSyncMob(mob) || atk==null ||
            !IsDamageFromLocalPlayer(atk) || !TryGetMobSyncId(mob,out int id) || id<=0 ||
            !TryGetCurrentLevelIdentityToken(out var gen) || suppressMobHitSendDepth>0)
        { orig(mob,atk); return; }

        if(!CanGuestDamageRoomMob(mob)) return;
        var previous=activeShield;
        int before=mob.life;
        var type=BuildMobStateTypeSignature(mob);
        double x=GetWorldX(mob),y=GetWorldY(mob);
        activeShield=mob;
        try
        {
            ApplyGuard(mob,false);
            orig(mob,atk);
            bool lethal=mob.destroyed || WasClientMobDeathSuppressed(mob);
            int after=lethal?0:mob.life;
            int damage=atk.isBlocked()?Math.Max(0,before-after):TogetherCombat.ResolvedShieldDamage(before,after,atk.inflictedDmg);
            if (damage<=0) return;
            var hit=new NetNode.MobEventUpdate(id,x,y,0,[GuestHitEvent(n,gen,id,mob,after,damage,damage)],type,gen);
            if (ModEntry.Instance?.HoldReflectedDamage(atk,hit)!=true) n.SendMobEvents([hit]);
        }
        finally
        {
            activeShield=previous;
            if (!mob.destroyed)
            {
                TryRecoverClientSyncMobLifeAfterLocalDamage(mob,before);
                TryRecoverSuppressedClientMobDie(mob,before);
            }
        }
    }

    private sealed class GuardFrame
    {
        internal int Face,Block,Frame;
        internal string Group="";
        internal long At;
        internal bool Winding;
    }
    private static readonly ConditionalWeakTable<Shield,GuardFrame> guards=new();

    private static void PublishGuard(Shield s,NetNode n)
    {
        if (s.destroyed || !SameNativeMobLevel(s._level,ModEntry.me?._level) || s.spr==null || s.spr.destroyed ||
            !TryGetMobSyncId(s,out int id) || id<=0 || !TryGetCurrentLevelIdentityToken(out var gen)) return;
        var state=guards.GetOrCreateValue(s);
        long now=Environment.TickCount64;
        int face=NormalizeDir(s.dir), block=NormalizeDir(s.shieldDir);
        bool winding=HasLocalQueuedOrChargingSkill(s);
        var group=s.spr.groupName?.ToString()??"";
        int frame=s.spr.frame;
        bool changed=group!=state.Group || winding!=state.Winding || face!=state.Face || block!=state.Block;
        if (!changed && now-state.At<(frame==state.Frame || ReplicaGait.Passive(group) ? 350 : 56)) return;
        state.At=now; state.Face=face; state.Block=block; state.Group=group; state.Frame=frame; state.Winding=winding;
        var pose=new GuardPose(id,face,block,winding,group,frame,BuildMobStateTypeSignature(s),(int)GetWorldX(s),(int)GetWorldY(s));
        n.SendTogether(ParryWire.Guard(s._level.map.id.ToString(),gen,pose));
    }

    internal static void ReceiveGuard(string[] p,bool owner,int sender,string area)
    {
        if(!TryGetCurrentLevelIdentityToken(out int current) ||
           !ParryWire.ReadGuard(p,owner,sender,area,current,out var pose))return;
        Shield? s;
        lock(Sync)
        {
            var bound=ResolveMobBySyncIdLocked(pose.Mob);
            if(bound==null)
                TryBindUnboundMobByTypeAndSpawnLocked(pose.Mob,pose.Type,pose.X,pose.Y,null,out bound);
            s=bound as Shield;
        }
        if (s==null || s.destroyed || !SameNativeMobLevel(s._level,ModEntry.me?._level)) return;
        var state=guards.GetOrCreateValue(s);
        state.At=Environment.TickCount64; state.Face=pose.Face; state.Block=pose.Block;
        state.Group=pose.Group; state.Frame=pose.Frame; state.Winding=pose.Winding;
        ApplyGuard(s,true);
        ModEntry.Instance?.ShowWindup(s,state.Winding);
    }

    private static void ApplyGuard(Shield s,bool render)
    {
        if (!guards.TryGetValue(s,out var g) || Environment.TickCount64-g.At>850) return;
        if (g.Face!=0) s.dir=g.Face;
        s.shieldDir=ShieldOpenFromParry(s)?0:g.Block;
        // A guard snapshot owns direction and block. The animation manager
        // advances locomotion and land -> rise -> walk locally. Reapplying an
        // old sprite frame on every postUpdate made the Shield slide.
        if (!render || ReplicaGait.Passive(g.Group) || s.spr?.lib==null ||
            s.spr.destroyed || g.Group.Length==0 || HasMobCooldownKey(s,ShieldDashKey)) return;
        ModEntry.SetVisualFrame(s.spr,s.spr.lib,g.Group.AsHaxeString(),g.Frame);
    }
}
