using dc;
using BossPlayback = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using dc.en.inter;
using dc.pr;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // The personal narrative is wholly native. Calling an NPC or a hidden
    // trigger with a different player's hero can walk, move or transform it.
    // A vote only ever completes an existing, local, skippable cinematic.
    private (Level Level, long Seat, long Until)? pendingCollectorLastHit;
    private bool replayingCollectorLastHit, collectorRequested;
    private Level? collectorEnded;
    private (Level Level, long Seat, long Until)? throneShield;

    private (Level Level,long Seat,long Until,DefeatCue Cue)? waitingDefeat;

    internal void AnnounceDefeat(NetNode net,dc.en.Mob boss,DefeatCue cue)
    {
        if(!cue.Supported||net!=_net||!net.DrivesCombat||!SameNativeProxy(boss._level,me?._level)||
           !IsBossCineCompleted(Area)||ArenaProgressGroup(net)?.Owner!=net.id)return;
#if TOGETHER_QA
        Logger.Information("[DefeatQA] p={P} publish={Cue}",net.id,cue.Wire);
#endif
        SendArenaProgress(net,"defeat",cue.Wire);
    }

    private GameCinematic? inspectedScene;
    private Level? inspectedLevel;
    private bool sceneIsPersonal;
    [ThreadStatic] private static Level? startingPersonalScene;
    private bool IsPersonalStory(GameCinematic? scene)
    {
        if(scene is not {destroyed:false} || _net is not {IsAlive:true,HasRemote:true} ||
           !LobbySession._inActualRun || IsRemoteKingTransitionActive || _localFakeDead ||
           me?._level is not {destroyed:false} level || !SameNativeProxy(level.game?.curLevel,level))return false;
        if(SameNativeProxy(inspectedScene,scene) && SameNativeProxy(inspectedLevel,level))return sceneIsPersonal;
        inspectedScene=scene;
        inspectedLevel=level;
        var name=scene.GetType().Name;
        var map=Area;
        sceneIsPersonal=PersonalScene.Supports(name,map,false) && !IsBossLevel(map);
        return sceneIsPersonal;
    }

    private bool LocalCombatSheltered=>LocalMenuOpen || IsPersonalStory(me?._level?.game?.curCine);

    // OnHeroUpdate intentionally skips cinematics. Consume the other player's
    // changing coordinates here as well, including a first contact made only
    // AFTER the opening dialogue started. Do not unlock the speaker's controls.
    private void TickPersonalStoryPeers(NetNode n)
    {
        if(me?._level?.game is not {paused:false,curCine:{destroyed:false} scene} active ||
           !IsPersonalStory(scene) || IsRemoteKingCreationBlocked || IsRecoveryBarrierBlocking(n))return;
        if(_ghost==null || !SameNativeProxy(_ghostOwnerHero,me) || !SameNativeProxy(_ghostOwnerGame,active))
            EnsureCoopRuntimeBootstrap(duringPersonalStory:true);
        if(_ghost==null || !SameNativeProxy(_ghostOwnerHero,me) || !SameNativeProxy(_ghostOwnerGame,active))return;
        SendHeroCoords();
        ReceiveGhostCoords();
    }

    private void RestoreStory()
    {
        CloseWatch();
        waitingDefeat=null;
        BossPlayback.ResetDefeat();
        inspectedScene=null;
        inspectedLevel=null;
        storyPoll.Reset();
        reportNext=0;
        pendingCollectorLastHit=throneShield=null;
        collectorEnded=null;
        replayingCollectorLastHit=collectorRequested=false;
        ResetGathering();
    }

    private bool OnDetachedFloor(NetNode n) =>
        FreeRoutes && n==_net && n is {IsAlive:true,LocalSeat:{Delegated:true} seat} &&
        (n.IsHost?seat.HostedArena:Environment.TickCount64-lastSeatAt<=3200) && seat.Contains(n.id) &&
        !IsRecoveryBarrierBlocking(n) && MayMergeNativeWorld(n) &&
        seat.World.SameGrid(CurrentNativeWorld(me?._level));

    private static string SkipKey(GameCinematic cine) =>
        cine is dc.cine.EnterDookuBRCineBase ? "DookuIntro" : cine.GetType().Name;

    private static bool CanShareSkip(GameCinematic cine) =>
        !cine.destroyed && cine is not dc.cine.LevelTransition && !IsModFakeDeathCine(cine) &&
        !IsPhysicsGatedBossIntroName(cine.GetType().Name);

    private void InstallStory()
    {
        InstallWatchInput();
        // #4407 interrupts every mob and destroys enemy projectiles on entry.
        // Preserve attacks only around the constructor of a personal scene.
        dc.Hook__GameCinematic.__constructor__+=(orig,scene)=>
        {
            if(!IsPersonalStory(scene) || _net is not {LeadsEnemyActions:true,CombatPartySize:>1} n ||
               IsRecoveryBarrierBlocking(n) || me?._level is not {} level)
            {orig(scene);return;}
            var prior=startingPersonalScene;
            List<dc.en.Bullet>? shots=null;
            try
            {
                startingPersonalScene=level;
                if(level.entitiesByClass?.get(dc.en.Bullet.Class.__eclids.getDyn(0)) is dc.hl.types.ArrayObj all)
                    for(int i=0;i<all.length;i++)
                        if(all.getDyn(i) is dc.en.Bullet {destroyed:false,destroyOnCinematic:true,atk.source:dc.en.Mob} shot)
                        {
                            (shots??=[]).Add(shot);
                            shot.destroyOnCinematic=false;
                        }
                orig(scene);
            }
            finally
            {
                startingPersonalScene=prior;
                if(shots!=null)foreach(var shot in shots)
                    if(!shot.destroyed)shot.destroyOnCinematic=true;
            }
        };
        Hook_Throne.loseShield+=(orig,seat)=>
        {
            orig(seat);
            if(_net is {IsAlive:true} n && LobbySession._inActualRun && Area=="Throne" &&
               SameNativeProxy(seat._level,me?._level) && !seat.inBossBattle())
                SendArenaProgress(n,"shield","Throne");
        };

        dc.en.mob.boss.Hook_Collector.onLastHit+=(orig,boss)=>
        {
            if(_net is {IsAlive:true} n && LobbySession._inActualRun && Area=="Observatory" &&
               SameNativeProxy(boss._level,me?._level))
            {
                AuthorizeBossOutro();
                pendingCollectorLastHit=null;
                collectorEnded=boss._level;
                if(n.DrivesCombat && !replayingCollectorLastHit)SendArenaProgress(n,"last","Collector");
            }
            return orig(boss);
        };
    }

    private CombatSeat? ArenaProgressGroup(NetNode n)
    {
        if(n==_net && n is {IsAlive:true,LocalSeat:{Delegated:true,Count:>=2} seat} &&
           actorEpoch>0 && LobbySession._inActualRun && seat.Contains(n.id) && seat.Contains(seat.Owner) &&
           (!seat.Contains(1) || seat.HostedArena) && (n.IsHost?seat.HostedArena:Environment.TickCount64-lastSeatAt<=3200) &&
           seat.World.SameGrid(CurrentNativeWorld(me?._level)))return seat;
        return SharedBossGroup(n);
    }

    private void SendArenaProgress(NetNode n,string action,string cue,int except=0)
    {
        if(ArenaProgressGroup(n) is not {} group)return;
        string line=SceneWire.Arena(actorEpoch,group.Epoch,action,cue);
        if(!n.IsHost){n.SendTogether(line);return;}
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(group.Contains(id) && id!=except && ConfirmedSeatMember(n,group,id))n.SendTogetherTo(id,line);
    }

    private bool ReceiveStory(NetNode n,int sender,string[] p)
    {
        if(p[0]=="meet"){ReceiveGathering(n,sender,p);return true;}
        if(p[0]!="arenaState")return false;
        if(n.IsHost && sender is >=2 and <=PartyLimits.MaxPlayers && assignments[sender] is {Delegated:true,Count:>=2} branch)
        {
            // The host can be waiting at spawn or in a different fight.
            // Verify the sender and forward only to confirmed members of this grid.
            if(ConfirmedSeatMember(n,branch,sender) && !IsKnownPeerWorldDivergent(n,sender) &&
               SceneWire.Allows(p,true,sender,actorEpoch,branch,branch.World.Map,BossDeathCineTypeNames.Contains))
                for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                    if(peer!=sender && branch.Contains(peer) && ConfirmedSeatMember(n,branch,peer) &&
                       !IsKnownPeerWorldDivergent(n,peer))n.SendTogetherTo(peer,string.Join('|',p));
            if(!branch.HostedArena || n.LocalSeat!=branch || IsKnownPeerWorldDivergent(n,sender))return true;
        }
        if(IsRemoteKingTransitionActive || ArenaProgressGroup(n) is not {} group ||
           !SceneWire.Allows(p,n.IsHost,sender,actorEpoch,group,Area,BossDeathCineTypeNames.Contains) ||
           !IsBossCineCompleted(Area) || me?._level is not {destroyed:false} level ||
           n.IsHost && !ConfirmedSeatMember(n,group,sender))return true;
        long epoch=group.Epoch;
        if(p[3]=="shield")
        {
            if(n.IsHost && !group.HostedArena)SendArenaProgress(n,"shield","Throne",sender);
            throneShield=(level,epoch,Environment.TickCount64+15000);
        }
        else if(p[3]=="outro")AuthorizeBossOutro();
        else if(p[3]=="defeat"&&!n.DrivesCombat&&DefeatCue.TryRead(p[4],out var cue))
        {
#if TOGETHER_QA
            Logger.Information("[DefeatQA] p={P} received={Cue}",n.id,cue.Wire);
#endif
            waitingDefeat=(level,epoch,Environment.TickCount64+8000,cue);
        }
        else if(p[3]=="last" &&
                pendingCollectorLastHit==null && !SameNativeProxy(collectorEnded,level))
        {
            pendingCollectorLastHit=(level,epoch,Environment.TickCount64+60000);
            collectorRequested=FreeRoutes;
            if(!FreeRoutes)MultiplayerUI.PushSystemMessage("收藏家已被击败。按 F5 确认进入结局演出。",12,1);
        }
        return true;
    }

    private bool AcceptCollectorFinale()
    {
        if(pendingCollectorLastHit is not {} cue || cue.Until<=Environment.TickCount64 || !CanAnswerGathering())return false;
        collectorRequested=true;
        return true;
    }

    private void TickStory(NetNode n)
    {
        long now=Environment.TickCount64;
        var cine=me?._level?.game?.curCine;
        if(inspectedScene!=null && (cine is not {destroyed:false} || !SameNativeProxy(inspectedScene,cine)))
        {inspectedScene=null;inspectedLevel=null;}
        TickWatch(n,cine,now);
        if(me?._level is not {destroyed:false} level || me.destroyed)return;
        // Native dialogue can suspend Hero.update for the whole conversation.
        // Keep party status live without taking over controls, moving a hero
        // or constructing a corpse cinematic while the scene owns curCine.
        if(cine is {destroyed:false} && cine is not dc.cine.LevelTransition &&
           !IsModFakeDeathCine(cine) && !_localFakeDead && !_fakeDeathFlowInProgress &&
           !IsRemoteKingTransitionActive && !_reviveOnArrival)
        {
            _fakeDeathFlowInProgress=true;
            try
            {
                ConsumeRemoteDownedStates(n);
                if(_remoteDowned.Count>0)PruneRemoteDownedStates(n);
            }
            finally {_fakeDeathFlowInProgress=false;}
        }
        ObserveBossCine(n,level.game?.curCine);
        TickGathering(n,now);

        bool Active((Level Level,long Seat,long Until) entry) =>
            now<entry.Until && !IsRemoteKingTransitionActive && SameNativeProxy(entry.Level,level) &&
            ArenaProgressGroup(n)?.Epoch==entry.Seat;
        BossPlayback.MonitorDefeat(n,level);
        if(waitingDefeat is {} ending)
        {
            if(!Active((ending.Level,ending.Seat,ending.Until)) || n.DrivesCombat || RoomEndingActive)
                waitingDefeat=null;
            else if(!_localFakeDead&&!_fakeDeathFlowInProgress&&!IsRecoveryBarrierBlocking(n)&&
                !LocalMenuOpen&&BossPlayback.PlayDefeat(n,level,ending.Cue))waitingDefeat=null;
        }
        if(throneShield is {} shield)
        {
            if(!Active(shield) || Area!="Throne")throneShield=null;
            else if(level.entities is {} all)
            {
                for(int i=0;i<all.length;i++)
                {
                    if(all.getDyn(i) is not Throne {destroyed:false} t)continue;
                    if(t.inBossBattle())break;
                    throneShield=null;
                    // Throne.loseShield also bumps and stuns every local hero.
                    // Replicate only the shield flag, never the player's reaction.
                    if(!t.kingIsDead() && !t.canBeActivated(me))
                    {
                        t.setGlitch(false);
                        t.removeAllAffects(28);
                    }
                    break;
                }
            }
        }
        bool requested=collectorRequested;
        collectorRequested=false;
        if(pendingCollectorLastHit is not {} finish)return;
        if(!Active(finish) || Area!="Observatory" || SameNativeProxy(level,collectorEnded) ||
           cine is dc.cine.coll.EndCollectorPreSmash or dc.cine.coll.SmashCinem or dc.cine.coll.EndCollectorPostSmash or dc.cine.coll.EndCollectorPostSmashKS)
        {pendingCollectorLastHit=null;return;}
        if(!FreeRoutes && !requested || !CanAnswerGathering() || level.boss is not dc.en.mob.boss.Collector {destroyed:false} collector ||
           !SameNativeProxy(level,collector._level))return;
        pendingCollectorLastHit=null;
        AuthorizeBossOutro();
        replayingCollectorLastHit=true;
        try{collector.onLastHit();}
        finally{replayingCollectorLastHit=false;}
    }
}
