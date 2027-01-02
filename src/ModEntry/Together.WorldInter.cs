using System;
using System.Collections.Generic;
using dc.en;
using dc.en.inter;
using dc.pr.infection;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private const int WorldInterMatchRadiusTiles = 4;
    private const long WorldInterHeartbeatIntervalMs = 2000;
    private const long ShieldPylonHeartbeatIntervalMs = 1500;
    private const long EliteShrineAskCooldownMs = 500;

    private int inCursedChestDropDepth;
    private readonly HashSet<dc.Entity> personalScrollDrops = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> latchedWorldInters = new(StringComparer.Ordinal);
    private readonly HashSet<string> appliedRemoteWorldInters = new(StringComparer.Ordinal);
    private sealed record BridgePress(dc.pr.Level Level, int Sender, long Received, BridgeHandoff Proof);
    private readonly record struct WorldInterEvent(string Verb, string Area, string Kind, int Cx, int Cy,
        BridgePress? Press, int Sender, long Lease);
    private readonly Queue<WorldInterEvent> pendingWorldInters = new();
    private readonly Dictionary<string, long> eliteShrineAskCooldownByKey = new(StringComparer.Ordinal);
    private bool applyingRemoteWorldInter;
    private (dc.pr.Level Level,PurpleBridge Bridge,int X,int Y,BridgeHandoff Transfer)? localBridge;
    private (SecretLever Lever, Portal Portal, int X, int Y)? pendingSecret;
    private EliteShrine? nativeHostShrineCreating;
    // EliteShrine.trigger, build 35, cooldown #874512384 (1.6 seconds).
    private const int ShrineSpawnCooldown=874512384;
    private readonly Dictionary<EliteShrine,(NetNode Net,long Last)> remoteShrines=new();
    private bool bypassImpAltarDangerCheck;
    private long nextWorldInterHeartbeatMs;

    // Elite ShieldPylon (invincibility crystal) synchronization
    private int nextShieldPylonId;
    private readonly PylonHistory pylonHistory=new();
    private bool applyingRemotePylon;
    private long nextShieldPylonHeartbeatMs;
    private readonly HashSet<ShieldPylon> pendingHostPylons = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, (ShieldPylon Pylon, int TargetSyncId)> hostPylons = new();
    private readonly Dictionary<ShieldPylon, int> hostPylonIds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, (string Area, int Cx, int Cy, int Life, int TargetSyncId)> desiredClientPylons = new();
    private readonly Dictionary<int, ShieldPylon> clientPylons = new();
    private readonly Dictionary<ShieldPylon, int> clientPylonIds = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ShieldPylon> clientLocallyDamagedPylons = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<(string Action, string Area, int PylonId, int Cx, int Cy, int Life, int TargetSyncId, int Sender, long Lease)> pendingPylonMessages = new();

    internal static int MalaiseClientSpawnSuppressedCount { get; private set; }
    internal static int MalaiseClientEliteSuppressedCount { get; private set; }

    internal static bool ShouldSuppressClientMalaiseWorldMutation(bool isNetAlive, bool isHost) =>
        isNetAlive && !isHost;

    internal static bool ShouldTreatScrollAsPersonal(bool isCursedChestDrop, string? sourceDropItemKind) =>
        isCursedChestDrop || string.Equals(sourceDropItemKind, "QuarterUp", StringComparison.Ordinal);

    internal static bool TryParseWorldInterMessage(
        string[] p,
        out string verb,
        out string area,
        out string kind,
        out int cx,
        out int cy)
    {
        verb = area = kind = string.Empty;
        cx = cy = 0;
        if (p == null || p.Length != 5)
            return false;

        verb = p[0];
        if (verb is not ("winter" or "winterAsk"))
            return false;

        area = p[1];
        if (string.IsNullOrEmpty(area) || area.Length > 80)
            return false;

        kind = p[2];
        if (kind is not ("wall" or "bridge" or "slever" or "light" or "bell" or "candle" or "imp" or "mimic" or "eshrine"))
            return false;

        return int.TryParse(p[3], out cx) &&
               int.TryParse(p[4], out cy) &&
               cx is >= 0 and <= 50000 &&
               cy is >= 0 and <= 50000;
    }

    internal static bool IsLatchedWorldInterKind(string kind) =>
        kind is "wall" or "bridge" or "slever" or "imp" or "mimic" or "eshrine";

    // onDie removes a stationary wall immediately. The next heartbeat can
    // find a different live wall two tiles away. It must never consume it.
    internal static bool MayBreakWall(int cx,int cy,int wallX,int wallY,bool destroyed,bool broken) =>
        cx==wallX && cy==wallY && !destroyed && !broken;

    internal static bool TryParseShieldPylonMessage(
        string[] p,
        out string action,
        out string area,
        out int pylonId,
        out int cx,
        out int cy,
        out int life,
        out int targetSyncId) =>
        PylonWire.Parse(p,out action,out area,out pylonId,out cx,out cy,out life,out targetSyncId);

    private bool IsPersonalScrollEntity(dc.Entity? source)
    {
        if (source == null)
            return false;

        var isCursedDrop = personalScrollDrops.Contains(source) || personalScrollDrops.Any(drop=>SameNativeProxy(drop,source));
        string? dropKind = null;
        try
        {
            var item = ScrollItem(source);
            if (item != null)
                dropKind = Kind(item);
        }
        catch
        {
        }

        return ShouldTreatScrollAsPersonal(isCursedDrop, dropKind);
    }

    private void InstallWorldInter()
    {
        // 5BC Malaise world mutations (MoreMobs / MobBecomesElite) are host-authoritative:
        // host spawns and elite mutations replicate through MonsterSynchronization, while
        // each player keeps their own personal Malaise bar (heroInfection).
        Hook_MoreMobs.onActiveUpdate += (orig, self) =>
        {
            if (ShouldSuppressClientMalaiseWorldMutation(_net?.IsAlive == true, _net?.IsHost == true))
            {
                MalaiseClientSpawnSuppressedCount++;
                return;
            }
            orig(self);
        };
        Hook_MoreMobs.spawnMobAtPos += (orig, self, pos) =>
        {
            if (ShouldSuppressClientMalaiseWorldMutation(_net?.IsAlive == true, _net?.IsHost == true))
            {
                MalaiseClientSpawnSuppressedCount++;
                return;
            }
            orig(self, pos);
        };
        Hook_MobBecomesElite.onActiveUpdate += (orig, self) =>
        {
            if (ShouldSuppressClientMalaiseWorldMutation(_net?.IsAlive == true, _net?.IsHost == true))
            {
                MalaiseClientEliteSuppressedCount++;
                return;
            }
            orig(self);
        };
        Hook_MobBecomesElite.onCompleteSpawnElite += (orig, self) =>
        {
            if (ShouldSuppressClientMalaiseWorldMutation(_net?.IsAlive == true, _net?.IsHost == true))
            {
                MalaiseClientEliteSuppressedCount++;
                return;
            }
            orig(self);
        };

        // Cursed chest contents (weapon + scroll) belong strictly to the player who accepted the curse.
        Hook_CursedChest.onCooldownEnd += (orig, self, k, idx) =>
        {
            inCursedChestDropDepth++;
            try
            {
                orig(self, k, idx);
            }
            finally
            {
                inCursedChestDropDepth = Math.Max(0, inCursedChestDropDepth - 1);
            }
        };

        // 3BC-5BC Scroll Fragments (QuarterUp) are collected independently per player (4 fragments -> 1 personal scroll).
        // Tag the source entity before native pickup clears/destroys it so the async TierItemFound popup stays personal.
        Hook_Hero.pickItem += (orig, hero, source, item, cb) =>
        {
            // ItemDrop.onActivate (#10050) checks lock, cooldown, recycle,
            // long press and usefulness before calling Hero.pickItem at PC124.
            bool localPickup=me!=null && SameNativeProxy(hero,me);
            if (localPickup && source is dc.en.inter.ItemDrop drop && item != null &&
                SameNativeProxy(drop.item,item) && TryKeyItemPickup(drop, item, cb, orig)) return;
            if (localPickup && source != null && item != null &&
                string.Equals(Kind(item), "QuarterUp", StringComparison.Ordinal))
            {
                personalScrollDrops.Add(source);
            }
            orig(hero, source, item, cb);
        };

        // Allow host-side remote ImpAltar activation requested by a safe client even if host is fighting elsewhere.
        Hook_Hero.inDanger += (orig, self) =>
            bypassImpAltarDangerCheck && self == me ? false : orig(self);

        Hook_BreakableWall.onDie += (orig, self) =>
        {
            var shouldPublish = !applyingRemoteWorldInter && IsLocalWorldInterReady(self);
            var wcx = self?.cx ?? 0;
            var wcy = self?.cy ?? 0;
            orig(self);
            if (shouldPublish)
                PublishWorldInter("wall", wcx, wcy);
        };

        // BridgeLever.onActivate walks the supplied hero across the level,
        // aims their camera and changes a personal story counter. Publish
        // the actual change of the bridge, after the initiating animation.
        Hook_PurpleBridge.onDistantTrigger += (orig, bridge, trigger, by) =>
        {
            if (trigger is not BridgeLever lever || !IsLocalWorldInterReady(lever) || applyingRemoteWorldInter)
            {
                orig(bridge, trigger, by);
                return;
            }
            // Two users can finish their local cinematics on adjacent ticks.
            // The native method toggles. Never raise an already lowered bridge.
            if (!bridge.isBridgeUp) return;
            orig(bridge, trigger, by);
            if (!bridge.isBridgeUp && SameNativeProxy(lever.bridge, bridge))
            {
                PublishWorldInter("bridge", lever.cx, lever.cy);
                if(_net is {IsHost:false} n && n==personalNet && FreeRoutes &&
                   bridge._level is {destroyed:false} level && SameNativeProxy(level,me?._level) &&
                   BridgeHandoff.Capture(n,actorEpoch,n.id,n.LocalSeat,CurrentNativeWorld(level)) is {} transfer)
                    localBridge=(level,bridge,lever.cx,lever.cy,transfer);
            }
        };

        // The secret lever is marked as used inside a delayed cinematic,
        // not when onActivate returns. Wait until its portal really opens.
        Hook_SecretLever.onActivate += (orig, self, by, lp) =>
        {
            if (!applyingRemoteWorldInter && !self.isUsed && SameNativeProxy(by, me) &&
                self.portal is {destroyed:false} portal && IsLocalWorldInterReady(self))
                pendingSecret = (self, portal, self.cx, self.cy);
            orig(self, by, lp);
        };
        Hook_Portal.show += (orig, portal) =>
        {
            orig(portal);
            if (applyingRemoteWorldInter || pendingSecret is not {} pending ||
                !SameNativeProxy(pending.Portal, portal)) return;
            pendingSecret=null;
            if (portal.visible && IsLocalWorldInterReady(portal))
                PublishWorldInter("slever", pending.X, pending.Y);
        };

        Hook_DarknessRemover.turnOn += (orig, self) =>
        {
            var wasActive = false;
            try { wasActive = self.active || self.depleted; } catch { }
            orig(self);
            var isNowActive = false;
            try { isNowActive = self.active; } catch { }
            if (!applyingRemoteWorldInter && !wasActive && isNowActive && IsLocalWorldInterReady(self))
                PublishWorldInter("light", self.cx, self.cy);
        };

        Hook_BigBell.ring += (orig, self, fromHit, volume) =>
        {
            orig(self, fromHit, volume);
            if (!applyingRemoteWorldInter && fromHit && IsLocalWorldInterReady(self))
                PublishWorldInter("bell", self.cx, self.cy);
        };

        Hook_CandleLighthouse.onTouch += (orig, self, e) =>
        {
            var wasActivated = false;
            try { wasActivated = self.hasBeenActivated; } catch { }
            orig(self, e);
            var isNowActivated = false;
            try { isNowActivated = self.hasBeenActivated; } catch { }
            if (!applyingRemoteWorldInter && !wasActivated && isNowActivated && IsLocalWorldInterReady(self))
                PublishWorldInter("candle", self.cx, self.cy);
        };

        // ImpAltar spawns 2 Imp mobs: client requests host to spawn authoritatively so no duplicate local mobs appear.
        Hook_ImpAltar.onActivate += (orig, self, by, lp) =>
        {
            if (applyingRemoteWorldInter)
            {
                orig(self, by, lp);
                return;
            }

            var n = _net;
            if (n?.IsAlive == true && !n.DrivesCombat && by == me && IsLocalWorldInterReady(self))
            {
                var alreadyActivated = false;
                try { alreadyActivated = self.isActivated; } catch { }
                if (alreadyActivated)
                    return;

                var danger = false;
                try { danger = by.inDanger(); } catch { }
                if (danger)
                {
                    orig(self, by, lp);
                    return;
                }

                n.SendTogether($"winterAsk|{CurrentWorldScope}|imp|{self.cx}|{self.cy}");
#if TOGETHER_QA
                if (self==qa644WrongBranchAltar && qa644WrongBranchAltar!=null)
                    QaMark("split-activation-sent");
#endif
                return;
            }

            var wasActivated = false;
            try { wasActivated = self.isActivated; } catch { }
            orig(self, by, lp);
            var isNowActivated = false;
            try { isNowActivated = self.isActivated; } catch { }
            if (!wasActivated && isNowActivated && IsLocalWorldInterReady(self))
                PublishWorldInter("imp", self.cx, self.cy);
        };

        // ShopMimicManager: sync triggerMimic across both peers and ensure rewards are populated on both
        // so both peers construct the ShopMimic with identical MerchantType/BonusAttackType (which then
        // binds cleanly in MonsterSynchronization without missing reference-type constructor arguments).
        Hook_ShopMimicManager.triggerMimic += (orig, self) =>
        {
            if (applyingRemoteWorldInter || !IsLocalWorldInterReady(self))
            {
                orig(self);
                return;
            }

            var n = _net!;
            var scope = CurrentWorldScope;
            var level = self._level;
            var x = self.cx;
            var y = self.cy;
            var key = WorldInterKey("mimic", x, y);
            if (appliedRemoteWorldInters.Contains(key)) return;
            EnsureMimicManagerHasReward(self);
            orig(self);
            // Only commit the trigger if the native call completed on this floor.
            if (n != _net || !n.IsAlive || !SameNativeProxy(level, me?._level) ||
                scope != CurrentWorldScope || !appliedRemoteWorldInters.Add(key)) return;
            if (n.DrivesCombat) PublishWorldInter("mimic", x, y);
            else n.SendTogether($"winterAsk|{scope}|mimic|{x}|{y}");
        };

        Hook_ShopMimicManager.initMob += (orig, self, cx, cy) =>
        {
            // Now that MonsterSynchronization.TryCreateClientMobReplica spawns runtime mobs via
            // native Mob.Class.create, Host's authoritative ShopMimic replicates cleanly to Client.
            // Skip Client's local initMob so Client never ends up with 2 ShopMimics.
            if (_net?.IsAlive == true && !_net.DrivesCombat)
                return;
            EnsureMimicManagerHasReward(self);
            orig(self, cx, cy);
        };

        // EliteShrine spawns an Elite mob via level.attachMob(lMob) in onCooldownEnd.
        // Route Client triggers through Host (winterAsk|eshrine) and suppress Client's local
        // attachMob so Client never sees a frozen unhittable shrine or an unbound local Elite.
        Hook_EliteShrine.trigger += (orig, self, by) =>
        {
            if (applyingRemoteWorldInter)
            {
                orig(self, by);
                return;
            }

            var n = _net;
            if (n?.IsAlive == true && IsLocalWorldInterReady(self))
            {
                var wasUsed = false;
                try { wasUsed = self.used; } catch { }
                if (wasUsed)
                    return;

                if (!n.DrivesCombat)
                {
                    var key = WorldInterKey("eshrine", self.cx, self.cy);
                    var now = Environment.TickCount64;
                    if (!eliteShrineAskCooldownByKey.TryGetValue(key, out var nextAt) || now >= nextAt)
                    {
                        eliteShrineAskCooldownByKey[key] = now + EliteShrineAskCooldownMs;
                        n.SendTogether($"winterAsk|{CurrentWorldScope}|eshrine|{self.cx}|{self.cy}");
                    }
                    return;
                }

                orig(self, by);
                var isNowUsed = false;
                try { isNowUsed = self.used; } catch { }
                if (isNowUsed)
                    PublishWorldInter("eshrine", self.cx, self.cy);
                return;
            }

            orig(self, by);
        };

        Hook_EliteShrine.onCooldownEnd += (orig, self, k, idx) =>
        {
            if (_net?.IsAlive == true && !_net.DrivesCombat && IsLocalWorldInterReady(self))
                return;
#if TOGETHER_QA
            Logger.Information("[QA655] Shrine callback key={K} parked={Parked}",k,remoteShrines.ContainsKey(self));
#endif
            var prior=nativeHostShrineCreating;
            if(_net is {IsAlive:true,DrivesCombat:true} && (SameNativeProxy(self._level,me?._level) || remoteShrines.ContainsKey(self)))
                nativeHostShrineCreating=self;
            try{orig(self,k,idx);}
            finally{nativeHostShrineCreating=prior;}
        };
        dc.pr.Hook_Level.attachMob+=(orig,lvl,recipe)=>
        {
            // #11733 attaches exactly this recipe. HL may return a new
            // managed wrapper for each read of a dormant Level or lMob.
            var shrine=nativeHostShrineCreating;
            bool fromShrine=shrine!=null && SameNativeProxy(shrine._level,lvl) &&
                recipe!=null && SameNativeProxy(shrine.lMob,recipe);
            var result=orig(lvl,recipe);
#if TOGETHER_QA
            if(shrine!=null)Logger.Information("[QA655] Attached shrine result={Type} elite={Elite} alive={Hp} origin={Origin}",result?.GetType().Name,result?.elite,result?.life,fromShrine);
#endif
            if(fromShrine && result!=null && SameNativeProxy(result._level,lvl))
                Mobs.MobsSynchronization.MobsSynchronization.RememberHostShrineReplica(result,shrine!.cx,shrine.cy);
            return result;
        };

        // ShieldPylon (Elite invincibility crystal): track local Client hits and synchronize
        // crystal destruction bidirectionally so Guests can see and break the Elite shield crystal.
        Hook_ShieldPylon.onDamage += (orig, self, atk) =>
        {
            if (_net?.IsAlive == true && !_net.DrivesCombat && self != null && clientPylonIds.ContainsKey(self))
                clientLocallyDamagedPylons.Add(self);
#if TOGETHER_QA
            ObserveCrystalHit(self,false);
#endif
            orig(self, atk);
        };

        Hook_ShieldPylon.onDie += (orig, self) =>
        {
#if TOGETHER_QA
            ObserveCrystalHit(self,true);
#endif
            var n = _net;
            var scope = IsLocalWorldInterReady(self) ? CurrentWorldScope : "";
            var pylonCx = 0;
            var pylonCy = 0;
            if (self != null)
            {
                try { pylonCx = self.cx; pylonCy = self.cy; } catch { }
            }

            orig(self);

            if (self == null || n?.IsAlive != true || n != _net)
                return;
            bool publish = !IsRemoteKingTransitionActive && scope.Length != 0 && scope == CurrentWorldScope;

            if (n.DrivesCombat)
            {
                pendingHostPylons.Remove(self);
                if (hostPylonIds.Remove(self, out var hostId))
                {
                    hostPylons.Remove(hostId);
                    if (publish) n.SendTogether(PylonWire.End(scope,hostId,pylonCx,pylonCy));
                }
                return;
            }

            if (clientPylonIds.Remove(self, out var clientId))
            {
                clientPylons.Remove(clientId);
                desiredClientPylons.Remove(clientId);
                var damagedLocally = clientLocallyDamagedPylons.Remove(self);
                if (publish && !applyingRemotePylon && damagedLocally)
                {
                    n.SendTogether(PylonWire.End(scope,clientId,pylonCx,pylonCy));
                }
            }
        };
    }

    private void OnShieldPylonRegistered(ShieldPylon pylon)
    {
        var n = _net;
        if (pylon == null || n?.IsAlive != true || !LobbySession._inActualRun || IsRemoteKingTransitionActive)
            return;

        if (n.DrivesCombat)
            pendingHostPylons.Add(pylon);
    }

    private void ClearWorldInter()
    {
        if(_net?.IsAlive!=true || !LobbySession._inActualRun)remoteShrines.Clear();
        inCursedChestDropDepth = 0;
        personalScrollDrops.Clear();
        pendingSecret=null;
        localBridge=null;
        latchedWorldInters.Clear();
        appliedRemoteWorldInters.Clear();
        pendingWorldInters.Clear();
        eliteShrineAskCooldownByKey.Clear();
        applyingRemoteWorldInter = false;
        bypassImpAltarDangerCheck = false;
        nextWorldInterHeartbeatMs = 0;
        applyingRemotePylon = false;
        nextShieldPylonHeartbeatMs = 0;
        pendingHostPylons.Clear();
        hostPylons.Clear();
        hostPylonIds.Clear();
        desiredClientPylons.Clear();
        clientPylons.Clear();
        clientPylonIds.Clear();
        clientLocallyDamagedPylons.Clear();
        pendingPylonMessages.Clear();
        pylonHistory.Clear();
    }

        private bool IsLocalWorldInterReady(dc.Entity? entity)
        {
            if (entity == null || _net?.IsAlive != true || !LobbySession._inActualRun || IsRemoteKingTransitionActive)
                return false;
            var level = me?._level;
            return level != null && SameNativeProxy(entity._level, level) && !string.IsNullOrEmpty(CurrentWorldScope);
        }

    private static string WorldInterKey(string kind, int cx, int cy) => $"{kind}|{cx}|{cy}";

    private void PublishWorldInter(string kind, int cx, int cy)
    {
        var n = _net;
        if (n?.IsAlive != true || string.IsNullOrEmpty(CurrentWorldScope))
            return;

        if (n.DrivesCombat && IsLatchedWorldInterKind(kind))
            latchedWorldInters.Add(WorldInterKey(kind, cx, cy));

        n.SendTogether($"winter|{CurrentWorldScope}|{kind}|{cx}|{cy}");
    }

    private static bool WithinWorldInterRange(int cx, int cy, int x, int y) =>
        Math.Abs((long)cx - x) <= 28 && Math.Abs((long)cy - y) <= 18;

    private bool CanRequestWorldInter(NetNode n, int peer, long lease, string area, int cx, int cy) =>
        n.DrivesCombat && lease > 0 && n.InteractionLease(peer) == lease &&
        TryGetAuthorityPeer(n, peer, out var world, out var x, out var y, requireReady: false) &&
        CoopWorldScope.Matches(ScopeOf(world), area) && WithinWorldInterRange(cx, cy, x, y);

    private bool ReceiveWorldInter(NetNode n, int sender, string[] p)
    {
        if (!TryParseWorldInterMessage(p, out var verb, out var area, out var kind, out var cx, out var cy))
            return false;

        // Only the combat owner can announce these spawns. A replica's notice
        // must not consume a mimic before a valid request reaches the owner.
        bool spawn = kind is "imp" or "mimic" or "eshrine";
        long lease = 0;
        if (verb == "winterAsk")
        {
            if (!spawn) return true;
            lease = n.InteractionLease(sender);
            if (!CanRequestWorldInter(n, sender, lease, area, cx, cy)) return true;
        }
        else if (spawn && n.DrivesCombat) return true;

        if(kind is "bridge" or "slever" && n.DrivesCombat &&
           (!TryGetAuthorityPeer(n,sender,out var source,out _,out _,false) ||
            !CoopWorldScope.Matches(ScopeOf(source),area)))return true;

        if(n.DrivesCombat && !IsRemoteKingTransitionActive)
        {
            if(verb=="winterAsk" && kind=="eshrine")
            {
                if(!TryGetHostResidentCombatBranch(n,sender,out var resident,out var world,out var px,out var py,
                        requireReady:false,allowActive:true) || !CoopWorldScope.Matches(ScopeOf(world),area) ||
                   Math.Abs((long)cx-px)>9 || Math.Abs((long)cy-py)>6 ||
                   FindNearestWorldInter<EliteShrine>(resident,cx,cy) is not {destroyed:false,lMob:not null} shrine ||
                   shrine.cx!=cx || shrine.cy!=cy || !SameNativeProxy(shrine._level,resident) || resident.map?.getRoomAt(cx,cy)==null)return true;
                if(shrine.used)
                {
                    n.SendTogetherTo(sender,$"winter|{area}|eshrine|{cx}|{cy}");
                    return true;
                }
                if(!SameNativeProxy(resident,me?._level))
                {
                    if(me==null || resident.viewport==null || resident.fx==null || resident.lDisp==null ||
                       shrine.cd==null || remoteShrines.Count>=16)return true;
                    // EliteShrine.trigger does not consume its actor. The native cooldown owns
                    // the spawn recipe, blueprint conditions, fade and invulnerability.
                    applyingRemoteWorldInter=true;
                    try { shrine.trigger(me); }
                    finally { applyingRemoteWorldInter=false; }
                    if(shrine.used)
                    {
                        remoteShrines[shrine]=(n,Environment.TickCount64);
#if TOGETHER_QA
                        Logger.Information("[QA655] Remote shrine started nativeCD={Active} fps={Fps}",shrine.cd.fastCheck.exists(ShrineSpawnCooldown),shrine.cd.baseFps);
#endif
                        n.SendTogether($"winter|{area}|eshrine|{cx}|{cy}");
                        Mobs.MobsSynchronization.MobsSynchronization.NotifyPeerChangedCombatBranch();
                    }
                    return true;
                }
            }
            else if(!string.Equals(area,CurrentWorldScope,StringComparison.Ordinal) &&
                    TryGetHostResidentLevelByScope(n,sender,area,out var branchLevel,out _,out var bpx,out var bpy) &&
                    !SameNativeProxy(branchLevel,me?._level))
            {
                // Cross-space world interactions inside a parked host sublevel (ShopMimic, ImpAltar,
                // breakable walls, levers). Execute against the parked level and poke mobBranch sync.
                if(WithinWorldInterRange(cx, cy, bpx, bpy))
                {
                    ApplyWorldInterEventOnLevel(n,branchLevel,area,verb,kind,cx,cy);
                    Mobs.MobsSynchronization.MobsSynchronization.NotifyPeerChangedCombatBranch();
                }
                return true;
            }
        }

        if (!string.Equals(area, CurrentWorldScope, StringComparison.Ordinal) || IsRemoteKingTransitionActive || (!n.DrivesCombat && sender!=1))
            return true;

        if (pendingWorldInters.Count < 128)
        {
            // A bridge request reached this branch through TryGetAuthorityPeer.
            // Do not turn a later promotion, level load or repeated heartbeat into proof.
            BridgePress? press=null;
            if(kind=="bridge" && n.DrivesCombat && !n.IsHost && n==personalNet && FreeRoutes &&
               me?._level is {destroyed:false} level &&
               BridgeHandoff.Capture(n,actorEpoch,n.id,n.LocalSeat,CurrentNativeWorld(level)) is {} candidate)
                press=new(level,sender,Environment.TickCount64,candidate);
            pendingWorldInters.Enqueue(new(verb, area, kind, cx, cy, press, sender, lease));
        }
        return true;
    }

    private void TickBridgeHandoff(NetNode n,(dc.pr.Level Level,PurpleBridge Bridge,int X,int Y,BridgeHandoff Transfer) item)
    {
        long now=Environment.TickCount64;
        if(!FreeRoutes || n!=personalNet || n!=_net || n.IsHost || !n.IsAlive ||
           !SameNativeProxy(item.Level,me?._level) || item.Level.destroyed ||
           item.Bridge.destroyed || item.Bridge.isBridgeUp || !SameNativeProxy(item.Level,item.Bridge._level) ||
           !item.Transfer.Active(n,actorEpoch,n.id,n.LocalSeat,CurrentNativeWorld(item.Level),now))
        {localBridge=null;return;}
        if(now-lastSeatAt<=3200 && MayMergeNativeWorld(n) && TryGetLiveHostWorld(n,out var host) &&
           item.Transfer.Due(host,now))
            PublishWorldInter("bridge",item.X,item.Y);
    }

    private void TickWorldInter(NetNode n)
    {
        if (IsRemoteKingTransitionActive || me?._level == null)
            return;

        // Level.hide pauses its process. Tick only the requested shrine, never the
        // entire parked level. Stop immediately on native activation or teardown.
        if(remoteShrines.Count>0)
            foreach(var (shrine,lease) in remoteShrines.ToArray())
            {
                if(!n.DrivesCombat || lease.Net!=n || shrine.destroyed || shrine._level is not {destroyed:false} level ||
                   SameNativeProxy(level,me._level) || !SameNativeProxy(level.game,me._level.game) || shrine.cd?.fastCheck?.exists(ShrineSpawnCooldown)!=true)
                { remoteShrines.Remove(shrine);continue; }
                long now=Environment.TickCount64;
                remoteShrines[shrine]=(n,now);
                if(!me._level.game.paused && now>lease.Last)
                    shrine.cd.update(Math.Min(120L,now-lease.Last)*shrine.cd.baseFps/1000.0);
            }
        while (pendingWorldInters.Count > 0)
        {
            var ev = pendingWorldInters.Dequeue();
            if (!string.Equals(ev.Area, CurrentWorldScope, StringComparison.Ordinal))
                continue;

            // A peer can change map, lease or position between receive and tick.
            if (ev.Verb == "winterAsk" &&
                !CanRequestWorldInter(n, ev.Sender, ev.Lease, ev.Area, ev.Cx, ev.Cy)) continue;
            ApplyWorldInterEvent(n, ev.Verb, ev.Kind, ev.Cx, ev.Cy, ev.Press);
        }

        if(localBridge is { } active && active.Transfer.Returning)TickBridgeHandoff(n,active);
        if (n.DrivesCombat && latchedWorldInters.Count > 0)
        {
            var now = Environment.TickCount64;
            if (now >= nextWorldInterHeartbeatMs)
            {
                nextWorldInterHeartbeatMs = now + WorldInterHeartbeatIntervalMs;
                foreach (var entry in latchedWorldInters)
                    n.SendTogether($"winter|{CurrentWorldScope}|{entry}");
            }
        }

        TickShieldPylons(n);
    }

    private bool ReceiveShieldPylon(NetNode n, int sender, string[] p)
    {
        if (!TryParseShieldPylonMessage(p, out var action, out var area, out var pylonId, out var cx, out var cy, out var life, out var targetSyncId))
            return false;

        if (IsRemoteKingTransitionActive || !PylonWire.Allowed(n.DrivesCombat,sender,action))
            return true;

        if (n.DrivesCombat && action == "die" && !string.Equals(area, CurrentWorldScope, StringComparison.Ordinal))
        {
            // A parked floor has no current pylon registry. Only resolve an
            // unambiguous native object at the reported tile of that exact floor.
            if (TryGetHostResidentLevelByScope(n, sender, area, out var branchLevel, out _, out _, out _))
            {
                try
                {
                    ShieldPylon? found = null;
                    if (branchLevel.entities is not {} objects) return true;
                    for (int i=0;i<objects.length;i++)
                    {
                        if (objects.getDyn(i) is not ShieldPylon { destroyed:false,life:>0 } live ||
                            live.cx!=cx || live.cy!=cy) continue;
                        if (found!=null) return true;
                        found=live;
                    }
                    if (found==null) return true;
                    found.kill();
                    Mobs.MobsSynchronization.MobsSynchronization.NotifyPeerChangedCombatBranch();
                }
                catch (Exception ex)
                {
                    Logger.Debug(ex, "[Together][WorldInter] Host cross-space ShieldPylon cleanup skipped");
                }
            }
            return true;
        }

        if (!string.Equals(area, CurrentWorldScope, StringComparison.Ordinal))
            return true;

        if (pendingPylonMessages.Count < 128)
            pendingPylonMessages.Enqueue((action, area, pylonId, cx, cy, life, targetSyncId, sender,
                n.DrivesCombat ? n.InteractionLease(sender) : n.LocalSeat?.Epoch ?? 0));
        return true;
    }

    private void TickShieldPylons(NetNode n)
    {
        var level = me?._level;
        if (level == null || string.IsNullOrEmpty(CurrentWorldScope))
            return;

        while (pendingPylonMessages.Count > 0)
        {
            var msg = pendingPylonMessages.Dequeue();
            if (!string.Equals(msg.Area, CurrentWorldScope, StringComparison.Ordinal) ||
                !PylonWire.Allowed(n.DrivesCombat, msg.Sender, msg.Action)) continue;
            if (n.DrivesCombat)
            {
                // A ranged hit need not be near its owner, but it must still belong to this fight.
                if (msg.Lease <= 0 || msg.Lease != n.InteractionLease(msg.Sender) ||
                    !IsActiveCombatPeerOnCurrentGrid(n, msg.Sender)) continue;
            }
            else if (msg.Lease != (n.LocalSeat?.Epoch ?? 0)) continue;

            if (n.DrivesCombat)
            {
                if (msg.Action == "die" && hostPylons.TryGetValue(msg.PylonId, out var entry))
                {
                    var pylon = entry.Pylon;
                    try
                    {
                        if (pylon != null && !pylon.destroyed && pylon.life > 0 &&
                            pylon.cx==msg.Cx && pylon.cy==msg.Cy && SameNativeProxy(pylon._level,level))
                        {
                            // Preserve onDie and the native cooldown. #21353 refreshes 28
                            // for .2 seconds. #920's hit gate 5 belongs to another source.
                            pylon.kill();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug(ex, "[Together][WorldInter] Host failed killing ShieldPylon {Id}", msg.PylonId);
                    }
                }
            }
            else
            {
                if(!pylonHistory.Admit(n.LocalSeat?.Epoch??0,msg.Area,msg.PylonId,msg.Action))continue;
                if (msg.Action == "spawn")
                {
                    // Several heartbeats may be drained before a frame. Crystals never heal.
                    int hp = msg.Life;
                    if (desiredClientPylons.TryGetValue(msg.PylonId, out var last) && last.Area == msg.Area &&
                        last.Cx == msg.Cx && last.Cy == msg.Cy && last.TargetSyncId == msg.TargetSyncId)
                        hp = Math.Min(hp, last.Life);
                    desiredClientPylons[msg.PylonId] = (msg.Area, msg.Cx, msg.Cy, hp, msg.TargetSyncId);
                }
                else if (msg.Action == "die")
                {
                    desiredClientPylons.Remove(msg.PylonId);
                    if (clientPylons.Remove(msg.PylonId, out var pylon))
                    {
                        clientPylonIds.Remove(pylon);
                        clientLocallyDamagedPylons.Remove(pylon);
                        applyingRemotePylon = true;
                        try
                        {
                            if (!pylon.destroyed && pylon.life > 0)
                                pylon.kill();
                        }
                        catch (Exception ex)
                        {
                            Logger.Debug(ex, "[Together][WorldInter] Client failed killing ShieldPylon {Id}", msg.PylonId);
                        }
                        finally
                        {
                            applyingRemotePylon = false;
                        }
                    }
                }
            }
        }

        if (n.DrivesCombat)
        {
            if (pendingHostPylons.Count > 0)
            {
                var snapshot = new List<ShieldPylon>(pendingHostPylons);
                foreach (var pylon in snapshot)
                {
                    var dead = true;
                    try { dead = pylon.destroyed || pylon.life <= 0 || !SameNativeProxy(pylon._level, level); } catch { }
                    if (dead)
                    {
                        pendingHostPylons.Remove(pylon);
                        continue;
                    }

                    if (hostPylonIds.ContainsKey(pylon))
                    {
                        pendingHostPylons.Remove(pylon);
                        continue;
                    }

                    Mob? targetMob = null;
                    try { targetMob = pylon.shieldTarget as Mob; } catch { }
                    var targetSyncId = targetMob != null
                        ? Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetSyncId(targetMob)
                        : 0;
                    if (targetSyncId <= 0)
                        continue;

                    pendingHostPylons.Remove(pylon);
                    var id = ++nextShieldPylonId;
                    hostPylons[id] = (pylon, targetSyncId);
                    hostPylonIds[pylon] = id;
                    var life = 1;
                    try { life = Math.Max(1, pylon.life); } catch { }
                    n.SendTogether(PylonWire.Spawn(CurrentWorldScope,id,pylon.cx,pylon.cy,life,targetSyncId));
                }
            }

            if (hostPylons.Count > 0)
            {
                var now = Environment.TickCount64;
                if (now >= nextShieldPylonHeartbeatMs)
                {
                    nextShieldPylonHeartbeatMs = now + ShieldPylonHeartbeatIntervalMs;
                    var staleIds = new List<int>();
                    foreach (var kv in hostPylons)
                    {
                        var pylon = kv.Value.Pylon;
                        var alive = false;
                        try { alive = pylon != null && !pylon.destroyed && pylon.life > 0 && SameNativeProxy(pylon._level, level); } catch { }
                        if (!alive)
                        {
                            staleIds.Add(kv.Key);
                            continue;
                        }

                        var life = 1;
                        try { life = Math.Max(1, pylon!.life); } catch { }
                        n.SendTogether(PylonWire.Spawn(CurrentWorldScope,kv.Key,pylon!.cx,pylon.cy,life,kv.Value.TargetSyncId));
                    }

                    foreach (var staleId in staleIds)
                    {
                        if (hostPylons.Remove(staleId, out var removed))
                            hostPylonIds.Remove(removed.Pylon);
                    }
                }
            }
            return;
        }

        // Client: instantiate any desired ShieldPylons whose target Elite replica is live.
        if (desiredClientPylons.Count > 0)
        {
            var desiredList = new List<KeyValuePair<int, (string Area, int Cx, int Cy, int Life, int TargetSyncId)>>(desiredClientPylons);
            foreach (var kv in desiredList)
            {
                var id = kv.Key;
                var info = kv.Value;
                if (!string.Equals(info.Area, CurrentWorldScope, StringComparison.Ordinal))
                    continue;

                if (clientPylons.TryGetValue(id, out var existing))
                {
                    var stillAlive = false;
                    try { stillAlive = !existing.destroyed && existing.life > 0 && SameNativeProxy(existing._level, level); } catch { }
                    if (stillAlive)
                    {
                        if (existing.life > info.Life && existing.cx == info.Cx && existing.cy == info.Cy)
                            existing.life = info.Life;
                        continue;
                    }

                    clientPylons.Remove(id);
                    clientPylonIds.Remove(existing);
                    clientLocallyDamagedPylons.Remove(existing);
                }

                var target = Mobs.MobsSynchronization.MobsSynchronization.ApiTryGetMobBySyncId(info.TargetSyncId);
                var targetAlive = false;
                try { targetAlive = target != null && !target.destroyed && target.life > 0 && SameNativeProxy(target._level, level); } catch { }
                if (!targetAlive)
                    continue;

                applyingRemotePylon = true;
                try
                {
                    var pylon = new ShieldPylon(level, info.Cx, info.Cy, target!);
                    pylon.init();
                    pylon.initLife(Math.Max(1, info.Life), null);
                    pylon.onPyloneDestroyed = new HlAction(() => { });
                    clientPylons[id] = pylon;
                    clientPylonIds[pylon] = id;
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "[Together][WorldInter] Failed spawning client ShieldPylon {Id} at ({Cx},{Cy})", id, info.Cx, info.Cy);
                }
                finally
                {
                    applyingRemotePylon = false;
                }
            }
        }
    }

    private void ApplyWorldInterEvent(NetNode n, string verb, string kind, int cx, int cy, BridgePress? press)
    {
        var level = me?._level;
        if (level == null || me == null)
            return;
        ApplyWorldInterEventOnLevel(n, level, CurrentWorldScope, verb, kind, cx, cy, press);
    }

    private void ApplyWorldInterEventOnLevel(NetNode n, dc.pr.Level level, string scope, string verb, string kind, int cx, int cy, BridgePress? press=null)
    {
        if (level == null || me == null)
            return;

        bool isCurrentLevel = SameNativeProxy(level, me._level);
        applyingRemoteWorldInter = true;
        try
        {
            switch (kind)
            {
                case "wall":
                {
                    var wall = FindNearestWorldInter<BreakableWall>(level, cx, cy);
                    if (wall != null && SameNativeProxy(wall._level,level) &&
                        MayBreakWall(cx,cy,wall.cx,wall.cy,wall.destroyed,wall.broken))
                    {
                        wall.onDie();
                        wall.broken = true;
                        if (n.DrivesCombat && isCurrentLevel)
                            latchedWorldInters.Add(WorldInterKey(kind, wall.cx, wall.cy));
                    }
#if TOGETHER_QA
                    QaWallReplayReceipt(n,level,scope,verb,cx,cy,wall);
#endif
                    break;
                }
                case "bridge":
                {
                    var lever = FindNearestWorldInter<BridgeLever>(level, cx, cy);
                    if (lever?.bridge is not {destroyed:false} bridge || lever.cx!=cx || lever.cy!=cy ||
                        !SameNativeProxy(bridge._level, level)) break;
                    if (bridge.isBridgeUp)
                    {
                        // Native bridge physics and animation, no Hero operand.
                        bridge.onDistantTrigger(lever, lever);
                        if(!bridge.isBridgeUp && press is {} request && isCurrentLevel &&
                           FreeRoutes && n==personalNet && n==_net && n.DrivesCombat && !n.IsHost &&
                           SameNativeProxy(level,request.Level) && SameNativeProxy(lever.bridge,bridge) &&
                           TryGetAuthorityPeer(n,request.Sender,out var source,out _,out _,false) &&
                           request.Proof.MayAdopt(n,actorEpoch,n.id,request.Sender,n.LocalSeat,
                               CurrentNativeWorld(level),Environment.TickCount64-request.Received) &&
                           source.SameGrid(CurrentNativeWorld(level)))
                            localBridge=(level,bridge,cx,cy,request.Proof);
#if TOGETHER_QA
                        if(!bridge.isBridgeUp)BridgePartyRemote(n,cx,cy);
#endif
                        if (!bridge.isBridgeUp)
                            lever.spr?.get_anim()?.play("End".AsHaxeString(),1,false)?.stopOnLastFrame(Ref<bool>.Null);
                    }
                    if (!bridge.isBridgeUp && n.DrivesCombat && isCurrentLevel)
                        latchedWorldInters.Add(WorldInterKey(kind, cx, cy));
                    break;
                }
                case "slever":
                {
                    var lever = FindNearestWorldInter<SecretLever>(level, cx, cy);
                    if (lever?.portal is not {destroyed:false} portal || lever.cx!=cx || lever.cy!=cy ||
                        !SameNativeProxy(portal._level, level) ||
                        pendingSecret is {} local && SameNativeProxy(local.Lever, lever) &&
                        level.game?.curCine is {destroyed:false}) break;
                    // Never create SecretExitOpening for a bystander. Besides
                    // the camera change it gives credit to the local profile.
                    if (!portal.visible)portal.show();
                    if (!portal.visible)break;
                    lever.isUsed = true;
                    lever.destroy();
                    if (n.DrivesCombat && isCurrentLevel)
                        latchedWorldInters.Add(WorldInterKey(kind, cx, cy));
                    break;
                }
                case "light":
                {
                    var lantern = FindNearestWorldInter<DarknessRemover>(level, cx, cy);
                    if (lantern != null && !lantern.destroyed && !lantern.active && !lantern.depleted)
                        lantern.turnOn();
                    break;
                }
                case "bell":
                {
                    var bell = FindNearestWorldInter<BigBell>(level, cx, cy);
                    if (bell != null && !bell.destroyed)
                        bell.ring(true, 1.0);
                    break;
                }
                case "candle":
                {
                    var candle = FindNearestWorldInter<CandleLighthouse>(level, cx, cy);
                    if (candle != null && !candle.destroyed && !candle.hasBeenActivated)
                        candle.hasBeenActivated = true;
                    break;
                }
                case "imp":
                {
                    var altar = FindNearestWorldInter<ImpAltar>(level, cx, cy);
                    if (altar == null || altar.destroyed || altar.isActivated)
                        break;

                    if (n.DrivesCombat && verb == "winterAsk")
                    {
                        bypassImpAltarDangerCheck = true;
                        try
                        {
                            altar.onActivate(me, false);
                        }
                        finally
                        {
                            bypassImpAltarDangerCheck = false;
                        }
                        if (altar.isActivated)
                        {
                            if (isCurrentLevel)
                                latchedWorldInters.Add(WorldInterKey(kind, altar.cx, altar.cy));
                            n.SendTogether($"winter|{scope}|imp|{altar.cx}|{altar.cy}");
                        }
                    }
                    else if (!n.DrivesCombat)
                    {
                        altar.isActivated = true;
                        try { altar.minimapTracking(); } catch { }
                        try { altar.activateLight(); } catch { }
                    }
                    break;
                }
                case "mimic":
                {
                    var mgr = FindNearestWorldInter<ShopMimicManager>(level, cx, cy);
                    if (mgr == null || mgr.destroyed)
                        break;

                    var key = WorldInterKey(kind, mgr.cx, mgr.cy);
                    if (isCurrentLevel && appliedRemoteWorldInters.Contains(key))
                        break;
                    if (n.DrivesCombat && (verb != "winterAsk" || mgr.mob != null))
                        break;

                    EnsureMimicManagerHasReward(mgr);
                    mgr.triggerMimic();
                    if (isCurrentLevel)
                    {
                        if (!SameNativeProxy(level, me?._level) || scope != CurrentWorldScope) break;
                        appliedRemoteWorldInters.Add(key);
                        if (n.DrivesCombat) latchedWorldInters.Add(key);
                    }
                    if (n.DrivesCombat && n == _net)
                        n.SendTogether($"winter|{scope}|mimic|{cx}|{cy}");
                    break;
                }
                case "eshrine":
                {
                    var shrine = FindNearestWorldInter<EliteShrine>(level, cx, cy);
                    if (shrine == null || shrine.destroyed || shrine.used || level.map?.getRoomAt(shrine.cx,shrine.cy)==null)
                        break;

                    if (n.DrivesCombat && verb == "winterAsk")
                    {
                        shrine.trigger(me);
                        if (shrine.used)
                        {
                            if (isCurrentLevel)
                                latchedWorldInters.Add(WorldInterKey(kind, shrine.cx, shrine.cy));
                            n.SendTogether($"winter|{scope}|eshrine|{shrine.cx}|{shrine.cy}");
                        }
                    }
                    else if (!n.DrivesCombat)
                    {
                        // Play the shrine activation fade/VFX so the client sees the shrine disappear.
                        // Hook_EliteShrine.onCooldownEnd skips local attachMob so Host's authoritative
                        // Elite replicates cleanly without a duplicate unbound client mob.
                        shrine.trigger(me);
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "[Together][WorldInter] Failed applying {Verb} {Kind} at ({Cx},{Cy})", verb, kind, cx, cy);
        }
        finally
        {
            applyingRemoteWorldInter = false;
        }
    }

    // Interaction messages name a fixed anchor. Only mobile replicas use a
    // radius, and cannot borrow the stock of a shop in an adjacent room.
    private static T? FindNearestWorldInter<T>(dc.pr.Level level, int cx, int cy, int radius = 0) where T : dc.Entity
    {
        var list = level.entities;
        if (list == null)
            return null;

        var room = radius > 0 ? level.map?.getRoomAt(cx, cy) : null;
        T? best = null;
        var bestDist = int.MaxValue;
        for (int i = 0; i < list.length; i++)
        {
            if (list.getDyn(i) is not T candidate || candidate.destroyed)
                continue;

            var dx = Math.Abs((long)candidate.cx - cx);
            var dy = Math.Abs((long)candidate.cy - cy);
            if (dx > radius || dy > radius || !SameNativeProxy(candidate._level, level) ||
                room != null && level.map?.getRoomAt(candidate.cx, candidate.cy) != room)
                continue;

            var dist = (int)(dx + dy);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = candidate;
            }
        }
        return best;
    }

    // An active, host-announced registry entry can recover a missing shrine elite via the
    // map's exact spawn recipe. The client visual trigger must not itself spawn an elite:
    // a settling/late client can replay the shrine fade for an elite which already died.
    internal bool TryAttachClientShrineMob(dc.pr.Level level,string typeId,int cx,int cy,out Mob? mob,int originX=-1,int originY=-1)
    {
        mob=null;
        if(_net is not {IsAlive:true,DrivesCombat:false} || !SameNativeProxy(me?._level,level) ||
            string.IsNullOrEmpty(typeId) || level.entities is not {} entities) return false;
        bool exact=originX>=0 && originY>=0;
        dc.level.Mob? match=null;
        for(int i=0;i<entities.length;i++)
        {
            if(entities.getDyn(i) is not EliteShrine shrine || !SameNativeProxy(shrine._level,level) ||
                shrine.lMob is not {} recipe ||
                (exact ? shrine.cx!=originX || shrine.cy!=originY : Math.Abs(recipe.cx-cx)>2 || Math.Abs(recipe.cy-cy)>2) ||
                !string.Equals(recipe.kind?.ToString(),typeId,StringComparison.OrdinalIgnoreCase)) continue;
            if(match!=null) return exact; // Ambiguous match: don't give another spawn the shrine's elite recipe.
            match=recipe;
        }
        if(match==null) return exact;
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("QA649_LEGACY_SHRINE")=="1") return false;
#endif
        try { mob=level.attachMob(match); }
        catch(Exception ex) { Logger.Warning(ex,"[Together] Native shrine replica temporarily unavailable for {Type} @{X},{Y}",typeId,cx,cy); }
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "elite649" or "roof6410" or "rune6410")
            Logger.Information("[QA649][ELITE] native shrine recipe {Type} @{X},{Y} attached={Attached}",typeId,cx,cy,mob!=null);
