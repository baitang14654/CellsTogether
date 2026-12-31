using dc.en;
using dc.pr;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private const int Falling=264241152,FallDamage=266338304,FallRepop=-1753219072,IgnoreFalls=815792128;
    private long belowLevelSince,nextGroundSample;
    private Level? safeGroundLevel;
    private (int X,int Y)? safeGround;

    private static void ClearFallTimer(Hero h,int key)
    {
        if(h.cd is not {fastCheck:{} index} cd || !index.exists(key))return;
        if(index.get(key) is {} timer)
        {
            cd.cdList?.remove(timer);
            if(timer is dc.tool._Cooldown.CdInst inst)inst.frames=0;
        }
        index.remove(key);
    }

    private void ResetFatalFall(Hero h)
    {
        belowLevelSince=0;
        bool interrupted=h.cd?.fastCheck?.exists(Falling)==true;
        ClearFallTimer(h,Falling);
        ClearFallTimer(h,FallDamage);
        ClearFallTimer(h,FallRepop);
        if(h._level?.game?.curCine is {destroyed:false})return;
        ClearFallTimer(h,IgnoreFalls);
        if(!interrupted)return;
        h.unlockControls();
        h.ignoreGround=null;
        h._level?.viewport?.track(h,false);
    }

    // #2057 restores coordinates and velocity but leaves a ladder's
    // collision mode active. #2155 can then hold the new position on
    // the wrong rope. #2133 is a no-op in non-climbing modes.
    private void InstallLighthouseReturn()
    {
        Hook_Hero.respawnOnLastStable+=(orig,h,climb,immunity)=>
        {
            if(_net is not {IsAlive:true} || !SameNativeProxy(h,me) || _localFakeDead ||
               h is not {destroyed:false,life:>0,_level:{destroyed:false,map:{} map} level} ||
               map.id?.ToString()!="Lighthouse")
            {
                orig(h,climb,immunity);
                return;
            }
#if TOGETHER_QA
            int x=h.cx,y=h.cy;
            var mode=h.collisionMode?.Index;
#endif
            h.stopClimbing();
            bool Valid(int cx,int cy)=>cx>0 && cx<map.wid-1 && cy>=0 && cy<map.hei && map.getRoomAt(cx,cy)!=null;
            var backup=SameNativeProxy(level,safeGroundLevel) ? safeGround : null;
            if(backup is {} a && (h.lastStablePt is not {} pt || !Valid(pt.cx,pt.cy)) &&
               Valid(a.X,a.Y) && SafeJoinDestination(level,a.X,a.Y))
                h.lastStablePt=new dc.tool.CPoint(a.X,a.Y);
            orig(h,climb,immunity);
            if(h.destroyed || h.life<=0 || _localFakeDead || !SameNativeProxy(level,h._level))return;
            // Native hazard avoidance can choose a different tile from
            // lastStablePt. Never replace a valid result or skip fall damage.
            if(!Valid(h.cx,h.cy) && backup is {} b && Valid(b.X,b.Y) && SafeJoinDestination(level,b.X,b.Y))
            {
                h.lastStablePt=new dc.tool.CPoint(b.X,b.Y);
                h.setPosCase(b.X,b.Y,null,null);
                level.viewport?.track(h,false);
            }
#if TOGETHER_QA
            Logger.Information("[TowerFallQA] {Data:l}",System.Text.Json.JsonSerializer.Serialize(new
                {x,y,mode,h.cx,h.cy,after=h.collisionMode?.Index,h.life,climb,valid=Valid(h.cx,h.cy),backupX=backup?.X}));
#endif
        };
    }

    private void TickFatalFallRecovery(long now)
    {
        if(_localFakeDead || IsRemoteKingTransitionActive || following!=0 || TradeSealed || AwaitingScroll ||
           me is not {destroyed:false,life:>0,_level:{destroyed:false,map:{} map,game:{paused:false,curCine:null}} level} h ||
           h.cd?.fastCheck is not {} cd || ShouldPauseNativeWorld(level))
        {belowLevelSince=0;return;}
        if(!SameNativeProxy(safeGroundLevel,level))
        {
            safeGroundLevel=level;safeGround=null;belowLevelSince=nextGroundSample=0;
        }
        // JumpDoor temporarily sets a 99,999s exemption. Preserve short native immunity.
        if(cd.get(IgnoreFalls) is dc.tool._Cooldown.CdInst {frames:>1000000})ClearFallTimer(h,IgnoreFalls);
        if(cd.exists(FallDamage) || cd.exists(FallRepop)){belowLevelSince=0;return;}
        if(cd.exists(Falling))ResetFatalFall(h);
        if(h.cy<map.hei+4)
        {
            belowLevelSince=0;
            if(now>=nextGroundSample)
            {
                nextGroundSample=now+300;
                if(TryGetSafeJoinCell(level,out var cell))safeGround=cell;
            }
            return;
        }
        if(belowLevelSince==0){belowLevelSince=now;return;}
        if(now-belowLevelSince<1500)return;
        var target=safeGround;
        if(h.lastStablePt is {} pt && SafeJoinDestination(level,pt.cx,pt.cy))target=(pt.cx,pt.cy);
        if(target==null && personalSafePoint is {} last && last.World.SameGrid(CurrentNativeWorld(level)))target=(last.X,last.Y);
        if(target==null || !SafeJoinDestination(level,target.Value.X,target.Value.Y))
        {
            target=null;
            for(int i=0;i<map.rooms.length && target==null;i++)
                if(map.rooms.getDyn(i) is dc.level.Room r)
                    for(int x=r.x;x<r.x+r.wid && target==null;x++)
                        for(int y=r.y;y<r.y+r.hei;y++)
                            if(SafeJoinDestination(level,x,y)){target=(x,y);break;}
        }
        belowLevelSince=0;
        if(target is not {} t)return;
        h.lastStablePt=new dc.tool.CPoint(t.X,t.Y);
        // Use the native damage path including T_Queen, downing and immunity.
        h.onFatalFallDamage();
        if(_localFakeDead || h.destroyed || h.life<=0)return;
        ClearFallTimer(h,FallRepop);
        h.respawnOnLastStable(false,1.0);
        level.viewport?.track(h,false);
    }
}
