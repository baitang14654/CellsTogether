using System.Globalization;
using dc.en;
using dc.en.mob;
using dc.en.mob.boss;
using dc.en.mob.boss.giant;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #7755 seeds the nemesis and #7772 tracks game.hero as the hand moves.
    // Hands are components, deliberately excluded by IsBossEncounterCombatant.
    // Scope these native target reads instead of promoting them to bosses.
    private static int? TakeGiantCharge(HandBase owner)
    {
        if(owner.giant is not {destroyed:false} g ||
           (owner.right?g.rightHand:g.leftHand) is not {destroyed:false} primary)return null;
        var cue=new ShoulderCharge(owner.right,owner is SecondaryHand,primary.superCharges,
            owner.right?g.rightSuperCharges:g.leftSuperCharges);
        return cue.Valid?cue.Code:null;
    }

    private static bool ApplyGiantCharge(HandBase owner,ShoulderCharge cue)
    {
        if(owner.giant is not {destroyed:false} g || owner.right!=cue.Right ||
           (cue.Right?g.rightHand:g.leftHand) is not {destroyed:false,initDone:true} primary ||
           !SameNativeMobLevel(primary._level,owner._level) ||
           !cue.Secondary && !IsSameNativeEntity(primary,owner))return false;
        // Only rewind the two counters. The original doSuperCharge still
        // owns the cooldown, recovery, sound and shoulder slot animations.
        primary.superCharges=cue.Hand;
        if(cue.Right)g.rightSuperCharges=cue.Display;
        else g.leftSuperCharges=cue.Display;
        return true;
    }

    private static void WithGiantHandHero(HandBase hand,Action run)
    {
        if(!IsHost(LobbySession.NetRef) || hand is not {destroyed:false,giant:{destroyed:false} giant} ||
            !SameNativeMobLevel(hand._level,giant._level))
        { run(); return; }
        GhostKing? remote=null;
        if(hand.aTarget is {} chosen && IsPreservablePlayerCombatTargetForMob(hand,chosen))
            remote=chosen as GhostKing;
        else if(TryResolveHostBossRemoteGhost(hand,out var owned))remote=owned;
        else if(TryResolveHostBossRemoteGhost(giant,out var parent))remote=parent;
        if(remote==null || !(SameThreatRoom(hand,remote) || SameThreatRoom(giant,remote)))
        { run(); return; }
        try { WithScopedGameHeroProbe(hand._level,remote,run); }
        finally { ScrubBossHeroProbeCaptures(hand,remote); }
    }

    // #7777 dispatches stomp/swipe/hell movement by curAction, not by
    // charging skill id. Never call startAction here: #7770 would pop a
    // second grid, prime the other hand or open a fresh laser windup.
    private static bool BindGiantHandAction(HandBase hand,string skill,int sideFall=0)
    {
        if(hand.giant is not {destroyed:false} giant || !SameNativeMobLevel(giant._level,hand._level) ||
            hand.curAction is GHAction.GH_Grounded)return false;
        int token=skill switch
        {
            "stomp" => sideFall==SideWaiting?0:2,
            "doubleStomp" when hand is Hand => 3,
            "swipe" => 4,
            "shootGrid" => 5,
            "chargeSuper" => 6,
            "bulletHell" => 7,
            "stompHell" when hand is Hand => 8,
            _ => -1
        };
        GHAction? action=GiantAction(giant,token);
        if(action==null)return false;
        if(hand.curAction==null || hand.curAction.Index!=action.Index)hand.curAction=action;
        return true;
    }

    // The hit that grounds a fist immediately restores its HP (#7764).
    // Movement and HP cannot express that transition. Attach the Giant's
    // own lastGroundedHand and weak point to his regular full snapshot,
    // leaving identity, position, damage and death with the ordinary registry.
    private static int TowerPose(Mob mob)
    {
        if(mob is AmazonTactic a)
            return a.telejumping && !a.playingPotionAnim && !a.playingDeathAnim ? 1 : 0;
        if(mob is AmazonBrutal b)
            return (b.dashPhase?1:0)|(b.spinning?2:0)|(b.onWall?4:0);
        if(mob is not Giant {initDone:true,eye:{destroyed:false} eye} g)return -1;
        int side=0,cell=0;
        if(g.lastGroundedHand is {destroyed:false,curAction:GHAction.GH_Grounded} hand)
        {
            side=hand.right?2:1;
            cell=hand.groundedCX;
            if(cell is <2 or >50000)return -1;
        }
        int open=eye.poppedOut ? (eye.right?2:1) : 0;
        int left=System.Math.Clamp(g.leftSuperCharges,0,3);
        int right=System.Math.Clamp(g.rightSuperCharges,0,3);
        int pose=(cell<<8)|(right<<6)|(left<<4)|(open<<2)|side;
        // #7844 appends two SecondaryHands in modified Boss Rush. A
        // disabled extra fist has full life like a live one, but it never
        // opens the eye and must not overwrite lastGroundedHand.
        if(g.bossRushModifiers?.enabled==true && g.hands is {length:4} hands)
        {
            for(int i=0;i<hands.length;i++)
            {
                if(hands.getDyn(i) is not SecondaryHand {destroyed:false,initDone:true} second ||
                   !IsSameNativeEntity(g,second.giant) || !SameNativeMobLevel(g._level,second._level))continue;
                int bit=second.right?25:24;
                pose|=1<<(bit+2);
                if(second.curAction is GHAction.GH_Grounded)pose|=1<<bit;
            }
        }
        return pose;
    }

    private static void ApplySecondaryHands(Giant giant,int pose)
    {
        if((pose>>26)==0 || giant.bossRushModifiers?.enabled!=true || giant.hands is not {length:4} hands)return;
        for(int i=0;i<hands.length;i++)
        {
            if(hands.getDyn(i) is not SecondaryHand {destroyed:false,initDone:true,life:>0} h ||
               !IsSameNativeEntity(giant,h.giant) || !SameNativeMobLevel(giant._level,h._level))continue;
            int bit=h.right?25:24;
            if((pose&(1<<(bit+2)))==0)continue;
            bool resting=(pose&(1<<bit))!=0;
            if(resting==(h.curAction is GHAction.GH_Grounded))continue;
            // #12055 moves to idle for 0.5s. @30349 then opens the 8s
            // recovery action at #12057. Replay only that latter edge,
            // leaving the pre-landing movement to normal position updates.
            if(resting)
            {
                h.interruptSkills();
                h.stopMove();
                if(GiantAction(giant,1) is {} token)
                {
                    h.setAction(token);
                    KeepGiantPlatform(h);
                }
            }
            else RecoverGiantHand(h); // #7743 cancels the old resetAction timer.
        }
    }

    private static int ReadTowerPose(string? payload)
    {
        if(string.IsNullOrEmpty(payload))return -1;
        int start=payload.StartsWith("tw:",StringComparison.Ordinal)?0:payload.IndexOf(".tw:",StringComparison.Ordinal);
        if(start<0)return -1;
        start+=payload[start]=='.'?4:3;
        int end=payload.IndexOf('.',start);
        if(end<0)end=payload.Length;
        return int.TryParse(payload.AsSpan(start,end-start),NumberStyles.None,CultureInfo.InvariantCulture,
            out var value)?value:-1;
    }

    private static bool TowerPoseChanged(Mob mob,string? payload) =>
        mob is (Giant or AmazonTactic or AmazonBrutal) && TowerPose(mob)!=ReadTowerPose(payload);

    private static string AppendTowerPose(Mob mob,string payload)
    {
        int pose=TowerPose(mob);
        if(pose<0)return payload;
        return string.Create(CultureInfo.InvariantCulture,$"{payload}{(payload.Length==0?"":".")}tw:{pose}");
    }

    private static void ApplyTowerPose(Mob mob,string payload)
    {
        if(!IsClient(LobbySession.NetRef) || mob is not (Giant or AmazonTactic or AmazonBrutal) ||
            mob.life<=0 || !mob.initDone || mob._level is not {destroyed:false,map:{} map} level ||
            !SameNativeMobLevel(level,currentLevel) || level.game?.curCine!=null ||
            HasResidentBranchPresentation(mob))return;
        int pose=ReadTowerPose(payload);
        if(pose<0)return;
        if(mob is AmazonTactic a)
        {
            // #27284 checks this bit again for each delayed arrow. We do
            // not replay the teleport itself or bypass potion/death guards.
            if(pose<=1)a.telejumping=pose==1;
            return;
        }
        if(mob is AmazonBrutal b)
        {
            if(pose>7)return;
            ApplyServantDashPose(b,pose);
            return;
        }
        var giant=(Giant)mob;
        if(!giant.isReady() || giant.eye is not {destroyed:false,initDone:true} eye ||
           giant.leftHand is not {destroyed:false,initDone:true} left ||
           giant.rightHand is not {destroyed:false,initDone:true} right ||
           !SameNativeMobLevel(level,eye._level) || !SameNativeMobLevel(level,left._level) ||
           !SameNativeMobLevel(level,right._level) || giant.leftEyePoint==null || giant.rightEyePoint==null)return;
        int side=pose&3, open=(pose>>2)&3, cell=(pose>>8)&65535;
        if((pose>>28)!=0 || ((pose>>24)&3&~(pose>>26))!=0 ||
           side==3 || open==3 || cell>50000 || side==0 && (cell!=0 || open!=0) ||
           side!=0 && (cell<giant.combatZoneCXMin+2 || cell>giant.combatZoneCXMax-3 ||
            cell<2 || cell+3>=map.wid || giant.combatZoneCYMax<6 || giant.combatZoneCYMax>=map.hei))return;
        Hand? down=side==0?null:side==1?left:right;
        try
        {
            ApplySecondaryHands(giant,pose);
            if(giant.lastGroundedHand is {destroyed:false,curAction:GHAction.GH_Grounded} prior &&
               (IsSameNativeEntity(prior,left) || IsSameNativeEntity(prior,right)) &&
               prior.groundedCX>=2 && prior.groundedCX+3<map.wid && !IsSameNativeEntity(prior,down))
                RecoverGiantHand(prior); // #7858 restores the native platform.
            if(down!=null && down.curAction is not GHAction.GH_Grounded)
            {
                if(down.cy<0 || down.cy>=map.hei)return;
                EnterGiantPlatform(giant,down,cell);
            }
            // A late join can miss the weakPosition movement signal (#7827).
            // Only native popOut/popIn update targetability and ammo cleanup.
            if(open!=0 && (!eye.poppedOut || eye.right!=(open==2)))eye.popOut(open==2);
            else if(open==0 && eye.poppedOut)eye.popIn();
            int lc=(pose>>4)&3, rc=(pose>>6)&3;
            left.superCharges=lc;
            right.superCharges=rc;
            bool showFx=false;
            if(giant.leftSuperCharges!=lc && giant.leftShoulderSlotPoints!=null)
                giant.updateSuperCharges(false,lc,HaxeProxy.Runtime.Ref<bool>.From(ref showFx));
            if(giant.rightSuperCharges!=rc && giant.rightShoulderSlotPoints!=null)
                giant.updateSuperCharges(true,rc,HaxeProxy.Runtime.Ref<bool>.From(ref showFx));
        }
        catch(Exception ex)
        {
            Log.Warning(ex,"[MobsSync] Giant pose could not be applied id={Id} pose={Pose}",ApiTryGetSyncId(giant),pose);
        }
    }
}
