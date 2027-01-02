using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
using Serilog;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #8890 creates one Rand per DookuBeast. Only its owner selects the
    // draw. In particular, do not use the global or the level's RNG.
    private static int ReadBeastDraw(DookuBeast b) =>
        b.rseed is {} r && r.seed is >0 and <int.MaxValue && r.seed==(int)r.seed?(int)r.seed:0;

    private sealed class WallRelease(DookuBeast boss)
    {
        internal readonly DookuBeast Boss=boss;
        internal int Origin;
    }
    [ThreadStatic] private static WallRelease? hostWall;
    private static int? RecordWallRelease(DookuBeast b,Action native)
    {
        var old=hostWall;
        var release=hostWall=new(b);
        try{native();}
        finally{hostWall=old;}
        return release.Origin>0?release.Origin:null;
    }
    private static void CaptureBeastHand(DookuBeast b)
    {
        if(hostWall is not {} release || !IsSameNativeEntity(b,release.Boss) ||
           b.sprite?.leftHandBone==null)return;
        bool reverse=true;
        release.Origin=BeastRock.Pack(b.getLeftHandX(HaxeProxy.Runtime.Ref<bool>.From(ref reverse)),b.getLeftHandY());
    }

    private static int BeastBatSide(int seed) => ((int)((seed*16807L)%2147483647L)&1)*2-1;

    private static bool PrepareBeastBats(DookuBeast b,OldMobSkill skill,int seed)
    {
        var random=b.rseed;
        double prior=random.seed;
        try
        {
            random.seed=seed;
            return skill.prepare(null);
        }
        finally { random.seed=prior; }
    }

    private sealed record BeastAim(NetNode Net,int Id,int Target,long Until);
    private static readonly ConditionalWeakTable<DookuBeast,BeastAim> beastPillars=new();
    private sealed record BeastDraw(NetNode Net,int Id,int Seed,string Skill,long Until);
    private static readonly ConditionalWeakTable<DookuBeast,BeastDraw> beastDelayedDraws=new();

    // #1504 executes a zero-charge OldMobSkill synchronously. @29371
    // calls #8931 -> #8933 -> wallRocks *inside* grabWall.execute.
    // Consequently the child @oldcc arrives before the parent's @oldexec.
    // Keep the ordered child for that same native stack and consume it once.
    private sealed class BeastWallCast(NetNode net,int id,long prep,int wall)
    {
        internal readonly NetNode Net=net;
        internal readonly int Id=id,Wall=wall;
        internal readonly long Prep=prep,Until=Environment.TickCount64+5500;
        internal long Rock;
        internal int Origin;
        internal ClientMobAttackIntent Child;
        internal bool Used;
    }
    private static readonly ConditionalWeakTable<DookuBeast,BeastWallCast> beastWalls=new();
    [ThreadStatic] private static BeastWallCast? finishingBeastWall;

    private static bool BeastVariantLive(DookuBeast b,NetNode? net) =>
        net is {IsAlive:true} && IsClient(net) && b is {destroyed:false,life:>0,sprite:not null} &&
        b._level is {destroyed:false,map:not null} && SameNativeMobLevel(b._level,currentLevel) &&
        !HasResidentBranchPresentation(b);

    private static void InstallBeastVariants()
    {
        InstallBeastJaw();
        // #29365 reads the position of a moving Spine bone while constructing
        // all delayed throws. A client several frames behind can be hundreds
        // of pixels from that hand. Limit the override to the native child.
        Hook_DookuBeast.getLeftHandX+=(orig,b,reverse)=>
            finishingBeastWall is {Used:true} visit && visit.Id==ApiTryGetSyncId(b) &&
            BeastRock.Unpack(visit.Origin,out var x,out _) ? x : orig(b,reverse);
        Hook_DookuBeast.getLeftHandY+=(orig,b)=>
            finishingBeastWall is {Used:true} visit && visit.Id==ApiTryGetSyncId(b) &&
            BeastRock.Unpack(visit.Origin,out _,out var y) ? y : orig(b);
        InstallBeastWaves();
        InstallBeastLaunches();
        InstallHarpyFlight();
        InstallBeastJump();
        // @29375 rolls the ground ally in the animation callback. @29399
        // shuffles batVolleySpawnOrder in a different callback. The normal
        // AI deck does not advance on the guest, so the local stream alone
        // cannot reproduce the host's selections.
        Hook_DookuBeast.onAnimEnd+=(orig,b,name)=>
        {
            string? skill=name?.ToString() switch
            {
                "callMobs"=>"spawnMobs",
                "atkBatSwarmLeft" or "atkBatSwarmRight"=>"batVolley",
                _=>null
            };
            if(skill==null || b.onLastAnimEnd==null || !BeastVariantLive(b,LobbySession.NetRef) ||
               !beastDelayedDraws.TryGetValue(BeastKey(b),out var plan) || plan.Skill!=skill ||
               plan.Net!=LobbySession.NetRef || plan.Id!=ApiTryGetSyncId(b) ||
               Environment.TickCount64>plan.Until || b.rseed is not {} random)
            {orig(b,name);return;}
            beastDelayedDraws.Remove(BeastKey(b));
            double prior=random.seed;
            random.seed=plan.Seed;
            try {orig(b,name);}
            finally {random.seed=prior;}
        };

        InstallBeastPillars();

        Hook_DookuBeast.startAction+=(orig,b,action,queue)=>
        {
            if(action is not DookuBeastAction.WallRocks || !b.onWall ||
               !BeastVariantLive(b,LobbySession.NetRef) || finishingBeastWall is not {} visit)
                return orig(b,action,queue);
            if(visit.Used || visit.Net!=LobbySession.NetRef || visit.Id!=ApiTryGetSyncId(b) ||
               visit.Until<Environment.TickCount64 || visit.Rock<=visit.Prep ||
               BeastWallData(b,b.pickedWallIdx)!=visit.Wall ||
               !TryGetMobOldSkill(b,"wallRocks",out var found) ||
               found is not OldMobSkill rock || rock.chargeMaxF!=0 ||
               rock.owner is not dc.en.Mob m || !IsSameNativeEntity(m,b) ||
               !TryResolveClientExecuteTargetEntity(b,visit.Child.TargetUserId,out _))return false;
            visit.Used=true;
            NoteClientAttackCommit(b,visit.Child);
            TrySetClientMobAttackTarget(b,visit.Child.TargetUserId,visit.Child.AttackDir,forceRetarget:true);
            // Preserve the parent commit while the zero-charge child runs.
            // Haxe Ref<bool> is stack-only and cannot enter an Action closure.
            var previous=clientCommittedFinish;
            clientCommittedFinish=rock;
            try
            {
                if(visit.Child.Data is >0 and <int.MaxValue && b.rseed is {} random)
                    random.seed=visit.Child.Data.Value; // @29365 and its delayed #8917 draws
                return orig(b,action,queue);
            }
            finally {clientCommittedFinish=previous;}
        };
    }

    private static bool ProcessBeastVariant(DookuBeast b,ClientMobAttackIntent i,long seq)
    {
        if(i.SkillId==BeastJawCue.Open)
        {
            // An unmarked opening retains native behaviour, including
            // after joining a crossing on a different combat seat.
            if(i.Data is null or 0)
            {
                if(currentLevel is {} level)beastJawCasts.Remove(level);
                return false;
            }
            StartClientBeastJaw(b,i,seq);
            return true;
        }
        bool pillar=i.SkillId is BeastKindleWarning or "@oldcc:kindleFire";
        string? draw=i.SkillId switch
        {
            "@oldcc:phaseAttack"=>"phaseAttack",
            "@oldcc:batVolley"=>"batVolley",
            "@oldexec:spawnMobs"=>"spawnMobs",
            _=>null
        };
        if(draw==null && !pillar && i.SkillId is not ("@oldprep:grabWall" or "@oldexec:grabWall" or "@oldcc:wallRocks"))
            return false;
        var net=LobbySession.NetRef;
        if(!BeastVariantLive(b,net))return false;
        int id=ApiTryGetSyncId(b);
        if(id<=0 || seq<=0 || i.TargetUserId is <1 or >PartyLimits.MaxPlayers || i.AttackDir is not (-1 or 1) ||
           i.RequiresTargetInArea)return true;
        var key=BeastKey(b);
        if(pillar)
        {
            if(i.SkillId==BeastKindleWarning)
            {
                if(i.Data is not >0 || i.Data!=BeastWarningData(b,BeastFloor(b,1),BeastKindleWarning))
                    return true;
                WatchBeastPillars(b,net!,seq);
            }
            beastPillars.Remove(key);
            beastPillars.Add(key,new(net!,id,i.TargetUserId,Environment.TickCount64+12000));
            return false;
        }
        try
        {
            if(draw!=null)
            {
                if(i.Data is null or 0)return false;
                if(i.Data is not (>0 and <int.MaxValue) || b.rseed is not {} rng ||
                   !TryResolveClientExecuteTargetEntity(b,i.TargetUserId,out _))return true;
                var clean=new ClientMobAttackIntent(i.SkillId,false,null,i.TargetUserId,i.AttackDir);
                NoteClientAttackCommit(b,clean);
                if(draw=="phaseAttack")
                {
                    // @29382 schedules @29389. Keep the boss-local stream
                    // for those delayed draws and #8913, not just execute.
                    var action=ClientAreaCompletion(b,draw,false);
                    if(action.HasExecuted)return true;
                    double prior=rng.seed;
                    rng.seed=i.Data.Value;
                    try {ProcessClientOldSkillExecute(b,draw,clean,seq);}
                    finally {if(!action.HasExecuted)rng.seed=prior;}
                }
                else
                {
                    beastDelayedDraws.Remove(key);
                    beastDelayedDraws.Add(key,new(net!,id,i.Data.Value,draw,Environment.TickCount64+7000));
                    ProcessClientOldSkillExecute(b,draw,clean,seq);
                    if(draw=="batVolley" && ClientAreaCompletion(b,draw,false).HasExecuted)
                        ArmBeastWaves(b,net!,i.TargetUserId,i.AttackDir,seq);
                }
                return true;
            }
            if(i.SkillId=="@oldprep:grabWall")
            {
                beastWalls.Remove(key);
                // @29369 selects the *other* wall and faces inwards.
                int selected=i.AttackDir==1?0:1;
                int wall=BeastWallData(b,selected);
                if(wall==0 || i.Data!=null || !TryGetMobOldSkill(b,"grabWall",out var grab) ||
                   grab==null || grab is OldMobSkill || grab.chargeMaxF<=0 ||
                   !TryResolveClientExecuteTargetEntity(b,i.TargetUserId,out _))return true;
                NoteClientAttackCommit(b,i);
                var prior=beastWarning;
                var w=new BeastWarningScope(b,null){Wall=1-selected};
                beastWarning=w;
                try { ProcessClientOldSkillPrepare(b,"grabWall",i); }
                finally { beastWarning=prior; }
                if(w.Queried && b.pickedWallIdx==selected && grab.chargeF>0)
                {
                    ClientAreaCompletion(b,"wallRocks",true);
                    beastWalls.Add(key,new(net!,id,seq,wall));
                }
                return true;
            }
            if(!beastWalls.TryGetValue(key,out var visit) || visit.Net!=net || visit.Id!=id ||
               visit.Until<Environment.TickCount64 || visit.Prep>=seq ||
               BeastWallData(b,b.pickedWallIdx)!=visit.Wall)
            {
                // A handover can inherit an already completed wall climb.
                return i.SkillId!="@oldcc:wallRocks" || !b.onWall || BeastWallData(b,b.pickedWallIdx)==0;
            }
            if(i.SkillId=="@oldcc:wallRocks")
            {
                if(visit.Rock==0){visit.Rock=seq;visit.Child=i;}
                return true;
            }
            beastWalls.Remove(key);
            if(visit.Rock<=visit.Prep || visit.Rock>=seq)return true;
            NoteClientAttackCommit(b,i);
            if(i.Data is {} anchor && BeastRock.Unpack(anchor,out double x,out double y) &&
               b._level.map is {} arena && x<arena.wid*24 && y<arena.hei*24)visit.Origin=anchor;
            var previous=finishingBeastWall;
            finishingBeastWall=visit;
            try {ProcessClientOldSkillExecute(b,"grabWall",i,seq);}
            finally {finishingBeastWall=previous;}
        }
        catch(Exception ex)
        {Log.Warning(ex,"[MobsSync] DookuBeast variant replay failed skill={Skill} seq={Seq}",i.SkillId,seq);}
        return true;
    }
}
