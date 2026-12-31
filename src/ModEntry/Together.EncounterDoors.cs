using dc.en;
using dc.en.inter;
using dc.en.inter.door;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // v35 #6891 picks the nearest triggerable in the room. #21388 toggles it
    // even if an earlier entrant has already sealed their own copy of the door.
    private readonly HashSet<(string Scope,int X,int Y)> personalGates=[];
    private readonly HashSet<(string Scope,int X,int Y)> defeatedGates=[];

    private void InstallEncounterDoors()
    {
        Hook_TriggeredDoor.onDistantTrigger+=(orig,door,trigger,by)=>
        {
            if(_net is not {IsAlive:true} || !LobbySession._inActualRun || trigger is not HiddenTrigger ||
               !SameNativeProxy(by,me) || !SameNativeProxy(door._level,me?._level) ||
               CurrentWorldScope is not {Length:>0} scope)
            {orig(door,trigger,by);return;}
            var key=(scope,door.cx,door.cy);
            if(defeatedGates.Contains(key) && !door._closed)return;
            bool entrance=!door._closed && door.locked && !door.broken;
            orig(door,trigger,by);
            if(entrance && door._closed && !door.broken)personalGates.Add(key);
        };
    }

    // Capture the room before native onDie detaches the mob. Only a native
    // open of a gate targeted by #1061 is a persistent victory witness.
    internal (string Scope,List<TriggeredDoor> Doors)? CaptureEliteGates(Mob mob)
    {
        if(_net is not {IsAlive:true} || !LobbySession._inActualRun || mob._level is not
           {destroyed:false,entities:{} entities,map:{} map} level || map.getRoomAt(mob.cx,mob.cy) is not {} room)return null;
        List<TriggeredDoor>? doors=null;
        for(int i=0;i<entities.length;i++)
            if(entities.getDyn(i) is TriggeredDoor {destroyed:false,broken:false} door && EliteGate(door) &&
               map.getRoomAt(door.cx,door.cy)?.id==room.id)(doors??=[]).Add(door);
        if(doors==null || FingerprintScope(CurrentNativeWorld(level)) is not {Length:>0} scope)return null;
        return (scope,doors);
    }

    internal void ConfirmEliteGates((string Scope,List<TriggeredDoor> Doors) witness)
    {
        foreach(var door in witness.Doors)
            if(!door.destroyed && !door.broken && !door._closed)
                defeatedGates.Add((witness.Scope,door.cx,door.cy));
        nextRoomDetailBroadcast=0;
    }

    private static bool EliteGate(TriggeredDoor door)=>door.markerCustomId?.ToString()=="elite";

    private bool ShareTrigger(TriggeredDoor door,string scope,bool broken,bool released,bool open,bool locked)
    {
        var key=(scope,door.cx,door.cy);
        if(broken)return true;
        if(released)return EliteGate(door) && open;
        if(defeatedGates.Contains(key) || EliteGate(door))return false;
        return !personalGates.Contains(key) || open && !locked;
    }
}
