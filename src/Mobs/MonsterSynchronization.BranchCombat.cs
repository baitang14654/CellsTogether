using System.Globalization;
using System.Runtime.CompilerServices;
using dc.en;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
public partial class MobsSynchronization
{
    private static NetNode? residentWireSession;
    private static long residentWireSerial,residentNextWire;
    private static readonly Dictionary<(int Peer,int Generation),int> residentLastHit=[];
    private static readonly Dictionary<int,long> residentHitLease=[];
    private static ProgressPages residentPages=new();
    private static Level? residentPresentationLevel;
    private static int residentPresentationGeneration;
    private static long residentPresentationUntil;
    private static HashSet<int> residentPresentationIds=[];
    private static readonly Dictionary<int,bool> residentConcealment=[];
    private static readonly Dictionary<int,long> localWakeRequests=[];
    [ThreadStatic] private static int applyingNativeConcealment;
    private static readonly Dictionary<int,int> residentReportedBranch=[];
    [ThreadStatic] private static int residentDeathOwner;
    internal const int EliteAngerAffectId = 34;
    internal const int EliteNoAngerAffectId = 35;
    private static readonly ConditionalWeakTable<Mob, StrongBox<bool>> s_eliteAngerTriggered = new();

    internal static bool ShouldTriggerEliteAngerPhase(bool isElite, int life, int maxLife,
        bool hasAnger, bool hasNoAnger, int brDifficulty) =>
        isElite && life > 0 && maxLife > 0 && !hasAnger && !hasNoAnger &&
        ((double)life / maxLife <= 0.55 || brDifficulty >= 1);

    internal static bool ShouldPruneSyncedMobAffect(bool isElite, int affectId, bool desiredContains) =>
        !desiredContains && !(isElite && affectId == EliteAngerAffectId);

    private static bool ShouldAllowEliteAnger(Mob? self)
    {
        if (self == null || self.destroyed)
            return false;
        if (LobbySession.NetRef is not { IsAlive: true })
            return true;
        try
        {
            if (self.hasAffect(EliteNoAngerAffectId) || self.hasAffect(EliteAngerAffectId))
                return false;
        }
        catch
        {
        }
        var box = s_eliteAngerTriggered.GetOrCreateValue(self);
        if (box.Value)
            return false;
        box.Value = true;
        return true;
    }

    private static void ApplyHostParkedEliteAngerIfNeeded(Mob m, bool fromDamage)
    {
        if (!m.elite || m.destroyed || m.life <= 0 || m.maxLife <= 0)
            return;
        try
        {
            if (m.hasAffect(EliteAngerAffectId) || m.hasAffect(EliteNoAngerAffectId))
                return;
            int brDifficulty = 0;
            if (fromDamage)
                try { brDifficulty = m._level?.game?.user?.br_getDifficulty() ?? 0; } catch { }
            if (!ShouldTriggerEliteAngerPhase(m.elite, m.life, m.maxLife, false, false, brDifficulty))
                return;
            var box = s_eliteAngerTriggered.GetOrCreateValue(m);
            if (!box.Value)
            {
                box.Value = true;
                double scaleStep = m is dc.en.mob.Tick ? 0.05 : 0.25;
                double nextScale = (m.sprScaleX + m.sprScaleY) * 0.5 + scaleStep;
                m.sprScaleX = nextScale;
                m.sprScaleY = nextScale;
            }
            m.setAffectS(EliteAngerAffectId, 99999.0, HaxeProxy.Runtime.Ref<double>.Null, null);
            residentNextWire = 0;
            Log.Information("[MobSync] Parked resident elite entered phase 2 type={Type} hp={Life}/{Max}",
                m.GetType().Name, m.life, m.maxLife);
        }
        catch
        {
        }
    }

    internal static void NotifyPeerChangedCombatBranch() => residentNextWire = 0;

    private static void ResetResidentWire(NetNode n)
    {
        if(residentWireSession==n)return;
        residentWireSession=n;
        residentNextWire=0;
        residentPages=new();
        residentPresentationLevel=null;
        residentPresentationGeneration=0;
        residentPresentationUntil=0;
        residentPresentationIds.Clear();
        residentConcealment.Clear();localWakeRequests.Clear();
        residentLastHit.Clear();
        residentHitLease.Clear();
        controlSerials.Clear(); sleepingControls.Clear();
        residentReportedBranch.Clear();
    }

