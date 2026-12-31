using dc.en.mob.boss;
using System.Runtime.CompilerServices;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    [ThreadStatic] private static Giant? replayStone;
    private static readonly ConditionalWeakTable<Giant,StrongBox<double>> pendingRain=new();

    private static bool InGiantBattle(Giant g,NetNode? net) =>
        net is {IsAlive:true,CombatPartySize:>1,LeadsResidentMotion:false} &&
        LobbySession._inActualRun && !IsResidentFollower(net) &&
        g is {destroyed:false,initDone:true,life:>0,_level:{destroyed:false,map:{} map} level} &&
        map.id?.ToString()=="Giant" && g.isReady() && level.game is {} game && !game.hasCinematic() &&
        SameNativeMobLevel(level,currentLevel) && SameNativeMobLevel(level,ModEntry.me?._level) &&
        IsSyncMob(g) && !HasResidentBranchPresentation(g) &&
        (net.DrivesCombat || ModEntry.Instance?.CombatSourceOnThisFloor()==true);

    private static void InstallGiantRain()
    {
        InstallGiantLanding();
        // Keep native #7819 on both sides, including its cooldown and AI
        // state. Its two RandMap shuffles use $Math.random (#29617).
        // Author the actual emissions, not a second roll of the delays.
        Hook_Giant.createStalactiteWave+=(orig,g)=>
        {
            if(IsClient(LobbySession.NetRef) && InGiantBattle(g,LobbySession.NetRef))
                pendingRain.GetOrCreateValue(g).Value=GetCurrentFrame(g)+420;
#if TOGETHER_QA
            if(towerWitness && InGiantBattle(g,LobbySession.NetRef))
                TowerRecord(g,"ceiling",data:new {min=g.combatZoneCXMin,max=g.combatZoneCXMax,top=g.combatZoneCYMin});
#endif
            orig(g);
        };
        Hook_Giant.createStalactite+=(orig,g,x,y)=>
        {
            if(replayStone!=null && IsSameNativeEntity(g,replayStone)){orig(g,x,y);return;}
            var net=LobbySession.NetRef;
            bool live=InGiantBattle(g,net);
            if(IsClient(net) && live || !live && !g.destroyed &&
               pendingRain.TryGetValue(g,out var active) && GetCurrentFrame(g)<active.Value)return;
            orig(g,x,y);
            if(!live || net==null || !net.DrivesCombat ||
               !GiantRain.Encode(g.combatZoneCXMin,g.combatZoneCXMax,g.combatZoneCYMin,x,y,out int word))return;
            TrySendHostMobAttack(g,GiantRain.Event,false,word,null,net.id);
        };
    }

    private static void ReceiveGiantRock(Giant g,int? word,long seq,int owner,bool needTarget)
    {
        var n=LobbySession.NetRef;
        if(needTarget || seq<=0 || n==null || owner!=(n.LocalSeat?.Owner??1) ||
           !IsClient(n) || !InGiantBattle(g,n) || IsMobCulledLocally(g) ||
           !GiantRain.Decode(g.combatZoneCXMin,g.combatZoneCXMax,g.combatZoneCYMin,word,out var x,out var y))return;
        var before=replayStone;
        try
        {
            replayStone=g;
#if TOGETHER_QA
            TowerWire(g,GiantRain.Event,owner,g.dir,seq,word,false);
#endif
            g.createStalactite(x,y); // same #7818, tag 19, attack, sprite and contact
        }
        finally {replayStone=before;}
    }
}
