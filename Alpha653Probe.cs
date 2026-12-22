#if TOGETHER_QA
using System.Net;
using dc;
using dc.pr;
using dc.en;
using dc.en.inter;
using DeadCellsMultiplayerMod;
using HaxeProxy.Runtime;
using ModCore.Utilities;

public sealed partial class NetNode
{
    internal void Qa653FillHostLevelCache()
    {
        if(!IsHost)throw new InvalidOperationException();
        lock(_hostCacheSync)
        {
            for(int i=0;i<15;i++)
            {
                var map="QaCache"+i;
                _cachedHostLevelSeedsByLevelId.Set(map,map+"|7|100");
                _cachedHostLevelGraphsByLevelId.Set(map,"not-requested");
            }
        }
    }
}

namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry
    {
        private int qa653Stage;
        private long qa653At;
        private (int X,int Y) qa653Own,qa653Host;
        private JoinLandingAction qa653Action;
        private (int X,int Y) qa653Actual;
        private int qa653Landings;
        private bool Qa653=>Qa645Scenario=="guest652" && qa652Case.StartsWith("join-",StringComparison.Ordinal);

        private void Qa653Landed(JoinLandingAction decision,int x,int y)
        {
            if(!Qa653)return;
            qa653Action=decision;
            qa653Actual=(x,y);
            qa653Landings++;
        }

        private void Qa653Tick(long now)
        {
            if(!Qa653)return;
            var n=_net;
            bool host=qaRole=="host";
            bool clock=qa652Case=="join-clock";
            bool cross=qa652Case=="join-cross";
            if(!host && qa653Stage==3)
            {
                if(TitleScreen.Class.ME is not {destroyed:false} || now-qa653At<1750)return;
                if(n?.IsAlive==true){StopNetworkFromMenu();qa653At=now;return;}
                QaMark("653-guest-actually-disconnected");
                if(!QaSeen("653-host-awaits-rejoin"))return;
                qa653Stage=4;
                qa653Landings=0;
                qa6413Choice=null;
                qa6413Stage=0; // Actual co-op title, slot picker and rejoin. Host stays in-game.
                return;
            }
            if(n is not {IsAlive:true,id:>0} || !LobbySession._inActualRun ||
                me?._level is not {destroyed:false} l || !TravelReady || passageFrames>0 || !MayMergeNativeWorld(n))return;
            if(qa652Case=="join-legacy")
            {
                if(Area!="TopClockTower")return;
                var witness=CurrentNativeWorld(l);
                if(!n.IsHost && (!personalRestored || pendingJoinLanding!=null || qa653Action!=JoinLandingAction.MeetHost ||
                    !TryGetLiveHostWorld(n,out var authority) || !witness.SameGrid(authority)))return;
                if(!n.IsHost)
                {
                    var retained=CapturePersonalRun();
                    if(retained?.Gold!=5172 || retained.Gear.Length!=4 ||
                        !retained.Gear.Any(i=>i.Id=="QuickSword" && i.Level==4) ||
                        !retained.Gear.Any(i=>i.Id=="Shield" && i.Level==1))
                    {QaFail("653 existing legacy guest gear did not restore");return;}
                }
                if(!QaSeen("653-legacy-arrived-"+qaRole))Qa644Write("653-legacy-arrived-"+qaRole,witness.Summary());
                if(QaSeen("653-legacy-arrived-host") && QaSeen("653-legacy-arrived-guest"))Qa653Done();
                return;
            }
            if(clock)
            {
                Qa653Clock(n,l,now);
                return;
            }
            if(host)
            {
                if(qa653Stage==0)
                {
                    if(!QaSeen("653-own-coordinates") || !TryGetSafeJoinCell(l,out qa653Host))return;
                    var own=File.ReadAllText(QaBarrier("653-own-coordinates")).Split(',');
                    if(own.Length!=2 || !int.TryParse(own[0],out int x) || !int.TryParse(own[1],out int y))return;
                    var actual=CurrentNativeWorld(l);
                    if(!personalProfiles.Values.Any(v=>v.ReturnPoint is {} p && p.X==x && p.Y==y && p.World.SameGrid(actual) &&
                        (qa652Case!="join-tiers" || v.Tiers==new PersonalTierSnapshot(8,9,10) &&
                         v.Gear.Any(x=>x.Id=="DualBow" && x.Level==4))))return;
                    QaMark("653-host-stored-own");
                    qa653Stage=1;
                }
                if(qa653Stage==1 && QaSeen("653-guest-actually-disconnected") && NetNode.ConnectedClientCount==0)
                {
                    if(cross && Area!="T_TopClockTower")
                    {
                        if(!QaSeen("653-cross-travel")){QaMark("653-cross-travel");ExecuteDebugWarp("T_TopClockTower");}
                        return;
                    }
                    if(!TryGetSafeJoinCell(l,out qa653Host))return;
                    Qa644Write("653-host-coordinate",$"{qa653Host.X},{qa653Host.Y}");
                    QaMark("653-host-awaits-rejoin");
                    qa653Stage=2;
                }
                if(qa653Stage==2 && QaSeen("653-guest-verified-rejoin") && NetNode.ConnectedClientCount==1)
                    Qa653Done();
                return;
            }
            if(qa653Stage==0)
            {
                if(!personalRestored || pendingJoinLanding!=null || !TryGetSafeJoinCell(l,out var at) ||
                   !locations.TryGetValue(1,out var hostLoc))return;
                // Pick a distinct physically safe cell from the actual generated native map.
                for(int dx=2;dx<=18;dx++)
                {
                    if(qa653Stage!=0)break;
                    foreach(int x in new[]{at.X+dx,at.X-dx})
                        if(System.Math.Abs(x-hostLoc.X)>=2 && SafeJoinDestination(l,x,at.Y))
                        {qa653Own=(x,at.Y);qa653Stage=1;break;}
                }
                if(qa653Stage==0){QaFail("653 test environment has no separate standable guest cell");return;}
                if(qa652Case=="join-tiers" && !ApplyPersonalTiers(new(8,9,10)))return;
                me.cancelVelocities();
                me.setPosCase(qa653Own.X,qa653Own.Y,null,null);
                Qa644Write("653-own-coordinates",$"{qa653Own.X},{qa653Own.Y}");
                return;
            }
            if(qa653Stage==1 && QaSeen("653-host-stored-own"))
            {
                qa653Stage=3;qa653At=now;LobbySession.ForceExitToMainMenu();
                return;
            }
            if(qa653Stage!=4 || !personalRestored || pendingJoinLanding!=null || qa653Landings<1 ||
               !TryGetLiveHostWorld(n,out var live) || !CurrentNativeWorld(l).SameGrid(live))return;
            var expected=qa653Own;
            var want=cross?JoinLandingAction.MeetHost:JoinLandingAction.RestoreOwn;
            if(cross)
            {
                var hostSpot=File.ReadAllText(QaBarrier("653-host-coordinate")).Split(',');
                expected=(int.Parse(hostSpot[0]),int.Parse(hostSpot[1]));
            }
            if(qa653Landings!=1 || qa653Action!=want || qa653Actual!=expected)
            {QaFail($"653 {qa652Case}: expected {want} at {expected}; actual={qa653Action} {qa653Actual} calls={qa653Landings}");return;}
            if(now-qa653At<1100)return;
            if(qa652Case=="join-tiers")
            {
                var actor=CapturePersonalRun();
                if(actor?.Tiers!=new PersonalTierSnapshot(8,9,10) || actor.Gold!=1626 ||
                    !actor.Gear.Any(x=>x.Id=="DualBow" && x.Level==4) ||
                    !actor.Gear.Any(x=>x.Id=="FastGrenade" && x.Level==3 && x.Affixes.Contains("DeathFire")))
                {QaFail("654 native title/reconnect lost equipment or tiers: "+System.Text.Json.JsonSerializer.Serialize(actor));return;}
                Logger.Information("[QA654][PASS] Native title exit, disconnect, reconnect preserved exact gear, affix and scrolls 8/9/10");
            }
            Logger.Information("[QA653] After native rejoin: {Action} one application tile={Position} native={Grid}",qa653Action,qa653Actual,live.Summary());
            QaMark("653-guest-verified-rejoin");
            Qa653Done();
        }

        private void Qa653Clock(NetNode n,Level l,long now)
        {
            if(n.IsHost && Area=="PrisonRoof" && QaSeen("653-initial-guest") && !QaSeen("653-clock-setup"))
            {QaMark("653-clock-setup");ExecuteDebugWarp("T_TopClockTower");return;}
            if(!n.IsHost && Area=="PrisonRoof" && personalRestored && pendingJoinLanding==null && !QaSeen("653-initial-guest"))
                QaMark("653-initial-guest");
            if(Area=="T_TopClockTower")
            {
                if(!QaSeen("653-clock-loaded-"+qaRole))QaMark("653-clock-loaded-"+qaRole);
                if(!QaSeen("653-clock-loaded-host") || !QaSeen("653-clock-loaded-guest") || QaSeen("653-clock-door-"+qaRole))return;
                if(l.entities==null)return;
                for(int i=0;i<l.entities.length;i++)
                {
                    if(l.entities.getDyn(i) is not Interactive d || d.destroyed ||
                        MultiplayerModUI.LevelExit.LevelExitSync.ResolveExitDestinationLevelId(d)!="TopClockTower")continue;
                    if(n.IsHost)n.Qa653FillHostLevelCache();
                    me.cancelVelocities();me.setPosCase(d.cx,d.cy,null,null);
                    if(d is Exit e)e.locked=false;
                    QaMark("653-clock-door-"+qaRole);
                    d.onActivate(me,false);
                    Logger.Information("[QA653] Real transition exit pressed after cache saturation role={Role} from={Map}",qaRole,Area);
                    return;
                }
                QaFail("653 could not find the real Time Keeper entrance");
                return;
            }
            if(Area=="TopClockTower" && CurrentNativeWorld(l) is {IsValid:true} w)
            {
                if(n.IsHost && (NativeRoomFor(n) is not {} room ||
                   n.GetNativeWorldRecipe(room,w.Run,"TopClockTower") is not {} recipe ||
                   recipe.Seed!=w.Seed || recipe.Layout!=w.Layout || !n.HasHostedLevelBootstrap("TopClockTower")))
                {QaFail("653 native boss map was dropped from the saturated cache");return;}
                if(!n.IsHost && (!TryGetLiveHostWorld(n,out var proof) || !proof.SameGrid(w)))return;
                if(!QaSeen("653-clock-arrival-"+qaRole))
                {
                    Qa644Write("653-clock-arrival-"+qaRole,w.Summary());
                    qa653At=now;
                }
                if(!QaSeen("653-clock-arrival-guest") || !QaSeen("653-clock-arrival-host") || now-qa653At<2500)return;
                Logger.Information("[QA653] Clock passage verified on {Role}: {Grid}",qaRole,w.Summary());
                Qa653Done();
            }
        }

        private void Qa653Done(){QaMark("6413-finished-"+qaRole);Logger.Information("[QA6] Complete");}
    }
}
#endif
