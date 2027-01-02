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
    private static ProgressPages residentPages=new();
    private static Level? residentPresentationLevel;
    private static NativeWorldWitness residentPresentationWorld;
    private static int residentPresentationGeneration;
    private static long residentPresentationUntil;
    private static HashSet<int> residentPresentationIds=[];
    private static readonly Dictionary<int,bool> residentConcealment=[];
    private static readonly Dictionary<int,long> localWakeRequests=[];
    [ThreadStatic] private static int applyingNativeConcealment;
    private static readonly Dictionary<int,int> residentReportedBranch=[];
    [ThreadStatic] private static int residentDeathOwner;
    [ThreadStatic] private static Mob? dyingResidentEnemy;
    internal static bool ResolvingParkedKill => dyingResidentEnemy!=null && residentDeathOwner is >=2 and <=PartyLimits.MaxPlayers;

    private static void InstallParkedKillGuards()
    {
        // #1061 2754, 2896 and 3377 are independent of Hero.onMobDeath.
        // Do not suspend a gameplay modifier for the rest of the frame or
        // edit the user's actual affixes, inventory or gameplayMods list.
        dc.pr.Hook_Game.hasGameplayMod+=(orig,game,mod)=>
            ResolvingParkedKill && mod?.Index==dc.level.GameplayMod.Indexes.BloodThirst &&
            ModEntry.SameNativeProxy(game,dyingResidentEnemy?._level?.game) ? false : orig(game,mod);
        dc.Hook_Entity.hasReceivedAffix+=(orig,entity,key)=>
            ResolvingParkedKill && IsSameNativeEntity(entity,dyingResidentEnemy) &&
            ParkedKill.SkipAffix(true,key?.ToString()) ? false : orig(entity,key);
    }
    internal const int EliteAngerAffectId = 34;
    internal const int EliteNoAngerAffectId = 35;
    private static readonly ConditionalWeakTable<Mob, StrongBox<bool>> s_eliteAngerTriggered = new();

    internal static bool ShouldTriggerEliteAngerPhase(bool isElite, int life, int maxLife,
        bool hasAnger, bool hasNoAnger, int brDifficulty) =>
        isElite && life > 0 && maxLife > 0 && !hasAnger && !hasNoAnger &&
        ((double)life / maxLife <= 0.55 || brDifficulty >= 1);

    internal static bool ShouldPruneSyncedMobAffect(bool isElite, int affectId, bool desiredContains) =>
        !desiredContains && !(isElite && affectId == EliteAngerAffectId);

    internal static bool ShouldReplayEliteAnger(bool elite, int life, bool active, bool disabled) =>
        elite && life > 0 && !active && !disabled;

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
        residentMotionAt.Clear();
        nextResidentMove=0;
        residentNextWire=0;
        residentPages=new();
        residentPresentationLevel=null;
        residentPresentationWorld=default;
        residentPresentationGeneration=0;
        residentPresentationUntil=0;
        residentPresentationIds.Clear();
        residentConcealment.Clear();localWakeRequests.Clear();
        controlSerials.Clear(); sleepingControls.Clear();
        residentReportedBranch.Clear();
    }

    private static bool CanSimulateLocalBranchMob(Mob m)=>
        !BossSyncHelpers.IsBossEncounterCombatant(m) && !IsBossOwnedTransientPart(m);

    // While the host camera is in a sibling room, visibility and ordinary native AI
    // can run near the guest. Only actors witnessed by the real host level qualify.
    // No client may publish roster, enemy HP, death, drops or boss phases.
    internal static bool HasVerifiedResidentMob(Mob? m)
    {
        if(m is not {destroyed:false,life:>0} || LobbySession.NetRef is not {IsAlive:true,IsHost:false} n ||
           residentWireSession!=n || residentPresentationUntil<Environment.TickCount64 ||
           // The roster already verified the exact layout. Check the active
           // level and generation before reusing it. Avoid rebuilding two
           // branch hashes and native map strings in every mob callback.
           s_levelIdentityToken!=residentPresentationGeneration ||
           !SameNativeMobLevel(residentPresentationLevel,m._level) || !CanSimulateLocalBranchMob(m) ||
           n.LocalSeat is {} seat && !seat.World.SameGrid(residentPresentationWorld) ||
           ModEntry.Instance?.IsClientAwayFromHostInResidentBranch(n,residentPresentationWorld)!=true)return false;
        return TryGetMobSyncId(m,out var id) && residentPresentationIds.Contains(id);

    }

    private static void RefreshBranchTarget(Mob m)
    {
        if(m.destroyed || m.life<=0)return;
        // The old presenter may now be in a menu, on the other side
        // of a ZDoor or gone. Unpin it *before* the native 250ms
        // acquisition delay can restart. Never interrupt a different
        // player's legitimate windup.
        bool Invalid(dc.Entity player) => player.destroyed ||
            !SameNativeMobLevel(player._level,m._level) || IsHardInvalidPlayerTargetEntity(player) ||
            player is Ghost.GhostBase.GhostKing && (!SameThreatRoom(m,player) ||
                LobbySession.NetRef is {LocalSeat:{} seat} net &&
                !seat.Contains(ResolveHostTargetUserId(player,net.id)));
        var current=m.aTarget;
        bool lose=current!=null && IsKnownPlayerEntity(current) && Invalid(current);
        if(lose && HasLocalQueuedOrChargingSkill(m))
            TryInterruptMobSkillsSafe(m,clearClientAttackState:true);
        if(m.nemesisTarget is {} forced && IsKnownPlayerEntity(forced) && Invalid(forced))
            ForgetOrdinaryNemesis(m);
        if(lose && IsSameNativeEntity(m.aTarget,current))
        {
            m.setAttackTarget(null);
            if(m.threatList!=null)m.removeAllThreatFor(current!);
        }
        if(LobbySession.NetRef is {LeadsResidentMotion:true} && !IsNativeMobConcealed(m))
        {
            TryAssignHostAttackTarget(m);
            if(HasValidLivingPlayerCombatTarget(m))return;
        }
        if(m.destroyed || m.life<=0 || ModEntry.me is not {destroyed:false,life:>0} hero ||
           !SameNativeMobLevel(hero._level,m._level) || ModEntry.IsEntityDownedForCombat(hero) ||
           !hero._targetable || !IsMobHostileToPlayers(m) || IsNativeMobConcealed(m) ||
           !IsWithinRangeBox(m,hero,24*24,12*24))return;
        // A lease and attack target from before a ZDoor can still refer to the
        // non-interactive host puppet. Never transfer its queued attack to the entrant.
        clientTargetLease.Remove(m);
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
        n.SendTogether(MobIntent.Wake(w,id,GetWorldX(m),GetWorldY(m)));
    }

    private static bool ReceiveMobWake(NetNode n,int sender,string[] p)
    {
        if(!MobIntent.Read(p,n.IsHost,sender,false,out var cmd) || ModEntry.Instance is not {} mod ||
            !mod.TryGetHostResidentCombatBranch(n,sender,out var level,out var w,out int px,out int py,requireReady:false,allowActive:true) ||
            !cmd.Matches(w) || GetResidentScope(level,n,cmd.Generation) is not {} scope || level.entities is not {} all)return true;
        var (id,x,y)=(cmd.Id,cmd.X,cmd.Y);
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
            if(!cmd.WakeNear(refX,refY,px,py,PixelsPerCase))continue;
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
        return !HasVerifiedResidentMob(m);

    }

    internal static void TickHostResidentCombatBranches(ModEntry mod,NetNode n,long now)
    {
        if(!n.HasRemote || !MultiplayerSettingsStorage.EnableMobsSync)return;
        if(!n.IsHost){TickResidentMotion(n,now);return;}
        ResetResidentWire(n);
        ExpireSleepingControls(now);
        if(now<residentNextWire)return;
        residentNextWire=now+480;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
        {
            if(!mod.TryGetHostResidentCombatBranch(n,peer,out var level,out var w,out var px,out var py,requireReady:false,forViewing:true) ||
               GetResidentScope(level,n,w.Generation) is not {} scope)
            { residentReportedBranch.Remove(peer);continue; }
            var native=level.entities;
            int occupants=mod.ResidentParty(peer,w);
            if(occupants<1 || native==null || native.length>6000)continue;
            bool canWake=!mod.DownOnPeerGrid(peer,w);
            var seen=new HashSet<int>();
            var rows=new List<NetNode.MobStateSnapshot>();
            for(int i=0;i<native.length && rows.Count<512;i++)
            {
                if(native.getDyn(i) is not Mob {destroyed:false,life:>0,maxLife:>0} m || !SameNativeMobLevel(m._level,level) ||
                   !IsSyncMob(m) || !IsMobHostileToPlayers(m) || BossSyncHelpers.IsBossEncounterCombatant(m) ||
                   IsBossOwnedTransientPart(m))continue;
                BossHpScaling.EnsureScaled(m,occupants);
                RememberParkedDurations(m,now);
                ApplyHostParkedEliteAngerIfNeeded(m,fromDamage:false);
                if(canWake && m.elite && m.hasAffect(33) && Math.Abs(m.cx-px)<=22 && Math.Abs(m.cy-py)<=14 &&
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
        var ids=new HashSet<int>();
        if(!MobWireBinary.TryParseMobStatesBase64(data,rows) || rows.Count>640 ||
           rows.Any(r=>r.Index<=0 || !ids.Add(r.Index) || r.Generation!=gen || string.IsNullOrWhiteSpace(r.Type) ||
               !double.IsFinite(r.X) || !double.IsFinite(r.Y) ||
               (r.MaxLife==-1 ? r.Life!=0 : r.MaxLife is <=0 or >100000000 || r.Life<=0 || r.Life>r.MaxLife)))return true;
        ids.Clear();
        var bind=new List<NetNode.MobRegistryEntry>();
        var dies=new List<NetNode.MobDie>();
        residentConcealment.Clear();
        lock(Sync)
        {
            foreach(var r in rows)
            {
                // A snapshot from another actor cannot retire an already bound local enemy.
                bool known=TryGetTrackedMobBySyncIdLocked(r.Index,out var m) && m is {destroyed:false};
                if(known && (!SameNativeMobLevel(m!._level,level) || !DoesMobMatchStateType(m,r.Type)))continue;
                if(r.MaxLife==-1)
                {
                    if(!IsConfirmedDeath(gen,r.Index))dies.Add(new(1,r.Index,r.X,r.Y,gen,r.Type,r.Dir));
                    continue;
                }
                if(r.Life<=0 || IsFinalDeath(gen,r.Index))continue;
                if(!known)bind.Add(RepairRegistryEntry(r));
            }
        }
        if(bind.Count>0)ApplyRegistry(bind,isFullAuthoritativeRepair:true);
        foreach(var r in rows)
        {
            if(r.Life<=0 || r.MaxLife<=0 || IsFinalDeath(gen,r.Index))continue;
            var canonical=ApiTryGetMobBySyncId(r.Index);
            if(canonical is not {destroyed:false} || !SameNativeMobLevel(canonical._level,level) ||
               !DoesMobMatchStateType(canonical,r.Type))continue;
            if(r.Dir==1)
            {
                ids.Add(r.Index);
                ParseMobMetaStateCore(r.StatePayload,out _,out bool hidden,out _);
                residentConcealment[r.Index]=hidden;
            }
            // Initial binding is spatial; after that host inactivity must not rewind
            // every local animation or walk. It still owns life/affects and kills.
            ApplyAuthoritativeLifeState(canonical,r.Life,r.MaxLife);
            ApplyAuthoritativeAffectState(r.Index,canonical,r.StatePayload);
        }
        if(dies.Count>0)ApplyIncomingMobDies(dies);
        if(!SameNativeMobLevel(residentPresentationLevel,level) || residentPresentationGeneration!=gen ||
           residentPresentationUntil<Environment.TickCount64)
            Log.Information("[MobSync] Applied verified separate branch gen={Gen} live={Count} newlyBound={Bound}",
                gen,rows.Count(r=>r.Life>0),bind.Count);
        residentPresentationLevel=level; residentPresentationGeneration=gen;
        residentPresentationWorld=w;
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
        if(!CoopCombatScopeRules.MayConsiderBranchCombatIntent(h.X,h.Y,playerX,playerY,PixelsPerCase) ||
           !AcceptNewHit(n,h))return;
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
#if TOGETHER_QA
            ShrineOrigin? confirmedShrine=null;
            if(scope.Shrines is {} known)known.TryGetValue(ResidentKey(m),out confirmedShrine);
#endif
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
                var priorEnemy=dyingResidentEnemy;
                var priorOwner=residentDeathOwner;
                try
                {
                    dyingResidentEnemy=m;
                    residentDeathOwner=h.UserId;
                    RunWithSuppressedMobDieSend(()=>{m.life=0;m.onDie();});
                }
                catch (Exception ex)
                {
                    Log.Warning(ex,"[MobSync] Parked branch mob onDie threw id={Id} type={Type}; forcing cleanup",saved.Id,h.Type);
                    try { m.life=0; if(!m.destroyed)m.destroy(); } catch { }
                }
                finally { residentDeathOwner=priorOwner; dyingResidentEnemy=priorEnemy; }
                if(m.destroyed || m.life<=0)
                {
                    if(scope.Deaths.Count>=128)scope.Deaths.Remove(scope.Deaths.Keys.Min());
                    scope.Deaths[saved.Id]=new(saved.Id,h.X,h.Y,h.UserId,0,-1,"",h.Type,"",w.Generation);
                    n.SendMobDie(saved.Id,h.X,h.Y,w.Generation,h.Type,h.UserId);
                }
            }
            SendMobHitReceipt(n,w.Generation,h.UserId,h.MobIndex,h.HitSerial,remain,Math.Max(1,l.ftime),hp);
#if TOGETHER_QA
            if(remain==0 && confirmedShrine is {} shrine)
                Log.Information("[QA655] shrine death id={Id} peer={Peer} at={X},{Y} grid={Grid}",
                    saved.Id,h.UserId,shrine.X,shrine.Y,w.Summary());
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