    private static bool CanSimulateLocalBranchMob(Mob m)=>
        !BossSyncHelpers.IsBossEncounterCombatant(m) && !IsBossOwnedTransientPart(m);

    // While the host camera is in a sibling room, visibility and ordinary native AI
    // can run near the guest. Only actors witnessed by the real host level qualify.
    // No client may publish roster, enemy HP, death, drops or boss phases.
    private static bool HasResidentBranchPresentation(Mob? m)
    {
        if(m is not {destroyed:false,life:>0} || LobbySession.NetRef is not {IsAlive:true,IsHost:false} n ||
           residentWireSession!=n || residentPresentationUntil<Environment.TickCount64 ||
           !SameNativeMobLevel(residentPresentationLevel,m._level) || !CanSimulateLocalBranchMob(m) ||
           ModEntry.Instance?.IsClientAwayFromHostInResidentBranch(n,ModEntry.CurrentNativeWorld(m._level))!=true)return false;
        return TryGetMobSyncId(m,out var id) && residentPresentationIds.Contains(id);

    }

    private static void RefreshBranchTarget(Mob m)
    {
        if(m.destroyed || m.life<=0 || ModEntry.me is not {destroyed:false,life:>0} hero ||
           !SameNativeMobLevel(hero._level,m._level) || ModEntry.IsEntityDownedForCombat(hero) ||
           !hero._targetable || !IsMobHostileToPlayers(m) || IsNativeMobConcealed(m) ||
           !IsWithinRangeBox(m,hero,24*24,12*24))return;
        // A lease and attack target from before a ZDoor can still refer to the
        // non-interactive host puppet. Never transfer its queued attack to the entrant.
        clientTargetLease.Remove(m);
        if(m.aTarget is {} previous && !IsSameNativeEntity(previous,hero) &&
           (previous.destroyed || !SameNativeMobLevel(previous._level,m._level) || ModEntry.SilentGhost(previous) ||
            IsHardInvalidPlayerTargetEntity(previous) ||
            (previous is Ghost.GhostBase.GhostKing && !SameThreatRoom(m,previous))))
        {
            if(HasLocalQueuedOrChargingSkill(m))TryInterruptMobSkillsSafe(m,clearClientAttackState:true);
            m.setAttackTarget(null);
        }
        if(!SameThreatRoom(m,hero) || !hero.canBeDetected() || m.hasAffect(8) || m.hasAffect(23) ||
           (!m.inDetectArea(hero) && !(IsRemotePlayerWithinProximityAggro(m,hero) && HasNativeLineToPlayer(m,hero))))return;
        if(m.elite && m.hasAffect(33))m.eliteWakeUp(hero);
        if(!m.aiLocked() && !HasLocalQueuedOrChargingSkill(m) &&
           (m.aTarget==null || m.aTarget is Ghost.GhostBase.GhostKing))
        {
            m.setAttackTarget(hero);
            if(m.nemesisTarget is Ghost.GhostBase.GhostKing)TrySetNemesisTargetExact(m,hero);
        }
    }

    private static bool IsResidentWakeActor(Mob m)=>m is dc.en.mob.SewerTtcl or dc.en.mob.Scorpio or dc.en.mob.WormZombie
        or dc.en.mob.FlyZombie or dc.en.mob.AxeStatue or dc.en.mob.Tick or dc.en.mob.NunchuckPitcher
        or dc.en.mob.HauntedArmor or dc.en.mob.Mimic or dc.en.mob.TimeKeeperBot or dc.en.mob.BootlegBase
        or dc.en.mob.EliteSideKick;

    private static void NotifyReplicaNativeWake(Mob m)
    {
        if(applyingNativeConcealment>0 || !IsResidentWakeActor(m) || m.destroyed ||
           LobbySession.NetRef is not {IsHost:false,IsAlive:true} n || !ModEntry.MayMergeNativeWorld(n) ||
           !SameNativeMobLevel(m._level,currentLevel) || !TryGetMobSyncId(m,out int id) || id<=0)return;
        var w=ModEntry.CurrentNativeWorld(m._level);
        if(!w.IsValid)return;
        long now=Environment.TickCount64;
        if(localWakeRequests.GetValueOrDefault(id)>now)return;
        if(localWakeRequests.Count>=512)localWakeRequests.Clear();
        localWakeRequests[id]=now+280;
        n.SendTogether(FormattableString.Invariant($"mobWake|{w.Generation}|{w.Layout:x16}|{id}|{GetWorldX(m):R}|{GetWorldY(m):R}"));
    }

