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
        internal long ProtectedUntil,ContactAt,DashAt;
        internal int LastDash,PendingDash,DashPeer,DashDir;
        internal double DashStart;
        internal int ContactPeer,SeenSerial;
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
    private static void ReceiveDashStop(NetNode n,int sender,string[] p,Shield shield)
    {
#if TOGETHER_QA
        if(n.IsHost && shieldParries.TryGetValue(shield,out var state) && ResolveHostPlayerCombatEntity(sender) is {} actor)
            Serilog.Log.Information("[QA656] stop request {Msg} age={Age} origin={Start} x={X} hero={H} dy={Y} dir={D} cd={CD}",
                string.Join("/",p),Environment.TickCount64-state.DashAt,state.DashStart,GetWorldX(shield),GetWorldX(actor),
                GetWorldY(actor)-GetWorldY(shield),shield.dir,HasMobCooldownKey(shield,ShieldDashKey));
#endif
        if(!n.IsHost || sender is <2 or >4 || p.Length!=5 || !int.TryParse(p[3],out int ticket) ||
           ticket<=0 || !double.TryParse(p[4],System.Globalization.NumberStyles.Float,
               System.Globalization.CultureInfo.InvariantCulture,out double hit) ||
           !shieldParries.TryGetValue(shield,out var s) || s.PendingDash!=ticket || s.DashPeer!=sender ||
           Environment.TickCount64-s.DashAt is <0 or >750 || shield.dir!=s.DashDir || shield.life<=0 ||
           !HasMobCooldownKey(shield,ShieldDashKey) || ModEntry.Instance?.IsActiveCombatPeerOnCurrentGrid(n,sender)!=true ||
           ResolveHostPlayerCombatEntity(sender) is not {destroyed:false,life:>0} hero ||
           hero._level!=shield._level || ModEntry.IsEntityDownedForCombat(hero) ||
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
            if(LobbySession.NetRef is not {IsHost:false,IsAlive:true} n ||
               !shieldParries.TryGetValue(mob,out var state) || state.PendingDash<=0 ||
               !HasMobCooldownKey(mob,ShieldDashKey) || ModEntry.me is not {} hero || mob._level!=hero._level ||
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
                n.SendTogether(FormattableString.Invariant($"shieldStop|{scope}|{id}|{ticket}|{x:R}"));
        };
        Hook_Shield.contactAttack+=(orig,mob,target)=>
        {
            var net=LobbySession.NetRef;
            int peer=net?.IsHost==true && target!=null?ResolveHostTargetUserId(target,net.id):0;
            if(peer is >=2 and <=4)
            {
                var s=shieldParries.GetOrCreateValue(mob);
                s.ContactPeer=peer;
                s.ContactAt=Environment.TickCount64;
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
                shield.destroyed || shield._level!=ModEntry.me?._level || !TryGetMobSyncId(shield,out int id) ||
                ModEntry.Instance?.WorldScopeForShieldParry is not {Length:>0} scope) return;

            var lease=shieldParries.GetOrCreateValue(shield);
            lease.ProtectedUntil=Environment.TickCount64+(n.IsHost?820:520);
            shield.shieldDir=0;
            if(n.IsHost) BroadcastShieldParry(shield,n,scope,id);
            else n.SendTogether($"shieldParried|{scope}|{id}|{Interlocked.Increment(ref shieldParrySerial)}");
        };
    }

#if TOGETHER_QA
    internal static bool Qa647HostShieldParried(Shield shield) =>
        shieldParries.TryGetValue(shield,out var state) && state.SeenSerial>0 && ShieldOpenFromParry(shield);
#endif
    private static bool ShieldOpenFromParry(Shield shield) =>
        shieldParries.TryGetValue(shield,out var state) && Environment.TickCount64<state.ProtectedUntil;

    private static void BroadcastShieldParry(Shield shield,NetNode n,string scope,int id)
    {
        QueueHostMobDirty(shield,HostMobDirtyFlags.State|HostMobDirtyFlags.ForceState);
        n.SendTogether($"shieldOpen|{scope}|{id}");
        PublishGuard(shield,n);
    }

    internal static bool ReceiveShieldParry(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("shieldParried" or "shieldOpen" or "shieldStop")) return false;
        if(p.Length<3 || !CoopWorldScope.Matches(ModEntry.Instance?.WorldScopeForShieldParry??"",p[1]) ||
            !int.TryParse(p[2],out int id) || ApiTryGetMobBySyncId(id) is not Shield shield || shield.destroyed ||
            shield._level!=ModEntry.me?._level) return true;
        if(p[0]=="shieldStop"){ReceiveDashStop(n,sender,p,shield);return true;}
        if(n.IsHost && p[0]=="shieldParried" && sender is >=2 and <=4 && p.Length==4 &&
            int.TryParse(p[3],out int serial) && serial>0 &&
            ResolveHostPlayerCombatEntity(sender) is {} attacker && attacker._level==shield._level &&
            Math.Abs(GetWorldX(attacker)-GetWorldX(shield))<=132 &&
            Math.Abs(GetWorldY(attacker)-GetWorldY(shield))<=76)
        {
            var s=shieldParries.GetOrCreateValue(shield);
            long now=Environment.TickCount64;
            bool witnessed=s.ContactPeer==sender && now-s.ContactAt is >=0 and <=950;
            // A queued native attack also qualifies while this exact player is its target:
            // the replica may resolve contact before the host reaches the same swing frame.
            bool targeted=ResolveHostTargetUserId(ResolveCurrentHostPlayerCombatTarget(shield),n.id)==sender &&
                HasLocalQueuedOrChargingSkill(shield);
            bool dashing=s.PendingDash>0 && s.DashPeer==sender && Environment.TickCount64-s.DashAt is >=0 and <=750 &&
                HasMobCooldownKey(shield,ShieldDashKey) && ModEntry.Instance?.IsActiveCombatPeerOnCurrentGrid(n,sender)==true;
            if(serial<=s.SeenSerial || (!witnessed && !targeted && !dashing)) return true;
            s.SeenSerial=serial;
            s.ContactAt=0;
            s.ProtectedUntil=now+820;
            shield.ccRepel(attacker);
            shield.shieldDir=0;
            BroadcastShieldParry(shield,n,p[1],id);
#if TOGETHER_QA
            Serilog.Log.Information("[QA647][SHIELD] host native stagger id={Id} peer={Peer} guard={Guard}",id,sender,shield.shieldDir);
#endif
        }
        else if(!n.IsHost && sender==1 && p[0]=="shieldOpen" && p.Length==3)
        {
            shieldParries.GetOrCreateValue(shield).ProtectedUntil=Environment.TickCount64+740;
            shield.shieldDir=0;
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
            var hit=new NetNode.MobEventUpdate(id,x,y,0,[GuestHitEvent(mob,after,damage,damage)],type,gen);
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
        if (s.destroyed || s._level!=ModEntry.me?._level || s.spr==null || s.spr.destroyed ||
            !TryGetMobSyncId(s,out int id) || id<=0 || !TryGetCurrentLevelIdentityToken(out var gen)) return;
        var state=guards.GetOrCreateValue(s);
        long now=Environment.TickCount64;
        int face=NormalizeDir(s.dir), block=NormalizeDir(s.shieldDir);
        bool winding=HasLocalQueuedOrChargingSkill(s);
        var group=s.spr.groupName?.ToString()??"";
        int frame=s.spr.frame;
        bool changed=group!=state.Group || winding!=state.Winding || face!=state.Face || block!=state.Block;
        if (!changed && now-state.At<(frame==state.Frame ? 350 : 56)) return;
        state.At=now; state.Face=face; state.Block=block; state.Group=group; state.Frame=frame; state.Winding=winding;
        var type=BuildMobStateTypeSignature(s).Replace('|','~');
        n.SendTogether($"guard|{s._level.map.id}|{gen}|{id}|{face}|{block}|{(winding?1:0)}|{group}|{frame}|{type}|{(int)GetWorldX(s)}|{(int)GetWorldY(s)}");
    }

    internal static void ReceiveGuard(string[] p)
    {
        if (p.Length!=12 || !int.TryParse(p[2],out int gen) || !TryGetCurrentLevelIdentityToken(out int current) ||
            gen!=current || !int.TryParse(p[3],out int id) || id<=0 || !int.TryParse(p[4],out int face) ||
            face is <-1 or >1 || !int.TryParse(p[5],out int block) || block is <-1 or >1 ||
            p[7].Length>120 || !int.TryParse(p[8],out int frame) || frame is <0 or >4095) return;
        Shield? s;
        lock(Sync)
        {
            var bound=ResolveMobBySyncIdLocked(id);
            if (bound==null && p[9].Length<=120 && int.TryParse(p[10],out int x) && int.TryParse(p[11],out int y) &&
                x is >=-50000 and <=1000000 && y is >=-50000 and <=1000000)
                TryBindUnboundMobByTypeAndSpawnLocked(id,p[9].Replace('~','|'),x,y,null,out bound);
            s=bound as Shield;
        }
        if (s==null || s.destroyed || s._level!=ModEntry.me?._level) return;
        var state=guards.GetOrCreateValue(s);
        state.At=Environment.TickCount64; state.Face=face; state.Block=block;
        state.Group=p[7]; state.Frame=frame; state.Winding=p[6]=="1";
        ApplyGuard(s,true);
        ModEntry.Instance?.ShowWindup(s,state.Winding);
    }

    private static void ApplyGuard(Shield s,bool render)
    {
        if (!guards.TryGetValue(s,out var g) || Environment.TickCount64-g.At>850) return;
        if (g.Face!=0) s.dir=g.Face;
        s.shieldDir=ShieldOpenFromParry(s)?0:g.Block;
        if (!render || s.spr?.lib==null || s.spr.destroyed || g.Group.Length==0) return;
        ModEntry.SetVisualFrame(s.spr,s.spr.lib,g.Group.AsHaxeString(),g.Frame);
    }
}
