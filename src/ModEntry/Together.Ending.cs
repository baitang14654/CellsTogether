using dc;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class FinalScene(NetNode net,long run,dc.pr.Game game,RoomEnding kind)
    {
        internal readonly NetNode Net=net;
        internal readonly long Run=run;
        internal readonly dc.pr.Game Game=game;
        internal readonly RoomEnding Kind=kind;
        internal EndingBarrier? Barrier;
        // Full-screen endings also wait for players leaving a menu, changing
        // levels or getting up. A room without a scene change still needs Ready.
        internal bool Running;
        internal GameCinematic? Held;
        internal bool Playing,Done,Advance,Released,AfterKing,Staging;
        internal long Next;
        internal readonly long Started=Environment.TickCount64;
        internal HlAction? Restart;
        internal Credits? Credits;
    }

    private FinalScene? finale;
    private bool RoomEndingActive=>finale is {} f&&f.Net==_net&&f.Run==actorEpoch&&SameNativeProxy(f.Game,me?._level?.game??dc.pr.Game.Class.ME);
    private bool CanEndTogether(NetNode n)=>n==_net&&n.IsAlive&&actorEpoch>0&&FreeRoutes&&
        LobbySession._inActualRun&&me?._level?.game is {destroyed:false} game&&!game.isBossRush()&&!game.isTraining();

    // #4407 installs the process on game.curCine inside its constructor.
    // Stop that process only (#610), not Main, the network pump or the level
    // loader. In particular the source must not finish an interactive Smash
    // while the last guest is still loading the Observatory.
    private static void HoldOpening(FinalScene f)
    {
        if(f.Running||f.Held!=null||f.Game.curCine is not {destroyed:false,paused:false} movie||
           movie is not (KillKingCinem or HomunculusFountainExit or SmashCinem or KillQueenCinem or KillDookuBeastCinem))return;
        movie.pause();
        f.Held=movie;
    }

    private static void BeginMovie(FinalScene f)
    {
        f.Running=true;
        if(f.Held is {destroyed:false} movie&&SameNativeProxy(movie,f.Game.curCine))movie.resume();
        f.Held=null;
        f.Next=0;
    }

    private void AbandonEnding()
    {
        if(finale is {Held:not null} f && SameNativeProxy(f.Game,dc.pr.Game.Class.ME))BeginMovie(f);
        finale=null;
    }

    private void ObserveEnding(RoomEnding kind)
    {
        if(_net is not {} n||!CanEndTogether(n)||RoomEndingActive||!EndingSignal.MatchesArea(kind,Area))return;
        var f=finale=new FinalScene(n,actorEpoch,me._level.game,kind){Playing=true};
        HoldOpening(f);
        if(n.IsHost)OpenEnding(n,f,n.id);
    }

    private void OpenEnding(NetNode n,FinalScene f,int origin)
    {
        f.Barrier=new(f.Run,f.Kind,origin,Math.Max(1,n.NativeWorldRecipeHighWater));
        CommitEndingProgress(f);
        f.Next=0;
        Logger.Information("[Together][Ending] Confirmed {Story} from P{Peer} run={Run}",f.Kind,origin,f.Run);
    }

    private void CommitEndingProgress(FinalScene f)
    {
        if(f.Barrier==null)return;
        if(f.Kind is RoomEnding.Collector or RoomEnding.KingCollector)
        {
            // Collector.onDie (#7685) ran on the source map only.
            f.Game.user.story.counters.set("collectorKilled".AsHaxeString(),1);
            if(f.Net.IsHost)MarkSharedResourcesChanged();
        }
    }

    // #9713 grants both when the throne script resumes. Publish as soon as
    // the terminal scene is loaded so an older inventory snapshot cannot
    // overwrite the reward before the next world's recipe is captured.
    private void ShareThroneReward(FinalScene f)
    {
        if(f.Kind!=RoomEnding.King||f.Barrier==null||f.Game.user is not {itemMeta:{} meta,story.counters:{} story})return;
        story.set("kingKilled".AsHaxeString(),1);
        var key="HomKey".AsHaxeString();
        if(!meta.hasPermanentItem(key))meta.addPermanentItem(key);
        if(!f.Net.IsHost)return;
        nextRoomRunePulse=0;
        MarkSharedResourcesChanged();
    }

    private static bool CanShowAfterCredits(dc.pr.Level? level)
    {
        // #9629 dereferences the first entity in each of these three lists.
        // A guest that arrived separately may share the map but not the head.
        if(level?.entitiesByClass is not {} classes)return false;
        bool Has(int id)=>classes.get(id) is dc.hl.types.ArrayObj {length:>0} list&&
            list.getDyn(0) is Entity {destroyed:false} item&&SameNativeProxy(item._level,level);
        return Has(3848)&&Has(17969)&&Has(7136);
    }

    private void InstallEndings()
    {
        Hook__HomunculusFountainExit.__constructor__+=(orig,e)=>{orig(e);ObserveEnding(RoomEnding.Fountain);};
        Hook__Credits.__constructor__+=(orig,credits,kind)=>
        {
            orig(credits,kind);
            RoomEnding? story=kind switch
            {
                EndRunKind.KingKilled=>RoomEnding.King,
                EndRunKind.KingPossessed=>RoomEnding.Fountain,
                EndRunKind.CollectorKilledByPrisoner=>RoomEnding.Collector,
                EndRunKind.CollectorKilledByKing=>RoomEnding.KingCollector,
                EndRunKind.QueenKilled=>RoomEnding.Queen,
                EndRunKind.DookuKilled=>RoomEnding.Dracula,
                _=>null
            };
            if(story==null)return;
            ObserveEnding(story.Value);
            if(!RoomEndingActive||finale is not {Released:false} f||f.Credits!=null)return;
            // #10401 is the stock save, speedrun and new-run continuation. Capture
            // it before the King and DoubleHero scripts install special callbacks.
            f.Credits=credits;
            f.Restart=credits.onDisposeCb;
        };
        Hook_GameCinematic.onDispose+=(orig,cine)=>
        {
            orig(cine);
            // libs.Process._dispose (#623) reads onDisposeCb after onDispose.
            if(!RoomEndingActive||finale is not {Released:false,Done:false} f)return;
            if(cine is Credits && SameNativeProxy(cine,f.Credits)&&f.Restart!=null)
            {
                if(f.Kind==RoomEnding.King&&Area=="Throne"&&f.AfterKing&&CanShowAfterCredits(me?._level))
                    return; // #18008 constructs AfterCredits with the actual RockPile.
                cine.onDisposeCb=null;
                DoneEnding(f);
            }
            else if(cine is AfterCredits && f.AfterKing&&f.Restart!=null)DoneEnding(f);
            else if(cine is HomunculusFountainExit&&f.Kind==RoomEnding.Fountain&&
                    f.Game.cd.fastCheck.exists(583008256)&&cine.onDisposeCb is {} resume)
            {
                // If credits already ran, the native exit goes straight to NewGame.
                f.Restart=resume;
                cine.onDisposeCb=null;
                DoneEnding(f);
            }
        };
    }

    private void DoneEnding(FinalScene f)
    {
        f.Done=true;
        f.Next=0;
        Logger.Information("[Together][Ending] Waiting for credits run={Run}",f.Run);
        MultiplayerUI.PushSystemMessage("等待其他玩家看完结局…",4);
    }

    // A late connection can stay on the lobby's Continue button. Until
    // actorHello binds that lease to this attempt it cannot see, or ack, a movie.
    internal long EndingParticipantLease(NetNode n,int id)
    {
        if(!n.IsHost||actorEpoch<=0||personalNet!=n||!personalPeers.TryGetValue(id,out var participant))return 0;
        long lease=n.CombatPlayerLease(id);
        return lease==participant.Lease?lease:0;
    }

    private void ReceiveEnding(NetNode n,int sender,string[] fields)
    {
        if(!CanEndTogether(n)||!EndingSignal.TryRead(fields,actorEpoch,sender,n.IsHost,out var msg))return;
        var f=RoomEndingActive?finale:null;
        if(n.IsHost)
        {
            if(msg.Step==EndingStep.Ready)
            {
                f?.Barrier?.Ready(sender,EndingParticipantLease(n,sender),msg);
                return;
            }
            if(msg.Step==EndingStep.Done)
            {
                if(f is {Running:true})f.Barrier?.Done(sender,EndingParticipantLease(n,sender),msg);
                return;
            }
            if(f!=null||EndingParticipantLease(n,sender)<=0||assignments[sender] is not {} seat||!ConfirmedSeatMember(n,seat,sender)||
               !TryGetAuthorityPeer(n,sender,out var grid,out _,out _,false)||!seat.World.SameGrid(grid)||
               IsKnownPeerWorldDivergent(n,sender)||!msg.ValidFor(seat,FingerprintScope(grid)))return;
            f=finale=new FinalScene(n,actorEpoch,me._level.game,msg.Story);
            OpenEnding(n,f,sender);
            return;
        }
        if(msg.Step==EndingStep.Advance)
        {
            if(f is {Done:true}&&f.Barrier?.Signal(EndingStep.Advance)==msg)f.Advance=true;
            return;
        }
        if(f?.Barrier==null)
        {
            f??=finale=new FinalScene(n,actorEpoch,me._level.game,msg.Story);
            f.Barrier=new(msg.Run,msg.Story,msg.Source,msg.Serial);
            f.Next=0;
            CommitEndingProgress(f);
            ReserveVictoryDoor(n,msg.Serial);
        }
        if(!f.Running&&msg.Step==EndingStep.Play&&f.Barrier.Signal(EndingStep.Play)==msg)BeginMovie(f);
    }

    private bool NeedsEndingLevel(NetNode n,dc.pr.Game game,string map)=>
        finale is {Barrier:not null,Released:false} f && f.Net==n && n==_net &&
        f.Run==actorEpoch && SameNativeProxy(game,f.Game) &&
        (f.Staging&&map==EndingSignal.SceneMap(f.Kind) ||
         f.Playing&&f.Kind==RoomEnding.KingCollector&&map=="Throne");

    private static T? SceneEntity<T>(dc.pr.Level level,int classId) where T:Entity=>
        level.entitiesByClass?.get(classId) is dc.hl.types.ArrayObj {length:>0} list&&
        list.getDyn(0) is T {destroyed:false} actor && SameNativeProxy(actor._level,level)?actor:null;

    private void StartThroneScene(FinalScene f,dc.pr.Level level)
    {
        // Keep the original callback (#9713) so the native AfterCredits
        // scene sees its own detached head and the corresponding rock pile.
        ShareThroneReward(f);
        if(SceneEntity<dc.en.inter.Throne>(level,7136) is {} throne)
        {
            f.AfterKing=true;
            throne.onActivate(me,false);
            return;
        }
        Logger.Warning("[Together][Ending] Missing throne, playing the full-screen sequence");
        _=new KillKingCinem(new HlAction(()=>{}));
    }

    private void StartFountainScene(dc.pr.Level level)
    {
        if(SceneEntity<dc.en.inter.HomonFountain>(level,37908) is {} exit)
        {
            MultiplayerModUI.LevelExit.LevelExitSync.EnsureDetachedHomunculusForExit(me,exit);
            if(SceneEntity<dc.en.Homunculus>(level,17969)!=null)
            {
                _=new HomunculusFountainExit();
                return;
            }
        }
        // #14258 throws if a custom map lacks either entity.
        Logger.Warning("[Together][Ending] Missing fountain or head, continuing at credits");
        _=new Credits(new EndRunKind.KingPossessed());
    }

    private void StartRoomMovie(NetNode n,FinalScene f)
    {
        if(IsRemoteKingTransitionActive||me is not {destroyed:false,_level:{destroyed:false} level}||
           !SameNativeProxy(level.game?.curLevel,level)||f.Game.curCine is LevelTransition {destroyed:false})return;
        if(travelMenu is {destroyed:false} ui)
        {
            ui.shouldClose=true;
            return;
        }
        if(_localFakeDead)ReviveLocalPlayer(n);
        if(panel is {destroyed:false} active){active.close();return;}
        if(activeForge is {destroyed:false} forge){forge.destroy();f.Game.resume();return;}
        if(choice!=null){DiscardTier(choice);return;}
        foreach(var picker in personalTierDialogs.ToArray())
            if(!picker.destroyed){DiscardTier(picker);return;}
        if(dc.ui.ModalPopUp.Class.ME is {destroyed:false,closing:false} popup){popup.close();return;}
        if(f.Game.curCine is {destroyed:false} prior)
        {
            // Retire the unrelated dialogue via its native skip path before
            // changing curCine. Never overwrite a level transition.
            if(prior.onSkip is {} skip){prior.onSkip=null;skip.Invoke();}
            else if(Environment.TickCount64-f.Started>2500)prior.destroy();
            return;
        }
        if(f.Game.wasModalPause)f.Game.resume();
        if(EndingSignal.SceneMap(f.Kind) is {} stage &&
           (level.isSubLevel||level.map?.id?.ToString()!=stage))
        {
            if(f.Staging)return;
            f.Staging=true;
            Logger.Information("[Together][Ending] Loading {Stage} for {Story}",stage,f.Kind);
            _=LevelTransition.Class.gotoNoLoading(stage.AsHaxeString());
            return;
        }
        f.Staging=false;
        f.Playing=true;
        Logger.Information("[Together][Ending] Playing {Story} in {Area}",f.Kind,Area);
        switch(f.Kind)
        {
            case RoomEnding.King:StartThroneScene(f,level);break;
            case RoomEnding.Queen:_=new KillQueenCinem();break;
            case RoomEnding.Dracula:_=new KillDookuBeastCinem();break;
            case RoomEnding.Collector:
            case RoomEnding.KingCollector:
                bool crown=f.Kind==RoomEnding.KingCollector;
                _=new SmashCinem(crown,new HlAction(()=>
                {
                    if(!RoomEndingActive||finale!=f||f.Credits!=null)return;
                    // The continuation reads directly from the active level.
                    // If another transition interrupted it, avoid dereferencing
                    // a disposed asset library or another area's entity list.
                    if(!SameNativeProxy(f.Game.curLevel,level)||level.destroyed||
                       level.map?.id?.ToString()!="Observatory"||level.slib==null||
                       !crown && level.slib.groups?.exists("endingLight".AsHaxeString())!=true)
                    {
                        Logger.Warning("[Together][Ending] Observatory unloaded before post-scene");
                        if(crown)_=new Credits(new EndRunKind.CollectorKilledByKing());
                        else _=new Credits(new EndRunKind.CollectorKilledByPrisoner());
                        return;
                    }
                    if(!crown){_=new EndCollectorPostSmash();return;}
                    // The royal continuation reads the corpse created by #7685,
                    // unlocks KingDefault, then loads the throne for DoubleHero.
                    // Never replay the boss's onDie (drops, achievements, XP).
                    var map=f.Game.curLevel;
                    if(map.entitiesByClass.get(36999) is not dc.hl.types.ArrayObj {length:>0})
                        new dc.en.CollectorCorpse(map,me.cx,me.cy,-me.dir).init();
                    _=new EndCollectorPostSmashKS();
                }));
                break;
            case RoomEnding.Fountain:StartFountainScene(level);break;
        }
        HoldOpening(f);
    }

    private void TickRoomEnding(NetNode n,long now)
    {
        if(finale is not {} f)return;
        if(!RoomEndingActive){AbandonEnding();return;}
        if(f.Released)return;
        if(f.Barrier is not {} round)
        {
            // If the offer never reaches an authoritative seat (a disconnect
            // during the trigger), do not strand the caller on a paused frame.
            if(now-f.Started>15000){AbandonEnding();return;}
            if(now<f.Next||n.IsHost||n.LocalSeat is not {} seat||!seat.Contains(n.id)||
               !seat.World.SameGrid(CurrentNativeWorld(me?._level)))return;
            f.Next=now+450;
            n.SendTogether(new EndingSignal(f.Run,EndingStep.Offer,f.Kind,n.id,seat.Epoch,FingerprintScope(seat.World)).Encode());
            return;
        }
        if(!f.Playing)StartRoomMovie(n,f);
        if(n.IsHost)
        {
            if(!f.Running&&round.CanPlay(f.Playing,id=>EndingParticipantLease(n,id)))BeginMovie(f);
            f.Advance=f.Running&&round.CanAdvance(f.Done,id=>EndingParticipantLease(n,id));
            if(now>=f.Next||f.Advance)
            {
                f.Next=now+600;
                var step=f.Advance?EndingStep.Advance:f.Running?EndingStep.Play:EndingStep.Stage;
                var body=round.Signal(step).Encode();
                for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
                    if(EndingParticipantLease(n,peer)>0)n.SendTogetherTo(peer,body);
            }
        }
        else if(!f.Advance&&now>=f.Next&&(f.Running?f.Done:f.Playing))
        {
            f.Next=now+300;
            n.SendTogether(round.Signal(f.Running?EndingStep.Done:EndingStep.Ready).Encode());
        }
        if(!f.Advance||!f.Done||f.Restart==null)return;
        f.Released=true;
        Logger.Information("[Together][Ending] Launching after {Story} run={Run}",f.Kind,f.Run);
        GameDataSync.NoteGuestVictoryExit(n,f.Game.user);
        f.Restart.Invoke();
    }
}
