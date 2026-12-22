using dc;
using dc.en.inter;
using dc.en.inter.npc;
using dc.tool;
using dc.haxe.ds;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.AdvancedCoop;
using System.Text.Json;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private string sceneArea="";
    private long sceneSerial,sceneReceived,sceneExpires;
    private dc.pr.Level? pendingSceneLevel;
    private bool replayingScene;
    private string activeScene="",skipPending="";
    private long skipUntil;
    private (string Key,string Action,int? Step,long Until)? pendingScene;
    private bool replayingCollectorLastHit;
    private bool replayingThroneShield;
    private long throneShieldDeadline;
    private (string Map,bool HostHasKingSkin,long Until)? pendingCollectorLastHit;

    private void RestoreStory()
    {
        pendingScene=null;
        deferredNarrative.Clear();acceleratedStory=null;
        pendingCollectorLastHit=null;
        replayingCollectorLastHit=false;
        replayingThroneShield=false;
        throneShieldDeadline=0;
        activeScene=skipPending=sceneArea="";
        sceneReceived=sceneExpires=skipUntil=0;
        requestedScenes.Clear();pendingSceneLevel=null;arenaRequest=null;openingArena=null;
    }

    private static bool SharedTrigger(HiddenTrigger t)
    {
        var id=t.genericEventId?.ToString();
        return id!=null && (SharedAreaEvents.Contains(id) || id.Contains("cine",StringComparison.OrdinalIgnoreCase));
    }

    private void InstallStory()
    {
        Hook_BloodFountain.triggerFountainCine += (orig,e) =>
        {
            if(AllowStory(e,"use"))orig(e);
        };
        Hook_ShovelCampFire.onActivate += (orig,e,h,b) => { if(h!=me || AllowStory(e,"use"))orig(e,h,b); };
        Hook_Examinable.onActivate += (orig,e,h,b) =>
        {
            if (h!=me || AllowStory(e,"use")) orig(e,h,b);
        };
        dc.en.mob.Hook_MariaCat.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_Throne.onActivate += (orig,e,h,b) =>
        {
            if (h!=me || Area!="Throne" || e.inBossBattle() || AllowStory(e,"use")) orig(e,h,b);
        };
        Hook_Throne.onActivateHomunculus += (orig,e,h) =>
        {
            if (Area!="Throne" || e.inBossBattle() || AllowStory(e,"homunculus")) orig(e,h);
        };
        Hook_Throne.loseShield += (orig, e) =>
        {
            orig(e);
            if (!replayingThroneShield && _net is { IsAlive: true } n && LobbySession._inActualRun && Area == "Throne")
            {
                n.SendTogether("throneShield|Throne|0");
                Logger.Information("[Together] Throne shield shattered locally; synced to peers");
            }
        };
        dc.en.mob.boss.Hook_Collector.onLastHit += (orig,self) =>
        {
            if (!replayingCollectorLastHit && _net is {IsAlive:true} n && LobbySession._inActualRun && Area=="Observatory")
            {
                if (n.IsHost)
                {
                    bool hasKing=false;
                    try { hasKing = me != null && me.hasSkin("king".AsHaxeString(), null); } catch { }
                    AuthorizeBossOutro();
                    n.SendTogether($"collectorLastHit|Observatory|{(hasKing ? 1 : 0)}");
                    Logger.Information("[Together] Collector last hit broadcast map=Observatory kingSkin={King}", hasKing);
                }
                else
                {
                    AuthorizeBossOutro();
                }
            }
            return orig(self);
        };
        Hook_Knight.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_GlitchedKnight.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_CryptDemon.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_RichterNpc.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_PlagueDoctor.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_AlucardNpc.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_TickPriest.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_SewerCreature.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_Fisherfish.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_Maria.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_TailorDaughter.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_GuillainMimic.onActivate += (orig,e,h,b) => { if (h!=me || AllowStory(e,"use")) orig(e,h,b); };
        Hook_Collector.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_CollectorIntern.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_CollectorShanoa.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_ScoringGuy.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_TrainingKnight.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_TrainingKnightBoss.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_GuillainMimic.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_BossRushNPC.onGreet += (orig,e,h) => { if(h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_GlitchedKnight.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_RichterNpc.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_AlucardNpc.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_TickPriest.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_SewerCreature.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_Fisherfish.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_Maria.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_TailorDaughter.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_Docker.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_GuillainLibrarian.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        Hook_PiggyBankKid.onGreet += (orig,e,h) => { if (h!=me || AllowStory(e,"greet")) orig(e,h); };
        dc.Hook_User.endMainGame+=(orig,user)=>
        {
            if(_net is {IsAlive:true,IsHost:true} n && LobbySession._inActualRun &&
               CurrentWorldScope is {Length:>0} scope)
                n.SendTogether($"skip|{scope}|0|Credits");
            orig(user);
        };
        dc.libs.misc.Hook_Cinematic.skip += (orig,cm) =>
        {
            if (!replayingScene && _net is {IsAlive:true} n && LobbySession._inActualRun &&
                me?._level?.game?.curCine is {} cine && cine.cm==cm && CanShareSkip(cine))
                SendSkip(n,cine);
            orig(cm);
        };
    }

    private static bool CanShareSkip(GameCinematic cine) =>
        !cine.destroyed && cine is not dc.cine.LevelTransition && !IsModFakeDeathCine(cine) &&
        !IsPhysicsGatedBossIntroName(cine.GetType().Name);

    // Named story NPCs can walk or stand on different tiles during greetings.
    private static string SceneKey(dc.Entity e) => e is Npc or dc.en.mob.MariaCat ? e.GetType().Name :
        e is HiddenTrigger t ? Spot("HiddenTrigger-"+t.genericEventId?.ToString(),t) : Spot(e.GetType().Name,e);

    private bool AllowStory(dc.Entity target,string action)
    {
        if (replayingScene || _net is not {IsAlive:true} n || !LobbySession._inActualRun ||
            me?._level==null || target._level!=me._level || !n.HasRemote) return true;
        string key=SceneKey(target);
        long now=Environment.TickCount64;
        if (now<sceneExpires && activeScene==key && sceneArea==Area) return false;
        if (!n.IsHost)
        {
            if (RequestSceneDue(key,now))
            {
                n.SendTogether($"sceneAsk|{CurrentWorldScope}|{action}|{key}");
            }
            return false;
        }
        if (now<sceneExpires && me._level.game?.curCine!=null) return false;
        sceneArea=Area;
        activeScene=key;
        sceneExpires=now+1500;
        sceneReceived=++sceneSerial;
        var step=target is Npc npc ? npc.progress : 0;
        n.SendTogether($"scene|{CurrentWorldScope}|{action}|{key}|{sceneSerial}|{step}");
        Logger.Information("[Together] Story start serial={Serial} key={Key}",sceneSerial,key);
        return true;
    }

    private static string SkipKey(GameCinematic cine) =>
        cine is dc.cine.EnterDookuBRCineBase ? "DookuIntro" : cine.GetType().Name;

    private void SendSkip(NetNode n,GameCinematic cine)
    {
        var type=SkipKey(cine);
        if(type is "Credits" or "AfterCredits")
        {
            if(n.IsHost)n.SendTogether($"skip|{CurrentWorldScope}|0|{type}");
            return;
        }
        long ticket=sceneArea==Area && !BossScene(cine) ? sceneReceived : 0;
        n.SendTogether($"skip|{CurrentWorldScope}|{ticket}|{type}");
    }

    private bool ReceiveStory(NetNode n,int sender,string[] p)
    {
        if(p[0]=="introAck")
        {
            if(n.IsHost && p[1]==introMap && sender is >=2 and <=4) introSeen.Add(sender);
            return true;
        }
        if(p[0] is "bossStart" or "bossEnd")
        {
            if(n.IsHost || sender!=1 || p.Length!=3 || p[1]!=Area) return true;
            if(p[0]=="bossStart")
            {
                if(BossDeathCineTypeNames.Contains(p[2])) AuthorizeBossOutro();
            }
            else
            {
                skipPending=p[2];
                skipUntil=Environment.TickCount64+(Area=="BossRushZone"?900:8500);
            }
            return true;
        }
        if (p[0]=="collectorLastHit")
        {
            if (n.IsHost || sender!=1 || p.Length<2 || p[1]!=Area || Area!="Observatory") return true;
            bool hostHasKing = p.Length>=3 && p[2]=="1";
            AuthorizeBossOutro();
            pendingCollectorLastHit=(Area,hostHasKing,Environment.TickCount64+20000);
            Logger.Information("[Together] Collector last hit received map={Map} kingSkin={King}",Area,hostHasKing);
            return true;
        }
        if (p[0]=="throneShield")
        {
            if (p.Length>=2 && p[1]=="Throne" && Area=="Throne" && !IsRemoteKingTransitionActive &&
                (n.IsHost ? sender is >=2 and <=4 : sender==1))
            {
                if (n.IsHost && sender is >= 2 and <= 4)
                    n.SendTogether("throneShield|Throne|0");
                throneShieldDeadline = Environment.TickCount64 + 15000;
                Logger.Information("[Together] Received remote Throne shield break from sender={Sender}", sender);
            }
            return true;
        }
        if (ReceiveBossPull(n, sender, p)) return true;
        if (p[0] is "bossAsk" or "sceneAsk")
        {
            if(n.IsHost && p.Length==4 && sender is >=2 and <=4 &&
               (p[0]=="bossAsk" ? p[2]=="boss" : p[2] is "use" or "greet" or "trigger" or "homunculus"))
                RequestRoomStory(n,sender,p[1],p[3],p[2]);
            return true;
        }
        int? startStep=null;
        if (p[0] is not ("scene" or "skip")) return false;
        if (!CoopWorldScope.Matches(CurrentWorldScope,p[1]) || IsRemoteKingTransitionActive) return true;
        if (p[0]=="skip")
        {
            if (p.Length!=4 || !long.TryParse(p[2],out var serial) || serial!=0 && serial!=sceneReceived) return true;
            if(p[3] is "Credits" or "AfterCredits" && (n.IsHost || sender!=1))return true;
            if (n.IsHost) n.SendTogether(string.Join('|',p));
            skipPending=p[3];
            skipUntil=Environment.TickCount64+(p[3] is "Credits" or "AfterCredits"?30000:3500);
            return true;
        }
        if (p.Length<4 || p[2] is not ("use" or "greet" or "trigger" or "homunculus")) return true;
        if (n.IsHost || sender!=1) return true;
        {
            if (p[0]!="scene" || p.Length!=6 || !long.TryParse(p[4],out var serial) || serial<=sceneReceived ||
                !int.TryParse(p[5],out int step)) return true;
            startStep=step;
            sceneReceived=serial;
            activeScene=p[3];
            sceneArea=Area;
            sceneExpires=Environment.TickCount64+1500;
        }
        sceneArea=Area;
        preparingThroneUntil=0;
        if(pendingScene is {} old && old.Key!=p[3] && me?._level is {entities:{} entities} level &&
           pendingSceneLevel==level && deferredNarrative.Count<96)
        {
            for(int i=0;i<entities.length && i<6000;i++)
                if(entities.getDyn(i) is dc.Entity {destroyed:false} entity && SceneKey(entity)==p[3])
                {
                    deferredNarrative.Enqueue((level,entity,p[3],p[2],startStep));
                    return true;
                }
        }
        pendingSceneLevel=me?._level;
        pendingScene=(p[3],p[2],startStep,Environment.TickCount64+6000);
        return true;
    }

    private long preparingThroneUntil;

    private void TickStory(NetNode n)
    {
        long now=Environment.TickCount64;
        if(pendingSceneLevel!=null && pendingSceneLevel!=me?._level){pendingScene=null;pendingSceneLevel=null;}
        if (sceneArea.Length>0 && sceneArea!=Area)
        {
            pendingScene=null;
            throneShieldDeadline=0;
            activeScene=skipPending=sceneArea="";
            sceneExpires=0;
        }
        if (throneShieldDeadline != 0)
        {
            if (Area != "Throne" || now > throneShieldDeadline)
            {
                throneShieldDeadline = 0;
            }
            else if (!IsRemoteKingTransitionActive && me != null && me._level?.entities is {} throneEnts)
            {
                for (int ti = 0; ti < throneEnts.length; ti++)
                {
                    if (throneEnts.getDyn(ti) is Throne tSeat && !tSeat.destroyed)
                    {
                        // A peer can finish the boss outro before the local
                        // fight flag is cleared. Don't consume the event yet.
                        if (tSeat.inBossBattle()) break;
                        throneShieldDeadline = 0;
                        if (!tSeat.kingIsDead() && !tSeat.canBeActivated(me))
                        {
                            replayingThroneShield = true;
                            try
                            {
                                tSeat.loseShield();
                                Logger.Information("[Together] Applied remote Throne shield break");
                            }
                            catch (Exception ex) { Logger.Warning(ex, "[Together] Failed applying remote Throne shield break"); }
                            finally { replayingThroneShield = false; }
                        }
                        break;
                    }
                }
            }
        }
        if (pendingCollectorLastHit is {} clh && (now>clh.Until || clh.Map!=Area))
            pendingCollectorLastHit=null;
        var cine=me?._level?.game?.curCine;
        TickBossRelay(n,cine,now);
        TickPendingBossPull(n);
        if (me == null || me.destroyed || me._level == null) return;
        if (pendingCollectorLastHit is {} activeClh && Area=="Observatory" && !IsRemoteKingTransitionActive)
        {
            if (cine is dc.cine.coll.EndCollectorPreSmash or dc.cine.coll.SmashCinem or dc.cine.coll.EndCollectorPostSmash or dc.cine.coll.EndCollectorPostSmashKS)
            {
                pendingCollectorLastHit=null;
            }
            else if (cine==null || cine.destroyed)
            {
                var collector = me._level.boss as dc.en.mob.boss.Collector;
                if (collector==null || collector.destroyed)
                {
                    var ents = me._level.entities;
                    for (int idx=0; ents!=null && idx<ents.length; idx++)
                    {
                        if (ents.getDyn(idx) is dc.en.mob.boss.Collector c && !c.destroyed) { collector=c; break; }
                    }
                }
                if (collector!=null && !collector.destroyed)
                {
                    pendingCollectorLastHit=null;
                    AuthorizeBossOutro();
                    if (activeClh.HostHasKingSkin)
                    {
                        try
                        {
                            if (!me.hasSkin("king".AsHaxeString(), null))
                                me.applySkin("KingDefault".AsHaxeString());
                        }
                        catch (Exception ex) { Logger.Warning(ex, "[Together] Failed aligning King skin for Collector ending"); }
                    }
                    replayingCollectorLastHit=true;
                    try
                    {
                        if (collector.life <= 0) collector.life = 1;
                        collector.onLastHit();
                        Logger.Information("[Together] Collector last hit replayed map=Observatory kingSkin={King}", activeClh.HostHasKingSkin);
                    }
                    finally { replayingCollectorLastHit=false; }
                    return;
                }
            }
        }
        if(cine==null || cine.destroyed){acceleratedStory=null;ResumeAreaStory(n,now);}
        else AdvanceRoomStory(n,cine,now);
        if (skipPending.Length>0 && now>skipUntil) skipPending="";
        if (cine!=null && CanShareSkip(cine) && !Narrative(cine) && SkipKey(cine)==skipPending && cine.cm!=null)
        {
            skipPending="";
            replayingScene=true;
            try
            {
                cine.cm.skip();
                Logger.Information("[Together] Story skip serial={Serial}",sceneReceived);
            }
            finally { replayingScene=false; }
        }
        if (pendingScene is not {} request) return;
        if(dc.ui.ModalPopUp.Class.ME!=null || cine is {destroyed:false} && !IsModFakeDeathCine(cine))
        {
            pendingScene=(request.Key,request.Action,request.Step,now+6000);
            return;
        }
        if (now>request.Until) { pendingScene=null; return; }
        bool isThroneEndingRequest = Area == "Throne" &&
            (request.Key.StartsWith("Throne:", StringComparison.Ordinal) ||
             request.Key.StartsWith("HomonFountain:", StringComparison.Ordinal));
        if (_localFakeDead && request.Action!="boss" && !isThroneEndingRequest) return;
        if (_localFakeDead && isThroneEndingRequest)
        {
            // Host/peer fell during Hand of the King while teammate finished the fight and
            // shattered the King's shield. Auto-revive cleanly so the ending cinematic runs on all peers.
            ReviveLocalPlayer(n);
        }
        var list=me._level.entities;
        for (int i=0;list!=null && i<list.length;i++)
        {
            if (list.getDyn(i) is not dc.Entity e || e.destroyed) continue;
            if (request.Action=="boss")
            {
                if (e is not HiddenTrigger boss || boss.used || SceneKey(boss)!=request.Key) continue;
                pendingScene=null;
                if (n.IsHost && (Area=="BossRushZone" || !IsBossCineCompleted(Area)))
                {
                    me.setPosCase(boss.cx,boss.cy,null,null);
                    var land=me._level;
                    var eventId=boss.genericEventId?.ToString()??"";
                    boss.trigger(me);
                    if(!boss.used && !GameHasAnyCinematic(land.game) && !IsBossCineCompleted(Area) &&
                       land.boss is {destroyed:false,life:>0} live && live._level==land &&
                       eventId is "roomBehemoth" or "roomBerserk" or "roomDeath" or "roomBeholder" or "roomGiant" or "roomGardenerBoss" or "roomQueen" &&
                       TryCreateBossCinematicDirectly(land,me,eventId,null,null,null,null,null,null) &&
                       IsBossIntroCinematic(land.game.curCine))
                    {
                        boss.used=true;
                        DetectAndSendBossCine();
                    }
                    if(boss.used && arenaRequest is {} entrant && entrant.Level==land && entrant.Key==request.Key &&
                       entrant.Until>=now && entrant.Lease>0 && n.CombatPlayerLease(entrant.Peer)==entrant.Lease)
                        openingArena=(land,entrant.Peer,entrant.Lease,now+6500);
                    arenaRequest=null;
                    Logger.Information("[Together] Guest arena request {Event} used={Used} scene={Scene} busy={Busy} completed={Done}",
                        eventId,boss.used,land.game.curCine?.GetType().Name,land.game.hasCinematic(),IsBossCineCompleted(Area));
                }
                return;
            }
            if (SceneKey(e)!=request.Key) continue;
            bool sharedGreeting=request.Action=="greet" && e is (dc.en.inter.npc.Collector or CollectorIntern or CollectorShanoa or
                ScoringGuy or TrainingKnight or TrainingKnightBoss or BossRushNPC);
            if (!sharedGreeting && e is not (ShovelCampFire or BloodFountain or Examinable or Throne or HomonFountain or dc.en.mob.MariaCat or Knight or GlitchedKnight or CryptDemon or RichterNpc or PlagueDoctor or AlucardNpc or TickPriest or SewerCreature or Fisherfish or Maria or TailorDaughter or GuillainMimic or Docker or GuillainLibrarian or PiggyBankKid)
                && !(e is HiddenTrigger t && !t.used && SharedTrigger(t))) continue;
            if (request.Action=="trigger" && e is not HiddenTrigger || request.Action=="greet" && e is not Npc ||
                request.Action=="homunculus" && e is not Throne ||
                request.Action=="use" && e is not (Npc or ShovelCampFire or BloodFountain or Examinable or Throne or HomonFountain or dc.en.mob.MariaCat)) continue;
            dc.en.Homunculus? head=null;
            if (e is HomonFountain fountain)
            {
                if (Area!="Throne") return;
                for (int j=0;j<list.length;j++)
                    if (list.getDyn(j) is dc.en.Homunculus h && !h.destroyed && fountain.canBeActivatedByHomunculus(h))
                    {
                        head=h;
                        break;
                    }
                if (head==null) return;
            }
            if (e is Throne seat)
            {
                if (Area!="Throne" || seat.inBossBattle() || seat.kingIsDead()) return;
                if (now<preparingThroneUntil) return;
                me.setPosCase(seat.cx,seat.cy,null,null);
                if (!seat.canBeActivated(me))
                {
                    if (preparingThroneUntil==0)
                    {
                        seat.loseShield();
                        preparingThroneUntil=now+650;
                    }
                    return;
                }
                preparingThroneUntil=0;
                if (request.Action=="homunculus")
                {
                    for (int j=0;j<list.length;j++)
                        if (list.getDyn(j) is dc.en.Homunculus h && !h.destroyed)
                        {
                            head=h;
                            break;
                        }
                    if (head==null)
                    {
                        try
                        {
                            var spawned = new dc.en.Homunculus(me._level, seat.cx, seat.cy, false, false, null);
                            spawned.init();
                            head = spawned;
                        }
                        catch (Exception ex) { Logger.Warning(ex, "[Together] Failed spawning Homunculus for Throne possession"); }
                    }
                    if (head!=null && head.attachedToHero)
                    {
                        try { head.detachFromHero(); } catch { }
                    }
                    if (head==null || !seat.canBeActivatedByHomunculus(head)) return;
                }
            }
            pendingScene=null;
            if (n.IsHost && request.Step==null && !AllowStory(e,request.Action)) return;
            if(e is Npc storyNpc && request.Step is int step && step>=0)storyNpc.progress=step;
            replayingScene=true;
            try
            {
                if (e is HomonFountain tap && head!=null)
                {
                    head.setPosCase(tap.cx,tap.cy,null,null);
                    tap.onActivateHomunculus(head);
                }
                else if (e is Throne throneHom && request.Action=="homunculus" && head!=null)
                {
                    head.setPosCase(throneHom.cx,throneHom.cy,null,null);
                    throneHom.onActivateHomunculus(head);
                }
                else if (e is Throne throne)
                    throne.onActivate(me,false);
                else if (e is HiddenTrigger hidden) hidden.trigger(me);
                else if (e is BloodFountain blood)
                {
                    if(!blood.bloodFlowActive)blood.triggerFountainCine();
                }
                else if (e is dc.en.mob.MariaCat cat) cat.onActivate(me,false);
                else if (request.Action=="greet" && e is Npc npc) npc.onGreet(me);
                else if (e is dc.en.Interactive interaction) interaction.onActivate(me,false);
                Logger.Information("[Together] Story replay serial={Serial} key={Key} action={Action}",sceneReceived,request.Key,request.Action);
            }
            finally { replayingScene=false; }
            return;
        }
    }
}
