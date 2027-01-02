using dc.en.mob.boss;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class EyeSweep(BeholderTtcl actor,int cx)
    {
        internal readonly BeholderTtcl Actor=actor;
        internal readonly int Begin=cx;
        internal bool Used;
    }
    [ThreadStatic] private static EyeSweep? eyeSweep;

    private static int? CaptureEyeSweep(BeholderTtcl t)
    {
        if(!t.sweepEnable || !t.isSweepingAttk || t.get_pf() is not {} pf ||
           !EarlyArenaCue.SweepEdge(t.sweepBeginX,pf.left,pf.wid))return null;
        return EarlyArenaCue.Pack(EarlyArenaCue.Sweep,t.bLevel,t.sweepBeginX);
    }

    private static void ReplayEyeSweep(BeholderTtcl t,ClientMobAttackIntent intent,long seq,Action<ClientMobAttackIntent> run)
    {
        if(LobbySession.NetRef is not {DrivesCombat:false} net || !EarlyArenaLive(t,net) ||
           intent.RequiresTargetInArea || seq is <=0 or >int.MaxValue ||
           intent.TargetUserId is <1 or >PartyLimits.MaxPlayers || IsMobCulledLocally(t) || t.move==null ||
           !EarlyArenaCue.Read(intent.SkillId,intent.Data,0,out _,out int level,out int cx) || level<1 ||
           t.get_pf() is not {} pf || !EarlyArenaCue.SweepEdge(cx,pf.left,pf.wid))return;
        if(TryEyeSweep(t) is {} old)
        {
            if(seq<=old.Last)return;
            CloseEyeSweep(t,old,true);
        }
        if(t.isSweepingAttk)return;
        var prior=eyeSweep;
        var cast=new EyeSweep(t,cx);
        eyeSweep=cast;
        try
        {
            // #19682 calls prepare(null) directly with a zero charge, so
            // @oldcc is also the opening of this action. Reopen a completed
            // sweep only after the previous one has ended.
            _=ClientAreaCompletion(t,"sweep",true);
            run(new(intent.SkillId,false,null,intent.TargetUserId,intent.AttackDir));
            if(!t.isSweepingAttk)return;
            if(!cast.Used && t.sweepBeginX!=cx)
            {
                t.sweepBeginX=cx;
                if(t.move is dc.tool.mv.MvWalk walk)walk.@goto(cx,t.cy);
                else if(t.move is dc.tool.mv.MvFly fly)fly.@goto(cx,t.cy);
            }
            ArmEyeSweep(t,net,seq,intent.Data!.Value);
        }
        finally{eyeSweep=prior;}
    }

    private static void InstallEyeCues()
    {
        InstallEyeVolleys();
        InstallEyeSweeps();
        // @29121 resolves Std.random and the distance-to-target override
        // before its single goto. Bind the final choice at that call. #19689
        // will derive its opposite edge and trigger the native sweep area.
        // #1637 AutoMove.goto is a throwing virtual stub. #21243 on
        // MvWalk is the actual route planner for this tentacle.
        dc.tool.mv.Hook_MvWalk.@goto+=(orig,move,cx,cy)=>
        {
            if(eyeSweep is {Used:false,Actor:{isSweepingAttk:true} t} cast &&
               ModEntry.SameNativeProxy(move,t.move) && cx==t.sweepBeginX && cy==t.cy)
            {
                cast.Used=true;
                t.sweepBeginX=cx=cast.Begin;
            }
            return orig(move,cx,cy);
        };
    }
}
