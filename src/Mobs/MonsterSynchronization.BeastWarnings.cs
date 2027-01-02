using dc.en;
using dc.en.inter;
using dc.en.mob.boss;
using dc.tool.skill;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #8933 calls #4957 directly. These moves skip the usual
    // prepareOnOwnerTarget hook. Waiting until @oldcc to reconstruct the
    // charge loses the warning, notably @29352 after goUp completes.
    private const string BeastFlightWarning="@dbwarn:flight", BeastDropWarning="@dbwarn:drop";
    private const string BeastStompWarning="@dbwarn:stomp", BeastFireWarning="@dbwarn:fire";
    private const string BeastLaserWarning="@dbwarn:target", BeastKindleWarning="@dbwarn:kindle";
    private const string BeastBatWarning="@dbwarn:bat";
    private sealed class BeastWarningScope(DookuBeast boss,DookuBreakableFloor? replay)
    {
        internal readonly DookuBeast Boss=boss;
        internal readonly DookuBreakableFloor? Replay=replay;
        internal DookuBreakableFloor? Selected;
        internal int Wall=-1;
        internal bool Queried;
    }
    [ThreadStatic] private static BeastWarningScope? beastWarning;

    private static int BeastWarningData(DookuBeast b,DookuBreakableFloor? f,string packet)
    {
        if(f is not {destroyed:false} || (!f.enabled && packet!=BeastKindleWarning) ||
           !SameNativeMobLevel(b._level,f._level) ||
           b._level?.map is not {} map || b.floatingPlatforms is not {length:>=3 and <=64})return 0;
        int left=f.get_leftX(),right=f.get_rightX();
        if(left<0 || right<=left || right>=map.wid || right>8191)return 0;
        // Two 13-bit cell coordinates and a distinct tag. Never serialize
        // a native object pointer, moving platform height or local deck slot.
        int tag=packet switch { BeastFlightWarning=>1, BeastDropWarning=>2, BeastStompWarning=>3,
            BeastLaserWarning=>6, BeastKindleWarning=>7, _=>0 };
        return tag==0?0:(tag<<26)|(right<<13)|left;
    }

    // #8941 normally picks a wall from local interpolated positions.
    // @29393 and #8946 also dereference the opposite wall. Check both
    // live points and bind by the selected cell and side.
    private static int BeastWallData(DookuBeast b,int side)
    {
        if(side is not (0 or 1) || b.wallPos is not {length:2} walls ||
           b._level?.map is not {} map || walls.getDyn(side) is not dc.tool.CPoint p ||
           walls.getDyn(1-side) is not dc.tool.CPoint q || p.cx==q.cx ||
           p.cx is <0 or >8191 || p.cy is <0 or >8191 || p.cx>=map.wid || p.cy>=map.hei ||
           q.cx<0 || q.cy<0 || q.cx>=map.wid || q.cy>=map.hei)return 0;
        return ((4+side)<<26)|(p.cx<<13)|p.cy;
    }

    // #8936 ends screenFlight by forcing another PfStompFromBg through
    // #8931/#8933. On a follower that reads the *local* game.hero before
    // @dbwarn:drop, overwriting the authenticated pad. Keep the native
    // flight reset and draw consumption, but wait for its actual warning
    // and finish (both of those call the OldMobSkill directly).
    private static bool BeastFollowsSeat(DookuBeast b,out NetNode net)
    {
        net=null!;
        if(LobbySession.NetRef is not {DrivesCombat:false,HasRemote:true,LeadsResidentMotion:false,
               LocalSeat:{MotionOwner:0,Epoch:>0,Count:>=2} seat} active ||
           !BeastVariantLive(b,active) || !LobbySession._inActualRun || ModEntry.IsRecoveryBarrierBlocking(active) ||
           !seat.Contains(active.id) || !seat.Contains(seat.Owner) || active.MobLease(seat.Owner)<=0 ||
           seat.World.Map!="DookuArena" || !seat.World.SameGrid(ModEntry.CurrentNativeWorld(b._level)) ||
           b.bossLevel<2 || b.life<=1 || !TryGetMobSyncId(b,out int id) || id<=0 ||
           !IsSameNativeEntity(ApiTryGetMobBySyncId(id),b))return false;
        net=active;
        return true;
    }

    private static bool ReserveBeastFollowUp(DookuBeast b,DookuBeastAction action)
    {
        if(action is not (DookuBeastAction.PfStompFromBg or DookuBeastAction.PhaseAttack or
                DookuBeastAction.PhaseAttackEnd) ||
           !BeastFollowsSeat(b,out var net))return false;
        if(action is DookuBeastAction.PfStompFromBg)return true;
        // #8893 places PhaseAttack in nextAnticipatedAttack. A client
        // applying the real rain from the wire need not have consumed
        // that card locally. It must not start a second rain wind-up
        // once that same boss finished its actual phaseAttackEnd.
        // Its delayed end can also re-enter #8933 after the host's
        // end commit. That second, unfinishable charge otherwise
        // occupies the slot when the next flight needs to land.
        return clientCommittedArea.TryGetValue(b,out var book) && book.Session==net &&
            SameNativeMobLevel(book.Level,b._level) &&
            book.Skills.TryGetValue("phaseAttackEnd",out var end) && end.HasExecuted;
    }

