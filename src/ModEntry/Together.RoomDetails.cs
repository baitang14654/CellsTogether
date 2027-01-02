using dc;
using dc.en;
using dc.en.inter;
using dc.en.inter.door;
using dc.en.inter.zdoor;
using dc.en.loot;
using dc.tool;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Door snapshots are local to the visible branch. Rune receipts have
    // their own lifetime across a host changing levels (Together.RuneGround).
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

    [ThreadStatic] private static PreciousItem? checkingAutoPickup;
    private void InstallRoomDetails()
    {
        InstallEncounterDoors();
        InstallRunePresentation();
        // #7327 pc1278 destroys a PreciousItem unconditionally after
        // pickUp returns. A network wait inside pickUp is too late. Hold
        // the eligibility check for this contact only, not the magnet or
        // fixedUpdate probes which call the same method from a distance.
        Hook_Loot.pickUpdate+=(orig,drop)=>
        {
            if(drop is not PreciousItem item || _net is not {IsAlive:true,IsHost:false})
            {orig(drop);return;}
            var prior=checkingAutoPickup;
            checkingAutoPickup=item;
            try{orig(drop);}
            finally{checkingAutoPickup=prior;}
        };
        Hook_Loot.canBePickedUpBy+=(orig,drop,by)=>
        {
            if(!orig(drop,by))return false;
            if(checkingAutoPickup is not {} item || !SameNativeProxy(item,drop) ||
               !SameNativeProxy(by,me) || item.magnetedTo is dc.en.mob.U28_VacuumCleaner ||
               _net is not {IsAlive:true,IsHost:false} || !LobbySession._inActualRun)return true;
            if(RequestSharedRune(item))return false;
            if(!TogetherRules.Keys.Contains(WorldKeyKind(item)))return true;
            if(AlreadyPickedKey(item)){checkScrolls.Add(item);return false;}
            return !TryPreciousKeyPickup(item,()=>{});
        };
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


    private void ResetRoomDetails(string scope)
    {
        roomDetailScope=scope;
        ResetVisibleRunes();
        nextRoomDetailBroadcast=0;
        reportedMissingDoor.Clear();
    }

    private void TickRoomDetails(NetNode n)
    {
        if(CurrentWorldScope is not {Length:>0} scope || me?._level?.entities==null ||
           IsRemoteKingTransitionActive) return;
        if(roomDetailScope!=scope) ResetRoomDetails(scope);
        long now=Environment.TickCount64;
        TickGroundRunes(n,me._level,now);
        TickRunePresentation(n,me._level);
        if(!n.DrivesMap || !n.IsHost && (n.LocalSeat is not {MapDelegated:true,Count:>1} group ||
            !group.World.SameGrid(CurrentNativeWorld(me._level))))return;
        if(now<nextRoomDetailBroadcast) return;
        nextRoomDetailBroadcast=now+550;
        PublishResidentDoors(n,me._level,scope,0);
        if(!n.IsHost)return;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
            if(TryGetHostResidentCombatBranch(n,peer,out var resident,out var verified,out _,out _,requireReady:false))
                PublishResidentDoors(n,resident,FingerprintScope(verified),peer);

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
                // lockZDoor is a constructor parameter (#14121), not usage.
                // The streak belongs to the encounter. A timed trial is
                // evaluated on each hero's own clock, including a late arrival.
                bool earned=z is ChallengeZDoor {type:dc.level.ZDoorType.PerfectKills} challenge && SidePassage.EarnedChallenge(
                    z.GetType()==typeof(ChallengeZDoor),challenge.isArrival,z.lockZDoor,challenge.state);
                int flags=(earned?1:0)|(z is MonsterDoor {isBroken:true}?2:0)|
                    (showWitness?4:0)|(z is ConditionalZDoor {isOpen:true}?8:0);
                Send($"zDoorState|{scope}|{z.cx}|{z.cy}|{z.linkId}|{dest}|{flags}|{variant}");
            }
            else if(all.getDyn(i) is TriggeredDoor {destroyed:false} door)
            {
                bool open=!door._closed || door.openFactor>0.95;
                bool released=defeatedGates.Contains((scope,door.cx,door.cy));
                if(!released && !SidePassage.PublishTrigger(peer!=0,door.broken,door.locked,open,!door.broken && CollectorDoor(door)))continue;
                if(!ShareTrigger(door,scope,door.broken,released,open,door.locked))continue;
                int state=(door.locked?1:0)|(open?2:0)|(door.broken?4:0)|(released?8:0);
                Send($"tDoorState|{scope}|{door.cx}|{door.cy}|{state}");
            }
        }
    }

    private bool ReceiveRoomDetails(NetNode n,int sender,string[] p)
    {
        if(p[0] is "runeDrop" or "runePlace" or "runeTake" or "runeGone" or "runeTaken")
        {
            ReceiveGroundRune(n,sender,p);
            return true;
        }
        if(p[0] is not ("zDoorState" or "tDoorState"))return false;
        if(p.Length<3 || !CoopWorldScope.Matches(CurrentWorldScope,p[1]) ||
           IsRemoteKingTransitionActive || me?._level?.entities is not {} list) return true;
        if(roomDetailScope!=p[1]) ResetRoomDetails(p[1]);
        if(p[0]=="tDoorState")
        {
            if(n.IsHost || sender!=1 || p.Length!=5 || !int.TryParse(p[2],out int tx) ||
               !int.TryParse(p[3],out int ty) || !int.TryParse(p[4],out int bits) || bits is <0 or >15) return true;
            for(int i=0;i<list.length;i++)
                if(list.getDyn(i) is TriggeredDoor door && !door.destroyed && door.cx==tx && door.cy==ty)
                {
                    bool locked=(bits&1)!=0, open=(bits&2)!=0, broken=(bits&4)!=0;
                    if(door.broken) break;
                    bool released=(bits&8)!=0;
                    if(!ShareTrigger(door,p[1],broken,released,open,locked))break;
                    if(released)defeatedGates.Add((p[1],tx,ty));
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
                if((flags&1)!=0 && !found.lockZDoor && found.linkId==link &&
                   found.GetType()==typeof(ChallengeZDoor) &&
                   found is ChallengeZDoor {type:dc.level.ZDoorType.PerfectKills,isArrival:false,hsDarkDoor:{destroyed:false}} challenge &&
                   challenge.state!=1)challenge.permaOpen();
                if((flags&4)!=0 && found.spr is {destroyed:false})found.visible=true;
                if(found is ConditionalZDoor {isOpen:false,willOpen:false,hsDoor:{destroyed:false}} conditional &&
                    (flags&8)!=0)conditional.open();
                if(found is MonsterDoor {isBroken:false} mon && (flags&2)!=0)
                {
                    mon.isBroken=true;
                    if(mon.spr is {destroyed:false})mon.updateDoorSkin();
                }
            }
            else if(reportedMissingDoor.Count<48 && reportedMissingDoor.Add($"{p[7]}:{link}:{zx}:{zy}"))
                Logger.Warning("[Together][Doors] Native counterpart absent/ambiguous scope={Scope} variant={Variant} to={Dest} at {X},{Y}",
                    p[1],p[7],p[5],zx,zy);
            return true;
        }
        return true;
    }
}
