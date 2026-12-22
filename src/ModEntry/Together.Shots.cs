using dc.en;
using dc.en.gr;
using dc.tool.weap;
using dc.tool.atk;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;
using Entity = dc.Entity;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class NativeShot(Mob? mob,int kind,int id)
    {
        public int Id=id;
        public int Owner;
        public long Sent;
        public readonly long Born=Environment.TickCount64;
        public bool UnconfirmedGrenade;
        public bool WasOutOfGame;
        public bool NativeGrenadeBurst;
        public ShotPoint Point(Entity entity)
        {
            if (Owner<=0 && mob!=null) Owner=Math.Max(0,MobSync.ApiTryGetSyncId(mob));
            return new(Owner,kind,(int)Math.Round((entity.cx+entity.xr)*24),
                (int)Math.Round((entity.cy+entity.yr)*24),Math.Sign(entity.dx));
        }
    }

    private sealed class Prediction(Entity reflected,long at,int shotId)
    {
        public readonly Entity Reflected=reflected;
        public readonly long At=at;
        public readonly int ShotId=shotId;
        public readonly List<NetNode.MobEventUpdate> Hits=[];
        public readonly Queue<CoopVisual> Frames=new();
        public long NextFrame;
        public void Sample(long now,bool last=false)
        {
            if ((!last && (now<NextFrame || Reflected.destroyed)) || Frames.Count>=12) return;
            var frame=CaptureReflectedVisual(1,Reflected,Frames.Count>0?Frames.Last():null);
            if (Frames.Count==0 || Frames.Last()!=frame) Frames.Enqueue(frame);
            NextFrame=now+24;
        }
    }

    private readonly ShotLedger shotLedger=new();
    private readonly ParryReceipts parryReceipts=new();
    private readonly Dictionary<Entity,NativeShot> projectiles=[];
    private readonly Dictionary<int,Entity> boundShots=[];
    private readonly Dictionary<int,(ShotPoint Point,double Dx,double Dy,long At)> hostShotMotion=[];
    private readonly Dictionary<int,long> finishingGrenades=[];
    private readonly Dictionary<int,Prediction> pendingParries=[];
    private readonly Dictionary<int,long> lateTurns=[];
    private readonly HashSet<Entity> localOnlyReflections=[];
    private int shotSequence,parrySequence;

    private void ClearShots()
    {
        shotLedger.Clear();
        parryReceipts.Clear();
        projectiles.Clear();
        boundShots.Clear();
        hostShotMotion.Clear();
        finishingGrenades.Clear();
        pendingParries.Clear();
        lateTurns.Clear();
        localOnlyReflections.Clear();
    }

    private bool IsUnconfirmedEnemyGrenade(Grenade obj) =>
        obj is EnemyGrenade && projectiles.TryGetValue(obj,out var shot) && shot.UnconfirmedGrenade;

    private readonly List<dc.h2d.Object> hiddenGrenadeArt=new();
    private int grenadeRenderDepth;
    private void HideUnconfirmedGrenadeArt()
    {
        if(++grenadeRenderDepth>1 || _net is not {IsAlive:true,IsHost:false} || projectiles.Count==0) return;
        foreach(var (entity,shot) in projectiles)
        {
            if(!shot.UnconfirmedGrenade || entity is not EnemyGrenade grenade || entity.destroyed) continue;
            if(grenade.spr is {} sprite) Hide(sprite);
            if(grenade.glow is {} glow) Hide(glow);
        }
        void Hide(dc.h2d.Object shape)
        {
            if(!shape.visible) return;
            hiddenGrenadeArt.Add(shape);
            shape.visible=false;
        }
    }

    private void RestoreUnconfirmedGrenadeArt()
    {
        if(grenadeRenderDepth<=0 || --grenadeRenderDepth>0)return;
        foreach(var shape in hiddenGrenadeArt) shape.visible=true;
        hiddenGrenadeArt.Clear();
    }

    private void InstallShots()
    {
        // A guest's attack-animation replay can instantiate a speculative extra grenade.
        // It must not render, explode, or collide while looking for a distinct host shot.
        Hook_Grenade.fixedUpdate += (orig,obj) => { if(!IsUnconfirmedEnemyGrenade(obj)) orig(obj); };
        Hook_Grenade.onTouch += (orig,obj,other) => { if(!IsUnconfirmedEnemyGrenade(obj)) orig(obj,other); };
        Hook_EnemyGrenade.postUpdate += (orig,obj) => { if(!IsUnconfirmedEnemyGrenade(obj)) orig(obj); };
        Hook_Grenade.isAboutToExplode += (orig,obj) => !IsUnconfirmedEnemyGrenade(obj) && orig(obj);
        Hook_Grenade.onAboutToExplode += (orig,obj) =>
        {
            if(obj is EnemyGrenade && projectiles.TryGetValue(obj,out var shot) && shot.Id>0)
                shot.NativeGrenadeBurst=true;
            orig(obj);
        };
        Hook__Bullet.__constructor__ += (orig,obj,source,attack,angle,speed,skin) =>
        {
            orig(obj,source,attack,angle,speed,skin);
            TrackHostileShot(obj,source as Mob ?? attack?.source ?? source,1);
        };
        Hook_BaseShield.counterBullet += (orig,shield,attack,bullet,full) =>
        {
            if (shield.owner!=me || _net is not {IsAlive:true})
                return orig(shield,attack,bullet,full);
            var original = bullet ?? attack?.carrier as Bullet;
            if (original==null || !projectiles.ContainsKey(original))
                original=projectiles.Keys.OfType<Bullet>().FirstOrDefault(b=>!b.destroyed &&
                    (b==original || attack!=null && b.atk==attack)) ?? original;
            if (original!=null && !projectiles.ContainsKey(original))
                TrackHostileShot(original,attack?.source ?? original.parent,1);
            return CaptureNativeTurn(original,1,()=>orig(shield,attack,bullet,full))!;
        };
        Hook__RepeledGrenade.__constructor__ += (orig,obj,hero,grenade,item,power) =>
        {
            if (hero!=me || grenade==null) { orig(obj,hero,grenade,item,power); return; }
            if (!projectiles.ContainsKey(grenade)) TrackHostileShot(grenade,grenade.parent,2);
            CaptureNativeTurn(grenade,2,()=>{orig(obj,hero,grenade,item,power);return obj;});
        };
    }

    private T? CaptureNativeTurn<T>(Entity? original,int kind,Func<T?> turn) where T:Entity
    {
        if (_net is not {IsAlive:true} n || IsRemoteKingTransitionActive || !LobbySession._inActualRun)
            return turn();
        NativeShot? reserved=null;
        if (original!=null) projectiles.Remove(original,out reserved);

        // Vanilla may unregister/destroy (or reuse) the hostile entity during
        // counterBullet/the grenade constructor. Reserve its identity *before*
        // crossing the hook boundary so ForgetEntity cannot emit an early "gone"
        // and make the reflected projectile invisible to the other players.
        var incoming=original==null ? (ShotPoint?)null :
            (reserved??new NativeShot(null,kind,0)).Point(original);
        T? reflected=null;
        try
        {
            reflected=turn();
            return reflected;
        }
        finally
        {
            if (reflected!=null && (reflected.parent==me || reflected is Bullet rb && rb.atk?.source==me))
                LocalTurn(n,original,reflected,reserved,incoming,kind);
            else if (original!=null && reserved!=null && !original.destroyed)
                projectiles.TryAdd(original,reserved);
            else if (reserved is {Id:>0})
            {
                boundShots.Remove(reserved.Id);
                HideShot(reserved.Id);
                if (n.IsHost) SendShotGone(n,reserved.Id);
            }
        }
    }

    private void TrackHostileShot(Entity obj,Entity? source,int kind)
    {
        if (_net is not {IsAlive:true} n || !LobbySession._inActualRun || IsRemoteKingTransitionActive ||
            projectiles.Count>=160 || obj==null || projectiles.ContainsKey(obj) || source==me ||
            obj is RepeledGrenade or GrenadeSkill) return;
        var mob=source as Mob ?? source?.parent as Mob;
        if (mob==null && obj is not EnemyGrenade) return;
        if (devices.ContainsKey(obj) || pendingParries.Values.Any(p=>p.Reflected==obj)) return;
        var shot=new NativeShot(mob,kind,n.IsHost ? ++shotSequence : 0);
        projectiles[obj]=shot;
        if(!n.IsHost && obj is EnemyGrenade)
        {
#if TOGETHER_QA
            if(Environment.GetEnvironmentVariable("QA649_LEGACY_SHOTS")=="1") return;
#endif
            shot.UnconfirmedGrenade=true;
            shot.WasOutOfGame=obj.isOutOfGame;
            obj.isOutOfGame=true;
        }
    }

    private void SendShotGone(NetNode n,int id,bool nativeGrenadeBurst=false)
    {
        shotLedger.End(id,Environment.TickCount64);
        var scope=CurrentWorldScope;
        if (scope.Length>0) n.SendTogether($"gone|{scope}|{id}"+(nativeGrenadeBurst?"|blast":""));
    }

    private void LocalTurn(NetNode n,Entity? original,Entity reflected,NativeShot? shot,ShotPoint? incoming,int kind)
    {
        var scope=CurrentWorldScope;
        if (IsRemoteKingTransitionActive || scope.Length==0 ||
            original?._level!=me?._level && reflected._level!=me?._level) return;
        if (devices.TryGetValue(reflected,out var existing) && existing.ReflectedKind>0) return;
        var now=Environment.TickCount64;
        var id=shot?.Id??0;
        if (id>0) { boundShots.Remove(id); HideShot(id); }
        projectiles.Remove(reflected);
        devices.Remove(reflected);
        // Remote reflected art is intentionally disabled. Vanilla's local projectile remains
        // visible and simulates immediately, regardless of network ownership arbitration.
#if TOGETHER_QA
        QaNativeTurn645(reflected,kind,incoming);
#endif
        if (n.IsHost)
        {
            if (incoming is not {} point) return;
            if (id>0) shotLedger.Observe(id,point,now);
            else id=shotLedger.Nearest(point,now,_=>false,true);
            if (id>0 && shotLedger.Claim(id,point,now)==id)
                n.SendTogether($"turned|{scope}|{id}|{point.Wire}|{n.id}|0");
            return;
        }
        if (incoming is not {} contact)
        {
            // This native bullet did reflect; there just is no incoming shot
            // identity to charge damage to. Its visual on peers is still valid.
            localOnlyReflections.Add(reflected);
            return;
        }
        if (id==0) id=shotLedger.Nearest(contact,now,ShotInUse,false);
        if (id>0) HideShot(id);
        int token=++parrySequence;
        pendingParries[token]=new(reflected,now,id);
        pendingParries[token].Sample(now);
        n.SendTogether($"parry|{scope}|{id}|{contact.Wire}|{token}");
    }

    // Native feedback stays immediate. Hold reports only for the predicted
    // projectile and copy the thread-local event buffer before the hook returns.
    internal bool HoldReflectedDamage(AttackData attack,NetNode.MobEventUpdate hit)
    {
        if (localOnlyReflections.Any(obj=>attack.carrier==obj || attack.source==obj ||
            obj is Bullet b&&b.atk==attack)) return true;
        if (pendingParries.Count==0) return false;
        foreach (var prediction in pendingParries.Values)
        {
            var obj=prediction.Reflected;
            if (attack.carrier!=obj && attack.source!=obj && !(obj is Bullet b && b.atk==attack)) continue;
            if (prediction.Hits.Count<64)
                prediction.Hits.Add(new(hit.Index,hit.X,hit.Y,hit.Dir,hit.Events.ToArray(),hit.Type,hit.Generation));
            return true;
        }
        return false;
    }

    private void ResolvePrediction(NetNode n,int token,bool won,int acceptedId=0)
    {
        if (!pendingParries.Remove(token,out var prediction)) return;
#if TOGETHER_QA
        if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="parry644")
            Logger.Information("[QA644][PARRY] Receipt token={Token} returnedId={Id} won={Won} captured={Frames}",token,acceptedId,won,prediction.Frames.Count);
