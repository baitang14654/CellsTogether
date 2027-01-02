using dc;
using dc.en;
using dc.en.inter;
using dc.tool;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private string traversalWorld="";
    private int traversalSeed,sharedTraversal,hostRoomRuneMask,guestRoomRuneMask,pendingNativeRuneMask;
    private NetNode? traversalNet;
    private long nextRoomRunePulse;
    private bool applyingRoomRuneStock;
    private ItemMetaManager? roomRuneAppliedMeta;
    private dc.hl.types.ArrayObj? roomRuneAppliedArray;
    private int roomRuneAppliedMask;

    private static int NativeRoomRuneMask(ItemMetaManager? meta)
    {
        if(meta==null)return 0;
        int bits=0;
        foreach(var key in TogetherRules.RoomRuneIds)
            if(meta.hasPermanentItem(key.AsHaxeString()))bits|=TogetherRules.RoomRuneBit(key);
        return bits;
    }

    private bool ApplyHostRuneProjection(ItemMetaManager meta,int mask)
    {
        if(roomRuneAppliedMeta==meta && roomRuneAppliedArray==meta.permanentItems && roomRuneAppliedMask==mask)return true;
        applyingRoomRuneStock=true;
        try
        {
            foreach(string key in TogetherRules.RoomRuneIds)
            {
                if((mask&TogetherRules.RoomRuneBit(key))==0)continue;
                var native=key.AsHaxeString();
                if(meta.hasPermanentItem(native))continue;
                meta.addPermanentItem(native);
                if(!meta.hasPermanentItem(native))return false;
            }
            roomRuneAppliedMeta=meta;
            roomRuneAppliedArray=meta.permanentItems;
            roomRuneAppliedMask=mask;
            return true;
        }
        finally{applyingRoomRuneStock=false;}
    }

    private void TickAuthoritativeRunes(NetNode n)
    {
        if(!SyncTraversalScope() || me?._level?.game?.user?.itemMeta is not {} meta)return;
        var now=Environment.TickCount64;
        if(n.IsHost)
        {
            if(now<nextRoomRunePulse)return;
            nextRoomRunePulse=now+1100;
            // Migrate the old same-run host-only movement cache to the actual native User.
            if(pendingNativeRuneMask!=0)
            {
                var retained=pendingNativeRuneMask;
                if(!ApplyHostRuneProjection(meta,retained))return;
                pendingNativeRuneMask=0;
                MarkSharedResourcesChanged();
            }
            hostRoomRuneMask=NativeRoomRuneMask(meta);
            sharedTraversal=hostRoomRuneMask&15;
            n.SendTogether(RoomRuneWire.Room(traversalWorld,traversalSeed,hostRoomRuneMask));
        }
        else if(guestRoomRuneMask>0) ApplyHostRuneProjection(meta,guestRoomRuneMask);
    }
    [ThreadStatic] private static (ItemMetaManager Meta,int Flag)? mobilityRead;
    private static int RuntimeRune(string? id) => id switch
    {
        "LadderKey"=>1,
        "TeleportKey"=>2,
        "WallJumpKey"=>4,
        "BreakableGroundKey"=>8,
        _=>0
    };

    private bool SyncTraversalScope()
    {
        if (_net?.IsAlive!=true || !LobbySession._inActualRun || MUser.GetCurrentCoopId() is not {} world ||
            me?._level?.game?.user?.mainGameData is not {gameSeed:>0} run) return false;
        if (traversalNet==_net && traversalWorld==world && traversalSeed==run.gameSeed) return true;
        traversalNet=_net;
        traversalWorld=world;
        traversalSeed=run.gameSeed;
        var room=_net.IsHost?ReadRoom():null;
        sharedTraversal=room?.RunSeed==traversalSeed ? room.TraversalMask & 15 : 0;
        pendingNativeRuneMask=sharedTraversal;
        hostRoomRuneMask=guestRoomRuneMask=roomRuneAppliedMask=0;
        roomRuneAppliedMeta=null;
        roomRuneAppliedArray=null;
        nextRoomRunePulse=0;
        return true;
    }

    private T InTraversal<T>(Hero? hero,int flag,Func<T> orig)
    {
        if (me?._level?.game?.user?.itemMeta is not {} meta || !SameNativeProxy(hero,me) ||
            (_net?.IsAlive!=true || !LobbySession._inActualRun) ||
            !SyncTraversalScope() || ((sharedTraversal|guestRoomRuneMask)&flag)==0)
            return orig();
        var prev=mobilityRead;
        mobilityRead=(meta,flag);
        try { return orig(); }
        finally { mobilityRead=prev; }
    }

    private void InTraversal(Hero? hero,int flag,Action orig) =>
        InTraversal(hero,flag,()=>{orig();return 0;});

    private void InstallSharedTraversal()
    {
        InstallRoomDetails();
        // Movement compatibility for earlier room checkpoints. Native permanent runes
        // now also follow the selected host slot's resources, including late joins.
        Hook_ItemMetaManager.hasPermanentItem += (orig,meta,id) =>
            mobilityRead is {} reading && SameNativeProxy(reading.Meta,meta) &&
            (RuntimeRune(id?.ToString())&reading.Flag)!=0 || orig(meta,id);
        Hook_ItemMetaManager.addPermanentItem += (orig,meta,id) =>
        {
            if(applyingRoomRuneStock)return orig(meta,id);
            bool added=orig(meta,id);
            if (added && id?.ToString() is {} key && TogetherRules.SharedRune(key) &&
                me?._level?.game?.user is {} user && SameNativeProxy(user.itemMeta,meta) && SyncTraversalScope() &&
                _net is {IsAlive:true} n)
            {
                int flag=RuntimeRune(key);
                if(n.IsHost)
                {
                    if(flag>0) GrantTraversal(n,flag);
                    nextRoomRunePulse=0;
                    MarkSharedResourcesChanged();
                }
                // A connected guest uses a host-issued ground pickup token; a bare
                // local permanent-key event is not authority for the room.
            }
            return added;
        };
        // The actual native vine action asks the live Hero inventory, not the
        // permanent item collection. Project these four non-consumable movement
        // keys into that read only, without minting inventory items or touching
        // either player's standalone save.
        Hook_Inventory.hasItem += (orig,bag,id) =>
        {
            string? name=id?.ToString();
            if(ParkedKill.SkipPerk(Mobs.MobsSynchronization.MobsSynchronization.ResolvingParkedKill,name) &&
               SameNativeProxy(bag,me?.inventory))
            {
#if TOGETHER_QA
                if(name=="P_HealOnKill" && orig(bag,id) && me!=null)
                    Logger.Information("[QA655] Parked death skipped owned Necromancy hp={Hp} max={Max}",me.life,me.maxLife);
#endif
                return false;
            }
            int flag=RuntimeRune(name);
            if(flag==0 || me is not {} hero || !SameNativeProxy(hero.inventory,bag) ||
               _net is not {IsAlive:true} n || !LobbySession._inActualRun ||
               !SyncTraversalScope())
                return orig(bag,id);
            if(!n.IsHost)return ((guestRoomRuneMask|sharedTraversal)&flag)!=0;
            var meta=hero._level?.game?.user?.itemMeta;
            return ((hostRoomRuneMask|sharedTraversal)&flag)!=0 ||
                meta?.hasPermanentItem(id)==true;
        };
        Hook_VineLadder.canBeActivated+=(orig,v,h)=>InTraversal(h,1,()=>orig(v,h));
        Hook_VineLadder.onActivate+=(orig,v,h,b)=>InTraversal(h,1,()=>orig(v,h,b));
        Hook_Teleport.canBeActivated+=(orig,v,h)=>InTraversal(h,2,()=>orig(v,h));
        Hook_Teleport.onActivate+=(orig,v,h,b)=>InTraversal(h,2,()=>orig(v,h,b));
        Hook_Hero.canWallGrab+=(orig,h)=>InTraversal(h,4,()=>orig(h));
        Hook_Hero.breakBreakableGround+=(orig,h,x,y)=>InTraversal(h,8,()=>orig(h,x,y));
    }

    private void GrantTraversal(NetNode n,int flag)
    {
        if ((sharedTraversal&flag)!=0) return;
        sharedTraversal|=flag;
        if (me?._level?.game?.user is {} u) RememberRoom(u);
        n.SendTogether(RoomRuneWire.Floor(CurrentWorldScope,sharedTraversal));
    }

    private bool ReceiveTraversal(NetNode n,int sender,string[] parts)
    {
        if(parts[0]=="roomRuneStock")
        {
            if(n.IsHost || sender!=1 || parts.Length!=4 || !SyncTraversalScope())return true;
            int previous=guestRoomRuneMask;
            if(!RoomRuneWire.ApplyRoom(parts,n.IsHost,sender,traversalWorld,traversalSeed,
                ref guestRoomRuneMask,ref sharedTraversal))return true;
            if(previous!=guestRoomRuneMask)
            {
                nextRuneScan=0;
                Logger.Information("[Together][Runes] applied authority from selected run seed={Seed} mask={Mask}",
                    traversalSeed,guestRoomRuneMask);
            }
            if(guestRoomRuneMask>0 && me?._level?.game?.user?.itemMeta is {} meta)
            {
                if((NativeRoomRuneMask(meta)&guestRoomRuneMask)!=guestRoomRuneMask)roomRuneAppliedMeta=null;
                ApplyHostRuneProjection(meta,guestRoomRuneMask);
            }
            return true;
        }
        if(parts[0]=="roomRune") return true;
        if (parts[0] is not ("runRuneFind" or "runRuneStock")) return false;
        if(!n.IsHost && sender==1 && parts.Length==3 && SyncTraversalScope())
            RoomRuneWire.ApplyFloor(parts,n.IsHost,sender,CurrentWorldScope,ref sharedTraversal);
        return true;
    }
}
