using dc.en;
using dc.en.inter;
using dc.en.gr;
using dc.en.mob;
using dc.en.inter.door;
using dc.pr;
using DeadCellsMultiplayerMod.Mobs.Bosses;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static Mob? ArenaBody(Level level,string? kind=null)
    {
        string? map=level.map?.id?.ToString();
        if(map!="Lighthouse" && level.boss is {destroyed:false,life:>0} main &&
            ArenaFrame.Biome(main.GetType().Name)==map)
            return kind==null || main.GetType().Name==kind ? main:null;
        if(level.entities is not {length:<=8000} all)return null;
        Mob? nearest=null;
        for(int i=0;i<all.length;i++)
        {
            if(all.getDyn(i) is not Mob {destroyed:false,life:>0} mob || ArenaFrame.Biome(mob.GetType().Name)!=map ||
                kind!=null && mob.GetType().Name!=kind || !BossSyncHelpers.IsBossEncounterCombatant(mob))continue;
            if(mob is AmazonBase {didIntroduce:false} && kind==null)continue;
            if(nearest==null || Math.Abs(mob.cy-me.cy)<Math.Abs(nearest.cy-me.cy))nearest=mob;
        }
        return nearest;
    }

    // Supply only a hint in the currently occupied room. The receiving
    // machine proves ground, ceiling, hazards and local room all over again.
    private static bool ArenaStand(Level level,Mob boss,int atX,int atY,out int x,out int y,int? flames=null,ArenaPlatforms? platforms=null)
    {
        x=y=0;
        if(level.map is not {} map || level.entities is not {length:<=8000} all ||
           !TeammateTravelPolicy.InInterior(atX,atY,map.wid,map.hei) ||
           map.getRoomAt(atX,atY) is not {} room)return false;
        // A normal travel/spawn target cannot be a floating floor.
        // An arena arrival may use a specifically confirmed stable pad.
        var blocked=boss is dc.en.mob.boss.DookuBeast beast && platforms is {} pads
            ? CollectStandBlocks(level,f=>VerifiedBeastFloor(beast,f,pads)).ToArray()
            : StandBlocks(level).ToArray();
        var hazards=new List<(int X,int Y,bool Wall)>();
        for(int k=0;k<all.length;k++)
        {
            if(all.getDyn(k) is not dc.Entity {destroyed:false} e ||
                e is not (ForceField {closed:true} or BossDoor {locked:true} or dc.en.Bullet or
                    EnemyGrenade or Mob {life:>0}) || Math.Abs(e.cx-atX)>15)continue;
            bool wall=e is ForceField or BossDoor;
            if(wall && ArenaRoom(level,e.cx,e.cy)?.id!=room.id || !wall && Math.Abs(e.cy-atY)>8)continue;
            hazards.Add((e.cx,e.cy,wall));
        }
        for(int i=0;i<=24;i++)
        {
            int tx=atX+(i%2==0?-i/2:(i+1)/2);
            if(tx<=room.x || tx>=room.x+room.wid-1 || tx<2 || tx>=map.wid-2)continue;
            int ty=map.getGroundY(tx,atY);
            if(!TeammateTravelPolicy.InInterior(tx,ty,map.wid,map.hei) || Math.Abs(ty-atY)>5 ||
               Math.Abs(tx-boss.cx)<4 && Math.Abs(ty-boss.cy)<4 ||
               !IsNativeTeammateStand(level,tx,ty,room.id,blocked) || !SafeArenaTowerLanding(level,boss,tx,ty,flames) ||
                !BeastLanding(level,boss,tx,ty,platforms))continue;
            bool clear=true;
            foreach(var hazard in hazards)
            {
                if(hazard.Wall ? hazard.X>=Math.Min(tx,atX) && hazard.X<=Math.Max(tx,atX) :
                    Math.Abs(hazard.X-tx)<3 && Math.Abs(hazard.Y-ty)<3){clear=false;break;}
            }
            if(clear){x=tx;y=ty;return true;}
        }
        return false;
    }

    private static ArenaHealth? CaptureArenaBoss(Level level)
    {
        if(ArenaBody(level) is not {maxLife:>0,initDone:true} boss || boss.life>boss.maxLife)return null;
        BossHpScaling.EnsureScaled(boss);
        var platforms=boss is dc.en.mob.boss.DookuBeast b ? CapturePlatforms(b):null;
        ArenaStand(level,boss,me.cx,me.cy,out int x,out int y,platforms:platforms);
        long fraction=(long)Math.Round(BossHpScaling.ArenaFraction(boss)*ArenaFrame.Precision);
        var state=BossStateSync.AppendBossState("",boss)+FormattableString.Invariant($".br:{fraction}")+
            CheckpointFields(level,boss);
        if(boss is Boss {bossLevel:>=1 and <=32} native && ArenaFrame.SeparateLevel(boss.GetType().Name))
            state+=FormattableString.Invariant($".bl:{native.bossLevel}");
        if(platforms is {} floors)
            state+=".bfloor:"+floors.Wire;
        if(boss is AmazonBase {manager:{fireInitDone:true,fireTargetY:>0} mgr})
            state+=FormattableString.Invariant($".bt:{(int)mgr.fireTargetY}");
        var health=new ArenaHealth(boss.GetType().Name,boss.life,boss.maxLife,BossHpScaling.ArenaBasis(boss),
            boss.cx,boss.cy,x,y,state);
        return health.Valid?health:null;
    }

    private static void ReconcileArenaBar(NetNode n,Level level,ArenaHealth bar)
    {
        if(ArenaBody(level,bar.Kind) is not {initDone:true,maxLife:>0} boss || boss.maxLife==bar.Max ||
            !MobSync.ArenaBarBound(n,boss))return;
        // Movement, damage and the grant can cross. Preserve hits that
        // reached this machine before the corresponding health checkpoint.
        ApplyArenaBar(boss,bar,ArenaFrame.Parse(bar)?.Fraction ?? bar.Life/(double)bar.Max);
    }

    internal bool WrongArenaBar(NetNode n,Mob mob,int maximum)
    {
        if(!FreeRoutes || n.DrivesCombat || arenaView is not {Done:false,Held:false,Health:{} h} view ||
           !view.Includes(n.id) || view.Players==0 || h.Max==maximum || h.Kind!=mob.GetType().Name ||
           n.LocalSeat is not {} seat || seat.Arena!=view.Id || seat.Epoch!=view.Seat ||
           !SameNativeProxy(mob._level,me?._level) || !arenaWorld.SameGrid(seat.World))return false;
        // A late MOBSTATE with the old party size cannot shrink or inflate
        // a newer grant. Native phase changes with a new basis still pass.
        for(int p=1;p<=PartyLimits.MaxPlayers;p++)
            if(p!=view.Players && maximum==Math.Clamp(Math.Round(h.Basis*n.CombatRules.Factor(LifeClass.Boss,p)),1,int.MaxValue))
                return true;
        return false;
    }

    private static void ApplyArenaBar(Mob boss,ArenaHealth health,double fraction)
    {
        double local=BossHpScaling.ArenaFraction(boss);
        if(local<fraction && Math.Clamp((int)Math.Round(fraction*boss.maxLife),1,boss.maxLife)>boss.life)
            fraction=local;
        bool resized=boss.maxLife!=health.Max;
        boss.maxLife=health.Max;
        boss.life=Math.Clamp((int)Math.Round(health.Max*fraction),1,health.Max);
        if(resized)
        {
            boss.oldLife=boss.life;
            boss.lifeBar?.init(health.Max,null);
        }
        BossHpScaling.AdoptArena(boss,health,fraction);
    }

    private static bool RestoreArenaBoss(NetNode n,Level level,ArenaHealth health,bool takeover)
    {
        if(level.game?.curCine is {destroyed:false} cine && !IsModFakeDeathCine(cine) ||
            !health.Valid || ArenaFrame.Parse(health) is not {} parsed ||
            !health.Matches(level.map.id.ToString()) ||
            ArenaBody(level,health.Kind) is not {initDone:true,maxLife:>0} boss)return false;
        // Compare percentages even when the old owner and this proxy used
        // different party sizes. A newer live update may already be ahead.
        double fraction=parsed.Fraction ?? health.Life/(double)health.Max;
        double local=BossHpScaling.ArenaFraction(boss);
        bool newer=local<fraction && Math.Clamp((int)Math.Round(fraction*boss.maxLife),1,boss.maxLife)>boss.life;
        // Inspect only the stage, without serializing action, affect or hit
        // flags from a possibly half-attached native actor during handoff.
        int? current=takeover && parsed.Phase.HasValue ? BossStateSync.GetBossPhase(boss):null;
        bool fresh=!takeover || !newer && (current==null || current<=parsed.Phase);
        bool apply=!takeover || fresh && parsed.Phase is {} expected && (current??-1)<expected;
        if(!ResolveFields(level,health,parsed,out var changes))return false;
        if(takeover && !MobSync.RestoreArenaLevel(n,boss,parsed))return false;
        ApplyArenaBar(boss,health,fraction);
        // A barrier event is independent of the AI phase. Reconcile missed
        // closes without interrupting an attack already running on this peer.
        if(fresh)ApplyFields(changes);
        if(apply)BossStateSync.ApplyBossStateFromPayload(boss,health.State);
        if(!takeover)MobSync.RefreshCombatRoster(n,CurrentNativeWorld(level).Generation);
        return true;
    }

    private bool CanOfferArena(int? peer=null)
    {
        long now=Environment.TickCount64;
        return FreeRoutes && !_localFakeDead && !RoomEndingActive && _net is {IsAlive:true} n &&
            arenaView is {Done:false} state && localArenaGate==null && !state.Includes(n.id) &&
            (!peer.HasValue || state.Includes(peer.Value)) &&
            arenaWorld.SameGrid(CurrentNativeWorld(me?._level)) && now-arenaSeen<=3200 &&
            (n.IsHost || n.LocalSeat is {} seat && seat.Arena==state.Id && seat.Epoch==state.Seat);
    }

    private bool RequestArenaJoin(bool fromMenu)
    {
        if(!CanOfferArena() || !fromMenu && (Environment.TickCount64>=arenaAskUntil ||
            !arenaOfferWorld.SameGrid(arenaWorld)))return false;
        arenaWantsJoin=!arenaWantsJoin;
        arenaPromptAt=arenaRearm=0;
        MultiplayerUI.PushSystemMessage(arenaWantsJoin?"已申请加入首领战。等待安全落点。":"已取消加入首领战。",3,1);
        return true;
    }

    private void RequestArenaRepair(NetNode n,long now)
    {
        if(n.DrivesCombat || now<arenaRequestRepairAt)return;
        arenaRequestRepairAt=now+1500;
        MobSync.RefreshCombatRoster(n,arenaWorld.Generation);
    }

    private void TryJoinArena(NetNode n,Level level,long now)
    {
        if(arenaView is not {} state || state.Done || _localFakeDead || !arenaWorld.SameGrid(CurrentNativeWorld(level)))
        {arenaWantsJoin=false;return;}
        if(now<arenaRearm || !CanOfferArena() || !CanAnswerGathering())return;
        arenaRearm=now+300;
        void Waiting(string reason="暂未找到安全落点")
        {
            if(now<arenaPromptAt)return;
            arenaPromptAt=now+6000;
            MultiplayerUI.PushSystemMessage($"{reason}，已保留增援申请。可在 Esc 队伍菜单取消。",4,1);
        }
        if(state.Busy && (!state.Held || state.Entered!=0)){Waiting("首领正在开场或转阶段");return;}
        if(!ArenaGate.CanFollow(FreeRoutes,true,!_localFakeDead,me.inCombat() || me.inDanger() ||
           me.controlsLocked(HaxeProxy.Runtime.Ref<bool>.Null),arenaWantsJoin,TryGetSafeJoinCell(level,out _)))
        {Waiting("当前角色无法安全移动");return;}
        var key=state.Gate;
        var door=FindArenaDoor(level,key);
        if(state.Health is {} focus && ArenaBody(level,focus.Kind) is {} candidate && !MobSync.ArenaBound(n,candidate))
        {
            RequestArenaRepair(n,now);
            Waiting("正在同步首领、召唤物和战场部位");
            return;
        }
        if(PlaceInBoundArena(n,level,state,door,now,false))return;
        // Bootstrap a missing native scene through its own gate, without
        // manufacturing a boss or fast-forwarding a physics-gated intro.
        if(door==null || door.used || state.Health is {HasLanding:false} ||
            state.Health!=null && ArenaBody(level)!=null ||
            state.Health!=null &&
           Area=="DookuArena" && state.Health.Value.Kind=="DookuBeast" ||
           !FindArenaArrival(level,door,out int x,out int y)){Waiting();return;}
        MoveToArena(x,y);
        if(TravelReady && !door.destroyed && !door.used)
        {
            enteringGate=door;
            try { door.trigger(me); }
            finally { enteringGate=null; }
        }
    }

    // Both a late join and the body of a returning teammate must be on
    // the playable side of the same sealed room. Never open it for others.
    private bool PlaceInBoundArena(NetNode n,Level level,ArenaView state,HiddenTrigger? door,long now,bool down)
    {
        var key=state.Gate;
        if(state.Health?.RecoveryHint(state.Held) is not {} h || !h.HasLanding ||
            ArenaBody(level,h.Kind) is not {initDone:true} live || !MobSync.ArenaBound(n,live) ||
            ArenaFrame.Parse(h) is not {} parsed || ArenaRoom(level,h.LandingX,h.LandingY) is not {} room ||
            ArenaRoom(level,live.cx,live.cy)?.id!=room.id && ArenaRoom(level,key.X,key.Y)?.id!=room.id &&
                (Area!="Lighthouse" || ArenaRoom(level,h.X,h.Y)?.id!=room.id) ||
            !ArenaStand(level,live,h.LandingX,h.LandingY,out int ax,out int ay,parsed.Flames,parsed.Platforms) ||
            !RestoreArenaBoss(n,level,h,false))return false;
        if(down)PlaceDownedArenaBody(n,ax,ay);
        else MoveToArena(ax,ay);
        if(live is AmazonBase servant)RestoreTower(servant,parsed.Flames);
        if(door!=null)door.used=true;
        if(Area!="Lighthouse")MarkBossCineCompleted(Area);
        arenaProtectionEnd=down?0:now+ArenaRoster.ProtectionMs;
        arenaRecoveredId=state.Id;
        AnnounceLocalArena(n,key);
        return true;
    }

    private static HiddenTrigger? FindArenaDoor(Level level,ArenaGate key)
    {
        if(level.entities is not {length:<=8000} all || !key.Matches(level.map?.id?.ToString()))return null;
        HiddenTrigger? result=null;
        for(int i=0;i<all.length;i++)
        {
            if(all.getDyn(i) is not HiddenTrigger {destroyed:false} gate || gate.cx!=key.X || gate.cy!=key.Y ||
                gate.genericEventId?.ToString()!=key.Event || !SameNativeProxy(gate._level,level))continue;
            if(result!=null)return null;
            result=gate;
        }
        return result;
    }

    private void MoveToArena(int x,int y)
    {
        me.stopClimbing();
        me.cancelVelocities();
        ResetFatalFall(me);
        me.setPosCase(x,y,null,null);
        me.lastStablePt=new dc.tool.CPoint(x,y);
        MarkDiveNetGuardAfterSpawnOrRoomChange();
        SendCurrentRoomTarget(force:true);
        nextBeacon=0;
    }
}
