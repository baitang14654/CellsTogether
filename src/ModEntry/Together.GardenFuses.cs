using dc.en.mob.boss;
using dc.en.mob.boss.gardener;
using System.Runtime.CompilerServices;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly ConditionalWeakTable<GardenerBoss,GardenPlants> groundPlants=new();
    private Mushroom? localGardenTouch;
    private GardenerBoss? resolvingHoe;

    private void InstallGardenFuses()
    {
        Hook_Mushroom.init+=(orig,m)=>
        {
            orig(m);
            if(m is {destroyed:false,sideOfTheRoom:0,thrown:false,_level:{boss:GardenerBoss b}} &&
               SameNativeProxy(m.coll,b))
                groundPlants.GetOrCreateValue(b).Register(m.cx,m.cy,m.__uid);
        };
        // #9481 moves the *local* Hero. #9488 can also light a fuse with
        // weapons. Neither may call bounce on a peer's Hero or remote proxy.
        Hook_Mushroom.bounce+=(orig,m)=>
        {
            var prior=localGardenTouch;
            localGardenTouch=m;
            try{orig(m);}
            finally{localGardenTouch=prior;}
        };
        Hook_Mushroom.onDamage+=(orig,m,attack)=>
        {
            var prior=localGardenTouch;
            localGardenTouch=m;
            try{orig(m,attack);}
            finally{localGardenTouch=prior;}
        };
        // #9383:18–31 checks a replay's local distance. An early check
        // can consume the body before the real hit arrives. Scope only
        // this caller, leaving #9481, #9482, #9488 and receipt calls live.
        Hook_GardenerBoss.corruptOrExplodeMushroom+=(orig,b,distance)=>
        {
            var prior=resolvingHoe;
            resolvingHoe=b;
            try{orig(b,distance);}
            finally{resolvingHoe=prior;}
        };
        Hook_Mushroom.willExplode+=(orig,m)=>
        {
            bool wasLit=m.excited;
            if(!wasLit && resolvingHoe is {} hoe && !SameNativeProxy(localGardenTouch,m) &&
               _net is {DrivesCombat:false} replica &&
               PlantGroup(replica,out var owner,out var room,out int bossId) &&
               SameNativeProxy(hoe,owner) && PlantKey(owner,room,bossId,m) is {} held &&
               held.CanAwaitHoe(room,replica.id))
            {
#if TOGETHER_QA
                if(QaReapActive)Logger.Information("[GardenHoeQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(
                    new {at=Environment.TickCount64,p=replica.id,uid=m.__uid,stamp=held.Encode(true),
                        m.excited,m.thrown,m.sideOfTheRoom,m.cx,m.cy}));
#endif
                return;
            }
            orig(m);
            // #9482 is the separately bound shovel projectile. #9383 (hoe)
            // may publish from authority but cannot raise client claims.
            if(wasLit || !m.excited || m.killCounter!=30 || m.thrown || m.sideOfTheRoom!=0 ||
               _net is not {} n || !n.DrivesCombat && !SameNativeProxy(localGardenTouch,m) ||
               !PlantGroup(n,out var b,out var group,out int id) ||
               PlantKey(b,group,id,m) is not {} key)return;
            string wire=key.Encode(n.DrivesCombat);
            if(n.DrivesCombat)
            {
                for(int peer=2;peer<=4;peer++)
                    if(peer!=n.id && group.Contains(peer) && (!n.IsHost || ConfirmedSeatMember(n,group,peer)))
                        n.SendTogetherTo(peer,wire);
            }
            // SendTogetherTo only targets downstream slots (2..4). The
            // ToOwner channel forwards to P1 or the elected side room.
            else n.SendTogether(wire);
#if TOGETHER_QA
            QaFuse(n,m,n.DrivesCombat?"offer":"tap",key);
#endif
        };
    }

    private bool PlantGroup(NetNode n,out GardenerBoss boss,out CombatSeat seat,out int id)
    {
        boss=null!;seat=null!;id=0;
        if(me?._level is not {destroyed:false,boss:GardenerBoss {destroyed:false,life:>0} b} l ||
           !SameNativeProxy(l,b._level) || !MayMergeNativeWorld(n) || IsRecoveryBarrierBlocking(n) ||
           ListeningGroup(n,Environment.TickCount64) is not {Epoch:>0,MotionOwner:0} s ||
           !s.Contains(s.Owner) || n.DrivesCombat!=(s.Owner==n.id) ||
           !n.DrivesCombat && (!CombatSourceOnThisFloor() || n.MobLease(s.Owner)<=0))return false;
        id=MobSync.ApiTryGetSyncId(b);
        if(id<=0 || !SameNativeProxy(b,MobSync.ApiTryGetMobBySyncId(id)))return false;
        boss=b;seat=s;return true;
    }

    private GardenPlant? PlantKey(GardenerBoss b,CombatSeat s,int id,Mushroom m)
    {
        if(m is not {destroyed:false,initDone:true,sideOfTheRoom:0,thrown:false} ||
           !SameNativeProxy(m.coll,b) || !SameNativeProxy(m._level,b._level) ||
           !groundPlants.TryGetValue(b,out var plants))return null;
        int birth=plants.Birth(m.cx,m.cy,m.__uid);
        return birth>0?new GardenPlant(actorEpoch,s.Epoch,s.World.Generation,id,m.cx,m.cy,birth):null;
    }

    private void ReceiveGardenFuse(NetNode n,int sender,string[] p)
    {
        if(p.Length!=8 || !PlantGroup(n,out var b,out var group,out int id) ||
           !group.Contains(sender) || sender==n.id || n.IsHost && !ConfirmedSeatMember(n,group,sender) ||
           n.DrivesCombat && DownIndicator(sender) || b.mushes is not {length:>0} list ||
           !int.TryParse(p[5],out int cx) || !int.TryParse(p[6],out int cy))return;
        for(int i=0;i<list.length;i++)
        {
            if(list.getDyn(i) is not Mushroom m || m.cx!=cx || m.cy!=cy ||
               PlantKey(b,group,id,m) is not {} key || !key.Matches(p,group,n.id,sender,n.DrivesCombat))continue;
            // #9483 changes only an unlit fuse. Never reset a local timer
            // after its own prediction, an echo or a simultaneous contact.
#if TOGETHER_QA
            if(!n.DrivesCombat)QaBeforeGardenOffer(b,m,key.Encode(true));
#endif
            bool lit=m.excited;
            if(!lit)m.willExplode();
#if TOGETHER_QA
            QaFuse(n,m,lit?"matched":"accept",key);
#endif
            return;
        }
    }

#if TOGETHER_QA
    private void QaFuse(NetNode n,Mushroom m,string kind,GardenPlant key)
    {
        if(QaReapActive)Logger.Information("[GardenFuseQA] {Row:l}",System.Text.Json.JsonSerializer.Serialize(
            new {kind,at=Environment.TickCount64,p=n.id,uid=m.__uid,stamp=key.Encode(true),m.excited,
                m.killCounter,m.thrown,m.sideOfTheRoom,m.cx,m.cy}));
    }
#endif
}