    private static bool ReceiveMobWake(NetNode n,int sender,string[] p)
    {
        if(!n.IsHost || p.Length!=6 || ModEntry.Instance is not {} mod ||
           !int.TryParse(p[1],out int gen) || !ulong.TryParse(p[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong layout) ||
           !int.TryParse(p[3],out int id) || id<=0 ||
           !double.TryParse(p[4],NumberStyles.Float,CultureInfo.InvariantCulture,out double x) || !double.IsFinite(x) ||
           !double.TryParse(p[5],NumberStyles.Float,CultureInfo.InvariantCulture,out double y) || !double.IsFinite(y) ||
           !mod.TryGetHostResidentCombatBranch(n,sender,out var level,out var w,out int px,out int py,requireReady:false,allowActive:true) ||
           w.Generation!=gen || w.Layout!=layout ||
           GetResidentScope(level,n,gen) is not {} scope || level.entities is not {} all)return true;
        // On the host's active level, prefer the live GhostKing cell over the 600ms-sampled
        // location beacon so fast movement or Tick's 20-tile reveal radius never fails proximity.
        if(SameNativeMobLevel(level,currentLevel) && TryGetHostRemoteGhostCell(sender,level,out int liveCx,out int liveCy))
        { px=liveCx; py=liveCy; }
        if(!CoopCombatScopeRules.MayConsiderBranchWakeIntent(x,y,px,py,PixelsPerCase))return true;
        for(int i=0;i<all.length && i<6000;i++)
        {
            if(all.getDyn(i) is not Mob {destroyed:false,life:>0} m || !IsResidentWakeActor(m) ||
               !CanSimulateLocalBranchMob(m) || !IsMobHostileToPlayers(m) ||
               !scope.Identities.TryGetValue(ResidentKey(m),out var witness) || witness.Id!=id)continue;
            double refX=SameNativeMobLevel(level,currentLevel)?GetWorldX(m):witness.LastX;
            double refY=SameNativeMobLevel(level,currentLevel)?GetWorldY(m):witness.LastY;
            if(Math.Abs(refX-x)>PixelsPerCase*28 || Math.Abs(refY-y)>PixelsPerCase*18 ||
               Math.Abs(refX/PixelsPerCase-px)>28 || Math.Abs(refY/PixelsPerCase-py)>18)continue;
            if(IsNativeMobConcealed(m))
            {
                ApplyNativeConcealment(m,false);
                witness.LastX=x; witness.LastY=y;
                if(SameNativeMobLevel(level,currentLevel))TryMarkMobAffectDirty(m);
                residentNextWire=0;
                Log.Information("[MobSync] Confirmed native wake peer={Peer} map={Map} branch={Branch} gen={Gen} mob={Id}",
                    sender,w.Map,w.Branch,w.Generation,id);
            }
            break;
        }
        return true;

    }

    internal static bool RejectUnverifiedReplicaAttack(NetNode? n,dc.Entity source)
    {
        // Native attacks can name the Mob directly or its Bullet/Grenade entity.
        // Retain anonymous hazards (spikes, lava etc.) as normal local combat.
        var actor=source;
        for(int depth=0;depth<4;depth++)
        {
            if(actor is Mob m)return RejectUnverifiedReplicaContact(n,m);
            if(actor is not (Bullet or Grenade or Active) || actor.parent is not {} next || actor==next)break;
            actor=next;
        }
        return false;
    }

    private static bool RejectUnverifiedReplicaContact(NetNode? n,Mob m)
    {
        if(n is not {IsHost:false,IsAlive:true} || !SameNativeMobLevel(m._level,currentLevel) || !IsSyncMob(m) ||
           !IsMobHostileToPlayers(m) || !CanSimulateLocalBranchMob(m) ||
           ModEntry.Instance?.IsClientAwayFromHostInResidentBranch(n,ModEntry.CurrentNativeWorld(m._level))!=true)return false;
        return !HasResidentBranchPresentation(m);

    }

    internal static void TickHostResidentCombatBranches(ModEntry mod,NetNode n,long now)
    {
        if(!n.IsHost || !n.HasRemote || !MultiplayerSettingsStorage.EnableMobsSync)return;
        ResetResidentWire(n);
        ExpireSleepingControls(now);
        if(now<residentNextWire)return;
        residentNextWire=now+480;
        for(int peer=2;peer<=4;peer++)
        {
            if(!mod.TryGetHostResidentCombatBranch(n,peer,out var level,out var w,out var px,out var py,requireReady:false) ||
               GetResidentScope(level,n,w.Generation) is not {} scope)
            { residentReportedBranch.Remove(peer);continue; }
            var native=level.entities;
            if(native==null || native.length>6000)continue;
            var seen=new HashSet<int>();
            var rows=new List<NetNode.MobStateSnapshot>();
            for(int i=0;i<native.length && rows.Count<512;i++)
            {
                if(native.getDyn(i) is not Mob {destroyed:false,life:>0,maxLife:>0} m || !SameNativeMobLevel(m._level,level) ||
                   !IsSyncMob(m) || !IsMobHostileToPlayers(m) || BossSyncHelpers.IsBossEncounterCombatant(m) ||
                   IsBossOwnedTransientPart(m))continue;
                BossHpScaling.EnsureScaled(m);
                RememberParkedDurations(m,now);
                ApplyHostParkedEliteAngerIfNeeded(m,fromDamage:false);
                if(m.elite && m.hasAffect(33) && Math.Abs(m.cx-px)<=22 && Math.Abs(m.cy-py)<=14 &&
                   level.map?.getRoomAt(m.cx,m.cy) is {} room && level.map.getRoomAt(px,py)?.id==room.id &&
                   !IsNativeMobDamageBlockedByConcealment(m))
                {
                    // The sleeping Level has no active viewport or hero. Run the native
                    // wake on the live replica; retire only EliteSleep on its host twin.
                    m.removeAllAffects(33);
                    Log.Information("[MobSync] Resident elite awake peer={Peer} gen={Generation}",peer,w.Generation);
                }
                int id;
                lock(Sync)id=GetHostResidentMobIdLocked(m,w.Generation);
                if(!seen.Add(id))continue;
                double x=GetWorldX(m),y=GetWorldY(m);
                if(TryGetResidentOrigin(m,w.Generation,out var bx,out var by)){x=bx;y=by;}
                if(!double.IsFinite(x) || !double.IsFinite(y))continue;
                rows.Add(new(id,x,y,CanSimulateLocalBranchMob(m)?1:0,m.life,m.maxLife,"",BuildMobStateTypeSignature(m),
                    EncodeStatePayloadForWire(BuildHostMobStatePayload(m)),w.Generation));
            }
            foreach(var d in scope.Deaths.Values.Take(128))rows.Add(d);
            if(!MobWireBinary.TryBuildMobStatesBinary(rows,out var data) || data==null)continue;
            string payload=Convert.ToBase64String(data);
            foreach(var chunk in ProgressPages.Encode(payload,++residentWireSerial,FormattableString.Invariant($"mobBranch|{w.Generation}|{w.Layout:x16}")))
                n.SendTogetherTo(peer,chunk);
            if(residentReportedBranch.GetValueOrDefault(peer)!=w.Generation)
            {
                residentReportedBranch[peer]=w.Generation;
                Log.Information("[MobSync] Host witnessed resident separate branch={Branch} gen={Gen} native hostile rows={Rows}",
                    w.Branch,w.Generation,rows.Count);
            }
        }
    }

    internal static bool ReceiveResidentBranchCombat(NetNode n,int sender,string[] p)
    {
        if(p[0]=="mobControl")return ReceiveGuestControl(n,sender,p);
        if(p[0]=="mobWake")return ReceiveMobWake(n,sender,p);
        if(p[0]!="mobBranch")return false;
        if(n.IsHost || sender!=1 || p.Length!=7 || !MultiplayerSettingsStorage.EnableMobsSync ||
           ModEntry.Instance is not {} v || ModEntry.me?._level is not {destroyed:false} level ||
           !SameNativeMobLevel(level,currentLevel) || IsSyncQuiescedForTransition() || !ModEntry.MayMergeNativeWorld(n) ||
           !int.TryParse(p[1],out int gen) || gen<=0 ||
           !ulong.TryParse(p[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong layout))return true;
        var w=ModEntry.CurrentNativeWorld(level);
        if(w.Generation!=gen || w.Layout!=layout || !v.IsClientAwayFromHostInResidentBranch(n,w))return true;
        ResetResidentWire(n);
        if(residentPages.Read(p,"mobBranch") is not {} data)return true;
        var rows=new List<NetNode.MobStateSnapshot>();
        if(!MobWireBinary.TryParseMobStatesBase64(data,rows) || rows.Count>640 ||
           rows.Any(r=>r.Index<=0 || r.Generation!=gen || !double.IsFinite(r.X) || !double.IsFinite(r.Y) ||
               r.MaxLife is < -1 or > 100000000 || r.Life<0 || r.MaxLife>0 && r.Life>r.MaxLife))return true;
        var bind=new List<NetNode.MobRegistryEntry>();
        var dies=new List<NetNode.MobDie>();
        var ids=new HashSet<int>();
        residentConcealment.Clear();
        lock(Sync)
        {
            foreach(var r in rows)
            {
                if(r.MaxLife==-1)
                {
                    if(!IsConfirmedDeath(gen,r.Index))dies.Add(new(1,r.Index,r.X,r.Y,gen,r.Type,r.Dir));
                    continue;
                }
                if(r.Life<=0 || IsFinalDeath(gen,r.Index))continue;
                if(!TryGetTrackedMobBySyncIdLocked(r.Index,out var m) || m==null || m.destroyed)
                    bind.Add(RepairRegistryEntry(r));
                if(r.Dir==1)
                {
                    ids.Add(r.Index);
                    ParseMobMetaStateCore(r.StatePayload,out _,out bool hidden,out _);
                    residentConcealment[r.Index]=hidden;
                }
            }
        }
        if(bind.Count>0)ApplyRegistry(bind,isFullAuthoritativeRepair:true);
        foreach(var r in rows)
        {
            if(r.Life<=0 || r.MaxLife<=0 || IsFinalDeath(gen,r.Index))continue;
            var canonical=ApiTryGetMobBySyncId(r.Index);
            if(canonical is not {destroyed:false} || !SameNativeMobLevel(canonical._level,level))continue;
            // Initial binding is spatial; after that host inactivity must not rewind
            // every local animation or walk. It still owns life/affects and kills.
            ApplyAuthoritativeLifeState(canonical,r.Life,r.MaxLife);
            ApplyAuthoritativeAffectState(r.Index,canonical,r.StatePayload);
        }
        if(dies.Count>0)ApplyIncomingMobDies(dies);
        if(residentPresentationLevel!=level || residentPresentationGeneration!=gen ||
           residentPresentationUntil<Environment.TickCount64)
            Log.Information("[MobSync] Applied verified separate branch gen={Gen} live={Count} newlyBound={Bound}",
                gen,rows.Count(r=>r.Life>0),bind.Count);
        residentPresentationLevel=level; residentPresentationGeneration=gen;
        residentPresentationUntil=Environment.TickCount64+3000;
        residentPresentationIds=ids;
        return true;
    }

    private static void ApplyHostResidentBranchHit(NetNode n,NetNode.MobHit h)
    {
        #if TOGETHER_QA
        Log.Information("[QA655] Received branch hit id={Id} type={Type} xy={X},{Y} damage={Damage}",h.MobIndex,h.Type,h.X,h.Y,h.ResolvedDamage);
#endif
        double damage=h.ResolvedDamage>0?h.ResolvedDamage:h.DamageHint;
        if(ModEntry.Instance is not {} v || h.Generation==s_levelIdentityToken || h.HitSerial<=0 ||
           !double.IsFinite(damage) || damage<1 || string.IsNullOrEmpty(h.Type) ||
           !double.IsFinite(h.X) || !double.IsFinite(h.Y) ||
           !v.TryGetHostResidentCombatBranch(n,h.UserId,out var l,out var w,out int playerX,out int playerY,requireReady:false) ||
           w.Generation!=h.Generation || GetResidentScope(l,n,w.Generation) is not {} scope)return;
        long lease=n.CombatPlayerLease(h.UserId);
        if(lease<=0)return;
        if(residentHitLease.GetValueOrDefault(h.UserId)!=lease)
        {
            residentHitLease[h.UserId]=lease;
            foreach(var key in residentLastHit.Keys.Where(k=>k.Peer==h.UserId).ToArray())residentLastHit.Remove(key);
        }
        var s=(h.UserId,h.Generation);
        if(h.HitSerial<=residentLastHit.GetValueOrDefault(s) ||
           !CoopCombatScopeRules.MayConsiderBranchCombatIntent(h.X,h.Y,playerX,playerY,PixelsPerCase))return;
        var list=l.entities;
        if(list==null)return;
        int mapWid=l.map?.wid??0,mapHei=l.map?.hei??0;
        for(int i=0;i<list.length && i<6000;i++)
        {
            if(list.getDyn(i) is not Mob {destroyed:false,life:>0,maxLife:>0} m || !SameNativeMobLevel(m._level,l) ||
               !scope.Identities.TryGetValue(ResidentKey(m),out var saved) || saved.Id!=h.MobIndex)continue;
#if TOGETHER_QA
            Log.Information("[QA656] Confirm id={Id} type={Type} hidden={Hidden} canHit={Hit} sleep={Sleep} origin={X},{Y} last={LX},{LY} peer={PX},{PY}",saved.Id,BuildMobStateTypeSignature(m),IsNativeMobConcealed(m),m.canBeHit(),m.hasAffect(33),saved.OriginX,saved.OriginY,saved.LastX,saved.LastY,playerX,playerY);
#endif
            if(!CanSimulateLocalBranchMob(m) || !IsMobHostileToPlayers(m) || !DoesMobMatchStateType(m,h.Type))continue;
            // Ranged/kited hits on a parked sublevel elite wake EliteSleep immediately.
            if(m.elite && m.hasAffect(33) && !IsNativeMobDamageBlockedByConcealment(m))
            {
                try { m.removeAllAffects(33); } catch { }
                residentNextWire=0;
            }
            if(IsNativeMobDamageBlockedByConcealment(m) || !m.canBeHit() || m.hasAffect(33) ||
               !CoopCombatScopeRules.MayConsiderBranchMobPosition(h.X,h.Y,saved.LastX,saved.LastY,PixelsPerCase,mapWid,mapHei))continue;
            saved.LastX=h.X; saved.LastY=h.Y;
            residentLastHit[s]=h.HitSerial;
            if(residentLastHit.Count>128)
                foreach(var key in residentLastHit.Keys.Where(k=>k!=s).Take(32).ToArray())residentLastHit.Remove(key);
            int hp=m.life;
            // The damage intent has already resolved the attacking player's mechanics.
            // Keep the exact same shield/damage ceiling as normal room combat; no absolute HP input.
            int remain=TogetherCombat.ApplyShieldDamage(hp,Math.Min(damage,Math.Max(1.0,m.maxLife)*8.0));
            if(remain>0)
            {
                ApplyAuthoritativeLifeState(m,remain,m.maxLife);
                ApplyHostParkedEliteAngerIfNeeded(m,fromDamage:true);
            }
            else
            {
                try
                {
                    residentDeathOwner=h.UserId;
                    RunWithSuppressedMobDieSend(()=>{m.life=0;m.onDie();});
                }
                catch (Exception ex)
                {
                    Log.Warning(ex,"[MobSync] Parked branch mob onDie threw id={Id} type={Type}; forcing cleanup",saved.Id,h.Type);
                    try { m.life=0; if(!m.destroyed)m.destroy(); } catch { }
                }
                finally { residentDeathOwner=0; }
                if(m.destroyed || m.life<=0)
                {
                    if(scope.Deaths.Count>=128)scope.Deaths.Remove(scope.Deaths.Keys.Min());
                    scope.Deaths[saved.Id]=new(saved.Id,h.X,h.Y,h.UserId,0,-1,"",h.Type,"",w.Generation);
                    n.SendMobDie(saved.Id,h.X,h.Y,w.Generation,h.Type,h.UserId);
                }
            }
            SendMobHitReceipt(n,w.Generation,h.UserId,h.MobIndex,h.HitSerial,remain,Math.Max(1,l.ftime));
#if TOGETHER_QA
            Log.Information("[QA655] branch hit id={Id} hp={Before}->{After}",h.MobIndex,hp,remain);
            if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="scope6413")
            {
                Log.Information("[QA6413][BRANCH] native host actor id={Id} branch={Branch} guest={Peer} confirmed HP={Before}->{After}",
                    h.MobIndex,w.Branch,h.UserId,hp,remain);
                ModEntry.Qa6413BranchDamageWitness(h.MobIndex,hp,remain);
            }
#endif
            return;
        }
    }
}
