using dc.level;
using ModCore.Utilities;
using Sound=dc.hxd.res.Sound;
using SfxEvent=dc.level._LevelAudio.Event;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Queue<(PartySound Sound,long Received)> pendingSounds=[];
    private readonly SoundWindow[] soundWindows=Enumerable.Range(0,PartyLimits.Slots).Select(_=>new SoundWindow()).ToArray();
    private readonly PartyLifeSounds[] lifeSounds=Enumerable.Range(0,PartyLimits.Slots).Select(_=>new PartyLifeSounds()).ToArray();
    private int soundSerial,localCueSerial;
    private long soundWarning;
    private readonly Dictionary<string,Sound?> gameSounds=new(StringComparer.Ordinal);

    private int nativePickupDepth;

    private bool AllowPartyMix(dc.pr.Level level)
    {
        var cine=level.game?.curCine;
        return cine==null || cine.destroyed || _localFakeDead && IsModFakeDeathCine(cine);
    }

    private (double X,double Y) ListeningPoint()
    {
        var focus=_spectatedRemoteCameraId>0 &&
            TryResolveRemoteCameraTarget(_spectatedRemoteCameraId,out var tracked) &&
            tracked is {destroyed:false} && SameNativeProxy(tracked._level,me._level) ? tracked : me;
        return ((focus.cx+focus.xr)*24,(focus.cy+focus.yr)*24-focus.hei*.5);
    }

    private void InstallPartySounds()
    {
        Hook_LevelAudio.postUpdate += MixPartyAudio;
        // Some native pickups use Audio.playUIEvent instead of LevelAudio.
        // Scope the tap to the real local pickup, never inventory restore,
        // scripts, UI navigation, notifications or our positional playback.
        dc.en.Hook_Hero.applyItemPickEffect += (orig,hero,source,item) =>
        {
            bool listen=source!=null && !SameNativeProxy(source,hero) && SameNativeProxy(hero,me) &&
                SameNativeProxy(source._level,hero._level) && _net is {IsAlive:true,HasRemote:true};
            if(listen)nativePickupDepth++;
            try
            {
                orig(hero,source,item);
#if TOGETHER_QA
                QaTierEffect(hero,source,item);
#endif
            }
            finally {if(listen)nativePickupDepth--;}
        };
        // GenericCell.pickUp (#19181) plays the absorb sample only for
        // an actual pickup and only after the native cooldown permits it.
        dc.en.loot.Hook_GenericCell.pickUp += (orig,cell,hero) =>
        {
            bool listen=_net is {IsAlive:true,HasRemote:true} && SameNativeProxy(hero,me) &&
                SameNativeProxy(cell._level,hero._level);
            if(listen)nativePickupDepth++;
            try {orig(cell,hero);}
            finally {if(listen)nativePickupDepth--;}
        };
        // A real recycle emits a LevelAudio event (#10051). Ignore the
        // same sample played by the inventory screen or other overlays.
        dc.en.inter.Hook_ItemDrop.recycle += (orig,drop,by) =>
        {
            if(_net is not {IsAlive:true,HasRemote:true} n || _localFakeDead || !SameNativeProxy(by,me) ||
               drop._level?.lAudio is not {} audio || !SameNativeProxy(drop._level,me?._level))
            {orig(drop,by);return;}
            var previous=audio.newEvents;
            orig(drop,by);
            try
            {
                long now=Environment.TickCount64;
                if(me is not {destroyed:false,_level:{destroyed:false} level} || !SameNativeProxy(by,me) ||
                   ListeningGroup(n,now) is not {} group || !AllowPartyMix(level) || IsRecoveryBarrierBlocking(n))return;
                int count=0;
                for(var e=audio.newEvents;e!=null && count++<8 && !SameNativeProxy(e,previous);e=e.next)
                {
                    if(PartySound.Recycled(e.snd?.entry?.get_path()?.ToString()) is not {} key)continue;
                    EmitPartyCue(n,group,key,e.volume,e.pitch,(me.cx+me.xr)*24,(me.cy+me.yr)*24-me.hei*.5,now);
                    break;
                }
            }
            catch(Exception ex){WarnPartyAudio(ex);}
        };
        dc.Hook_Audio.playUIEvent += (orig,audio,snd,gain) =>
        {
            var channel=orig(audio,snd,gain);
            if(nativePickupDepth==0 || _net is not {IsAlive:true} n || _localFakeDead)return channel;
            try
            {
                long now=Environment.TickCount64;
                if(PartySound.Id(snd?.entry?.get_path()?.ToString()) is {} key &&
                   PartySound.Pickup(key) && ListeningGroup(n,now) is {} group &&
                   AllowPartyMix(me._level) && !IsRecoveryBarrierBlocking(n))
                {
                    double x=(me.cx+me.xr)*24,y=(me.cy+me.yr)*24-me.hei*.5;
                    EmitPartyCue(n,group,key,gain??1,1,x,y,now);
                }
            }
            catch(Exception ex){WarnPartyAudio(ex);}
            return channel;
        };
    }

    // ShopBooth.buy (#18852) uses a UI event, and the callback from
    // ReplaceItem does not always go through the hooked buy method.
    // Send only the confirmed purchase here. The buyer already heard it.
    private void SharePurchaseSound(NetNode n)
    {
        try
        {
            long now=Environment.TickCount64;
            if(_localFakeDead || me is not {destroyed:false,life:>0,_level:{destroyed:false} level} ||
               !AllowPartyMix(level) || IsRecoveryBarrierBlocking(n) || ListeningGroup(n,now) is not {} group)return;
            EmitPartyCue(n,group,PartySound.Purchase,1,1,(me.cx+me.xr)*24,(me.cy+me.yr)*24-me.hei*.5,now);
        }
        catch(Exception ex){WarnPartyAudio(ex);}
    }

    // The guest's ItemDrop.onActivate is suppressed for a shared key until
    // the host confirms it. Restore the short event at native gain (#10050)
    // here, on the picker. The normal LevelAudio tap shares it once.
    private void PlayConfirmedKey(int x,int y)
    {
        try
        {
            if(_localFakeDead || me is not {destroyed:false,life:>0,_level:{destroyed:false,lAudio:{} audio} level} ||
                !AllowPartyMix(level) || !DynamicDrop.WithinReach(me.cx,me.cy,x,y) ||
                LoadPartyClip("epick_key") is not {} clip)return;
            audio.playEventAt(clip,x*24+12,y*24+12,.5,1,"pickupKey".AsHaxeString());
        }
        catch(Exception error){WarnPartyAudio(error);}
    }

    private void WarnPartyAudio(Exception error)
    {
        if(Environment.TickCount64<soundWarning)return;
        soundWarning=Environment.TickCount64+15000;
        Logger.Warning(error,"[Relay] Could not mix a party sound");
    }

    // Opening a shrine is itself a reliable world event. Run the native
    // break animation once on the live offer, never from spent-item replay.
    // Native breakIt uses a non-positional sound. Attach it to this shrine
    // and respect the listener's mix instead of sending a second SFX packet.
    private void ShowOpenedShrine(NetNode n,int picker,WorldPickups.Receipt receipt)
    {
        if(receipt.Dynamic || receipt.X<0 || receipt.Y<0)return;
        try
        {
            if(FindScroll(receipt.X,receipt.Y) is not dc.en.inter.UpgradeShrine
               {destroyed:false,item:not null,icon:not null,spr:not null,_level.lAudio:{} audio} shrine)return;
            int x=(int)Math.Round((shrine.cx+shrine.xr)*24);
            int y=(int)Math.Round((shrine.cy+shrine.yr)*24-shrine.hei*.5);
            var before=audio.newEvents;
            shrine.breakIt();
            for(var e=audio.newEvents;e!=null && !SameNativeProxy(before,e);e=e.next)
            {
                if(PartySound.Id(e.snd?.entry?.get_path()?.ToString())!="epick_scroll_breakglass")continue;
                e.pos=new dc.h2d.col.Point(HaxeProxy.Runtime.Ref<double>.Null,HaxeProxy.Runtime.Ref<double>.Null){x=x,y=y};
                if(picker!=n.id)
                {
                    var point=ListeningPoint();
                    var sound=new PartySound(actorEpoch,0,picker,-receipt.Ticket,"epick_scroll_breakglass",x,y,100,(int)Math.Round(e.pitch*100));
                    e.volume=AllowPartyMix(me._level)?sound.Volume(point.X,point.Y,MultiplayerSettingsStorage.PartyVolume):0;
#if TOGETHER_QA
                    if(qaListen && e.volume>0)QaHear(audio,e,sound,e.volume);
#endif
                }
                break;
            }
        }
        catch(Exception error){WarnPartyAudio(error);}
    }

    private CombatSeat? ListeningGroup(NetNode n,long now)
    {
        if(n!=_net || personalNet!=n || !LobbySession._inActualRun || actorEpoch<=0 ||
           !n.IsAlive || !n.HasRemote || IsRemoteKingTransitionActive ||
           me is not {destroyed:false,_level:{destroyed:false} level} ||
           !SameNativeProxy(level.game?.curLevel,level) || !n.IsHost && now-lastSeatAt>3200 ||
           WatchGroup(n) is not {Count:>=2} group || !group.Contains(n.id) ||
           !group.World.SameGrid(CurrentNativeWorld(level)))return null;
        return group;
    }

    // Capture the actual sound (including material, variant, pitch and
    // intensity) determined by native code. Incoming events are inserted
    // AFTER this scan, so a replicated sound can never echo through a peer.
    private void MixPartyAudio(Hook_LevelAudio.orig_postUpdate orig,LevelAudio audio)
    {
        if((audio.newEvents!=null || pendingSounds.Count!=0) && _net is {IsAlive:true} n &&
           me is {destroyed:false,_level:{destroyed:false} level} && SameNativeProxy(level.lAudio,audio))
        {
            try
            {
                long now=Environment.TickCount64;
                if(ListeningGroup(n,now) is {} group && AllowPartyMix(level) && !IsRecoveryBarrierBlocking(n))
                {
                    if(!_localFakeDead && me.life>0 && !LocalMenuOpen)
                    {
                        int count=0;
                        for(var e=audio.newEvents;e!=null && count++<48;e=e.next)
                            CaptureSound(n,group,e,now);
                    }
                    if(pendingSounds.Count!=0)PlayPartySounds(n,group,audio,now);
                }
                else pendingSounds.Clear();
            }
            catch(Exception error)
            {
                pendingSounds.Clear();
                WarnPartyAudio(error);
            }
        }
        orig(audio);
#if TOGETHER_QA
        InspectPartyAudio(audio);
#endif
    }

    private void CaptureSound(NetNode n,CombatSeat group,SfxEvent e,long now)
    {
        if(e.loop || e.holdCond!=null || e.channel!=null || e.volume<=0 ||
           !double.IsFinite(e.volume) || !double.IsFinite(e.pitch) || e.pitch<=0 || e.snd?.entry is not {} file)return;
        var target=e.target;
        if(target!=null && !SameNativeProxy(target,me) && !devices.ContainsKey(target) &&
           (target.destroyed || !locallyTurned(target)))return;
        string? path=file.get_path()?.ToString();
#if TOGETHER_QA
        if(qaListen)Logger.Information("[SfxQA] local id={Id} path={Path} group={Group} vol={Gain:F2} pitch={Pitch:F2}",
            n.id,path,e.group?.ToString(),e.volume,e.pitch);
#endif
        if(PartySound.Id(path) is not {} key || PartySound.FromState(key))return;
        double px=(me.cx+me.xr)*24,py=(me.cy+me.yr)*24-me.hei*.5,x=px,y=py;
        if(e.pos is {} p){x=p.x;y=p.y;}
        else if(target!=null && !SameNativeProxy(target,me))
        {
            if(target.destroyed || !SameNativeProxy(target._level,me._level))return;
            x=(target.cx+target.xr)*24;y=(target.cy+target.yr)*24-target.hei*.5;
        }
        EmitPartyCue(n,group,key,e.volume,e.pitch,x,y,now);
    }

    private void EmitPartyCue(NetNode n,CombatSeat group,string key,double volume,double pitch,double x,double y,long now)
    {
        if(!double.IsFinite(volume) || volume<=0 || !double.IsFinite(pitch) || pitch<=0 ||
           !double.IsFinite(x) || !double.IsFinite(y))return;
        var sound=new PartySound(actorEpoch,group.Epoch,n.id,++soundSerial,key,(int)Math.Round(x),(int)Math.Round(y),
            (int)Math.Round(Math.Min(volume,1.5)*100),(int)Math.Round(Math.Clamp(pitch,.45,2.05)*100));
        if(!sound.Valid(group,actorEpoch,n.id) ||
           !sound.Near((me.cx+me.xr)*24,(me.cy+me.yr)*24-me.hei*.5,key[0]=='a'?4:23) ||
           !soundWindows[n.id].Accept(sound,now))return;
        if(n.IsHost)RoutePartySound(n,group,sound);
        else n.SendTogether(sound.Encode());
    }

    private void RoutePartySound(NetNode n,CombatSeat group,PartySound sound)
    {
        string? packet=null;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            if(id==sound.Actor || !group.Contains(id) || !ConfirmedSeatMember(n,group,id))continue;
            n.SendTogetherTo(id,packet??=sound.Encode());
        }
    }

    private void ReceivePartySound(NetNode n,int sender,string[] p)
    {
        if(n!=_net || personalNet!=n || actorEpoch<=0 || !n.IsAlive || !LobbySession._inActualRun ||
           sender is <1 or >PartyLimits.MaxPlayers)return;
        long now=Environment.TickCount64;
        // A host in another biome still routes between the two guests on
        // this exact floor. The host's local mixer never receives that cue.
        var group=n.IsHost?assignments[sender]:ListeningGroup(n,now);
        if(group==null || PartySound.Parse(p,group,actorEpoch,sender,n.IsHost,n.id) is not {} sound)return;
        if(n.IsHost && (!ConfirmedSeatMember(n,group,sender) ||
           !TryGetAuthorityPeer(n,sender,out var world,out int cx,out int cy,false) || !world.SameGrid(group.World) ||
           !sound.Near(cx*24+12,cy*24+12,40)))return;
        if(!soundWindows[sound.Actor].Accept(sound,now))return;
        if(n.IsHost)RoutePartySound(n,group,sound);
        if(!group.Contains(n.id) || me?._level is not {} level || !AllowPartyMix(level) || pendingSounds.Count>=20)return;
        pendingSounds.Enqueue((sound,now));
    }

    // Mod revives bypass the native game-over / extra-life jingles.
    // Use the two short native clips through the world's spatial mixer.
    // No additional packet, no global jingle, no sound on rejoin or room change.
    private void ReceiveLifeSound(NetNode n,TeamStatus card,long now)
    {
        int id=card.Player;
        if(id is <1 or >PartyLimits.MaxPlayers || id==n.id)return;
        try
        {
            var group=RescueGroup(n,id);
            string? key=lifeSounds[id].Observe(actorEpoch,group?.Epoch??0,card.Down,now);
            if(key==null || group==null || !AllowPartyMix(me._level) || pendingSounds.Count>=20 ||
               !locations.TryGetValue(id,out var loc) || now-loc.Seen>2800 ||
               loc.Map!=group.World.Map || loc.Branch!=group.World.Branch)return;
            var sound=new PartySound(actorEpoch,group.Epoch,id,int.MaxValue-++localCueSerial,key,
                loc.X*24+12,loc.Y*24+6,key=="ahero_die"?90:68,100);
            if(sound.Valid(group,actorEpoch,id))pendingSounds.Enqueue((sound,now));
        }
        catch(Exception error){WarnPartyAudio(error);}
    }

    private Sound? LoadPartyClip(string key)
    {
        if(gameSounds.TryGetValue(key,out var sound))return sound;
        if(PartySound.Path(key) is not {} path)return null;
        var resource=path.AsHaxeString();
        var loader=dc.hxd.Res.Class.get_loader();
        if(loader!=null && loader.exists(resource))sound=loader.load(resource)?.toSound();
        if(gameSounds.Count>=256)gameSounds.Clear();
        return gameSounds[key]=sound;
    }

    private void PlayPartySounds(NetNode n,CombatSeat group,LevelAudio audio,long now)
    {
        double slider=MultiplayerSettingsStorage.PartyVolume;
        var (x,y)=ListeningPoint();
        int budget=7;
        while(pendingSounds.TryDequeue(out var item))
        {
            var cue=item.Sound;
            if(budget<=0 || slider<=0 || now-item.Received>PartySound.LifetimeMs || cue.Actor==n.id ||
                !cue.Valid(group,actorEpoch,cue.Actor))continue;
            double gain=cue.Volume(x,y,slider);
            if(gain<.008 || LoadPartyClip(cue.Key) is not {} clip)continue;
            // A separate group prevents native same-frame aggregation from
            // centering the two players' footsteps on their midpoint.
            var evt=audio.playEventAt(clip,cue.X,cue.Y,gain,cue.Pitch*.01,$"coop{cue.Actor}_{cue.Key}".AsHaxeString());
            budget--;
#if TOGETHER_QA
            if(qaListen)QaHear(audio,evt,cue,gain);
#endif
        }
    }
}
