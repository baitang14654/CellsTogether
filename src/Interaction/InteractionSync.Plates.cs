using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.button;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    private readonly Dictionary<dc.en.deco.BossRushTierHotel,BossRushTierButton> _rushTierSelections=new();

    private void Hook_RushTier_success(Hook_BossRushTierButton.orig_onActivationSuccess orig,BossRushTierButton self,Hero actor)
    {
        orig(self,actor); // Original actor alone receives original personal pick effect (f2011).
        if(_applyingRemotePressurePlateEvents || actor!=ModEntry.me || self?.tierHotel==null ||
            !self.isActivated() || !self.tierHotel.activated)return;
        var tier=self.tier?.ToString();
        if(!InterActivatorAddress.IsTier(tier))return;
        _rushTierSelections[self.tierHotel]=self;
        TrySendActivatorEvent(self,InterActivatorKind.RushTier,tier!);
    }

    private void Hook_PressurePlate_trigger(Hook_PressurePlate.orig_trigger orig, PressurePlate self, Entity by)
    {
        orig(self, by);
#if TOGETHER_QA
        ModEntry.Qa660NativePlate(self,by,_applyingRemotePressurePlateEvents);
#endif
        TrySendPressurePlateEvent(self);
    }

    /// <summary>
    /// Detects Button/ATSwitch activation without relying on generated Hook_Button or Hook_ATSwitch
    /// classes, which are absent from some GameProxy versions. Only rising activation edges are
    /// transmitted, so initial already-open fixtures and steady one-shot buttons do not spam events.
    /// </summary>
    private void PollLocalButtonActivations(Level? level)
    {
        if (level == null || _applyingRemotePressurePlateEvents)
            return;

        var cache = GetInteractionCache(level);
        bool replaced = PollLocalButtonCandidates(level, cache.Buttons);
        replaced |= PollLocalButtonCandidates(level, cache.TriggerButtons);
        if (replaced)
        {
            // A despawn and a spawn can leave both list lengths unchanged. Establish
            // the replacement's baseline now, before the next genuine rising edge.
            RebuildInteractionCache(level);
            PollLocalButtonCandidates(level, cache.Buttons);
            PollLocalButtonCandidates(level, cache.TriggerButtons);
        }
    }

    private bool PollLocalButtonCandidates(Level level, IReadOnlyList<Button> buttons)
    {
        bool replaced = false;
        for (var i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            if (button == null || button is BossRushTierButton)
                continue;

            // Inline try/catch instead of SafeRead(lambda): the lambda captured `button`, so every
            // poll of every button allocated a closure + delegate per frame.
            bool isActivated;
            try
            {
                if (button.destroyed || !ModEntry.SameNativeProxy(button._level,level))
                {
                    replaced |= _buttonActivationState.Remove(button);
                    continue;
                }
                isActivated = button.isActivated();
            }
            catch
            {
                // Missing a sample is not evidence of a release.
                continue;
            }

            if (!_buttonActivationState.TryGetValue(button, out var wasActivated))
            {
                // Establish a baseline. A button that was already active when the level became ready
                // must not be replayed as a fresh local press.
                _buttonActivationState[button] = isActivated;
                continue;
            }

            _buttonActivationState[button] = isActivated;
            if (!wasActivated && isActivated)
                TrySendActivatorEvent(button,InterActivatorKind.Button);
        }
        return replaced;
    }

    private void TrySendPressurePlateEvent(PressurePlate self) => TrySendActivatorEvent(self,InterActivatorKind.Plate);

    private void TrySendActivatorEvent(Entity self,InterActivatorKind kind,string tier="")
    {
        if(_applyingRemotePressurePlateEvents || !IsNetReadyForSend(LobbySession.NetRef))return;
        PublishActivator(LobbySession.NetRef!,self,GetCurrentInteractionLevelId(),kind,tier);
    }

    private void PublishActivator(NetNode net,Entity self,string levelId,InterActivatorKind kind,string tier="")
    {
        TrySendInteractEvent(self,(x,y)=>net.SendInterPressurePlate(net.id,x,y,
            ++_nextPressurePlateSequence,levelId,kind,tier),kind.ToString());
    }

    private BossRushTierButton? CurrentRushChoice(BossRushTierButton candidate)
    {
        var hotel=candidate.tierHotel;
        if(hotel==null || !hotel.activated)return null;
        if(_rushTierSelections.TryGetValue(hotel,out var known) && known!=null && known.tierHotel==hotel)return known;
        // A cold-joined native Boss Rush already restores mainTier in Hotel.initGfx.
        // In a different mode we have no equivalent witness; three set bits aren't a choice.
        var game=candidate._level?.game;
        if(game==null || !game.isBossRush() || game.bossRush==null)return null;
        var tier=game.bossRush.mainTier?.ToString();
        if(!InterActivatorAddress.IsTier(tier))return null;
        var choice=tier switch{"Brutality"=>hotel.brutalityButton,"Tactic"=>hotel.tacticButton,
            "Survival"=>hotel.survivalButton,_=>null};
        return choice!=null && !choice.destroyed && ModEntry.SameNativeProxy(choice._level,candidate._level) &&
            choice.tier?.ToString()==tier && choice.isActivated()?choice:null;
    }

    private Entity? ResolveActivator(Level level,InterPressurePlateEvent ev,ref bool refreshMissing,bool refresh=true)
    {
        var cache=GetInteractionCache(level);
        bool stale=false;
        Entity? best=null;
        InterActivatorKind bestKind=InterActivatorKind.Legacy;
        int candidates=0;
        bool tied=false;
        double bestSq=PlatePosTolerance*PlatePosTolerance;
        void Consider(Entity e, InterActivatorKind actual)
        {
            if(e==null || e.destroyed || !ModEntry.SameNativeProxy(e._level,level)){stale=true;return;}
            if(ev.Kind!=InterActivatorKind.Legacy && ev.Kind!=actual)return;
            if(ev.Kind==InterActivatorKind.RushTier && (e as BossRushTierButton)?.tier?.ToString()!=ev.Tier)return;
            var (ex,ey)=GetEntityPixelPos(e);
            var dx=ex-ev.X;var dy=ey-ev.Y;var ds=dx*dx+dy*dy;
            if(!double.IsFinite(ds) || ds>=PlatePosTolerance*PlatePosTolerance)return;
            candidates|=1<<(int)actual;
            if(ds<bestSq){bestSq=ds;best=e;bestKind=actual;tied=false;}
            else if(ds==bestSq && best!=null && best!=e && ((HaxeProxyBase)best).HashlinkPointer!=((HaxeProxyBase)e).HashlinkPointer)tied=true;
        }
        void Buttons(IReadOnlyList<Button> buttons)
        {
            foreach(var b in buttons)
                if(b!=null) Consider(b,b is BossRushTierButton?InterActivatorKind.RushTier:InterActivatorKind.Button);
        }
        if(ev.Kind is InterActivatorKind.Plate or InterActivatorKind.Legacy)
            foreach(var p in cache.PressurePlates)Consider(p,InterActivatorKind.Plate);
        if(ev.Kind!=InterActivatorKind.Plate){Buttons(cache.Buttons);Buttons(cache.TriggerButtons);}
        if(refresh && (stale || best==null && refreshMissing))
        {
            // A newly created plate may replace an unrelated entity with no
            // change in list lengths. Retry a miss once per batch. A stale
            // candidate can also hide a new plate or break a real tie.
            refreshMissing=false;
            RebuildInteractionCache(level);
            return ResolveActivator(level,ev,ref refreshMissing,false);
        }
        bool mixed=(candidates&(candidates-1))!=0;
        return !tied && best!=null && InterActivatorAddress.MayProject(ev.Kind,bestKind,mixed)?best:null;
    }

    private void ApplyRushChoice(NetNode net,BossRushTierButton button,InterPressurePlateEvent ev)
    {
        if(!net.IsHost && ev.UserId!=1)return; // No client-to-client speculative tier changes.
        var hotel=button.tierHotel;var game=button._level?.game;
        if(hotel==null || game==null || button.tier==null)return;
        var known=CurrentRushChoice(button);
        if(net.IsHost && known!=null && known!=button)
        {
            PublishActivator(net,known,ev.LevelId,InterActivatorKind.RushTier,known.tier.ToString());
            return;
        }
        if(known==button)return;
        // f22406 originally latches this button; f22419 then latches the two siblings
        // through f22389 and writes the mode's choice. The remaining f2011 belongs
        // exclusively to the person who actually pressed: do not call it on our hero.
        button.setActivated();
        hotel.setActivated(button.tier,Ref<bool>.Null);
        if(game.isBossRush() && game.bossRush!=null)game.bossRush.mainTier=button.tier;
        if(!button.isActivated() || !hotel.activated)return;
        _rushTierSelections[hotel]=button;
        if(net.IsHost)PublishActivator(net,button,ev.LevelId,InterActivatorKind.RushTier,ev.Tier);
    }

    // #8026 and #8028 branch on the concrete triggerer's type. Passing
    // the receiving Hero makes #7969/#7970 seize *their* controls, even
    // across the room. Use the linked mechanism as environmental source:
    // native plate, warning, chain and weight, no pull on this machine.
    private readonly HashSet<PulleyAttachPoint> _waitingPulleys=new();

    private static bool ProjectPulley(Level level,PulleyAttachPoint plate)
    {
        if(plate.destroyed || !ModEntry.SameNativeProxy(plate._level,level) || !plate.active ||
           plate.linkedTrap is not {destroyed:false,triggered:false} trap || !ModEntry.SameNativeProxy(trap._level,level))
            return true;
        // #7968 creates the ball with initGfx. #7970 assumes it exists.
        if(!trap.initialized || trap.ball==null || plate.spr==null || trap.triggerPlate==null)return false;
        if(!trap.ball.destroyed && ModEntry.SameNativeProxy(trap.triggerPlate,plate))plate.trigger(trap);
        return true;
    }

    private void FlushPulleys(Level? level)
    {
        if(_waitingPulleys.Count==0 || level==null)return;
        _applyingRemotePressurePlateEvents=true;
        try
        {
            _waitingPulleys.RemoveWhere(plate=>
            {
                try{return ProjectPulley(level,plate);}
                catch(Exception ex)
                {
                    _log.Warning(ex,"[InteractionSync] Delayed pulley activation failed");
                    return true;
                }
            });
        }
        finally{_applyingRemotePressurePlateEvents=false;}
    }

    private void ApplyRemotePressurePlateEvents(List<InterPressurePlateEvent> events)
    {
        var level = ModEntry.me?._level;
        if (level?.entities == null || events == null || events.Count == 0)
            return;

        var localHeroTyped = ModEntry.me;
        var localHero = localHeroTyped as Entity;
        var localId = LobbySession.NetRef?.id ?? 0;
        if (localHero == null || localHeroTyped == null)
            return;

        _applyingRemotePressurePlateEvents = true;
        try
        {
            RunWithSuppressedRemoteCurse(() =>
            {
                bool refreshMissing=true;
                foreach (var ev in events)
                {
                    if (ev.UserId > 0 && ev.UserId == localId)
                        continue;
                    if (!IsInteractionEventForCurrentLevel(ev.LevelId))
                        continue;

                    var activator=ResolveActivator(level,ev,ref refreshMissing);
                    // A Temple switch cannot notify its map until the manager exists.
                    // Keep the sequence available for a retry during level construction.
                    if(activator==null || activator is ATSwitch && level.atManager==null)continue;

                    if (ev.Sequence > 0 && ev.UserId > 0)
                    {
                        var key = (activator, ev.UserId);
                        var serial=new InteractionSequence(ev.Connection,ev.Sequence);
                        if(!serial.Follows(LobbySession.NetRef?.InteractionLease(ev.UserId)??0,
                            _pressurePlateLastAppliedSequence.GetValueOrDefault(key)))continue;
                        _pressurePlateLastAppliedSequence[key]=serial;
                    }

                    try
                    {
                        if(activator is PressurePlate plate)
                        {
                            // A scoped, sequenced physical activation is already de-duplicated.
                            // A legacy packet has weaker identity. Keep its old timing guard only.
                            if(ev.Kind==InterActivatorKind.Legacy)
                            {
                                var now=System.Environment.TickCount64;
                                if(_lastRemotePlateTriggerTickMs.TryGetValue(plate,out var last) &&
                                   now-last<RemotePlateRetriggerGuardMs)continue;
                                _lastRemotePlateTriggerTickMs[plate]=now;
                            }
                            if(plate is PulleyAttachPoint rope)
                            {
                                if(!ProjectPulley(level,rope))_waitingPulleys.Add(rope);
                            }
                            else plate.trigger(localHero);
                        }
                        else if(activator is BossRushTierButton rush && LobbySession.NetRef is {} net)
                        {
                            ApplyRushChoice(net,rush,ev);
                        }
                        else if(activator is Button button && !button.isActivated())
                        {
                            if(button is not ATSwitch && button.GetType()!=typeof(Button))continue;
                            // f22406 invokes slot 131 BEFORE slot 130: latch + change native
                            // sprite/glow first (f22405/25101), then notify the map manager
                            // and minimap (f25102). f22404 alone is literally a return.
                            button.setActivated();
                            button.onActivationSuccess(localHeroTyped);
                            _buttonActivationState[button]=button.isActivated();
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warning(ex, "[InteractionSync] Apply activator event failed x={X} y={Y}", ev.X, ev.Y);
                    }
                }
            });
        }
        finally
        {
            _applyingRemotePressurePlateEvents = false;
        }
    }

}
