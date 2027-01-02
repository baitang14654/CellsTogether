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
        public long Sent, RefreshBy;
        public bool Finishing;
        public readonly long Born=Environment.TickCount64;
        public bool UnconfirmedGrenade;
        public bool WasOutOfGame;
        public bool NativeFuseBurst;
        public ThroneFuse? Fuse;
        public ThroneBlast? Blast;
#if TOGETHER_QA
        public long ThroneReceived;
        public double ThroneRemaining;
#endif
        public long Waiting;
        public GrenadePath? LastPath;
        public QueenFlight? Turn;
        public (double Dx,double Dy)? BeastBirth;
        public BeastRock? Rock;
        public ServantArrow? Air;
        public PendingAir? AirLaunch;
        public bool AirStepped,LastAirStep;
        public double AirFinalFrame;
        public ShotPoint Point(Entity entity)
        {
            if (Owner<=0 && mob!=null) Owner=Math.Max(0,MobSync.ApiTryGetSyncId(mob));
            return new(Owner,kind,(int)Math.Round((entity.cx+entity.xr)*24),
                (int)Math.Round((entity.cy+entity.yr)*24),Math.Sign(entity.dx));
        }
    }

    private sealed class Prediction(Entity reflected,long at,int shotId,ShotPoint contact)
    {
        public readonly Entity Reflected=reflected;
        public readonly long At=at;
        public readonly int ShotId=shotId;
        public readonly ShotPoint Contact=contact;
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
    private readonly Dictionary<int,(ShotPoint Point,double Dx,double Dy,long At,GrenadePath? Path)> hostShotMotion=[];
    private readonly Dictionary<int,long> finishingFuses=[];
    private readonly Dictionary<int,Prediction> pendingParries=[];
    private readonly Dictionary<int,long> lateTurns=[];
    private readonly HashSet<Entity> localOnlyReflections=[];
    private int shotSequence,parrySequence;

    private void ClearShots()
    {
        ClearQueenReturns();
        ClearServantVolleys();
        beastShotResolver.Clear();
        beastRocks.Clear();
        shotLedger.Clear();
        parryReceipts.Clear();
        projectiles.Clear();
        boundShots.Clear();
        hostShotMotion.Clear();
        finishingFuses.Clear();
        throneFlights.Clear();
        pendingParries.Clear();
        lateTurns.Clear();
        localOnlyReflections.Clear();
    }

    // Shot ids survive a handover if both peers have the same live native
    // projectile. Combat seats filter old packets. Peers allocate disjoint
    // ids so the next throw cannot reuse a shot still travelling on a peer.
    private void SwitchShotAuthority(NetNode n,CombatSeat? prior,CombatSeat next)
    {
        if(prior!=next){ClearQueenReturns();ClearServantVolleys();}
        beastShotResolver.Clear();
        beastRocks.Clear();
        bool sameFloor=prior!=null && prior.World.SameGrid(next.World);
        long now=Environment.TickCount64;
        foreach(int token in pendingParries.Keys.ToArray())ResolvePrediction(n,token,false);
        foreach(var key in displays.Keys.Where(k=>k.Id<0).ToArray())HideShot(-key.Id);
        parryReceipts.Clear();
        hostShotMotion.Clear();
        throneFlights.Clear();
        lateTurns.Clear();
        boundShots.Clear();
        foreach(var (obj,shot) in projectiles.ToArray())
        {
            if(obj.destroyed || !MobSync.SameNativeMobLevel(obj._level,me?._level) || locallyTurned(obj))
            {
                projectiles.Remove(obj);
                continue;
            }
            // An unmatched replica is speculative, never a second attack.
            // A finishing native fuse already has permission to finish once.
            if(shot.Id>0 && finishingFuses.ContainsKey(shot.Id))
            {
                boundShots[shot.Id]=obj;
                shot.Finishing=true;
                continue;
            }
            if(shot.UnconfirmedGrenade || sameFloor && shot.Id<=0 || shot.Id>0 && shotLedger.Finished(shot.Id))
            {
                projectiles.Remove(obj);
                obj.destroy();
                continue;
            }
            shot.Owner=0; // registry ids can change during the rebuild
            shot.Sent=0;
            if(n.LeadsEnemyActions)
            {
                if(shot.Id<=0)shot.Id=ShotLedger.NextId(n.id,ref shotSequence);
                shot.RefreshBy=0;
            }
            else shot.RefreshBy=next is {MotionOwner:0,Owner:1,Count:1} && !next.Contains(1)?0:now+800;
            if(shot.Id>0)boundShots[shot.Id]=obj;
        }
        shotLedger.Clear();
    }

    private bool IsUnconfirmedEnemyGrenade(Grenade obj) =>
        obj is EnemyGrenade && (ArenaHazardsHeld(obj) || projectiles.TryGetValue(obj,out var shot) && shot.UnconfirmedGrenade);

    private readonly List<dc.h2d.Object> hiddenGrenadeArt=new();
    private int grenadeRenderDepth;
    private void HideUnconfirmedGrenadeArt()
    {
        if(++grenadeRenderDepth>1 || _net is not {IsAlive:true,DrivesCombat:false} || projectiles.Count==0) return;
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
        InstallRockTracking();
        InstallServantVolley();
        // A guest's attack-animation replay can instantiate a speculative extra grenade.
        // It must not render, explode, or collide while looking for a distinct host shot.
        Hook_Grenade.fixedUpdate += (orig,obj) => { if(!IsUnconfirmedEnemyGrenade(obj) && !HoldThroneFuse(obj)) orig(obj); };
        Hook_Grenade.onTouch += (orig,obj,other) => { if(!IsUnconfirmedEnemyGrenade(obj)) orig(obj,other); };
        Hook_EnemyGrenade.postUpdate += (orig,obj) => { if(!IsUnconfirmedEnemyGrenade(obj)) orig(obj); };
        Hook_Grenade.isAboutToExplode += (orig,obj) => !IsUnconfirmedEnemyGrenade(obj) && orig(obj);
        Hook_Grenade.onAboutToExplode += (orig,obj) =>
        {
            if(obj is EnemyGrenade && ArenaHazardsHeld(obj))return;
            if(obj is EnemyGrenade && projectiles.TryGetValue(obj,out var shot) && shot.Id>0)
                shot.NativeFuseBurst=true;
            orig(obj);
        };
        // #21845 -> #21846 is a timed area attack. Preserve the native
        // client fuse only for a confirmed natural explosion. A shield,
        // interrupted skill or early destroy still retires it immediately.
        dc.en.bu.Hook_DookuExplosiveFireBall.explode+=(orig,ball)=>
        {
            if(ArenaHazardsHeld(ball))return;
            if(projectiles.TryGetValue(ball,out var shot) && shot.Id>0)shot.NativeFuseBurst=true;
            orig(ball);
        };
        Hook__Bullet.__constructor__ += (orig,obj,source,attack,angle,speed,skin) =>
        {
            orig(obj,source,attack,angle,speed,skin);
            TrackHostileShot(obj,source as Mob ?? attack?.source ?? source,1);
            if(source is dc.en.mob.AmazonTactic bow && skin?.ToString()=="smallArrow")
                ObserveAirArrow(bow,obj);
        };
        Hook_BaseShield.counterBullet += (orig,shield,attack,bullet,full) =>
        {
            if (_net is not {IsAlive:true} || !IsLocalShotOwner(shield.owner))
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
            if (grenade==null || !IsLocalShotOwner(hero)) { orig(obj,hero,grenade,item,power); return; }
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
        ReserveBeastTurn(n,original,reserved,incoming);
        if(!n.LeadsEnemyActions && reserved is {Fuse:{} fuse,Id:0})
            reserved.Id=ReserveThroneFlight(fuse,Environment.TickCount64);
        T? reflected=null;
        try
        {
            reflected=turn();
            return reflected;
        }
        finally
        {
            if (reflected!=null && (IsLocalShotOwner(reflected.parent) || reflected is Bullet rb && IsLocalShotOwner(rb.atk?.source)))
                LocalTurn(n,original,reflected,reserved,incoming,kind);
            else if (original!=null && reserved!=null && !original.destroyed)
                projectiles.TryAdd(original,reserved);
            else if (reserved is {Id:>0})
            {
                boundShots.Remove(reserved.Id);
                HideShot(reserved.Id);
                if (n.LeadsEnemyActions) SendShotGone(n,reserved.Id);
            }
        }
    }

    private void TrackHostileShot(Entity obj,Entity? source,int kind)
    {
        if (_net is not {IsAlive:true} n || !LobbySession._inActualRun || IsRemoteKingTransitionActive ||
            projectiles.Count>=160 || obj==null || projectiles.ContainsKey(obj) || IsLocalShotOwner(source) ||
            obj is RepeledGrenade or GrenadeSkill) return;
        var mob=source as Mob ?? source?.parent as Mob;
#if TOGETHER_QA
        if (obj is Bullet missile && mob!=null) QaSideArrow(mob,missile);
#endif
        if (obj is Bullet && mob is dc.en.mob.Archer archer) MobSync.ObserveReplicaArrow(archer);
        if (mob==null && obj is not EnemyGrenade) return;
        // A parked host never ticks a fuse. An isolated explorer keeps the
        // native throw. With two or more explorers the elected motion owner
        // confirms exactly one native fuse, just like an active host.
        if (n.LocalSeat is {MotionOwner:>0})
        {
            if (!MobSync.HasVerifiedResidentMob(mob)) return;
        }
        else if (obj is EnemyGrenade && MobSync.HasVerifiedResidentMob(mob)) return;
        if (devices.ContainsKey(obj) || pendingParries.Values.Any(p=>p.Reflected==obj)) return;
        var shot=new NativeShot(mob,kind,n.LeadsEnemyActions ? ShotLedger.NextId(n.id,ref shotSequence) : 0);
        if(obj is dc.en.bu.DookuRock && throwingRock is {} rock &&
           SameNativeProxy(rock.Boss,mob) && Area=="DookuArena")
            shot.Rock=BeastRock.For(rock.X,rock.Y,rock.Vx,obj is dc.en.bu.DookuRockBig);
        if(!n.LeadsEnemyActions && obj is dc.en.bu.DookuBFireBall &&
           mob is dc.en.mob.boss.DookuBeast && Area=="DookuArena")
            shot.BeastBirth=(obj.dx,obj.dy);
        projectiles[obj]=shot;
        if(!n.LeadsEnemyActions && obj is EnemyGrenade)
        {
#if TOGETHER_QA
            if(Environment.GetEnvironmentVariable("QA649_LEGACY_SHOTS")=="1") return;
#endif
            shot.UnconfirmedGrenade=true;
            shot.WasOutOfGame=obj.isOutOfGame;
            obj.isOutOfGame=true;
        }
    }

    private void SendShotGone(NetNode n,int id,bool nativeFuseBurst=false,ThroneBlast? blast=null,
        ServantArrow? stepped=null)
    {
        shotLedger.End(id,Environment.TickCount64);
        var scope=CurrentWorldScope;
        if (scope.Length>0) n.SendTogether($"gone|{scope}|{id}"+
            (blast?.Tail??(nativeFuseBurst?"|blast":stepped is {} arrow?"|"+arrow.Wire:"")));
    }

    private void LocalTurn(NetNode n,Entity? original,Entity reflected,NativeShot? shot,ShotPoint? incoming,int kind)
    {
        var scope=CurrentWorldScope;
        if (IsRemoteKingTransitionActive || scope.Length==0 ||
            !MobSync.SameNativeMobLevel(original?._level,me?._level) && !MobSync.SameNativeMobLevel(reflected._level,me?._level)) return;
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
        if (n.LeadsEnemyActions)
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
        if(id==0 && shot?.Rock!=null){localOnlyReflections.Add(reflected);return;}
        if (id==0) id=shotLedger.BindReplica(contact,now,ReservedShot,false);
        if (id>0) HideShot(id);
        int token=++parrySequence;
        pendingParries[token]=new(reflected,now,id,contact);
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
        finishingFuses.Remove(id);
        HideShot(id);
        if (!boundShots.Remove(id,out var obj) || !projectiles.Remove(obj)) return false;
        if (!obj.destroyed && MobSync.SameNativeMobLevel(obj._level,me?._level) && !locallyTurned(obj)) obj.destroy();
        return true;
    }

    private bool IsLocalShotOwner(Entity? owner) =>
        me!=null && owner is Hero && SameNativeProxy(owner,me);

    private bool locallyTurned(Entity obj) =>
        localOnlyReflections.Contains(obj) || pendingParries.Values.Any(record=>record.Reflected==obj) ||
        IsLocalShotOwner(obj.parent) || obj is Bullet b && IsLocalShotOwner(b.atk?.source);

    private bool ReceiveShot(NetNode n,int sender,string[] p)
    {
        if (p[0] is not ("orb" or "gone" or "parry" or "turned" or "miss")) return false;
        if (p.Length<3 || !CoopWorldScope.Matches(CurrentWorldScope,p[1]) || IsRemoteKingTransitionActive ||
            (!n.LeadsEnemyActions && sender!=(n.LocalSeat is {MotionOwner:>0} room?room.MotionOwner:1)) ||
            (n.LeadsEnemyActions && !(n.LeadsResidentMotion ? sender is >=2 and <=PartyLimits.MaxPlayers : n.IsCombatFollower(sender)))) return true;
        if (!int.TryParse(p[2],out var id) || id is <0 or >10000000) return true;
        long now=Environment.TickCount64;
        if (!n.LeadsEnemyActions && p[0]=="miss" && p.Length==4 && id==n.id && int.TryParse(p[3],out var lost))
        {
            ResolvePrediction(n,lost,false);
            return true;
        }
        if (!n.LeadsEnemyActions && p[0]=="gone" && id>0)
        {
            if(shotLedger.Finished(id))return true;
            // A typed outcome must agree with the flight before it can close the id.
            // Otherwise a stale/wrong slot also masks the later, valid explosion.
            if(p.Length==6)
            {
                if(ThroneOutcome(n,id,p,now))shotLedger.End(id,now);
                return true;
            }
            if(p.Length!=3 && (p.Length!=4 || throneFlights.ContainsKey(id) ||
                p[3]!="blast" && !ServantArrow.Parse(p[3],out _)))return true;
            shotLedger.End(id,now);
            if(p.Length==4 && p[3].StartsWith("a.",StringComparison.Ordinal) &&
               HoldServantStep(n,sender,id,p[3],now))return true;
            if(p.Length==4 && p[3]=="blast" && boundShots.TryGetValue(id,out var active) &&
                active is (EnemyGrenade {destroyed:false} or dc.en.bu.DookuExplosiveFireBall {destroyed:false}) &&
                !locallyTurned(active))
            {
                // The host has finished its real fuse. Do not destroy the guest's
                // sole bound native body a few frames before its own damage callback.
                // No new entity, hit, or damage amount is synthesized here.
                hostShotMotion.Remove(id);
                HideShot(id);
                finishingFuses.TryAdd(id,now+520);
#if TOGETHER_QA
                if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO") is "grenade649" or "damage649")
                    Logger.Information("[QA649][GRENADE] host natural blast complete; let bound guest shot {Id} finish native fuse",id);
#endif
            }
            else RetireShot(id);
            return true;
        }
        if (!ShotPoint.Read(p,out var point)) return true;
        // Never let a movement grant introduce an unverified emitter. A
        // confirmed projectile may outlive the mob that threw it.
        if(n.LocalSeat is {MotionOwner:>0} && p[0]=="orb" && !hostShotMotion.ContainsKey(id) &&
           !MobSync.HasVerifiedResidentMob(MobSync.ApiTryGetMobBySyncId(point.Owner)))return true;
        if (n.LeadsEnemyActions)
        {
            if (p[0]!="parry" || p.Length!=9 || !int.TryParse(p[8],out var token) || token<=0) return true;
            // Check the live floor before consuming a token. A guest leading
            // a parked room receives claims via the host's current seat.
            if (n.IsHost ? !IsActiveCombatPeerOnCurrentGrid(n,sender) :
                n.LocalSeat is not {} seat || !seat.Contains(sender) || now-lastSeatAt>3200 ||
                !seat.World.SameGrid(CurrentNativeWorld(me?._level)) || DownOnPeerGrid(sender,seat.World)) return true;
            if(!parryReceipts.Accept(sender,n.MobLease(sender),token))return true;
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
        if (id==0 || !shotLedger.Consistent(id,point)) return true;
        if (p[0]=="turned" && p.Length==10 && int.TryParse(p[8],out int winner) && int.TryParse(p[9],out int receipt))
        {
            // CombatWire exposes a delegated owner as seat 1 for delivery.
            // Its native self-parry still names the actual player on the wire.
            int leader=n.LocalSeat is {Delegated:true} party ? party.Owner : sender;
            if (winner is <1 or >PartyLimits.MaxPlayers || (winner==leader ? receipt!=0 : winner==1 || receipt<=0)) return true;
            // The owner echoes the original request. A stale token must
            // neither retire another flight nor publish a buffered hit.
            if (winner==n.id && pendingParries.TryGetValue(receipt,out var prediction) &&
                (prediction.ShotId>0 && prediction.ShotId!=id || prediction.Contact!=point)) return true;
            shotLedger.Observe(id,point,now);
            shotLedger.End(id,now);
            if (!RetireShot(id) && winner!=n.id && !ShotInUse(id)) lateTurns[id]=now+360;
            if (winner==n.id) ResolvePrediction(n,receipt,true,id);
        }
        if (p[0]!="orb" || shotLedger.Finished(id)) return true;
        GrenadePath? path=null;
        QueenOrbit? turn=null;
        ThroneFuse? fuse=null;
        BeastRock? rock=null;
        ServantArrow? air=null;
        var raw=p;
        if(p.Length is 21 or 24)
        {
            if(point.Kind==1 && QueenOrbit.Read(p[^1],out var stamp))
            {
                if(HoldEarlyQueenOrbit(n,sender,id,point,stamp,p,now))return true;
                turn=stamp;
            }
            else if(point.Kind==1 && BeastRock.Parse(p[^1],out var stone))rock=stone;
            else if(point.Kind==1 && ServantArrow.Parse(p[^1],out var arrow))air=arrow;
            else if(point.Kind==2 && ThroneFuse.Read(p[^1],out var pair))fuse=pair;
            else if(point.Kind!=2 || (path=GrenadePath.Read(p[^1]))==null)return true;
            p=p[..^1];
        }
        if(p.Length is not (20 or 23))return true;
        if (!CoopVisual.Read(p[5..^2],out var image) || image.Id!=id ||
            !int.TryParse(p[^2],out int wireVx) || !int.TryParse(p[^1],out int wireVy) ||
            wireVx is <-8192 or >8192 || wireVy is <-8192 or >8192) return true;
        var motion=(Point:point,Dx:wireVx/1024.0,Dy:wireVy/1024.0,At:now,Path:path);
        if(rock is {} key)
        {
            if(Area!="DookuArena" ||
               MobSync.ApiTryGetMobBySyncId(point.Owner) is not dc.en.mob.boss.DookuBeast {destroyed:false} beast ||
               !MobSync.SameNativeMobLevel(beast._level,me?._level) ||
               boundShots.TryGetValue(id,out var heldRock) &&
                 (!projectiles.TryGetValue(heldRock,out var flight) || flight.Rock!=key) ||
               !beastRocks.Observe(id,point.Owner,key,now))return true;
        }
        else if(beastRocks.Tracks(id))return true;
        if(fuse is {} route)
        {
            if(!RememberThroneFlight(n,id,point,route,now))return true;
        }
        else if(throneFlights.ContainsKey(id))return true;
        if(air is {} release && !BindServantArrow(n,sender,id,point,image,release,motion.Dx,motion.Dy,now,raw))return true;
        if(air==null && (earlyAir.ContainsKey(id) || boundShots.TryGetValue(id,out var bow) &&
           projectiles.TryGetValue(bow,out var inAir) && inAir.Air!=null))return true;
        if(turn is {} tagged && !BindQueenFlight(n,id,point,image,tagged,motion.Dx,motion.Dy,now))return true;
        if(turn==null && boundShots.TryGetValue(id,out var held) &&
           projectiles.TryGetValue(held,out var tracked) && tracked.Turn!=null)return true;
        hostShotMotion[id]=motion;
        shotLedger.Observe(id,point,now,boundShots.ContainsKey(id));
        ObserveBeastShot(point,image,wireVx,wireVy,now);
        if (boundShots.TryGetValue(id,out var native))
        {
            if (!native.destroyed && projectiles.TryGetValue(native,out var local))
            {
                local.RefreshBy=0;
                CorrectHostShot(native,local,motion,now,false);
            }
        }
        else if (!ShotInUse(id) && displays.Count<200)
        {
            if(rock!=null && shotLedger.InLaunchWindow(id,now))return true;
            // The native boss launch runs on the next delayer tick. A bare
            // "nucleus" is a tiny white dot here. Give the corresponding
            // coloured body time to bind, keeping a fallback for a lost cue.
            if(point is {Kind:1,Owner:>0} && image.Group is ("nucleus" or "dookuMiniFireBall") &&
               (beastShotResolver.Tracks(id) ||
                MobSync.ApiTryGetMobBySyncId(point.Owner) is dc.en.mob.boss.Dooku {destroyed:false}) &&
               shotLedger.InLaunchWindow(id,now))return true;
            // The first host frame already has launch velocity; do not wait for a
            // second packet or fit straight-line velocity across a grenade bounce.
            if (!displays.TryGetValue((1,-id),out var view)) displays[(1,-id)]=view=new();
            view.Scope=p[1];
            view.PushAuthoritativeShot(image,now,motion.Dx,motion.Dy);
        }
        return true;
    }

    private static GrenadePath? CaptureGrenadePath(Entity e)
    {
        if(e is not EnemyGrenade {parent:dc.en.mob.Grenader} bomb)return null;
        if(!bomb.useFakePhysics)return default(GrenadePath);
        if(bomb.origin is not {} origin || bomb.target is not {} target)return null;
        return GrenadePath.From(origin.x,origin.y,target.x,target.y);
    }

    private static void CorrectNativeGrenade(EnemyGrenade bomb,NativeShot local,
        GrenadePath? path,bool relocate,double x,double y)
    {
        // Both native setPos methods overwrite origin. Feeding correction
        // positions back as the launch point recursively bends the arc.
        var old=bomb.origin;
        bool change=path!=null && local.LastPath!=path;
        if(change && path is {Ground:true} && bomb.useFakePhysics)bomb.disableFakePhysics();
        if(relocate)
        {
            var level=bomb._level;
            int cx=(int)Math.Floor(x/24),cy=(int)Math.Floor(y/24);
            if(bomb.hasGravity && MobSync.FeetAtCellEdge(y) && level?.map is {} map &&
                cx>0 && cx<map.wid-1 && cy>0 && cy<map.hei && map.getGroundY(cx,cy-1)==cy-1)
                bomb.setPosCase(cx,cy-1,x/24-cx,1.0);
            else bomb.setPosPixel(x,y);
            if(old!=null)bomb.origin=old;
        }
        if(change && path is {Ground:false} arc && bomb.parent is dc.en.mob.Grenader)
        {
            bomb.origin=new dc.tool.FPoint(arc.OriginX,arc.OriginY);
            // Use the native throw to recalculate speed, curve and collision
            // mode once. The existing object, fuse and callback stay intact.
            bomb.throwUsingFakePhysics(arc.TargetX/24-.5,arc.TargetY/24-.5);
        }
        if(path!=null)local.LastPath=path;
    }

    private void CorrectHostShot(Entity e,NativeShot local,(ShotPoint Point,double Dx,double Dy,long At,GrenadePath? Path) motion,long now,bool first)
    {
        if(me?._level is not {} level || locallyTurned(e) || !MobSync.SameNativeMobLevel(e._level,level) || now-motion.At>160) return;
        var pos=local.Point(e);
        var (x,y)=TogetherRules.ProjectileSamplePoint(motion.Point.X,motion.Point.Y,motion.Dx,motion.Dy,now-motion.At);
        double errorX=x-pos.X,errorY=y-pos.Y;
        double gap=Math.Max(Math.Abs(errorX),Math.Abs(errorY));
        double heroDistance=Math.Max(Math.Abs(pos.X-(me.cx+me.xr)*24),Math.Abs(pos.Y-(me.cy+me.yr)*24));
        bool landing=motion.Path is {Ground:true} && local.LastPath!=motion.Path;
        bool relocate=first || gap>5 || landing;
        // Small adjustments near the player are gradual. Always rebase
        // the first contact with the ground before applying its velocity.
        double limit=first||landing||gap>56?double.MaxValue:(heroDistance<60?5:13);
        double px=pos.X+Math.Clamp(errorX,-limit,limit),py=pos.Y+Math.Clamp(errorY,-limit,limit);
        if(e is EnemyGrenade bomb)CorrectNativeGrenade(bomb,local,motion.Path,relocate,px,py);
        else if(relocate && local.Fuse!=null && e is BossGrenade g)
        {
            // #4668 overwrites the original launch position. Never bend
            // the fake-physics arc by restarting it at a sampled position.
            g.cx=(int)Math.Floor(px/24);g.xr=px/24-g.cx;
            g.cy=(int)Math.Floor(py/24);g.yr=py/24-g.cy;
        }
        else if(relocate)e.setPosPixel(px,py);
        e.dx=motion.Dx;
        e.dy=motion.Dy;
    }

    // Native BeholderSpike pierces up to 999 times and has virtually no
    // distance limit. A replayed barrage must not survive the real scream
    // or deal damage when it cannot be matched to an active flight.
    private bool UnconfirmedEyeSpike(NetNode n, dc.en.mob.boss.Beholder eye, dc.en.bu.BeholderSpike spike)
    {
        if (n.DrivesCombat || !MultiplayerSettingsStorage.EnableMobsSync || Area!="BeholderPit") return false;
        return eye.destroyed || eye.bHidden || eye.isDying || spike.destroyed ||
               !projectiles.TryGetValue(spike,out var local) || local.Id<=0 ||
               !boundShots.TryGetValue(local.Id,out var bound) || !SameNativeProxy(bound,spike) ||
               shotLedger.Finished(local.Id) || !hostShotMotion.TryGetValue(local.Id,out var motion) ||
               Environment.TickCount64-motion.At>640;
    }

    private void SendShotSample(NetNode n,Entity obj,NativeShot shot,ShotPoint pos,CoopVisual frame)
    {
        int id=shot.Id;
        int vx=(int)Math.Round(Math.Clamp(obj.dx,-8,8)*1024);
        int vy=(int)Math.Round(Math.Clamp(obj.dy,-8,8)*1024);
        string tail=CaptureGrenadePath(obj) is {} flight?"|"+flight.Wire:"";
        if(shot.Fuse is {} stamp)tail="|"+stamp.Wire;
        if(shot.Rock is {} stone)tail="|"+stone.Wire;
        if(shot.Turn is {} turn && obj is Bullet body)tail="|"+turn.Sample(body).Wire;
        if(shot.Air is {} air)tail="|"+air.Wire;
        n.SendTogether($"orb|{CurrentWorldScope}|{id}|{pos.Wire}|{frame.Wire}|{vx}|{vy}{tail}");
    }

    private void TickShots(NetNode n)
    {
        var scope=CurrentWorldScope;
        if(scope.Length==0) return;
        long now=Environment.TickCount64;
        shotLedger.Prune(now);
        beastShotResolver.Prune(now);
        beastRocks.Prune(now);
        PruneServantVolleys(now);
        foreach(var (key,row) in throneFlights)
            if(now-row.At>2000 && !boundShots.ContainsKey(key))throneFlights.Remove(key);
        foreach(var (finishedId,until) in finishingFuses)
            if(now>=until || !boundShots.ContainsKey(finishedId))RetireShot(finishedId);
        localOnlyReflections.RemoveWhere(e=>e.destroyed || !MobSync.SameNativeMobLevel(e._level,me?._level));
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
            if(shot.Finishing)continue;
            if(shot.AirLaunch!=null)
            {
                // A queued release has never been advertised. In particular
                // neither periodic samples nor a tombstone may race its birth.
                if(obj.destroyed || !n.LeadsEnemyActions || !MobSync.SameNativeMobLevel(obj._level,me._level) ||
                   now-shot.Born>1800)
                {
                    if(obj.destroyed)DiscardPendingArrow(shot,now);
                    projectiles.Remove(obj);
                }
                continue;
            }
            if(shot.LastAirStep)
            {
                if(obj.destroyed || !MobSync.SameNativeMobLevel(obj._level,me._level) ||
                   !ServantArrow.StepPending(shot.AirStepped,obj._level.ftime-shot.AirFinalFrame,now-shot.Born))
                    RetireShot(id);
                continue;
            }
            if(shot.Turn is {} ticket && !CurrentQueenFlight(n,ticket.Session,now))
            {
                if(n.LeadsEnemyActions)
                {
                    projectiles.Remove(obj);
                    if(id>0){boundShots.Remove(id);SendShotGone(n,id);}
                    if(!ticket.Session.Native && !obj.destroyed && obj._level is {destroyed:false} &&
                       !locallyTurned(obj))obj.destroy();
                }
                else if(id>0)RetireShot(id);
                continue;
            }
            if(shot.RefreshBy!=0 && now>=shot.RefreshBy)
            {
                if(id>0)RetireShot(id);
                else projectiles.Remove(obj);
                continue;
            }
            if (!n.DrivesCombat && obj is dc.en.bu.BeholderSpike {destroyed:false} &&
                Area=="BeholderPit" && MultiplayerSettingsStorage.EnableMobsSync &&
                MobSync.SameNativeMobLevel(obj._level,me._level) && !locallyTurned(obj) &&
                (obj._level.boss is dc.en.mob.boss.Beholder {bHidden:true} ||
                 now-shot.Born>680 && (id<=0 || !hostShotMotion.TryGetValue(id,out var activeMotion) ||
                     now-activeMotion.At>680))) obj.destroy();
            if (obj.destroyed || !MobSync.SameNativeMobLevel(obj._level,me._level))
            {
                projectiles.Remove(obj);
                if (id<=0) continue;
                boundShots.Remove(id);
                if (n.LeadsEnemyActions)
                {
                    SendShotGone(n,id,shot.NativeFuseBurst,shot.Blast,shot.AirStepped?shot.Air:null);
                }
                continue;
            }
            if (n.LeadsEnemyActions)
            {
                var pos=shot.Point(obj);
                boundShots[id]=obj;
                shotLedger.Observe(id,pos,now);
#if TOGETHER_QA
                if(shot.Sent==0)QaFlightReceipt(n,obj,shot,pos,now);
#endif
                if (now-shot.Sent<38) continue;
#if TOGETHER_QA
                if(shot.Sent==0 && shot.Turn is {} f && obj is Bullet returned)
                    QaQueenCounter(f.Session.Boss,returned,id,f.Sample(returned),true);
#endif
                shot.Sent=now;
                SendShotSample(n,obj,shot,pos,CaptureVisual(id,"",obj));
            }
            else if (id<=0)
            {
                var pos=shot.Point(obj);
                id=BindReplicaShot(obj,shot,pos,now,true);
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
                    if (lateTurns.Remove(id) || beastShotResolver.Tracks(id) || beastRocks.Tracks(id))
                    {
                        projectiles.Remove(obj);
                        if(!locallyTurned(obj))obj.destroy();
#if TOGETHER_QA
                        QaBeastLateShot(obj,id);
#endif
                        continue;
                    }
                    id=BindReplicaShot(obj,shot,pos,now,false);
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
#if TOGETHER_QA
                QaFlightReceipt(n,obj,shot,pos,now);
#endif
                HideShot(id);
            }
        }
    }
}
