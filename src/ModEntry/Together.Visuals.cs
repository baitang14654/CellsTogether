using dc;
using Math = System.Math;
using dc.en;
using dc.en.gr;
using dc.en.active;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using dc.libs.heaps.slib;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class LocalVisual(int id, string icon)
    {
        public readonly int Id = id;
        public string Icon = icon;
        public List<LocalVisual>? Parts;
        public CoopVisual? Last;
        public int ReflectedKind;
        public string Scope="";
        public long Sent,RetainUntil;
    }

    private sealed class RemoteVisual
    {
        public dc.h2d.Object? Image;
        public int Layer;
        public CoopVisual State;
        public (int Left,int Top)? Lift;
        public bool InStory;
        public PeerPose? Pose;
        public long Updated,EndAt;
        public int ReflectedKind;
        public string Scope="";
        public dc.h2d.Graphics? ReflectFx;
        public void Remove()
        {
            Image?.remove();
            ReflectFx?.remove();
            Image=null;
            ReflectFx=null;
        }
        private int fromX,fromY;
        public int PreviousX=>fromX;
        public int PreviousY=>fromY;
        private long duration;
        private double velocityX,velocityY;
        private bool fast;
        public void PushAuthoritativeShot(CoopVisual next,long now,double dx,double dy)
        {
            Push(next,now);
            velocityX=dx*24.0*60.0/1000.0;
            velocityY=dy*24.0*60.0/1000.0;
            duration=0;
            fast=true;
        }
        public void Push(CoopVisual next,long now)
        {
            fromX=State.X;
            fromY=State.Y;
            duration=Updated==0 || now-Updated>150 ? 0 : Math.Clamp(now-Updated,0,70);
            // Attachment belongs to the latest sample, not the held attack animation.
            Lift=next.Id==0 && next.Icon=="lift" ? (next.X,next.Y) : null;
            InStory=next.Id==0 && next.Icon=="story";
            State=next.Id==0 && !string.IsNullOrEmpty(next.Group) ? (Pose??=new()).Push(next,now) : next;
            Updated=now;
        }
        public (double X,double Y) Position(long now)
        {
            if(fast)
            {
                double lead=Math.Clamp(now-Updated,0,38);
                return (State.X+velocityX*lead,State.Y+velocityY*lead);
            }
            double t=duration==0 ? 1 : Math.Clamp((now-Updated)/(double)duration,0,1);
            return (fromX+(State.X-fromX)*t,fromY+(State.Y-fromY)*t);
        }
    }

    private readonly Dictionary<Entity,LocalVisual> devices = [];
    private readonly HashSet<Entity> registeredShots = [];
    private readonly Dictionary<(int Peer,int Id),RemoteVisual> displays = [];
    private LocalVisual body = new(0,"");
    private int deviceSequence;
    private long nextVisualFrame;
    private readonly Dictionary<int,PeerMovement> movement = [];
    private readonly HashSet<int> receivedPose = [];

    private void ForgetPeerBody(int peer)
    {
        if (displays.Remove((peer,0),out var previous)) previous.Remove();
        receivedPose.Remove(peer);
        movement.Remove(peer);
    }

    private void TrackPeerMovement(int peer,double x,double y)
    {
        if (!movement.TryGetValue(peer,out var motion)) movement[peer] = motion = new();
        motion.Observe(x,y,Environment.TickCount64);
    }

    internal void ApplyPeerFrame(GhostKing ghost)
    {
        if (IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked || me == null || ghost.destroyed) return;
        try
        {
            var slot = FindGhostSlot(ghost);
            if (slot < 0 || _pendingClientDisposeTicks.ContainsKey(slot) || SilentGhost(ghost)) return;
            int peer = clientIds[slot];
            if (peer <= 0 || _remoteDowned.ContainsKey(peer) || !SameNativeProxy(ghost._level,me._level) ||
                ghost.spr == null || ghost.spr.destroyed || ghost.spr.lib == null || SameNativeProxy(ghost.spr,me.spr)) return;
            var now = Environment.TickCount64;
            var current = ghost.spr.groupName?.ToString() ?? "";
            // Render can run between a level change and the next visual cleanup.
            displays.TryGetValue((peer,0),out var v);
            if (v!=null && v.Scope!=CurrentWorldScope) return;
            var valid = v!=null && now - v.Updated < 750;
            if (valid && !ghost.isOutOfGame && me._level.game?.curCine == null)
            {
                if (!ghost.visible) ghost.visible=true;
                if (!ghost.spr.visible) ghost.spr.visible=true;
                if (ghost.spr.alpha<=0.01) ghost.spr.alpha=1;
            }
            if(valid && v!.Pose is {} pose)v.State=pose.Select(now);
            var raw = valid ? v!.State.Group : current;
            // KingSkin integrates its own vertical acceleration between network updates.
            // Align the sprite's foot point to the sender, without moving local physics.
            if (valid && movement.ContainsKey(peer) && double.IsFinite(rLastY[slot]))
                ghost.spr.y = v!.Lift is {} lift && now - v.Updated <= 500
                    ? Interaction.InteractionSync.RiderDisplayY(me,lift.Left,lift.Top,rLastX[slot],rLastY[slot])
                    : rLastY[slot];
            movement.TryGetValue(peer,out var motion);
            if (!valid && !TogetherCombat.AirPose(raw) && !receivedPose.Contains(peer) &&
                (motion?.Walking(now)!=true || ghost.isOutOfGame || me._level.game?.curCine!=null || IsInMenu(peer)))return;
            var group = motion?.Resolve(valid ? raw : "jump",now) ?? raw;
            if (!valid && group=="jump") return;
            var name = group.AsHaxeString();
            var lib = ghost.spr.lib;
            if (lib.groups?.get(name) is not LibGroup frames || frames.frames == null || frames.frames.length == 0)
            {
                // Unavailable animation groups must not leave KingSkin on its spawn frame.
                name = "idle".AsHaxeString();
                if (lib.groups?.get(name) is not LibGroup idle || idle.frames == null || idle.frames.length == 0) return;
                frames = idle;
            }
            int count = frames.frames.length;
            int frame = valid && group == raw ? Math.Clamp(v!.State.Frame,0,count-1) : (int)(now/80%count);
            // KingSkin runs its own animation controller even while standing at a
            // network position. Stop the old track before setting the authoritative frame.
            if (ghost.spr._animManager is {} anim)
            {
                if(SameNativeProxy(anim,me.spr?._animManager))return;
                if(!anim.suspended)anim.suspend();
            }
            var stop=true;
            if (!receivedPose.Contains(peer) || ghost.spr.groupName?.ToString()!=name.ToString())
                ghost.spr.set(lib,name,Ref<int>.From(ref frame),Ref<bool>.From(ref stop));
            else if (ghost.spr.frame!=frame) ghost.spr.setFrame(frame);
#if TOGETHER_QA
            if(valid && ghost.spr.visible && ghost.spr.alpha>0 && ghost.spr.parent!=null)
                QaBladeFrame("apply",peer,ghost.spr.groupName?.ToString()??"");
#endif
            if (receivedPose.Add(peer)) Logger.Information("[Together] Peer {Peer} body={Source} applied={Group} frames={Count}",peer,raw,name.ToString(),count);
        }
        catch (Exception ex) { Logger.Debug(ex,"[Together] Skipped invalid peer pose"); }
    }

    private void ConfirmPeerFrames()
    {
        if(IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked || me?._level==null)return;
        for(int i=0;i<clients.Length;i++)
        {
            var peer=clientIds[i];
            if(_pendingClientDisposeTicks.ContainsKey(i) || !displays.TryGetValue((peer,0),out var view) ||
                view.Pose is not {NeedsDraw:true} pose ||
                !receivedPose.Contains(peer) || _remoteDowned.ContainsKey(peer))continue;
            try
            {
                if(view.Scope!=CurrentWorldScope || Environment.TickCount64-view.Updated>=750 ||
                   clients[i] is not {destroyed:false,visible:true,spr:{destroyed:false,visible:true,alpha:>0,parent:not null} spr} ghost ||
                    !SameNativeProxy(ghost._level,me._level) || SameNativeProxy(spr,me.spr) ||
                    spr.groupName?.ToString()!=view.State.Group)continue;
                pose.Presented(view.State);
#if TOGETHER_QA
                QaRenderedPose(peer,view.State.Group,view.Updated);
#endif
            }
            catch(Exception e) { Logger.Debug(e,"[Together] Could not observe rendered body for {Peer}",peer); }
        }
    }

    private void TrackThrown(Entity entity,string icon = "")
    {
        if (entity == null || IsLocalShotOwner(entity) || _net?.IsAlive != true || devices.Count >= 48) return;
        if (!devices.TryGetValue(entity,out var visual)) devices.Add(entity,new(++deviceSequence,icon));
        else if (visual.Icon.Length==0 && icon.Length>0) visual.Icon=icon;
    }

    private void CheckLaunch(Grenade obj)
    {
        if (obj is RepeledGrenade || _net?.IsAlive!=true || me==null) return;
        if (obj is GrenadeSkill || IsLocalShotOwner(obj.parent)) TrackThrown(obj);
        else TrackHostileShot(obj,obj.parent,2);
    }

    private void InstallVisuals()
    {
        InstallBossFx();
        InstallDeathSickles();
        // Boot.update may finish before the view performs a final interpolation.
        // The remote body uses network frames, never KingSkin's airborne state machine.
        // Both sprite overrides bracket the same original Boot.render.
        // Use one managed handler instead of a second delegate adapter.
        Hook_Boot.render += (orig,boot,engine) =>
        {
            try { DrawTogether(orig,boot,engine); }
            finally { Mobs.MobsSynchronization.MobsSynchronization.FinishRelayFrame(); }
        };

        void DrawTogether(Hook_Boot.orig_render orig,dc.Boot boot,dc.h3d.Engine engine)
        {
            var inForceRender = false;
            var hidGrenades = false;
            try { inForceRender = dc.Boot.Class.isInForceRender; } catch { }
            NoteBootForceRender(inForceRender);
            MarkPassageStage(inForceRender ? "boot:forceRender-enter" : "boot:render-enter");
            try
            {
                if (!inForceRender && _net?.IsAlive==true && !IsRemoteKingTransitionActive && receivedPose.Count>0)
                    for (int i=0;i<clients.Length;i++)
                        if (clients[i] is {} ghost && receivedPose.Contains(clientIds[i]) && !ghost.destroyed)
                            ApplyPeerFrame(ghost);
#if TOGETHER_QA
                if (!inForceRender) Qa645BeforeRender();
#endif
                HideUnconfirmedGrenadeArt();
                hidGrenades = true;
                orig(boot,engine);
                if(!inForceRender && receivedPose.Count>0 && _net?.IsAlive==true)ConfirmPeerFrames();
#if TOGETHER_QA
                if (!inForceRender) { QaTierDrawn(); Qa645AfterRender(); }
#endif
            }
            finally
            {
#if TOGETHER_QA
                if (!inForceRender) Qa645RestoreDraw();
#endif
                if (hidGrenades) RestoreUnconfirmedGrenadeArt();
                NoteBootForceRender(false);
                MarkPassageStage(inForceRender ? "boot:forceRender-done" : "boot:render-done");
            }
        }
        Hook_Grenade.throwClassic += (orig,obj,flag) => { orig(obj,flag); CheckLaunch(obj); };
        Hook_Grenade.throwFree += (orig,obj,x,y) => { orig(obj,x,y); CheckLaunch(obj); };
        Hook_Grenade.throwUsingFakePhysics += (orig,obj,x,y) => { orig(obj,x,y); CheckLaunch(obj); };
        Hook__GrenadeSkill.__constructor__ += (orig,obj,hero,item) =>
        {
            orig(obj,hero,item);
            if (SameNativeProxy(hero,me)) TrackThrown(obj,item?._itemData?.icon?.ToString() ?? "");
        };
        Hook__Active.__constructor__ += (orig,obj,hero,x,y,item) =>
        {
            orig(obj,hero,x,y,item);
            if (SameNativeProxy(hero,me) && _net?.IsAlive == true && devices.Count < 48)
                TrackThrown(obj,item?._itemData?.icon?.ToString() ?? "");
        };
        dc.en.Hook__Rod.__constructor__+=(orig,obj,l,x,y,power,last)=>
        {
            orig(obj,l,x,y,power,last);
            if(SameNativeProxy(power?.owner,me))TrackThrown(obj);
        };
        dc.en.inter.door.Hook__EtheralDoor.__constructor__+=(orig,obj,l,x,y,xr,item)=>
        {
            orig(obj,l,x,y,xr,item);
            if(item!=null && me?.inventory?.isEquiped(item)==true)TrackThrown(obj);
        };
        dc.en.mob.Hook__Decoy.__constructor__+=(orig,obj,owner,grenade,item)=>
        {
            orig(obj,owner,grenade,item);
            if(SameNativeProxy(owner,me) || SameNativeProxy(grenade?.parent,me))TrackThrown(obj);
        };
        Hook__CaltropBase.__constructor__+=(orig,obj,h,x,y,data,power,count)=>
        {
            orig(obj,h,x,y,data,power,count);
            if(SameNativeProxy(h,me))TrackThrown(obj);
        };
        Hook__Grenade.__constructor__ += (orig,obj,source,power) =>
        {
            orig(obj,source,power);
            if (obj is RepeledGrenade) return;
            if (source != null && (IsLocalShotOwner(source) || devices.ContainsKey(source))) TrackThrown(obj);
            else TrackHostileShot(obj,source,2);
        };
    }

    private void ClearVisuals()
    {
        foreach (var view in displays.Values)
            try { view.Remove(); } catch { }
        foreach (var warning in guardWarnings.Values)
            try { warning.Marker.remove(); } catch { }
        guardWarnings.Clear();
        registeredShots.Clear();
        movement.Clear();
        receivedPose.Clear();
        displays.Clear();
        devices.Clear();
        body = new(0,"");
        nextVisualFrame = 0;
    }

    private static SpriteLib? SpriteLibrary(int code) => code switch
    {
        1 => Assets.Class.gameElements, 2 => Assets.Class.fxWeapon,
        3 => Assets.Class.common, 4 => Assets.Class.fx, 5 => Assets.Class.fxEnemy, _ => null
    };

    private static int LibraryId(SpriteLib? lib)
    {
        if (lib != null)
            for (var i=1;i<=5;i++) if (SameNativeProxy(lib,SpriteLibrary(i))) return i;
        return 0;
    }

    private static bool HasFrame(SpriteLib? lib,dc.String group,int frame) =>
        lib?.groups?.get(group) is LibGroup g && g.frames != null && frame >= 0 && frame < g.frames.length;

    private static int Pivot(double value)=>Math.Clamp((int)Math.Round(value*100),0,100);

    private static CoopVisual CaptureSprite(int id,string icon,HSprite spr,int layer,int x,int y)=>
        new(id,LibraryId(spr.lib),spr.groupName.ToString(),Math.Max(0,spr.frame),x,y,
            (int)(spr.scaleX*100),(int)(spr.scaleY*100),(int)((spr.rotation%Math.Tau)*1000),icon,
            Math.Clamp(layer,5,15),Pivot(spr.pivot?.centerFactorX??0.5),Pivot(spr.pivot?.centerFactorY??1));

    private static CoopVisual CaptureVisual(int id,string icon,Entity entity)
    {
        var spr = entity.spr;
        bool pose = id == 0;
        bool hasSprite = spr != null && !spr.destroyed && spr.groupName != null && spr.groupName.length > 0;
        if (pose && !hasSprite) return default;
        var group = hasSprite ? spr!.groupName!.ToString() : "flight";
        var x = (int)Math.Round((entity.cx+entity.xr)*24);
        var y = (int)Math.Round((entity.cy+entity.yr)*24);
        if (!pose && hasSprite && Math.Abs(spr!.x-x)<80 && Math.Abs(spr.y-y)<80)
        { x=(int)Math.Round(spr.x); y=(int)Math.Round(spr.y); }
        if(!pose && hasSprite)return CaptureSprite(id,"",spr!,entity.curLayer,x,y);
        return new CoopVisual(id,pose || !hasSprite ? 0 : LibraryId(spr!.lib),group,
            hasSprite ? Math.Max(0,spr!.frame) : 0,pose ? 0 : x,pose ? 0 : y,
            hasSprite ? (int)(spr!.scaleX*100) : 100,hasSprite ? (int)(spr!.scaleY*100) : 100,
            hasSprite ? (int)((spr!.rotation % Math.Tau)*1000) : 0,icon);
    }

    private static CoopVisual CaptureReflectedVisual(int id,Entity entity,CoopVisual? previous=null)
    {
        var current=CaptureVisual(id,"",entity);
        return current.Group=="flight" && previous is {Group:not "flight"} art
            ? art with {Id=id,X=current.X,Y=current.Y} : current;
    }

    private void PublishReflection(NetNode n,Entity entity,int kind,long now)
    {
        var scope=CurrentWorldScope;
        if (scope.Length==0 || kind is not (1 or 2) || devices.Count>=96) return;
        var state=new LocalVisual(++deviceSequence,kind==2?"reflectGrenade":"reflectArrow")
        {
            ReflectedKind=kind,Scope=scope,RetainUntil=now+145
        };
        devices[entity]=state;
        PublishVisual(n,state,entity,now);
    }

    private void SendVisual(NetNode net,LocalVisual state,CoopVisual image)
    {
        if(state.Scope.Length==0)return;
#if TOGETHER_QA
        if(image.Id==0)QaBladeFrame("send",net.id,image.Group);
#endif
        if (state.ReflectedKind<=0) net.SendTogether($"vis|{state.Scope}|{net.id}|{image.Wire}");
        else if (state.Scope.Length>0 && state.Scope==CurrentWorldScope)
            net.SendTogether($"rvis|{state.Scope}|{net.id}|{image.Wire}");
    }

    private static bool KeepReflectedVisual(LocalVisual state,long now) =>
        state.ReflectedKind>0 && now<state.RetainUntil;

    private void EndVisual(NetNode net,LocalVisual state)
    {
        if(state.Parts!=null)foreach(var part in state.Parts)EndVisual(net,part);
        if(state.Last!=null)SendVisual(net,state,new CoopVisual(state.Id,0,"",0,0,0,0,0,0,""));
        state.Last=null;
    }

    private void PublishParts(NetNode n,LocalVisual state,Entity entity,long now)
    {
        int index=0;
        void Part(HSprite? spr,int layer=8)
        {
            var parts=state.Parts??=[];
            if(index==parts.Count)parts.Add(new(++deviceSequence,""));
            var part=parts[index++];
            part.Scope=state.Scope;
            if(spr is not {destroyed:false,visible:true,alpha:>0,groupName:{length:>0},parent:not null})
            {
                EndVisual(n,part);
                return;
            }
            PublishFrame(n,part,CaptureSprite(part.Id,"",spr,layer,(int)Math.Round(spr.x),(int)Math.Round(spr.y)),now);
        }
        void ArrayParts(dc.hl.types.ArrayObj? list,int layer)
        {
            for(int i=0;list!=null && i<list.length && i<24;i++)Part(list.getDyn(i) as HSprite,layer);
        }
        switch(entity)
        {
            case StandardTurret t:Part(t.bow);ArrayParts(t.saws,8);break;
            case HorizontalTurret t:Part(t.bow0);Part(t.bow1);break;
            case HeavyTurret t:Part(t.bow0);Part(t.bow1);break;
            case Cannon t:Part(t.leftCannon,7);Part(t.rightCannon,7);break;
            case CeilTurret t:ArrayParts(t.links,10);ArrayParts(t.balloons,10);break;
            case GroundSaw t:ArrayParts(t.sawSprites,8);break;
        }
        if(state.Parts is {} list)while(index<list.Count)EndVisual(n,list[index++]);
    }

    private void PublishVisual(NetNode n,LocalVisual state,Entity entity,long now)
    {
        if(state.ReflectedKind==0 && state.Scope!=CurrentWorldScope)
        {
            EndVisual(n,state);
            state.Scope=CurrentWorldScope;
        }
        if(state.Scope.Length==0)return;
        if(entity is Active)
        {
            PublishParts(n,state,entity,now);
            if(entity.spr is not {destroyed:false,visible:true,alpha:>0})
            {
                if(state.Last!=null)SendVisual(n,state,new(state.Id,0,"",0,0,0,0,0,0,""));
                state.Last=null;
                return;
            }
        }
        var image=state.ReflectedKind>0 ? CaptureReflectedVisual(state.Id,entity,state.Last) :
            CaptureVisual(state.Id,state.Icon,entity);
        if (state.Id==0 && entity is Hero hero && image.Group!=null)
        {
            image=Interaction.InteractionSync.MarkLiftRider(hero,image);
            if (image.Icon.Length==0 && IsPersonalStory(hero._level?.game?.curCine))
                image=image with {Icon="story"};
        }
        if (state.ReflectedKind>0) image=image with {Icon=state.Icon};
        PublishFrame(n,state,image,now);
    }

    private void PublishFrame(NetNode n,LocalVisual state,CoopVisual image,long now)
    {
        if (image.Group==null) return;
        if (image == state.Last && now - state.Sent < 350) return;
        if (image.Group.Contains('|') || image.Icon.Contains('|')) return;
        SendVisual(n,state,image);
        state.Last = image;
        state.Sent = now;
    }

    // The room host may still own a sleeping side room. Relay only validated
    // pictures to its occupants. Never create those sprites on the main map.
    private void RelayParkedVisual(NetNode n,int sender,string[] p)
    {
        if (sender is <2 or >PartyLimits.MaxPlayers || assignments[sender] is not {Owner:1,Count:>=2} group ||
            group.Contains(1) || !ConfirmedSeatMember(n,group,sender) ||
            !CoopWorldScope.Matches(FingerprintScope(group.World),p[1]) ||
            !int.TryParse(p[2],out int author) || author!=sender || !CoopVisual.Read(p,out var frame)) return;
        for (int id=2;id<=PartyLimits.MaxPlayers;id++)
            if (id!=sender && group.Contains(id) && ConfirmedSeatMember(n,group,id))
                n.SendTogetherTo(id,$"{p[0]}|{p[1]}|{author}|{frame.Wire}");
    }

    private void ReceiveVisual(NetNode n,int sender,string[] p)
    {
        if (IsRemoteKingTransitionActive || !int.TryParse(p[2],out var peer) || peer is <1 or >PartyLimits.MaxPlayers ||
            peer == n.id || !CoopVisual.Read(p,out var image)) return;
        if (n.LocalSeat is {Delegated:true} seat)
        {
            if (sender != peer || !seat.Contains(peer)) return;
        }
        else if (n.IsHost ? peer != sender : sender != 1) return;
        if (p[0]=="rvis" && (image.Id<=0 || image.Group.Length>0 &&
            image.Icon is not ("reflectArrow" or "reflectGrenade"))) return;
        var key = (peer,image.Id);
        if (!displays.TryGetValue(key,out var view) && displays.Count >= 150) return;
        if (n.IsHost && NetNode.ConnectedClientCount > 1)
            n.SendTogether($"{p[0]}|{p[1]}|{peer}|{image.Wire}");
        if (image.Group.Length == 0)
        {
            if (view is {ReflectedKind:>0}) view.EndAt=Environment.TickCount64+85;
            else if (displays.Remove(key,out var removed)) removed.Remove();
            return;
        }
        // Relay to other recipients as usual. This observer must not resurrect
        // a pending swing over walkOut or carry it into the return animation.
        if (image.Id==0 && TryGetClientIndex(n.id,peer,out var slot) && _pendingClientDisposeTicks.ContainsKey(slot)) return;
        if(view!=null && view.Scope!=p[1]){view.Remove();view=null;}
        view ??= displays[key] = new();
        view.Scope=p[1];
        if (p[0]=="rvis")
        {
            view.ReflectedKind=image.Icon=="reflectArrow"?1:2;
            view.Scope=p[1];
        }
        view.EndAt=0;
#if TOGETHER_QA
        if (p[0]=="rvis" && Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="parry644")
            Logger.Information("[QA644][PARRY] Received reflected frame from={Peer} id={Id} group={Group} x={X} y={Y} old={Old}",peer,image.Id,image.Group,image.X,image.Y,view.State.X);
#endif
        view.Push(image,Environment.TickCount64);
#if TOGETHER_QA
        if(image.Id==0)QaBladeFrame("receive",peer,image.Group);
#endif
    }

    internal static void SetVisualFrame(HSprite sprite,SpriteLib lib,dc.String name,int frame)
    {
        if (!HasFrame(lib,name,frame)) return;
        if (sprite.groupName?.ToString() != name.ToString() || !SameNativeProxy(sprite.lib,lib))
        {
            bool stop = true;
            sprite.set(lib,name,Ref<int>.From(ref frame),Ref<bool>.From(ref stop));
        }
        else if (sprite.frame != frame) sprite.setFrame(frame);
    }

    private void RenderVisual(int peer,RemoteVisual view)
    {
        var state = view.State;
        var name = state.Group.AsHaxeString();
        if (state.Id == 0)
        {
            if (!TryGetClientIndex(_net!.id,peer,out int slot)) return;
            var ghost = clients[slot];
            if (clientIds[slot] != peer || ghost == null) return;
            ApplyPeerFrame(ghost);
            return;
        }

        if (view.ReflectedKind>0)
        {
            RenderReflectedProjectile(view);
            return;
        }
        if(view.Scope!=CurrentWorldScope || me._level?.scroller is not {} parent){view.Remove();return;}
        if(view.Image!=null && (!SameNativeProxy(view.Image.parent,parent) || view.Layer!=state.Layer))view.Remove();
        view.Layer=state.Layer;
        var lib = SpriteLibrary(state.Library);
        if (state.Group != "flight" && (lib == null || !HasFrame(lib,name,state.Frame)))
            lib = Enumerable.Range(1,5).Select(SpriteLibrary).FirstOrDefault(l => HasFrame(l,name,state.Frame));
        if (lib != null)
        {
            if (view.Image is not HSprite s)
            {
                view.Image?.remove();
                view.Image = s = new HSprite(lib,name,Ref<int>.Null,null);
                parent.addChildAt(s,state.Layer);
            }
            SetVisualFrame(s,lib,name,state.Frame);
            s.pivot.usingFactor=true;
            s.pivot.centerFactorX=state.PivotX/100.0;
            s.pivot.centerFactorY=state.PivotY/100.0;
            s.scaleX = state.ScaleX/100.0;
            s.scaleY = state.ScaleY/100.0;
            s.rotation = state.Angle/1000.0;
        }
        else if (view.Image == null || view.Image is HSprite)
        {
            dc.h2d.Tile? tile = null;
            if (state.Icon.Length > 0)
                try { tile = Assets.Class.getItem(state.Icon.AsHaxeString()); } catch { }
            view.Image?.remove();
            view.Image = tile != null ? new dc.h2d.Bitmap(tile.center(),null)
                : Assets.Class.makeText("●".AsHaxeString(),0xffba52,false,null);
            parent.addChildAt(view.Image,state.Layer);
        }
        var pos=view.Position(Environment.TickCount64);
        view.Image.x = pos.X;
        view.Image.y = pos.Y;
    }

    private void RenderReflectedProjectile(RemoteVisual view)
    {
        if (view.Scope!=CurrentWorldScope || me?._level?.scroller is not {} world)
        {
            view.Remove();
            return;
        }
        var state=view.State;
        var now=Environment.TickCount64;
        var pos=view.Position(now);
        var name=state.Group.AsHaxeString();
        var lib=SpriteLibrary(state.Library);
        if (state.Group!="flight" && !HasFrame(lib,name,state.Frame))
            lib=Enumerable.Range(1,5).Select(SpriteLibrary).FirstOrDefault(l=>HasFrame(l,name,state.Frame));
        var artOk=state.Group!="flight" && HasFrame(lib,name,state.Frame);
        if (artOk)
        {
            if (view.Image is not HSprite || !SameNativeProxy(view.Image.parent,world))
            {
                view.Image?.remove();
                view.Image=new HSprite(lib!,name,Ref<int>.Null,null);
                world.addChildAt(view.Image,11);
            }
            var sprite=(HSprite)view.Image;
            SetVisualFrame(sprite,lib!,name,state.Frame);
            sprite.pivot.usingFactor=true;
            sprite.pivot.centerFactorX=state.PivotX/100.0;
            sprite.pivot.centerFactorY=state.PivotY/100.0;
            sprite.x=pos.X;
            sprite.y=pos.Y;
            sprite.scaleX=Math.Abs(state.ScaleX)<10?1:state.ScaleX/100.0;
            sprite.scaleY=Math.Abs(state.ScaleY)<10?1:state.ScaleY/100.0;
            sprite.rotation=state.Angle/1000.0;
            sprite.visible=true;
        }
        else if (view.Image!=null) { view.Image.remove(); view.Image=null; }

        // Keep a short return streak in the actual world render tree. Native frame
        // atlases may differ or not yet have loaded on a peer; a shot still has a
        // readable direction instead of disappearing as an empty/zero-scale sprite.
        if (view.ReflectFx==null || !SameNativeProxy(view.ReflectFx.parent,world))
        {
            view.ReflectFx?.remove();
            view.ReflectFx=new dc.h2d.Graphics(null);
            world.addChildAt(view.ReflectFx,11);
        }
        var fx=view.ReflectFx;
        fx.x=pos.X;
        fx.y=pos.Y;
        fx.visible=true;
        fx.clear();
        var dx=(double)(state.X - view.PreviousX);
        var dy=(double)(state.Y - view.PreviousY);
        var d=Math.Sqrt(dx*dx+dy*dy);
        if (d<0.1 || d>180)
        {
            dx=Math.Cos(state.Angle/1000.0)*Math.Sign(state.ScaleX==0?100:state.ScaleX);
            dy=Math.Sin(state.Angle/1000.0);
            d=1.0;
        }
        dx/=d; dy/=d;
        double opacity=0.9;
        int color=view.ReflectedKind==2?0xffcb64:0x93edff;
        fx.rotation=Math.Atan2(dy,dx);
        fx.beginFill(Ref<int>.From(ref color),Ref<double>.From(ref opacity));
        fx.drawRect(-16,-1.25,16,2.5);
        if (!artOk || view.ReflectedKind==2)
            fx.drawCircle(0,0,view.ReflectedKind==2?4.5:2.5,Ref<int>.Null);
        fx.endFill();
    }

    // Some derived projectiles are registered before their owner/parent is
    // initialized. Inspect those once on the next frame, after native construction.
    private void InspectRegisteredShots()
    {
        if (registeredShots.Count==0) return;
        foreach (var obj in registeredShots)
        {
            if (obj.destroyed || !SameNativeProxy(obj._level,me._level) || devices.ContainsKey(obj) || projectiles.ContainsKey(obj)) continue;
            if (obj is Bullet b) TrackHostileShot(obj,b.atk?.source ?? b.parent,1);
            else if (obj is Grenade grenade) CheckLaunch(grenade);
        }
        registeredShots.Clear();
    }

    private long nextBodyCheck;
    private void TickVisuals(NetNode n)
    {
        if (IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked || me?._level == null) return;
        var now = Environment.TickCount64;
        TickGuardWarnings(now);
        if (now>=nextBodyCheck && me._level.game?.curCine==null)
        {
            nextBodyCheck=now+800;
            for(int slot=0;slot<clients.Length;slot++)
            {
                var c=clients[slot];
                int peer=clientIds[slot];
                if (c==null || c.destroyed || !SameNativeProxy(c._level,me._level) || c.isOutOfGame || _remoteDowned.ContainsKey(peer)
                    || c.spr is {destroyed:false} || !displays.TryGetValue((peer,0),out var pose) ||
                    now-pose.Updated>750 || Math.Abs(c.cx-me.cx)>25 || Math.Abs(c.cy-me.cy)>18) continue;
                if (c.spr!=null) c.disposeGfx();
                c.initGfx();
                if (c.spr==null) continue;
                EnsureGhostKingRenderSafe(c,"body recovery",detachForTransition:false);
                ScheduleGhostHeadRecreate(slot,immediate:true);
                ApplyPeerFrame(c);
            }
        }
        if (now >= nextVisualFrame)
        {
            nextVisualFrame = now + 28;
            if (!_localFakeDead) PublishVisual(n,body,me,now);
            var skills=me.activeSkillsManager?.activeSkills;
            for (int i=0;skills!=null && i<skills.length;i++)
            {
                if (skills.getDyn(i) is not dc.tool.hero.HeroActiveSkill skill || skill.entities is not {} list) continue;
                for (int j=0;j<list.length;j++)
                    if (list.getDyn(j) is Entity e && e is Active or GrenadeSkill or dc.en.inter.door.EtheralDoor or
                        dc.en.inter.DarknessRemover or Rod or CaltropBase or FireWall or dc.en.mob.Decoy &&
                        !e.destroyed && SameNativeProxy(e._level,me._level))
                        TrackThrown(e);
            }
            foreach (var (obj,state) in devices)
            {
                if (obj.destroyed || !SameNativeProxy(obj._level,me._level))
                {
                    if (KeepReflectedVisual(state,now)) continue;
                    devices.Remove(obj);
                    EndVisual(n,state);
                }
                else PublishVisual(n,state,obj,now);
            }
        }
        foreach (var (key,view) in displays)
        {
            if (view.Scope!=CurrentWorldScope || now-view.Updated > (view.ReflectedKind>0?320:1250) || view.EndAt!=0 && now>=view.EndAt)
            {
                displays.Remove(key);
                view.Remove();
                continue;
            }
            try { RenderVisual(key.Peer,view); }
            catch (Exception ex)
            {
                displays.Remove(key);
                view.Remove();
                Logger.Debug(ex,"[Together] Dropped visual for {Group}",view.State.Group);
            }
        }
    }
}
