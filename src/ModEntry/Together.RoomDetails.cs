using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.zdoor;
using dc.en.loot;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed record RuneGround(Entity Entity,string Key,int Kind,long Seen);
    private readonly Dictionary<int,RuneGround> hostGroundRunes=new();
    private readonly Dictionary<int,RuneGround> guestGroundRunes=new();
    private readonly Dictionary<int,(long Next,long Until)> requestedGroundRunes=new();
    private string roomDetailScope="";
    private long nextRoomDetailBroadcast;
    private readonly HashSet<string> reportedMissingDoor=new(StringComparer.Ordinal);

    private static int RuneDropKind(Entity e)=>e switch {PreciousItem=>1,ItemDrop=>2,_=>0};
    private static string NativeRuneGroundKey(Entity e)=>e switch
    {
        PreciousItem {item:{} i}=>Kind(i),
        ItemDrop {item:{} i}=>Kind(i),
        _=>""
    };

    private void InstallRoomDetails()
    {
        Hook_PreciousItem.pickUp+=(orig,drop,hero)=>
        {
            if(SameNativeProxy(hero,me) && RequestSharedRune(drop)) return;
            orig(drop,hero);
        };
        Hook_ItemDrop.onActivate+=(orig,drop,hero,held)=>
        {
            if(SameNativeProxy(hero,me) && ItemDropCanReachPickItem(drop,hero,held) && RequestSharedRune(drop)) return;
            orig(drop,hero,held);
        };
    }

    private bool RequestSharedRune(Entity entity)
    {
        if(_net is not {IsAlive:true,IsHost:false} n || !LobbySession._inActualRun ||
           CurrentWorldScope is not {Length:>0} scope || !SameNativeProxy(me?._level,entity._level) ||
           !TogetherRules.SharedRune(NativeRuneGroundKey(entity))) return false;
        long now=Environment.TickCount64;
        foreach(var (id,row) in guestGroundRunes)
            if(SameNativeProxy(row.Entity,entity))
            {
                var pending=requestedGroundRunes.GetValueOrDefault(id);
                if(pending.Next<=now)
                {
                    requestedGroundRunes[id]=(now+420,now+4600);
                    SendRuneTake(n,scope,id);
                }
                return true;
            }
        // A locally generated copy without a host token cannot award a room rune.
        return true;
    }

    private void SendRuneTake(NetNode n,string scope,int id)
    {
        // The player can click during the first frame in range while the host still
        // has their previous half-second position. Send the same scoped position
        // as ordinary movement before the request; the host still verifies the token.
        if(TryGetCurrentVisibilityContext(out var map,out var branch) && me!=null)
            n.SendTogether($"loc|{n.id}|{map}|{branch}|{me.cx}|{me.cy}|{(TravelReady?1:0)}");
        n.SendTogether($"runeTake|{scope}|{id}");
#if TOGETHER_QA
        if(Environment.GetEnvironmentVariable("TOGETHER_SCENARIO")=="rune6410")
            Logger.Information("[QA6410][RUNE] sent native guest pickup token={Id} tile={X},{Y} map={Scope}",id,me?.cx,me?.cy,scope);
#endif
    }

    private void ResetRoomDetails(string scope)
    {
        roomDetailScope=scope;
        hostGroundRunes.Clear();
        guestGroundRunes.Clear();
        requestedGroundRunes.Clear();
        nextRoomDetailBroadcast=0;
        reportedMissingDoor.Clear();
    }

    private void TickRoomDetails(NetNode n)
    {
        if(CurrentWorldScope is not {Length:>0} scope || me?._level?.entities is not {} entities ||
           IsRemoteKingTransitionActive) return;
        if(roomDetailScope!=scope) ResetRoomDetails(scope);
        long now=Environment.TickCount64;
        if(!n.IsHost)
        {
            foreach(var (id,retry) in requestedGroundRunes.ToArray())
            {
                if(now>=retry.Until || !guestGroundRunes.TryGetValue(id,out var row) ||
                    row.Entity.destroyed || row.Entity._level!=me._level ||
                    System.Math.Abs(row.Entity.cx-me.cx)>5 || System.Math.Abs(row.Entity.cy-me.cy)>5)
                {requestedGroundRunes.Remove(id);continue;}
                if(now<retry.Next)continue;
                requestedGroundRunes[id]=(now+420,retry.Until);
                SendRuneTake(n,scope,id);
            }
            return;
        }
        if(now<nextRoomDetailBroadcast) return;
        nextRoomDetailBroadcast=now+550;
        PublishResidentDoors(n,me._level,scope,0);
        for(int peer=2;peer<=4;peer++)
            if(TryGetHostResidentCombatBranch(n,peer,out var resident,out var verified,out _,out _,requireReady:false))
                PublishResidentDoors(n,resident,FingerprintScope(verified),peer);
        for(int i=0;i<entities.length;i++)
        {
            if(entities.getDyn(i) is not Entity e || e.destroyed) continue;
            int kind=RuneDropKind(e);
            if(kind==0 || !TogetherRules.SharedRune(NativeRuneGroundKey(e))) continue;
            int id=e.__uid;
            if(id<=0) continue;
            string key=NativeRuneGroundKey(e);
            hostGroundRunes[id]=new(e,key,kind,now);
            n.SendTogether($"runeDrop|{scope}|{id}|{key}|{kind}|{e.cx}|{e.cy}");
        }
        foreach(var (id,row) in hostGroundRunes.ToArray())
            if(row.Entity.destroyed || row.Seen!=now)
            {
                hostGroundRunes.Remove(id);
                n.SendTogether($"runeGone|{scope}|{id}");
                // A normal host pickup runs vanilla's own animation and acquisition.
                // Snapshot its resulting native unlock as well as guest-initiated pickups.
                if(me._level.game?.user?.itemMeta?.hasPermanentItem(row.Key.AsHaxeString())==true)
                    MarkSharedResourcesChanged();
            }
    }

    private static void ShowRuneAcquired(string key)
    {
        string label=key switch
        {
            "LadderKey"=>"Vine Rune", "CustomKey"=>"Customization Rune",
            "TeleportKey"=>"Teleportation Rune", "BreakableGroundKey"=>"Ram Rune", "WallJumpKey"=>"Spider Rune",
            _=>key
        };
        DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI.MultiplayerUI.PushSystemMessage(LobbySession.Localize(label),4.0);
    }

    // CollectorPanelNpc.setDoor owns every triggered door in its own room.
    // Each player has a separate cell balance, so let vanilla evaluate that lock.
    private static bool CollectorDoor(TriggeredDoor door)
    {
        if(door._level is not {map:{} map,entities:{} all} || map.getRoomAt(door.cx,door.cy) is not {} room)return false;
        for(int i=0;i<all.length;i++)
            if(all.getDyn(i) is dc.en.inter.npc.CollectorPanelNpc {destroyed:false} npc &&
                map.getRoomAt(npc.cx,npc.cy)?.id==room.id)return true;
        return false;
    }

    private void PublishResidentDoors(NetNode n,dc.pr.Level level,string scope,int peer)
    {
        if(scope.Length==0 || level.entities is not {} all)return;
        void Send(string text){if(peer==0)n.SendTogether(text);else n.SendTogetherTo(peer,text);}
        for(int i=0;i<all.length && i<4096;i++)
        {
            if(all.getDyn(i) is ZDoor {destroyed:false,destMap:{} destMap} z &&
               destMap.id?.ToString() is {} dest && LobbySession.IsRoomResourceId(dest))
            {
                string variant=z.GetType().Name;
                if(!LobbySession.IsRoomResourceId(variant))continue;
                // Visibility of a dormant native level belongs to that camera.
                // Never broadcast a dormant camera's false bit as a hidden door.
                bool showWitness=peer==0 && z.visible && z.GetType()!=typeof(ZDoor);
                int flags=(z.lockZDoor?1:0)|(z is MonsterDoor {isBroken:true}?2:0)|
                    (showWitness?4:0)|(z is ConditionalZDoor {isOpen:true}?8:0);
                Send($"zDoorState|{scope}|{z.cx}|{z.cy}|{z.linkId}|{dest}|{flags}|{variant}");
            }
            else if(all.getDyn(i) is TriggeredDoor {destroyed:false} door && (door.broken || !CollectorDoor(door)))
            {
                int state=(door.locked?1:0)|((!door._closed || door.openFactor>0.95)?2:0)|(door.broken?4:0);
                Send($"tDoorState|{scope}|{door.cx}|{door.cy}|{state}");
            }
        }
    }

    private bool ReceiveRoomDetails(NetNode n,int sender,string[] p)
    {
        if(p[0] is not ("runeDrop" or "runeTake" or "runeGone" or "runeTaken" or "zDoorState" or "tDoorState")) return false;
        if(p.Length<3 || !CoopWorldScope.Matches(CurrentWorldScope,p[1]) ||
           IsRemoteKingTransitionActive || me?._level?.entities is not {} list) return true;
        if(roomDetailScope!=p[1]) ResetRoomDetails(p[1]);
        if(p[0]=="tDoorState")
        {
            if(n.IsHost || sender!=1 || p.Length!=5 || !int.TryParse(p[2],out int tx) ||
               !int.TryParse(p[3],out int ty) || !int.TryParse(p[4],out int bits) || bits is <0 or >7) return true;
            for(int i=0;i<list.length;i++)
                if(list.getDyn(i) is TriggeredDoor door && !door.destroyed && door.cx==tx && door.cy==ty)
                {
                    bool locked=(bits&1)!=0, open=(bits&2)!=0, broken=(bits&4)!=0;
                    if(door.broken) break;
                    if(broken)
                    {
                        door.life=0;
                        door.onDie();
                    }
                    else
                    {
                        if(open==door._closed)
                        {
                            if(open)
                            {
                                door.locked=false;
                                door.openFast(1,null);
                            }
                            else door.closeFast(null);
                        }
                        door.locked=locked;
                    }
                    break;
                }
            return true;
        }
        if(p[0]=="zDoorState")
        {
            if(n.IsHost || sender!=1 || p.Length!=8 || !int.TryParse(p[2],out int zx) ||
                !int.TryParse(p[3],out int zy) || !int.TryParse(p[4],out int link) ||
                !int.TryParse(p[6],out int flags) || flags is <0 or >15 ||
                !LobbySession.IsRoomResourceId(p[5]) || !LobbySession.IsRoomResourceId(p[7]))return true;
            ZDoor? found=null;bool ambiguous=false;
            for(int i=0;i<list.length && i<4096;i++)
            {
                if(list.getDyn(i) is not ZDoor {destroyed:false} z || z.cx!=zx || z.cy!=zy ||
                   z.GetType().Name!=p[7] || z.destMap?.id?.ToString()!=p[5])continue;
                if(z.linkId==link){found=z;ambiguous=false;break;}
                if(found!=null)ambiguous=true;
                found=z;
            }
            if(found!=null && !ambiguous)
            {
                found.lockZDoor=(flags&1)!=0;
                if((flags&4)!=0 && found.spr is {destroyed:false})found.visible=true;
                if(found is ConditionalZDoor {isOpen:false,willOpen:false,hsDoor:{destroyed:false}} conditional &&
                    (flags&8)!=0)conditional.open();
                if(found is MonsterDoor mon && mon.isBroken!=((flags&2)!=0))
                {
                    mon.isBroken=(flags&2)!=0;
                    if(mon.spr is {destroyed:false})mon.updateDoorSkin();
                }
            }
            else if(reportedMissingDoor.Count<48 && reportedMissingDoor.Add($"{p[7]}:{link}:{zx}:{zy}"))
                Logger.Warning("[Together][Doors] Native counterpart absent/ambiguous scope={Scope} variant={Variant} to={Dest} at {X},{Y}",
                    p[1],p[7],p[5],zx,zy);
            return true;
        }
        if(!int.TryParse(p[2],out int serial) || serial<=0) return true;
        if(n.IsHost)
        {
            if(p[0]!="runeTake" || p.Length!=3 || sender is <2 or >4 ||
               !hostGroundRunes.TryGetValue(serial,out var entry) || entry.Entity.destroyed ||
               entry.Entity._level!=me._level || NativeRuneGroundKey(entry.Entity)!=entry.Key ||
               me._level.game?.user?.itemMeta is not {} meta) return true;
            if(!RoomResourceNearPeer(sender,entry.Entity.cx,entry.Entity.cy))
            {
                Logger.Debug("[Together][Runes] Busy pickup token {Id} waits for current player position in the same room",serial);
                return true;
            }
            // Grant the host's native permanent key, never replay a distant pickup's
            // FX/cinematic with the host hero, and never accept a bare key string.
            var nativeKey=entry.Key.AsHaxeString();
            bool existed=meta.hasPermanentItem(nativeKey);
            if(!existed && (!meta.addPermanentItem(nativeKey) || !meta.hasPermanentItem(nativeKey))) return true;
            hostGroundRunes.Remove(serial);
            entry.Entity.destroy();
            MarkSharedResourcesChanged();
            nextRoomRunePulse=0;
            TickAuthoritativeRunes(n);
            n.SendTogether($"runeTaken|{p[1]}|{serial}|{entry.Key}|{sender}");
            if(!existed) ShowRuneAcquired(entry.Key);
            Logger.Information("[Together][Runes] Native host ground rune consumed peer={Peer} key={Rune} token={Id}",sender,entry.Key,serial);
            return true;
        }
        if(sender!=1) return true;
        if(p[0]=="runeTaken")
        {
            if(p.Length!=5 || !TogetherRules.SharedRune(p[3]) || !int.TryParse(p[4],out int picker) || picker is <2 or >4) return true;
            bool requested=requestedGroundRunes.Remove(serial);
            if(guestGroundRunes.Remove(serial,out var item) && item.Key==p[3] && !item.Entity.destroyed &&
                item.Entity._level==me._level)item.Entity.destroy();
            if(picker==n.id && requested)ShowRuneAcquired(p[3]);
            return true;
        }
        if(p[0]=="runeGone" && p.Length==3)
        {
            requestedGroundRunes.Remove(serial);
            if(guestGroundRunes.Remove(serial,out var removed) && !removed.Entity.destroyed &&
               removed.Entity._level==me._level) removed.Entity.destroy();
            return true;
        }
        if(p[0]!="runeDrop" || p.Length!=7 || !TogetherRules.SharedRune(p[3]) ||
           !int.TryParse(p[4],out int kind) || kind is not (1 or 2) ||
           !int.TryParse(p[5],out int x) || !int.TryParse(p[6],out int y) ||
           x is <0 or >50000 || y is <0 or >50000) return true;
        if(me._level.game?.user?.itemMeta is {} pocket && pocket.hasPermanentItem(p[3].AsHaxeString())) return true;
        if(guestGroundRunes.TryGetValue(serial,out var existing) && !existing.Entity.destroyed)
        {
            if(existing.Key==p[3] && (System.Math.Abs(existing.Entity.cx-x)>2 || System.Math.Abs(existing.Entity.cy-y)>2))
                existing.Entity.setPosCase(x,y,null,null);
            return true;
        }
        Entity? ground=null;
        for(int i=0;i<list.length;i++)
            if(list.getDyn(i) is Entity e && !e.destroyed && RuneDropKind(e)==kind &&
               NativeRuneGroundKey(e)==p[3] && System.Math.Abs(e.cx-x)<=2 && System.Math.Abs(e.cy-y)<=2 &&
               !guestGroundRunes.Values.Any(v=>v.Entity==e))
            { ground=e;break; }
        if(ground==null)
        {
            if(guestGroundRunes.Count>=16) return true;
            var item=InventItem.Class.fromItem(p[3].AsHaxeString(),null);
            if(item?._itemData==null) return true;
            if(kind==1) ground=new PreciousItem(me._level,x,y,item);
            else
            {
                // The Haxe constructor does not complete an ItemDrop spawn. In native
                // paths .init() sets up its process and sprite before the next update.
                // Without it a real CustomKey crashes the guest in libs.Process._update.
                var drop=new ItemDrop(me._level,x,y,item,true,Ref<bool>.Null);
                drop.init();
                ground=drop;
            }
        }
        guestGroundRunes[serial]=new(ground,p[3],kind,Environment.TickCount64);
#if TOGETHER_QA
        Logger.Information("[QA648][RUNE] exact host drop bound to native guest ground entity {Key}#{Id} type={Kind} x={X},y={Y}",p[3],serial,ground.GetType().Name,x,y);
#endif
        return true;
    }
}