#if TOGETHER_QA
    private static void QaBeastRoute(DookuBeast b,string kind,string skill,long seq,int? data=null)
    {
        var n=LobbySession.NetRef;
        if(b.destroyed || b._level==null)return;
        var row=new {kind,skill,seq,data,at=Environment.TickCount64,p=n?.id,mob=ApiTryGetSyncId(b),
            frame=b._level.ftime,level=b.bossLevel,action=b.curAction?.GetType().Name,
            next=b.nextAnticipatedAttack?.GetType().Name,forced=b.forcedNextAttack?.GetType().Name,
            charge=b.getChargingOldSkill()?.id?.ToString(),wall=b.pickedWallIdx,b.dir,
            travelling=b.isOnFireballTravel(),culled=IsMobCulledLocally(b),
            epoch=n==null?null:ModEntry.Instance?.BeastShotSeat(n,b)?.Epoch,gen=s_levelIdentityGeneration};
        Log.Information("[BeastRouteQA] {Info}",System.Text.Json.JsonSerializer.Serialize(row));
    }
#endif

    private static void InstallBeastWarnings()
    {
        // #8929 calls #8931 even when the follower's AI loop is off.
        // A discretionary local card can replace kindleFire midway through
        // its warning. Leave forced landings and the #8893 interphase intact.
        Hook_DookuBeast.pickNextAction+=(orig,b)=>
        {
            if(b.curAction is DookuBeastAction.Idle && ModEntry.Instance?.WaitForRushBeast(b)==true)return;
            if(b.curAction is DookuBeastAction.Idle && b.forcedNextAttack==null &&
               b.nextAnticipatedAttack is not (DookuBeastAction.GoBackground or DookuBeastAction.PhaseAttack or
                   DookuBeastAction.PhaseAttackEnd or DookuBeastAction.PfStomp or DookuBeastAction.PfStompFromBg) &&
               BeastFollowsSeat(b,out _))return;
            orig(b);
        };
        InstallBeastVariants();
        // @29351 captures the returned platform inside a delayed closure.
        // Preserve the native enabled/nearest rules, changing only the query
        // cell during this one synchronous replay. Never move a player.
        Hook_DookuBeast.getPfOnXPos+=(orig,b,x,near,enabled,margin)=>
        {
            if(beastWarning is not {} w || w.Queried || !IsSameNativeEntity(b,w.Boss))
                return orig(b,x,near,enabled,margin);
            w.Queried=true;
            int cell=w.Replay is {} f?(f.get_leftX()+f.get_rightX())/2:x;
            var pf=orig(b,cell,near,enabled,margin);
            if(w.Replay!=null && (pf==null || !IsSameNativeEntity(w.Replay,pf)))return null!;
            w.Selected=pf;
            return pf;
        };
        Hook_DookuBeast.getClosestWallPos+=(orig,b)=>
        {
            if(beastWarning is not {Wall:>=0,Queried:false} w || !IsSameNativeEntity(b,w.Boss))
                return orig(b);
            w.Queried=true;
            return w.Wall;
        };
        Hook_DookuBeast.startAction+=(orig,b,action,queue)=>
        {
            if(ReserveBeastFollowUp(b,action))
            {
#if TOGETHER_QA
                QaBeastRoute(b,"reserve",action.GetType().Name,0);
#endif
                return true;
            }
            string? packet=action switch
            {
                DookuBeastAction.ScreenFlight=>BeastFlightWarning,
                DookuBeastAction.PfStompFromBg=>BeastDropWarning,
                DookuBeastAction.PfStomp=>BeastStompWarning,
                DookuBeastAction.FireBall=>BeastFireWarning,
                DookuBeastAction.TargetedHeadLaser=>BeastLaserWarning,
                DookuBeastAction.KindleFire=>BeastKindleWarning,
                DookuBeastAction.BatVolley=>BeastBatWarning,
                _=>null
            };
            if(packet==null ||
               !IsHost(LobbySession.NetRef) || b.destroyed || b.life<=0 ||
               !SameNativeMobLevel(b._level,currentLevel) || HasResidentBranchPresentation(b))
                return orig(b,action,queue);
            int batSeed=packet==BeastBatWarning?ReadBeastDraw(b):0;
            var old=beastWarning;
            var scope=new BeastWarningScope(b,null);
            beastWarning=scope;
            bool ok;
            try {ok=orig(b,action,queue);}
            finally {beastWarning=old;}
            if(!ok || b.destroyed || b.life<=0)return ok;
            string skill=BeastWarningSkill(packet);
            var floor=packet switch { BeastFlightWarning=>scope.Selected, BeastLaserWarning=>b.targetHLPf,
                BeastKindleWarning=>BeastFloor(b,1), _=>b.targetStpPf };
            int data=packet switch
            {
                BeastFireWarning=>BeastWallData(b,b.pickedWallIdx),
                BeastBatWarning=>batSeed>0 && BeastBatSide(batSeed)==b.batPickedDir?batSeed:0,
                _=>BeastWarningData(b,floor,packet)
            };
            if(data>0 && TryGetMobOldSkill(b,skill,out var charge) &&
               charge is OldMobSkill {chargeF:>0} &&
               (packet is not (BeastFlightWarning or BeastStompWarning) || b.onLastAnimEnd!=null))
                TrySendHostMobAttack(b,packet,false,data,b.aTarget);
            return ok;
        };
    }

    private static string BeastWarningSkill(string packet)=>packet switch
    {
        BeastFlightWarning=>"screenFlight",
        BeastDropWarning=>"platformStompFromBg",
        BeastStompWarning=>"platformStomp",
        BeastFireWarning=>"fireBall",
        BeastLaserWarning=>"targetHeadLaser",
        BeastKindleWarning=>"kindleFire",
        BeastBatWarning=>"batVolley",
        _=>""
    };

    // Called inside the normal authenticated boss sequence and replay
    // context after the culled/teleport guards. A failed warning leaves
    // the existing committed finish path available.
    private static bool ProcessBeastWarning(Mob mob,ClientMobAttackIntent i,long seq)
    {
#if TOGETHER_QA
        if(mob is DookuBeast seen && (BeastWarningSkill(i.SkillId).Length!=0 ||
           i.SkillId is ("@oldcc:platformStompFromBg" or "@oldcc:platformStomp" or BeastJawCue.Open)))
            QaBeastRoute(seen,"receive",i.SkillId,seq,i.Data);
#endif
        if(mob is DookuBeast variant && ProcessBeastVariant(variant,i,seq))return true;
        string skill=BeastWarningSkill(i.SkillId);
        if(skill.Length==0)return false;
        if(mob is not DookuBeast {destroyed:false,life:>0,sprite:not null} b ||
           !IsClient(LobbySession.NetRef) || HasResidentBranchPresentation(b) ||
           !SameNativeMobLevel(b._level,currentLevel) || b._level is not {destroyed:false,map:not null} ||
           i.RequiresTargetInArea || seq<=0 || i.Data is not >0 ||
           i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1))return true;
        bool flight=i.SkillId==BeastFlightWarning,fire=i.SkillId==BeastFireWarning;
        bool laser=i.SkillId==BeastLaserWarning,kindle=i.SkillId==BeastKindleWarning,bats=i.SkillId==BeastBatWarning;
        bool stomp=i.SkillId is BeastDropWarning or BeastStompWarning;
        try
        {
            if(!TryGetMobOldSkill(b,skill,out var value) ||
               value is not OldMobSkill native || native.owner is not Mob owner || !IsSameNativeEntity(owner,b) ||
               !WaitForAuthoritativeCharge(b,skill) || TryGetChargingOldSkillId(b,out _) ||
               native.chargeMaxF<=0 || native.chargeMul<=0 || !native.isReady())return true;
            DookuBreakableFloor? found=null;
            int wall=-1;
            if(bats)
            {
                if(i.Data is not (>0 and <int.MaxValue) || ReadBeastDraw(b)<=0 ||
                   b.aerialSpawnPos is not {length:>=2} points || points.getDyn(0) is not dc.tool.CPoint ||
                   points.getDyn(1) is not dc.tool.CPoint || b.manager?.dookuBatManager==null)return true;
            }
            else if(fire)
            {
                wall=i.AttackDir==1?1:0; // #8884, @29392
                if(BeastWallData(b,wall)!=i.Data)return true;
            }
            else for(int slot=0;slot<3;slot++)
            {
                if(BeastFloor(b,slot) is not {} f)return true;
                if(BeastWarningData(b,f,i.SkillId)!=i.Data)continue;
                if(found!=null)return true;
                found=f;
            }
            if(!bats && !fire && found==null || kindle && (BeastFloor(b,1) is not {} mid || !IsSameNativeEntity(found!,mid)) ||
               laser && b.maxBattleZoneY<=0 || ResolveClientAttackTargetEntity(b,i.TargetUserId)==null ||
               !TryResolveClientExecuteTargetEntity(b,i.TargetUserId,out _))return true;
            var prep=new ClientMobAttackIntent(OldSkillPreparePacketPrefix+skill,false,null,
                i.TargetUserId,i.AttackDir);
            NoteClientAttackCommit(b,prep);
            if(ClientAreaCompletion(b,skill,false).HasExecuted)return true;
            RegisterClientNetworkAttackExecuted(b);
            TrySetClientMobAttackTarget(b,i.TargetUserId,i.AttackDir,forceRetarget:true);
            TryWakeMobForForcedSimulation(b);
            var old=beastWarning;
            var prior=b.targetStpPf;
            var previousLaser=b.targetHLPf;
            double px=b.headlaserTargetX,py=b.headlaserTargetY,previousSpeed=b.laserS;
            if(flight || fire)beastWarning=new(b,found){Wall=wall};
            else if(stomp)b.targetStpPf=found;
            else if(laser)
            {
                b.targetHLPf=found;
                b.headlaserTargetX=24*found!.get_rightX();
                b.headlaserTargetY=b.maxBattleZoneY;
                b.laserS=0;
            }
            bool prepared=false;
            try {prepared=bats?PrepareBeastBats(b,native,i.Data.Value):native.prepare(null);}
            finally
            {
                beastWarning=old;
                if(!prepared && !b.destroyed)
                {
                    if(stomp)b.targetStpPf=prior;
                    if(laser)
                    {
                        b.targetHLPf=previousLaser;
                        b.headlaserTargetX=px;
                        b.headlaserTargetY=py;
                        b.laserS=previousSpeed;
                    }
                }
            }
            if(prepared && !b.destroyed)FinishPriorBeastJaw(b,seq,i.SkillId);
        }
        catch(Exception ex){Log.Warning(ex,"[MobsSync] DookuBeast warning failed skill={Skill} seq={Seq}",skill,seq);}
        return true;
    }
}