#endif
        return true;
    }

    // initMob also creates a monster. Bind its rewards to the one replica
    // already allocated by MOBREG instead of running that constructor twice.
    internal void AttachMimicRewards(dc.en.mob.ShopMimic mimic)
    {
        if(_net is not {IsAlive:true,DrivesCombat:false} || mimic._level is not {} level ||
            FindNearestWorldInter<ShopMimicManager>(level,mimic.cx,mimic.cy,WorldInterMatchRadiusTiles) is not {} mgr ||
            mgr.mob!=null || !SameNativeProxy(level,mgr._level))return;
        EnsureMimicManagerHasReward(mgr);
        if(mgr.rewards is not {} rewards)return;
        mgr.mob=mimic;
        for(int i=0;i<rewards.length;i++)
            if(rewards.getDyn(i) is InventItem item)mimic.addToLoot(new dc.LootType.InvItem(item),Ref<bool>.Null);
    }

    private void EnsureMimicManagerHasReward(ShopMimicManager mgr)
    {
        try
        {
            if (mgr.rewards != null && mgr.rewards.length > 0)
                return;

            var level = mgr._level;
            var map = level?.map;
            var entities = level?.entities;
            InventItem? candidate = null;
            if (map != null && entities != null)
            {
                var mgrRoom = map.getRoomAt(mgr.cx, mgr.cy);
                for (int i = 0; i < entities.length; i++)
                {
                    if (entities.getDyn(i) is ShopBooth booth && !booth.destroyed && booth.item != null)
                    {
                        if (mgrRoom != null && SameNativeProxy(booth._level,level) && map.getRoomAt(booth.cx, booth.cy) == mgrRoom)
                        {
                            candidate = booth.item;
                            break;
                        }
                    }
                }
            }

            candidate ??= InventItem.Class.fromItem("StartSword".AsHaxeString(), null);
            if (candidate != null)
            {
                int count = 1;
                mgr.setItemReward(candidate, ref count);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "[Together][WorldInter] EnsureMimicManagerHasReward fallback skipped");
        }
    }
}
