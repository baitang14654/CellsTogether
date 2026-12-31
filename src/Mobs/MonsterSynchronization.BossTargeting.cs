using dc;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.death;
using dc.en.mob.boss.dooku;
using dc.en.mob.boss.gardener;
using dc.en.mob.boss.giant;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using DeadCellsMultiplayerMod.Mobs.Bosses;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static bool s_bossTargetingHooksInstalled;
    private const double HostBossRemoteProbeRangeXPx = 24.0 * 120.0;
    private const double HostBossRemoteProbeRangeYPx = 24.0 * 180.0;

    internal static bool TryResolveHostBossRemoteGhost(Entity? bossOrHelper, out GhostKing ghost)
    {
        ghost = null!;
        if (bossOrHelper == null || bossOrHelper.destroyed || !IsHost(LobbySession.NetRef))
            return false;

        var level = bossOrHelper._level;
        if (level == null || level.destroyed)
            return false;

        if (bossOrHelper is Mob mob)
        {
            if (mob.aTarget is Hero current && IsSameNativeEntity(current, ModEntry.me) &&
                !current.destroyed && current.life > 0 && !ModEntry.IsEntityDownedForCombat(current))
                return false;
            if (mob.aTarget is GhostKing at && !at.destroyed && at.life > 0 && at._targetable &&
                !ModEntry.IsEntityDownedForCombat(at) && SameNativeMobLevel(at._level, level))
            {
                ghost = at;
                return true;
            }
            if (mob.nemesisTarget is GhostKing nt && !nt.destroyed && nt.life > 0 && nt._targetable &&
                !ModEntry.IsEntityDownedForCombat(nt) && SameNativeMobLevel(nt._level, level))
            {
                ghost = nt;
                return true;
            }
        }

        if (!TryFindClosestLivingRemoteGhost(bossOrHelper, HostBossRemoteProbeRangeXPx, HostBossRemoteProbeRangeYPx, out var nearest))
            return false;

        var host = ModEntry.me;
        bool hostInvalid = host == null || host.destroyed || host.life <= 0 || !host._targetable ||
            ModEntry.IsEntityDownedForCombat(host) || !SameNativeMobLevel(host._level, level);
        if (hostInvalid)
        {
            ghost = nearest;
            return true;
        }

        return false;
    }

    internal static void WithScopedBossHeroProbe(Mob? boss, Action action, bool includeHeroClassList = false
#if TOGETHER_QA
        , [System.Runtime.CompilerServices.CallerLineNumber] int line=0
        , [System.Runtime.CompilerServices.CallerFilePath] string path=""
#endif
        )
    {
        // Collector aims through aTarget and nemesisTarget. Its game.hero
        // accesses write to the actual player's controls, skills or position
        // (#7657, #7671, #7689 and @29185-86). Never substitute a probe.
        if(boss is Collector)
        {
            action();
            return;
        }
        if (boss is Death death && PinFor(death) is {} caught)
        {
            WithDeathPin(caught,action);
            return;
        }
        if (boss == null || boss.destroyed || !IsHost(LobbySession.NetRef) ||
            !BossSyncHelpers.IsBossEncounterCombatant(boss) ||
            !TryResolveHostBossRemoteGhost(boss, out var ghost))
        {
            action();
            return;
        }

        var level = boss._level;
#if TOGETHER_QA
        var witness=ScopedHeroEvidence.Observe(boss,ghost,includeHeroClassList,line,path);
        if(witness!=null)
        {
            var original=action;
            action=()=>witness.Run(original);
        }
#endif
        try
        {
            if (includeHeroClassList)
            {
                WithScopedHeroClassProbe(level, ghost, () =>
                    WithScopedGameHeroProbe(level, ghost, action));
            }
            else
            {
                WithScopedGameHeroProbe(level, ghost, action);
            }
        }
        finally
        {
            ScrubBossHeroProbeCaptures(boss, ghost);
#if TOGETHER_QA
            witness?.Finish();
#endif
        }
    }

    private static void ScrubBossHeroProbeCaptures(Mob boss, GhostKing ghost)
    {
        try
        {
            if (boss.destroyed)
                return;
            if (IsHybridHeroProbe(boss.aTarget))
                boss.aTarget = ghost;
            if (IsHybridHeroProbe(boss.nemesisTarget))
                boss.nemesisTarget = ghost;
            if (boss is AmazonTactic archer && TryGetHybridHeroProbeGhost(archer.curTargetEntity,out var tracked))
                archer.curTargetEntity=tracked; // @27275 reads an Entity, not a Hero.
            if (boss is Queen queen && IsHybridHeroProbe(queen.grabbedHero))
                queen.grabbedHero = null;
            if (boss is Dooku dooku && IsHybridHeroProbe(dooku.grabbedHero))
                dooku.grabbedHero = null;
            var threats = boss.threatList;
            if (threats != null)
            {
                for (int i = 0; i < threats.length; i++)
                {
                    if (threats.getDyn(i) is MobThreat t && IsHybridHeroProbe(t.e))
                        t.e = ghost;
                }
            }
        }
        catch
        {
        }
    }

    // These v35 behaviourAi implementations read Entity positions directly
    // from nemesisTarget even after setAttackTarget has accepted a co-op
    // choice (#11641, #10500, #9378, #7536, #8942, #7677). Temporarily
    // align the spatial read only. Never add threat, write Game.hero here,
    // replace a door/decoy, or feed GhostKing to #7461's Hero cast.
    private static void WithArenaDecision(Mob boss,Action decide)
    {
        if(LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} n || boss.destroyed ||
           n.CombatPartySize<2 || !attention.TryGetValue(boss,out var state) ||
           state.ScoredPlayer<=0 || state.ScoredUntil<Environment.TickCount64 ||
           boss.nemesisTarget is not {} old || !IsKnownPlayerEntity(old) || IsHybridHeroProbe(old) ||
           boss.aTarget is not {} current || !IsKnownPlayerEntity(current) ||
           ShouldSuppressHostRetarget(boss) || !TryGetScoredNativeFocus(boss,old,out var chosen) ||
           !IsSameNativeEntity(current,chosen) || !SameThreatRoom(boss,chosen) ||
           boss._level?.game?.curCine is {destroyed:false})
        {decide();return;}
        // Queen #8749 delegates to #8747/48 which test Hero and then
        // inspect weapons. TimeKeeper #7461 PC139 casts directly to Hero.
        // Use only a validated spatial Hero for the nested read. The normal
        // setAttackTarget hook maps it back to the real registered shell.
        Entity aim=chosen;
        if(boss is Queen or TimeKeeper && chosen is GhostKing remote)
        {
            if(!TryGetSafeSpatialHeroProbe(remote,boss._level,out var point) ||
               point.collisionMode==null || boss is Queen && point.weaponsManager?.mainWeapons==null)
            {decide();return;}
            aim=point;
        }
        boss.nemesisTarget=aim;
        try{decide();}
        finally
        {
            if(!boss.destroyed && (IsSameNativeEntity(boss.nemesisTarget,aim) ||
               IsSameNativeEntity(boss.nemesisTarget,chosen)))
                boss.nemesisTarget=old;
        }
    }

    private static void InstallBossTargetingHooks()
    {
        if (s_bossTargetingHooksInstalled)
            return;
        s_bossTargetingHooksInstalled = true;
        InstallPitcher();
        InstallServantInterrupts();
#if TOGETHER_QA
        InstallTowerWitness();
#endif

        // Boss.checkForLevelUp (u4438:381) gates ALL boss phase-ups on
        // `nemesisTarget != null && nemesisTarget.life > 0`. When Host is downed,
        // substitute the living remote player's spatial Hero probe so phase-ups execute.
        Hook_Boss.checkForLevelUp += (orig, self) =>
        {
            if(self is TimeKeeper clock && FollowsKeeper(clock))return;
            if (!IsHost(LobbySession.NetRef) || self == null || self.destroyed)
            {
                orig(self);
                return;
            }

            Entity? priorNemesis = null;
            bool swappedNemesis = false;
            GhostKing? ghost = null;
            try
            {
                priorNemesis = self.nemesisTarget;
                bool nemesisDeadOrMissing = priorNemesis == null || priorNemesis.destroyed || priorNemesis.life <= 0 ||
                    ModEntry.IsEntityDownedForCombat(priorNemesis);
                if (nemesisDeadOrMissing && TryResolveHostBossRemoteGhost(self, out ghost))
                {
                    self.nemesisTarget = ghost;
                    swappedNemesis = true;
                }
            }
            catch { }

            try
            {
                if (ghost != null)
                    WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                else
                    orig(self);
            }
            finally
            {
                if (swappedNemesis && !self.destroyed)
                {
                    try
                    {
                        if (IsSameNativeEntity(self.nemesisTarget, ghost) || IsHybridHeroProbe(self.nemesisTarget))
                            self.nemesisTarget = priorNemesis;
                    }
                    catch { }
                }
            }
        };

        // Death + helpers (DeathChain, DeathSickle, SoulOrb): all hardcode game.hero.
        InstallDeathScythe();
        Hook_Death.chooseNextAction += ChooseDeathAction;
        Hook_Death.onHeroCaughtByChain += CatchDeathChain;
        Hook_Death.endHeroChoke += EndDeathChain;
        Hook_Death.fixedUpdate += (orig, self) =>
        {
            if (PinFor(self) is {} pin)
                WithDeathPin(pin,()=>orig(self));
            else if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out _))
            {
                WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
            }
            else
            {
                orig(self);
            }
            // Prevent Death from stalling against the solid floor if a remote hero's snapshot
            // briefly dipped below groundY when chooseNextAction computed moveDest.y.
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                self.moveDest is { } dst && self.groundY > 0 && self.hei > 0)
            {
                double maxCenterY = self.groundY - self.hei * 0.5 - 5.0;
                if (dst.y > maxCenterY)
                    dst.y = maxCenterY;
            }
        };
        Hook_DeathChain.fixedUpdate += UpdateDeathChain;
        // #30265 captures game.hero while #10742 is inside a scoped probe.
        // #30254 uses only Entity coordinates and life. Never retain the
        // temporary Hero in the serializable target field (#30260).
        Hook_DeathSickle.init += (orig,self) =>
        {
            if(TryGetHybridHeroProbeGhost(self.target,out var remote))self.target=remote;
            orig(self);
        };
        Hook_DeathSickle.fixedUpdate += (orig,self) =>
        {
            if(IsHost(LobbySession.NetRef) && !self.destroyed)
            {
                if(TryGetHybridHeroProbeGhost(self.target,out var behind))self.target=behind;
                if(self.target is not {destroyed:false,life:>0} target ||
                   ModEntry.IsEntityDownedForCombat(target) || !SameNativeMobLevel(target._level,self._level))
                {
                    if(TryResolveHostBossRemoteGhost(self.parent,out var ghost))self.target=ghost;
                    else if(ModEntry.me is {destroyed:false,life:>0} local &&
                            !ModEntry.IsEntityDownedForCombat(local) && SameNativeMobLevel(local._level,self._level))
                        self.target=local;
                    else self.target=null;
                }
            }
            orig(self);
        };
        Hook_SoulOrb.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // Queen: behaviourAi, fixedUpdate, splitScreenTest cut aiming, and combo target checks.
        InstallQueenReplies();
        Hook_Queen.aiLocked += (orig,q) => orig(q) || ModEntry.Instance?.QueenWaiting(q)==true;
        Hook_Queen.releaseGrabbedHero += (orig,q) =>
        {
            if(q.grabbedHero!=null)ModEntry.Instance?.QueenInterrupted(q,false);
            orig(q);
        };
        Hook_Queen.interruptSkills += (orig,q) =>
        {
            ModEntry.Instance?.QueenInterrupted(q,true);
            orig(q);
        };
        Hook_Queen.behaviourAi += (orig, self) =>
            WithArenaDecision(self,()=>WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true));
        Hook_Queen.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // Lighthouse Servants (AmazonManager caches this.hero; AmazonSurvival queries 60929 for chain).
        Hook_AmazonManager.fixedUpdate += (orig, self) =>
        {
            if (ModEntry.Instance?.ArenaHazardsHeld(self)==true) return;
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var priorHero = self.hero;
                self.hero = probe;
                try
                {
                    WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                }
                finally
                {
                    if (!self.destroyed)
                        self.hero = priorHero;
                }
                return;
            }
            orig(self);
        };
        Hook_AmazonBase.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_AmazonSurvival.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        // #7070 runs from the chain long after behaviourAi has returned.
        Hook_AmazonSurvival.pullBack += (orig,self,branch) =>
            WithScopedBossHeroProbe(self, () => orig(self,branch));
        Hook_AmazonBrutal.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        // #7169 can start the dash from the manager, outside a servant tick.
        Hook_AmazonBrutal.getWallPosition += (orig,self) =>
        {
            Hashlink.Virtuals.virtual_x_y_<int,int>? result=null;
            WithScopedBossHeroProbe(self, () => result=orig(self));
            return result!;
        };
        Hook_AmazonTactic.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        // #7243 is called independently from both fixedUpdate and landing.
        Hook_AmazonTactic.checkDiveAttackHit += (orig,self) =>
            WithScopedBossHeroProbe(self, () => orig(self));

        // MamaTick: fixedUpdate, postUpdate, behaviourAi read game.hero for claw/impale aiming.
        Hook_MamaTick.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_MamaTick.fixedUpdate += (orig, self) =>
        {
            // #20513 PCs 1307..1359 push the local Hero out from behind
            // the side wall. The attack selectors have their own probes.
            if(self is {ready:true,isOnSide:true,isEmerged:false} && EarlyArenaLive(self,LobbySession.NetRef))
                orig(self);
            else WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        };
        Hook_MamaTick.postUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);

        // Beholder: behaviourAi + onScream (60929 shock/knockback scan).
        Hook_Beholder.behaviourAi += (orig, self) =>
            WithArenaDecision(self,()=>WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true));
        Hook_Beholder.onScream += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);

        InstallGiantRain();
        // Giant + HandBase: laser, stomp, preUpdate/postUpdate, and onCooldownEnd (60929).
        Hook_Giant.preUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Giant.postUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Giant.onCooldownEnd += (orig, self, k, idx) =>
            WithScopedBossHeroProbe(self, () => orig(self, k, idx), includeHeroClassList: true);
        Hook_Giant.applyLaser += (orig, self, fromX, fromY, toX, dir) =>
            WithScopedBossHeroProbe(self, () => orig(self, fromX, fromY, toX, dir), includeHeroClassList: true);
        Hook_HandBase.preUpdate += (orig, self) =>
            WithGiantHandHero(self, () => orig(self));
        Hook_HandBase.postUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_HandBase.updateStomp += (orig, self) =>
            WithGiantHandHero(self, () => orig(self));

        // TimeKeeper + HookChainTimeKeeper (60929 hook target scan).
        Hook_TimeKeeper.behaviourAi += (orig, self) =>
            WithArenaDecision(self,()=>WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true));
        Hook_TimeKeeper.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: true);
        dc.tool.Hook_HookChainTimeKeeper.update += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null &&
                ModEntry.me?._level is { destroyed: false, boss: TimeKeeper tk } &&
                TryResolveHostBossRemoteGhost(tk, out var ghost))
            {
                WithScopedHeroClassProbe(tk._level, ghost, () =>
                    WithScopedGameHeroProbe(tk._level, ghost, () => orig(self)));
                return;
            }
            orig(self);
        };

        // GardenerBoss.behaviourAi checks hero.life <= 0 directly.
        Hook_GardenerBoss.behaviourAi += (orig, self) =>
            WithArenaDecision(self,()=>WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false));
        Hook_GardenerBoss.fixedUpdate += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_Mushroom.fixedUpdate += (orig, self) =>
        {
            // #9492 writes game.hero's cell and velocity on the wall (#395-442),
            // and #9481 applies the local bounce for a planted mushroom. A remote
            // spatial probe is safe only for the thrown proximity fuse (#444-500):
            // #9482 accepts ground plants only and #9481 exits before writing.
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                self.thrown && self.sideOfTheRoom == 0 &&
                TryResolveHostBossRemoteGhost(self, out var ghost))
            {
                WithScopedGameHeroProbe(self._level, ghost, () => orig(self));
                return;
            }
            orig(self);
        };

        // Hand of the King (KingsHand): preUpdate + behaviourAi + closed-barrier safety backstop.
        InstallThroneWaves();
        Hook_KingsHand.preUpdate += (orig, self) =>
        {
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed && self.life > 0 &&
                self._level is { destroyed: false } lvl &&
                string.Equals(lvl.map?.id?.ToString(), "Throne", StringComparison.Ordinal) &&
                lvl.game?.hasCinematic() != true)
            {
                ModEntry.EnsureKingsHandInsideClosedBarriers(lvl);
            }
        };
        Hook_KingsHand.behaviourAi += (orig, self) =>
            WithArenaDecision(self,()=>WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false));

        // Dracula (Dooku), DookuBeast, DookuHead, DookuManager.
        Hook_Dooku.pickNextAction += (orig, boss) =>
        {
            // #10964 -> #10968 pops a random local deck *inside* a
            // replayed landing. The simulator already selected the next
            // attack. Keep all reset cleanup, omit only the replica's roll.
            if(ReplicaDooku(boss))return;
            orig(boss);
        };
        InstallGridStop();
        InstallDookuLevel();
        InstallDookuSteps();
        Hook_Dooku.fixedUpdate += (orig, self) =>
            CheckDookuGrid(self,()=>WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false));
        Hook_Dooku.behaviourAi += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        InstallBeastGrabLanding();
        InstallBeastWarnings();
        Hook_DookuBeast.fixedUpdate += (orig, self) =>
        {
            TickPillarEnd(self);
            TickBeastWaves(self);
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        };
        Hook_DookuBeast.createFirePillar += (orig, self) =>
            WithScopedBossHeroProbe(self, () => orig(self), includeHeroClassList: false);
        Hook_DookuHead.fixedUpdate += (orig, self) =>
        {
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var prior = self.hero;
                self.hero = probe;
                try { WithScopedGameHeroProbe(self._level, ghost, () => orig(self)); }
                finally { if (!self.destroyed) self.hero = prior; }
                return;
            }
            orig(self);
        };
        Hook_DookuManager.fixedUpdate += (orig, self) =>
        {
            if (ModEntry.Instance?.ArenaHazardsHeld(self)==true) return;
            if (IsHost(LobbySession.NetRef) && self != null && !self.destroyed &&
                TryResolveHostBossRemoteGhost(self, out var ghost) &&
                TryGetSafeSpatialHeroProbe(ghost, self._level, out var probe))
            {
                var prior = self.hero;
                self.hero = probe;
                try { WithScopedGameHeroProbe(self._level, ghost, () => orig(self)); }
                finally { if (!self.destroyed) self.hero = prior; }
                return;
            }
            orig(self);
        };

        Hook_Collector.behaviourAi+=(orig,b)=>WithArenaDecision(b,()=>orig(b));
        Hook_DookuBeast.behaviourAi+=(orig,b)=>
            WithArenaDecision(b,()=>WithScopedBossHeroProbe(b,()=>orig(b)));

        InstallCollectorRooms();

        // Behemoth: onCooldownEnd (60929 roar/knockback scan).
        Hook_Behemoth.onCooldownEnd += (orig, self, k, idx) =>
            WithScopedBossHeroProbe(self, () => orig(self, k, idx), includeHeroClassList: true);
    }
}
