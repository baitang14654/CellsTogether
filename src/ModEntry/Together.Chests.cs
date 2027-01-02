using dc.en.inter;
using dc.tool;
using HaxeProxy.Runtime;
using ModCore.Utilities;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly ChestBook chestBook=new();
    private readonly Dictionary<ChestSite,ChestState> localChestView=[];
    private readonly Dictionary<ChestSite,long> pendingChests=[];
    private readonly (long Epoch,long Lease,long Retry)[] chestSnapshot=new (long,long,long)[PartyLimits.Slots];
    private long nextChestSync;
    private dc.pr.Level? checkedChestLevel;
    private bool scanChests;

    private void ResetChests()
    {
        inspectedOffer=null;
        chestBook.Reset();
        localChestView.Clear();
        pendingChests.Clear();
        Array.Clear(chestSnapshot);
        checkedChestLevel=null;
        nextChestSync=0;
        scanChests=false;
    }

    // Never consume blueprints, keys, scrolls, currencies, curses, special
    // rooms or subclass-specific scripts through an ordinary gear receipt.
    private ChestSite? GearChest(TreasureChest chest)
    {
        if(chest==null || chest.destroyed || chest.isOpen || chest.GetType()!=typeof(TreasureChest) ||
            chest.blueprint!=null || chest.contents is not {length:>0 and <=8} items ||
            !SameNativeProxy(chest._level,me?._level))return null;
        var site=new ChestSite(CurrentNativeWorld(chest._level),chest.cx,chest.cy);
        if(!site.Valid || site.Grid.Run!=personalRoomSeed)return null;
        for(int i=0;i<items.length;i++)
        {
            if(items.getDyn(i) is not InventItem item || Kind(item) is not {Length:>0} kind ||
                SharedDropKind(kind) || TogetherRules.SharedRune(kind) || TogetherRules.IsKingsLance(kind) ||
                item.getWeaponData()==null && !(item.getGroup() is >=0 and <=6 && item.canBeForged()))return null;
        }
        return site;
    }

    private ChestState ChestView(NetNode n,ChestSite site) => n.IsHost
        ? chestBook.View(site,LobbySession.GetRoomPersonalKey(personalRoomWorld)??"")
        : localChestView.GetValueOrDefault(site);

    private static void ShowOpenedChest(TreasureChest chest)
    {
        // Native open() adds score, schedules loot and shuffles trap enemies.
        // Restore just the open state, as initGfx does for a loaded chest.
        chest.isOpen=true;
        chest.set_targetable(false);
        chest.baseWeight=0;
        chest.isFocused=false;
        chest.isTrapped=false;
        if(chest.spr is {} sprite)
        {
            int frame=0;
            bool stop=true;
            sprite.set(sprite.lib,"chestBasicOpen".AsHaxeString(),Ref<int>.From(ref frame),Ref<bool>.From(ref stop));
        }
    }

    internal bool PrepareGearChest(TreasureChest chest,out ChestSite? site,out bool spent)
    {
        site=null;
        spent=false;
        if(_net is not {IsAlive:true} n || personalNet!=n || actorEpoch<=0 ||
            !LobbySession._inActualRun || IsRemoteKingTransitionActive || IsRecoveryBarrierBlocking(n))return true;
        try
        {
            if(GearChest(chest) is not {} spot)return true;
            var state=ChestView(n,spot);
            if((state&ChestState.OpenedHere)!=0)
            {
                ShowOpenedChest(chest);
                return false;
            }
            site=spot;
            spent=(state&ChestState.TrapSpent)!=0;
        }
        catch(Exception e){Logger.Debug(e,"[Relay] Gear chest check skipped");}
        return !chest.isOpen;
    }

    internal void RecordGearReceipt(ChestSite site)
    {
        if(_net is not {IsAlive:true} n || actorEpoch<=0)return;
        if(n.IsHost)
        {
            if(LobbySession.GetRoomPersonalKey(personalRoomWorld) is {} key)RememberChest(site,key,site.Stock==null);
        }
        else if(n.LocalSeat is {} seat && seat.World.SameGrid(site.Grid))
        {
            if(localChestView.Count>=256 && !localChestView.ContainsKey(site))return;
            localChestView[site]=ChestView(n,site)|ChestState.OpenedHere|
                (site.Stock==null && n.DrivesCombat?ChestState.TrapSpent:0);
            pendingChests[site]=Environment.TickCount64+7000;
            nextChestSync=0;
        }
    }

    private void RememberChest(ChestSite site,string key,bool driver)
    {
        if(!chestBook.Remember(site,key,driver))return;
        if(floorSaveAt==0)floorSaveAt=Environment.TickCount64+1200;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
            if(assignments[peer]?.World==site.Grid)chestSnapshot[peer]=default;
        nextChestSync=0;
    }

    private bool ChestNearby(NetNode n,CombatSeat seat,ChestSite site)
    {
        if(seat.Contains(1) && me!=null && site.Grid.SameGrid(CurrentNativeWorld(me._level)) &&
            InSurveyRange(me.cx,me.cy,site.X,site.Y))return true;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
            if(seat.Contains(peer) && TryGetAuthorityPeer(n,peer,out var grid,out int x,out int y,false) &&
                grid.SameGrid(site.Grid) && InSurveyRange(x,y,site.X,site.Y))return true;
        return false;
    }

    private void ReceiveChest(NetNode n,int sender,string[] p)
    {
        if(actorEpoch<=0 || personalNet!=n || !LobbySession._inActualRun)return;
        if(n.IsHost)
        {
            if(sender is <2 or >PartyLimits.MaxPlayers || assignments[sender] is not {} seat ||
                !ChestSite.Read(p,actorEpoch,seat,sender,true,out var site,out _) ||
                !ConfirmedSeatMember(n,seat,sender) || !personalPeers.TryGetValue(sender,out var peer) ||
                peer.Lease!=n.CombatPlayerLease(sender))return;
            if(site.Stock!=null)
            {
                // Unlike shared chest activation, a paid purchase can only be
                // reported for the customer standing at this stall.
                if(!TryGetAuthorityPeer(n,sender,out var grid,out int x,out int y,false) ||
                    !grid.SameGrid(site.Grid) || System.Math.Abs((long)site.X-x)>5 ||
                    System.Math.Abs((long)site.Y-y)>4)return;
            }
            else if(!ChestNearby(n,seat,site))return;
            RememberChest(site,peer.Key,seat.Owner==sender);
        }
        else if(sender==1 && ChestSite.Read(p,actorEpoch,n.LocalSeat,n.id,false,out var site,out var state) &&
            site.Grid.SameGrid(CurrentNativeWorld(me?._level)) && (localChestView.Count<256 || localChestView.ContainsKey(site)))
        {
            var prior=localChestView.GetValueOrDefault(site);
            localChestView[site]=prior|state;
            if((state&ChestState.OpenedHere)!=0)
            {
                pendingChests.Remove(site);
                if((prior&ChestState.OpenedHere)==0)scanChests=true;
            }
        }
    }

    private void TickChests(NetNode n,long now)
    {
        if(inspectedOffer!=null)CheckShopPurchase();
        if(actorEpoch<=0 || n!=personalNet || now<nextChestSync || !TravelReady ||
            me?._level is not {destroyed:false,entities:{} all} level)return;
        nextChestSync=now+580;
        if(n.IsHost)
        {
            for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            {
                if(assignments[id] is not {} seat || !personalPeers.TryGetValue(id,out var peer) ||
                    peer.Lease!=n.CombatPlayerLease(id))continue;
                var sent=chestSnapshot[id];
                if(sent.Epoch==seat.Epoch && sent.Lease==peer.Lease && now<sent.Retry)continue;
                chestSnapshot[id]=(seat.Epoch,peer.Lease,now+8200);
                foreach(var site in chestBook.In(seat.World))
                {
                    var state=chestBook.View(site,peer.Key);
                    if(state!=ChestState.New)n.SendTogetherTo(id,site.Project(actorEpoch,seat.Epoch,state));
                }
            }
        }
        else if(pendingChests.Count>0)
        {
            foreach(var (site,until) in pendingChests)
            {
                if(now>=until || !site.Grid.SameGrid(CurrentNativeWorld(level)))pendingChests.Remove(site);
                else if(n.LocalSeat is {} assigned && assigned.World.SameGrid(site.Grid))
                    n.SendTogether(site.Report(actorEpoch,assigned.Epoch));
            }
        }
        if(LocalMenuOpen || !scanChests && SameNativeProxy(level,checkedChestLevel))return;
        var grid=CurrentNativeWorld(level);
        if(!grid.IsValid)return;
        scanChests=false;
        checkedChestLevel=level;
        if(!(n.IsHost?chestBook.In(grid).Any():localChestView.Keys.Any(c=>c.Grid==grid)))return;
        for(int i=System.Math.Min(all.length,6000)-1;i>=0;i--)
        {
            switch(all.getDyn(i))
            {
                case TreasureChest {destroyed:false,isOpen:false} chest:
                    PrepareGearChest(chest,out _,out _);
                    break;
                case ShopBooth {destroyed:false,item:not null} booth:
                    RestorePurchasedOffer(booth);
                    break;
            }
        }
    }
}
