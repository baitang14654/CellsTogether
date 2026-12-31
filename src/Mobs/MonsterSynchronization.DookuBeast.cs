using dc.en.inter;
using dc.en.mob.boss;
using dc.hl.types;
using Hashlink.Virtuals;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private static DookuBreakableFloor? BeastFloor(DookuBeast b,int slot)
    {
        if(b.floatingPlatforms is not {length:>0 and <=64} floors ||
           slot<0 || slot>=floors.length ||
           floors.getDyn(slot) is not DookuBreakableFloor {destroyed:false} pf ||
           !SameNativeMobLevel(b._level,pf._level))return null;
        return pf;
    }

    private static int BeastSweep(DookuBeast b,ArrayObj? path,int index)
    {
        if(path is not {length:4} || path.getDyn(0) is not virtual_pf_pos_ a ||
           path.getDyn(1) is not virtual_pf_pos_ next || path.getDyn(2) is not virtual_pf_pos_ c ||
           path.getDyn(3) is not virtual_pf_pos_ d || BeastFloor(b,0) is not {} first ||
           BeastFloor(b,2) is not {} third || d.pos!=first.get_leftX()-1 || c.pos!=third.get_rightX()+1)
            return 0;
        return BeastCue.Sweep(index,(a.pf,a.pos),(next.pf,next.pos),(c.pf,c.pos),(d.pf,d.pos));
    }

    private static int? CaptureBeastCue(DookuBeast b,string skill)
    {
        if(skill is "wallRocks" or "phaseAttack" or "batVolley")
            return ReadBeastDraw(b) is >0 and var draw?draw:null;
        if(!BeastCue.Required(skill) || skill=="grab")return null;
        try
        {
            if(skill=="headLaser")return BeastSweep(b,b.actualTl,b.targetIndex);
            if(skill=="onHeroHeadLaser")
            {
                double x=b.headlaserTargetX/24, y=b.headlaserTargetY/24;
                return x==(int)x && y==(int)y?BeastCue.Pack(skill,(int)x,(int)y):0;
            }
            var pf=skill=="targetHeadLaser"?b.targetHLPf:b.targetStpPf;
            return pf is {destroyed:false} && SameNativeMobLevel(b._level,pf._level)
                ?BeastCue.Pack(skill,pf.get_leftX(),pf.get_rightX()):0;
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Failed to capture DookuBeast {Skill} before execute",skill);
            return 0;
        }
    }

    // @29406 writes targetGrabPf inside the original execute. Any pre-execute
    // value belongs to a previous use. An interrupted action has no landing.
    private static int CaptureBeastGrabLanding(DookuBeast b)
    {
        if(b.destroyed || b.life<=0 || b.curAction is not DookuBeastAction.Grab ||
           b.onLastAnimEnd==null || b.targetGrabPf is not {destroyed:false,enabled:true} selected ||
           !SameNativeMobLevel(b._level,currentLevel) ||
           b.floatingPlatforms is not {length:>0 and <=64} floors)return 0;
        for(int i=0;i<floors.length;i++)
            if(BeastFloor(b,i) is {} live && IsSameNativeEntity(live,selected))
                return BeastCue.Pack("grab",live.get_leftX(),live.get_rightX());
        return 0;
    }

    // Only the synchronous #29406 query is redirected. The original still
    // checks enabled, cooldowns and interruption. Neither the Hero nor its
    // position, the floor state, AI, damage or delayed callbacks are replaced.
    [ThreadStatic] private static (DookuBeast Boss,BeastCue Cue,int Peer,long Seq)? beastLanding;
    private static void ReplayBeastGrabLanding(DookuBeast boss,BeastCue cue,int peer,long seq,Action native)
    {
        var old=beastLanding;
        beastLanding=(boss,cue,peer,seq);
        try
        {
            native();
            if(beastLanding==null && !boss.destroyed &&
               boss.targetGrabPf is {destroyed:false} pf && pf.get_leftX()==cue.X && pf.get_rightX()==cue.Y)
                ModEntry.Instance?.BeastCommitted(boss,ApiTryGetSyncId(boss),peer,seq,false);
        }
        finally {beastLanding=old;}
    }

    private static void InstallBeastGrabLanding()
    {
        Hook_DookuBeast.getPfOnXPos+=(orig,b,x,nearest,enabled,margin)=>
        {
            if(beastLanding is not {} pick || !IsSameNativeEntity(b,pick.Boss))
                return orig(b,x,nearest,enabled,margin);
            beastLanding=null;
            var cue=pick.Cue;
            var pf=orig(b,cue.GrabCell,nearest,enabled,margin);
            bool ok=pf is {destroyed:false,enabled:true} && SameNativeMobLevel(pf._level,b._level) &&
                pf.get_leftX()==cue.X && pf.get_rightX()==cue.Y;
#if TOGETHER_QA
            Log.Information("[BeastPadQA] id={Id} seq={Seq} peer={Peer} at={At} read={Read} used={Used} left={Left} right={Right} valid={Valid}",
                ApiTryGetSyncId(b),pick.Seq,pick.Peer,Environment.TickCount64,x,cue.GrabCell,cue.X,cue.Y,ok);
#endif
            // #8940 may otherwise return a different nearby platform.
            return ok?pf:null!;
        };
    }

    // Called only after the live generation, target, owner and charge checks.
    // A malformed/missing completion must not enter @29341 or leave #8944
    // with a dangling timeline. Do not start an autonomous follow-up on P2.
    private static bool BindBeastCue(DookuBeast b,string skill,int? data,BeastCue cue)
    {
        if(b._level is not {destroyed:false,map:{} map} || b.sprite==null || b.life<=0 || b.destroyed ||
           !SameNativeMobLevel(b._level,currentLevel) || b.maxBattleZoneY<=0)return false;
        if(skill=="onHeroHeadLaser")
        {
            if(cue.X>=map.wid || cue.Y>=map.hei)return false;
            b.headlaserTargetX=24*cue.X;
            b.headlaserTargetY=24*cue.Y;
            return true;
        }
        if(skill=="headLaser")
        {
            if(b.laserTl is not {size:>0 and <=8,a:{} entries} deck || deck.max<deck.size)return false;
            ArrayObj? match=null;
            for(int i=0;i<deck.size;i++)
            {
                if(entries.getDyn(i) is not ArrayObj path || BeastSweep(b,path,cue.Index)!=data)continue;
                if(match!=null)return false;
                match=path;
            }
            if(match==null)return false;
            b.actualTl=match;
            b.targetIndex=cue.Index;
            b.queueCount=0; // #8936 must wait for each authenticated host finish.
            b.laserS=0;
            b.headlaserTargetX=24*(cue.Index==2 || cue.Reversed?cue.Y:cue.X);
            b.headlaserTargetY=b.maxBattleZoneY;
            return true;
        }

        // Match the original horizontal bounds, not the slot number or the
        // animated Y position. Never invent or enable a platform on a peer.
        if(b.floatingPlatforms is not {length:>0 and <=64} fs)return false;
        DookuBreakableFloor? found=null;
        for(int i=0;i<fs.length;i++)
        {
            if(BeastFloor(b,i) is not {} pf || pf.get_leftX()!=cue.X || pf.get_rightX()!=cue.Y)continue;
            if(found!=null)return false;
            found=pf;
        }
        if(found==null)return false;
        if(skill=="grab")return found.enabled && cue.Y<map.wid;
        if(skill=="targetHeadLaser")
        {
            b.targetHLPf=found;
            b.laserS=0;
            b.headlaserTargetX=24*cue.Y;
            b.headlaserTargetY=b.maxBattleZoneY;
        }
        else b.targetStpPf=found;
        return true;
    }
}