#endif
        var obj=prediction.Reflected;
        if (!won) { localOnlyReflections.Add(obj); return; }
        // Only the winning native reflection can publish combat intents.
        if (prediction.Hits.Count>0) n.SendMobEvents(prediction.Hits.ToArray());
    }

    private bool ShotInUse(int id)
    {
        if (boundShots.ContainsKey(id)) return true;
        foreach (var p in pendingParries.Values) if (p.ShotId==id) return true;
        return false;
    }

    private void HideShot(int id)
    {
        if (displays.Remove((1,-id),out var view)) view.Image?.remove();
    }

    private bool RetireShot(int id)
    {
        hostShotMotion.Remove(id);
        finishingGrenades.Remove(id);
        HideShot(id);
        if (!boundShots.Remove(id,out var obj) || !projectiles.Remove(obj)) return false;
        if (!obj.destroyed && obj._level==me?._level && !locallyTurned(obj)) obj.destroy();
        return true;
    }

    private bool locallyTurned(Entity obj) =>
        localOnlyReflections.Contains(obj) || pendingParries.Values.Any(record=>record.Reflected==obj) ||
        obj.parent==me || obj is Bullet b && b.atk?.source==me;

    private bool ReceiveShot(NetNode n,int sender,string[] p)
    {
        if (p[0] is not ("orb" or "gone" or "parry" or "turned" or "miss")) return false;
        if (p.Length<3 || !CoopWorldScope.Matches(CurrentWorldScope,p[1]) || IsRemoteKingTransitionActive ||
            (!n.IsHost && sender!=1) || (n.IsHost && sender is <2 or >4)) return true;
        if (!int.TryParse(p[2],out var id) || id is <0 or >10000000) return true;
        long now=Environment.TickCount64;
        if (!n.IsHost && p[0]=="miss" && p.Length==4 && id==n.id && int.TryParse(p[3],out var lost))
        {
            ResolvePrediction(n,lost,false);
            return true;
        }
        if (!n.IsHost && p[0]=="gone" && id>0)
        {
            shotLedger.End(id,now);
            if(p.Length==4 && p[3]=="blast" && boundShots.TryGetValue(id,out var active) &&
                active is EnemyGrenade {destroyed:false} && !locallyTurned(active))
            {
                // The host has finished its real fuse. Do not destroy the guest's
                // sole bound native grenade a few frames before its own damage callback.
                // No new entity, hit, or damage amount is synthesized here.
                hostShotMotion.Remove(id);
                HideShot(id);
                finishingGrenades.TryAdd(id,now+520);
#if TOGETHER_QA
                if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "grenade649" or "damage649")
                    Logger.Information("[QA649][GRENADE] host natural blast complete; let bound guest shot {Id} finish native fuse",id);
#endif
            }
            else RetireShot(id);
            return true;
        }
        if (!ShotPoint.Read(p,out var point)) return true;
        if (n.IsHost)
        {
            if (p[0]!="parry" || p.Length!=9 || !int.TryParse(p[8],out var token) || token<=0) return true;
            if(!parryReceipts.Accept(sender,n.CombatPlayerLease(sender),token))return true;
            var won=shotLedger.Claim(id,point,now);
#if TOGETHER_QA
            if (Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="parry644")
                Logger.Information("[QA644][PARRY] Host claim request={Id} won={Win} sender={Peer} point={Point}",id,won,sender,point.Wire);
#endif
            if (won==0) n.SendTogether($"miss|{CurrentWorldScope}|{sender}|{token}");
            else
            {
                n.SendTogether($"turned|{CurrentWorldScope}|{won}|{point.Wire}|{sender}|{token}");
                RetireShot(won);
            }
            return true;
        }
        if (id==0) return true;
        if (p[0]=="turned" && p.Length==10 && int.TryParse(p[8],out int winner) && int.TryParse(p[9],out int receipt))
        {
            shotLedger.Observe(id,point,now);
            shotLedger.End(id,now);
            if (!RetireShot(id) && winner!=n.id && !ShotInUse(id)) lateTurns[id]=now+360;
            if (winner==n.id) ResolvePrediction(n,receipt,true,id);
        }
        if (p[0]!="orb" || p.Length is not (20 or 23) || shotLedger.Finished(id)) return true;
        if (!CoopVisual.Read(p[5..^2],out var image) || image.Id!=id ||
            !int.TryParse(p[^2],out int wireVx) || !int.TryParse(p[^1],out int wireVy) ||
            wireVx is <-8192 or >8192 || wireVy is <-8192 or >8192) return true;
        var motion=(Point:point,Dx:wireVx/1024.0,Dy:wireVy/1024.0,At:now);
        hostShotMotion[id]=motion;
        shotLedger.Observe(id,point,now);
        if (boundShots.TryGetValue(id,out var native))
        {
            if (!native.destroyed && projectiles.TryGetValue(native,out var local))
                CorrectHostShot(native,local,motion,now,false);
        }
        else if (!ShotInUse(id) && displays.Count<200)
        {
            // The first host frame already has launch velocity; do not wait for a
            // second packet or fit straight-line velocity across a grenade bounce.
            if (!displays.TryGetValue((1,-id),out var view)) displays[(1,-id)]=view=new();
            view.Scope=p[1];
            view.PushAuthoritativeShot(image,now,motion.Dx,motion.Dy);
        }
        return true;
    }

    private void CorrectHostShot(Entity e,NativeShot local,(ShotPoint Point,double Dx,double Dy,long At) motion,long now,bool first)
    {
        if(locallyTurned(e) || e._level!=me?._level || now-motion.At>160) return;
        var pos=local.Point(e);
        var (x,y)=TogetherRules.ProjectileSamplePoint(motion.Point.X,motion.Point.Y,motion.Dx,motion.Dy,now-motion.At);
        double errorX=x-pos.X,errorY=y-pos.Y;
        double gap=Math.Max(Math.Abs(errorX),Math.Abs(errorY));
        double heroDistance=Math.Max(Math.Abs(pos.X-(me.cx+me.xr)*24),Math.Abs(pos.Y-(me.cy+me.yr)*24));
        if(first || gap>5)
        {
            // Keep physical hit/parry timing near the local player: small corrections
            // there are gradual; a gross divergence must still adopt the real flight.
            double limit=first||gap>56?double.MaxValue:(heroDistance<60?5:13);
            e.setPosPixel(pos.X+Math.Clamp(errorX,-limit,limit),pos.Y+Math.Clamp(errorY,-limit,limit));
        }
        e.dx=motion.Dx;
        e.dy=motion.Dy;
    }

    private void TickShots(NetNode n)
    {
        var scope=CurrentWorldScope;
        if(scope.Length==0) return;
        long now=Environment.TickCount64;
        shotLedger.Prune(now);
        foreach(var (finishedId,until) in finishingGrenades)
            if(now>=until || !boundShots.ContainsKey(finishedId))RetireShot(finishedId);
        localOnlyReflections.RemoveWhere(e=>e.destroyed || e._level!=me?._level);
        foreach (var (id,until) in lateTurns) if (now>until) lateTurns.Remove(id);
        foreach(var (id,motion) in hostShotMotion) if(now-motion.At>1500) hostShotMotion.Remove(id);
        foreach (var (token,prediction) in pendingParries)
        {
            if (now-prediction.At>2500) ResolvePrediction(n,token,false);
            else prediction.Sample(now);
        }
        foreach (var (obj,shot) in projectiles)
        {
            int id=shot.Id;
            if (obj.destroyed || obj._level!=me._level)
            {
                projectiles.Remove(obj);
                if (id<=0) continue;
                boundShots.Remove(id);
                if (n.IsHost)
                {
                    SendShotGone(n,id,shot.NativeGrenadeBurst);
                }
                continue;
            }
            if (n.IsHost)
            {
                var pos=shot.Point(obj);
                boundShots[id]=obj;
                shotLedger.Observe(id,pos,now);
                if (now-shot.Sent<38) continue;
                shot.Sent=now;
                var frame=CaptureVisual(id,"",obj);
                int vx=(int)Math.Round(Math.Clamp(obj.dx,-8,8)*1024);
                int vy=(int)Math.Round(Math.Clamp(obj.dy,-8,8)*1024);
                n.SendTogether($"orb|{CurrentWorldScope}|{id}|{pos.Wire}|{frame.Wire}|{vx}|{vy}");
            }
            else if (id<=0)
            {
                var pos=shot.Point(obj);
                id=shotLedger.Nearest(pos,now,ShotInUse,lateTurns.Count>0);
                if (id==0)
                {
                    if(shot.UnconfirmedGrenade && now-shot.Born>520)
                    {
                        projectiles.Remove(obj);
                        if(!locallyTurned(obj)) obj.destroy();
                    }
                    continue;
                }
                if (shotLedger.Finished(id))
                {
                    if (lateTurns.Remove(id)) { projectiles.Remove(obj); if(!locallyTurned(obj)) obj.destroy(); continue; }
                    id=shotLedger.Nearest(pos,now,ShotInUse,false);
                    if (id==0) continue;
                }
                shot.Id=id;
                if(shot.UnconfirmedGrenade && obj is EnemyGrenade)
                {
                    shot.UnconfirmedGrenade=false;
                    obj.isOutOfGame=shot.WasOutOfGame;
                    obj.onOutOfGameChange();
                }
                boundShots[id]=obj;
                if(hostShotMotion.TryGetValue(id,out var motion)) CorrectHostShot(obj,shot,motion,now,true);
                HideShot(id);
            }
        }
    }
}
