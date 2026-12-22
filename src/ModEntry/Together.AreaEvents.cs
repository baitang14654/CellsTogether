using dc;
using dc.en.inter;
using dc.pr;
namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // HiddenTrigger.hx:65. HUD, tutorials, puzzle sensors, item drops and player-only
    // traversal must still run on the actual entrant. Boss entrances have their own relay.
    private static readonly HashSet<string> SharedAreaEvents=new(StringComparer.Ordinal)
    {
        "DLCPUnlock","bank_entrance","bank_entranceMIChallenge","checkGlitchNeeded",
        "entranceLighthouse","firstCastleScreamerMeet","flyingSwordCine","giantEscape","giantNoise",
        "greenhouseReached","introduceAmazonBrutal","introduceAmazonTactic","nunchuckPanCine",
        "purpleBridge","startAmazonBrutalBossFight","startAmazonSurvivalBossFight",
        "startAmazonTacticBossFight","tentacleDLC3Cine","unlockShipwreck",
        "openTriggeredDoors","cursedDoorClose","castleEliteRoom","lockBossRune","paxEnd"
    };

    private readonly Dictionary<string,long> requestedScenes=new(StringComparer.Ordinal);
    private bool RequestSceneDue(string key,long now)
    {
        if(requestedScenes.GetValueOrDefault(key)>now)return false;
        if(requestedScenes.Count>=96)requestedScenes.Clear();
        requestedScenes[key]=now+500;
        return true;
    }

    private GameCinematic? acceleratedStory;
    private bool advancingStory;
    // Physics-gated boss intros (EnterThroneRoom, EnterThroneRoomAsKing, EnterThroneBossRush,
    // EnterRoomDeathBoss) drive the boss's physical jump/flight across the ForceField into the
    // arena before calling ForceField.close() with onSkip=null. Turbo-draining or skipping their
    // queue closes the ForceField early and traps KingsHand or Death outside/on the barrier.
    internal static bool IsPhysicsGatedBossIntroName(string? name) =>
        name is "EnterThroneRoom" or "EnterThroneRoomAsKing" or "EnterThroneBossRush" or "EnterRoomDeathBoss";

    internal static bool TryClampKingsHandInsideBarrier(double bossX, double leftBarrierX, double rightBarrierX, out double clampedX)
    {
        clampedX = bossX;
        if (!double.IsFinite(bossX) || !double.IsFinite(leftBarrierX) || !double.IsFinite(rightBarrierX) ||
            rightBarrierX - leftBarrierX < 160.0)
            return false;
        const double edgeMarginPx = 36.0;
        const double safeInsetPx = 72.0;
        if (bossX < leftBarrierX + edgeMarginPx)
        {
            clampedX = leftBarrierX + safeInsetPx;
            return true;
        }
        if (bossX > rightBarrierX - edgeMarginPx)
        {
            clampedX = rightBarrierX - safeInsetPx;
            return true;
        }
        return false;
    }

    internal static void EnsureKingsHandInsideClosedBarriers(dc.pr.Level? level)
    {
        if (level is not { destroyed: false, entities: {} ents })
            return;
        dc.en.Mob? boss = level.boss is (dc.en.mob.boss.KingsHand or dc.en.mob.boss.death.Death) ? level.boss : null;
        double minClosedX = double.PositiveInfinity;
        double maxClosedX = double.NegativeInfinity;
        int closedCount = 0;
        for (int i = 0; i < ents.length; i++)
        {
            var e = ents.getDyn(i);
            if (boss == null && e is dc.en.Mob b && (b is dc.en.mob.boss.KingsHand or dc.en.mob.boss.death.Death) && !b.destroyed && b.life > 0)
                boss = b;
            if (e is dc.en.inter.ForceField ff && !ff.destroyed && ff.closed)
            {
                double fx = (ff.cx + ff.xr) * 24.0;
                if (fx < minClosedX) minClosedX = fx;
                if (fx > maxClosedX) maxClosedX = fx;
                closedCount++;
            }
        }
        if (boss == null || boss.destroyed || boss.life <= 0 || closedCount < 2)
            return;
        double bx = (boss.cx + boss.xr) * 24.0;
        if (!TryClampKingsHandInsideBarrier(bx, minClosedX, maxClosedX, out double clampedX))
            return;
        double by = (boss.cy + boss.yr) * 24.0;
        try
        {
            boss.dx = 0;
            boss.setPosPixel(clampedX, by);
            Serilog.Log.Warning("[Together][Barrier] Clamped {Boss} inside closed ForceField barrier: x={OldX:F1}->{NewX:F1} bounds=[{MinX:F1},{MaxX:F1}]",
                boss.GetType().Name, bx, clampedX, minClosedX, maxClosedX);
        }
        catch
        {
        }
    }

    private static bool Narrative(GameCinematic c)
    {
        if(!CanShareSkip(c) || c is dc.cine.HeroDeathBase)return false;
        var name=c.GetType().Name;
        if(IsPhysicsGatedBossIntroName(name))return false;
        if(BossScene(c))return true;
        // Native non-narrative cinematics include the full duration of ZDoor, healing,
        // item choice and teleport physics. Fast forwarding these can drop the hero.
        return name is "AfterCredits" or "BankEntrance" or "BankEntering" or "Credits" or
            "DoubleHero" or "SpawnTheBeast" or "EnterLighthouse" or "FirstCastleScreamerMeeting" or
            "FlyingSwordCine" or "FlyingSwordJealous" or "GiantDisapeared" or "GiantEscape" or
            "GiantNoise" or "GotoClockTower" or "HomunculusAnal" or "IntroduceAmazonBrutal" or
            "IntroduceAmazonTactic" or "LeaveCollector" or "PurpleLevelIntro" or "NunchuckPanIntro" or
            "ShovelSleep" or "StaphyRoomCine" or "TailorDaughterCine" or "TentacleDLC3Cine" or
            "EndQueenPreSmash" or "Revealed" or "RevealedCinem" or "CollectorSaying" or "CollectorTransform" or
            "BloodFountainTrigger" or "BrokenElevator" or "DLCPUnlock" or "DiscoverPurpleBridge" or
            "EncounterAlucard" or "EncounterRichter" or "EnterRichterCastle" or "FlyingSwordJealousCat" or
            "RichterUpsideDown" or "TakeControlCultist" or "BrArchitectFirstMet" or "BrNpcFirstMet" or
            "BrNpcFirstRun" || name.StartsWith("Meet",StringComparison.Ordinal) ||
            name.StartsWith("Alucard",StringComparison.Ordinal) || name.StartsWith("StartAmazon",StringComparison.Ordinal) ||
            name.StartsWith("StartCollectorFight",StringComparison.Ordinal);
    }

    private long creditsDeadline;
    private GameCinematic? creditsScene;
    private void AdvanceRoomStory(NetNode n,GameCinematic c,long now)
    {
        if(advancingStory || dc.ui.ModalPopUp.Class.ME!=null || !n.HasRemote || !LobbySession._inActualRun || !CanShareSkip(c) ||
           c.cm is not {} cm || me?._level?.game is not {} game || game.curCine!=c ||
           !(Narrative(c) || c.GetType()==typeof(GameCinematic) &&
             (c.onSkip!=null || sceneArea==Area && activeScene.Length>0 && now<sceneExpires+4000)))return;
        if(c is dc.cine.Credits or dc.cine.AfterCredits)
        {
            if(!SameNativeProxy(c,creditsScene)){creditsScene=c;creditsDeadline=now+22000;}
            // Leave the native credits running until the host advances.
            if(!n.IsHost && skipPending!=SkipKey(c) && now<creditsDeadline)return;
            if(n.IsHost && acceleratedStory!=c)SendSkip(n,c);
        }
        if(acceleratedStory!=c)
        {
            acceleratedStory=c;
            // Preserve one native tick for init, boss entry broadcast and camera ownership.
            if(n.IsHost && IsBossIntroCinematic(c))DetectAndSendBossCine();
            Logger.Information("[Together] Auto story map={Map} type={Type} host={Host}",Area,SkipKey(c),n.IsHost);
            return;
        }
        bool prior=replayingScene;
        replayingScene=advancingStory=true;
        try
        {
            if(c.onSkip is {} skip)
            {
                // GameCinematic.update:319-321. Custom native endings own their callbacks.
                skip.Invoke();
                if(!c.destroyed)c.destroy();
                return;
            }
            // Cinematic.skip() drains queues synchronously, including waits for external
            // actors. Use the same turbo update with a frame budget for unskippable scenes.
            bool old=cm.turbo;
            try
            {
                cm.turbo=true;
                for(int i=0;i<32 && !c.destroyed && SameNativeProxy(game.curCine,c) && SameNativeProxy(c.cm,cm) && cm.queues is {length:>0};i++)
                    cm.update(1);
            }
            finally { cm.turbo=old; }
        }
        finally {replayingScene=prior;advancingStory=false;}
    }

    private static string ScopeOf(NativeWorldWitness w)=>
        CoopWorldScope.Encode(w.Map,w.Run,w.Seed,w.Branch,w.Layout);

    // Scope, trigger and player position must agree with the host's own level graph.
    private bool TryWitnessArea(NetNode n,int sender,string scope,string key,string action,
        out Level level,out Entity target)
    {
        target=null!;
        if(!TryGetHostResidentCombatBranch(n,sender,out level,out var w,out var x,out var y,
                requireReady:false,allowActive:true) || !CoopWorldScope.Matches(ScopeOf(w),scope) ||
           level.entities is not {length:<=6000} all)return false;
        for(int i=0;i<all.length;i++)
        {
            if(all.getDyn(i) is not Entity {destroyed:false} e || e._level!=level)continue;
            if(action is "trigger" or "boss")
            {
                if(e is not HiddenTrigger t || t.used || SceneKey(t)!=key || t.r is not {} rect ||
                   (action=="boss" ? !BossRoomGenericEventIds.Contains(t.genericEventId?.ToString()??"") : !SharedTrigger(t)))continue;
                if(x*24<rect.x-120 || x*24>rect.x+rect.w+120 || y*24<rect.y-96 || y*24>rect.y+rect.h+96)continue;
            }
            else if(e is not (Npc or ShovelCampFire or BloodFountain or Examinable or Throne or HomonFountain or dc.en.mob.MariaCat) ||
                    SceneKey(e)!=key || System.Math.Abs(x-e.cx)>14 || System.Math.Abs(y-e.cy)>9)continue;
            target=e;
            return true;
        }
        return false;
    }

    private readonly Queue<(Level Level,Entity Actor,string Key,string Action,int? Step)> deferredNarrative=new();
    private void ResumeAreaStory(NetNode n,long now)
    {
        if(pendingScene!=null || me?._level is not {} here || here.game.curCine!=null)return;
        for(int i=deferredNarrative.Count;i>0;i--)
        {
            var row=deferredNarrative.Dequeue();
            if(row.Level.destroyed || row.Actor.destroyed || row.Actor is HiddenTrigger {used:true})continue;
            if(row.Level!=here){deferredNarrative.Enqueue(row);continue;}
            if(n.IsHost && row.Step==null && now<sceneExpires && activeScene==row.Key && sceneArea==Area)continue;
            sceneArea=Area;
            pendingSceneLevel=here;
            pendingScene=(row.Key,row.Action,row.Step,now+6000);
            return;
        }
    }

    // Host entry moves game.hero onto the trigger. Keep the actual initiator
    // separate from that temporary native position, including deferred requests.
    private (Level Level,string Key,int Peer,long Lease,long Until)? arenaRequest;
    private (Level Level,int Peer,long Lease,long Until)? openingArena;
    internal int OpeningArenaPeer(NetNode n,dc.en.Mob mob,long now)
    {
        if(openingArena is not {} a)return 0;
        if(now>a.Until || !n.IsHost || a.Level!=me?._level || a.Level.destroyed ||
           a.Lease<=0 || n.CombatPlayerLease(a.Peer)!=a.Lease)
        {openingArena=null;return 0;}
        if(mob._level!=a.Level || a.Level.boss!=mob || a.Level.game.curCine is {destroyed:false})return 0;
        return a.Peer;
    }

    private void RequestRoomStory(NetNode n,int sender,string scope,string key,string action)
    {
        if(IsRemoteKingTransitionActive || !TryWitnessArea(n,sender,scope,key,action,out var level,out var actor))return;
        long now=Environment.TickCount64;
        if(level!=me?._level)
        {
            // Never hand a hero from another Level to a native trigger. A live arena needs
            // the host simulation, so enter through the existing verified teammate route.
            if(action=="boss" || actor is HiddenTrigger arena &&
               arena.genericEventId?.ToString()?.StartsWith("startAmazon",StringComparison.Ordinal)==true)
            {
                if(following==0 && TeammateAvailability(n,sender,now,false)==TeammateTravelState.Ready)
                    Follow(sender);
                return;
            }
            if(deferredNarrative.Count>=96 || deferredNarrative.Any(q=>q.Actor==actor && q.Action==action))return;
            int step=actor is Npc npc?npc.progress:0;
            deferredNarrative.Enqueue((level,actor,key,action,step));
            n.SendTogether($"scene|{scope}|{action}|{key}|{++sceneSerial}|{step}");
            return;
        }
        if(now<sceneExpires && activeScene==key && sceneArea==Area)return;
        if(action=="boss" && (arenaRequest is not {} a || a.Level!=level || a.Key!=key || a.Until<now))
            arenaRequest=(level,key,sender,n.CombatPlayerLease(sender),now+15000);
        if(pendingScene is {} prior)
        {
            if(prior.Key!=key && deferredNarrative.Count<96 && !deferredNarrative.Any(q=>q.Actor==actor && q.Action==action))
                deferredNarrative.Enqueue((level,actor,key,action,null));
            return;
        }
        pendingSceneLevel=level;
        sceneArea=Area;
        preparingThroneUntil=0;
        pendingScene=(key,action,null,now+6000);
    }
}
