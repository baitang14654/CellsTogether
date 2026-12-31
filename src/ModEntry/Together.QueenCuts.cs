using dc;
using dc.en.mob.boss;
using ModCore.Utilities;
using CutLine = Hashlink.Virtuals.virtual_angle_centerX_centerY_isActive_;
using MobSync = DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // #4292 puts this very object in three 99999-second particle callbacks.
    // #8213 retires them only after isActive becomes false. The same line can
    // strike repeatedly in #29872, including several strikes in one frame.
    // CT1 fxBoss 13 therefore carries a line number, an edge (1 open, 2 cut,
    // 0 close) and either the phase or the number of native passes so far.
    private sealed class QueenLine(int number,int phase,CutLine line,long born)
    {
        internal readonly int Number=number,Phase=phase;
        internal readonly CutLine Shape=line;
        internal readonly long Born=born;
        internal int Passes;
        internal CutLine? Single;
        internal object? Power;
        internal double Width;
        internal bool Closed,Played;
        internal bool Matches(double x,double y,double angle) =>
            Shape.centerX==x && Shape.centerY==y && Shape.angle==angle;
    }

    private readonly Dictionary<int,QueenLine> queenLines=[];
    private readonly Queue<(BossFxPulse Pulse,long Until)> queenEdges=new();
    private Queen? queenLineBoss,queenSingleOwner;
    private QueenLine? queenSingleReplay,queenStrikeReplay;
    private CombatSeat? queenLineSeat;
    private long queenLineRun,queenLineLease;
    private int queenLineMob,queenLineSerial,queenLineSeen;
    private bool queenLineOwner;

    private void ClearQueenLines()
    {
        // Only the simulator can close an original native line.
        if(!queenLineOwner)
            foreach(var line in queenLines.Values)line.Shape.isActive=false;
        queenLines.Clear();
        queenLineBoss=null;
        queenLineSeat=null;
    }

    private void ResetQueenCuts()
    {
        ClearQueenLines();
        queenEdges.Clear();
        queenLineSeen=0;
    }

    private bool CurrentQueenLines(NetNode n,long now) =>
        n==bossFxNet && n==_net && n.IsAlive && n.DrivesCombat==queenLineOwner &&
        actorEpoch==queenLineRun && queenLineSeat is {} seat && ListeningGroup(n,now)==seat &&
        (queenLineOwner || queenLineLease>0 && n.MobLease(seat.Owner)==queenLineLease) &&
        queenLineBoss is {destroyed:false,life:>0} boss && SameNativeProxy(boss._level,me?._level) &&
        SameNativeProxy(boss,MobSync.ApiTryGetMobBySyncId(queenLineMob)) &&
        CoopWorldScope.Matches(CurrentWorldScope,bossFxScope) &&
        CurrentNativeWorld(boss._level).Generation==bossFxGeneration;

    private bool BindQueenLines(NetNode n,Queen q,int id,long now)
    {
        if(queenLineBoss!=null && !CurrentQueenLines(n,now))ClearQueenLines();
        if(queenLineBoss!=null)return queenLineMob==id && SameNativeProxy(queenLineBoss,q);
        if(id<=0 || !SameNativeProxy(q._level,me?._level) || ListeningGroup(n,now) is not {} seat ||
           n.DrivesCombat!=(seat.Owner==n.id) || !SameNativeProxy(q,MobSync.ApiTryGetMobBySyncId(id)))return false;
        queenLineBoss=q;
        queenLineMob=id;
        queenLineRun=actorEpoch;
        queenLineSeat=seat;
        queenLineOwner=n.DrivesCombat;
        queenLineLease=n.DrivesCombat?0:n.MobLease(seat.Owner);
        return true;
    }

    private void SendQueenEdge(NetNode n,QueenLine row,int edge,int value)
    {
        var line=row.Shape;
        n.SendTogether(FormattableString.Invariant($"fxBoss|{bossFxScope}|{bossFxGeneration}|{queenLineMob}|{(int)BossFxKind.QueenCut}|{line.centerX:R}|{line.centerY:R}|{line.angle:R}|{value}|{row.Number}|{edge}"));
    }

    private void StartQueenLine(Queen q,CutLine line)
    {
        if(_net is not {IsAlive:true,DrivesCombat:true,HasRemote:true,CombatPartySize:>=2} n ||
           !line.isActive || q.destroyed || q.life<=0 || !SameNativeProxy(q._level,me?._level) ||
           !MayMergeNativeWorld(n) || !LobbySession._inActualRun)return;
        var world=CurrentNativeWorld(q._level);
        if(!world.IsValid || string.IsNullOrEmpty(CurrentWorldScope))return;
        ResetBossFxScope(n,CurrentWorldScope,world.Generation);
        long now=Environment.TickCount64;
        int phase=SameNativeProxy(q,queenSingleOwner)?0:q.bossLevel;
        if(phase is not (0 or 2 or 4 or 6) ||
           !BindQueenLines(n,q,MobSync.ApiTryGetSyncId(q),now) || queenLines.Count>=64)return;
        var row=new QueenLine(++queenLineSerial,phase,line,now);
        queenLines.Add(row.Number,row);
        SendQueenEdge(n,row,1,phase);
    }

    private QueenLine? FindQueenLine(CutLine line)
    {
        // A ToVirtual conversion in #29872 can return another proxy. Never
        // merge nearby cuts, or guess between coincident native objects.
        QueenLine? candidate=null;
        int matches=0;
        foreach(var row in queenLines.Values)
        {
            if(SameNativeProxy(row.Shape,line))return row;
            if(!row.Matches(line.centerX,line.centerY,line.angle))continue;
            matches++;
            candidate=row;
        }
        return matches==1?candidate:null;
    }

    private void InstallQueenCuts()
    {
        // #29872 checks canLevelUp before clearing activeCutLines. A replica
        // now runs every native cast, including the last one. Its private
        // delayed callback must never rebuild the authoritative phase table.
        Hook_Queen.canLevelUp+=(orig,q)=>
            !(q.activeCutLines is {length:>0} && q._level?.fx is {} fx && SuppressReplicaBossArt(fx,q))
            && orig(q);
        Hook_Queen.singleCutLineAttack+=(orig,q,x,y,angle)=>
        {
            if(queenSingleReplay==null && q._level?.fx is {} fx && SuppressReplicaBossArt(fx,q))return;
            var previous=queenSingleOwner;
            queenSingleOwner=q;
            try{orig(q,x,y,angle);}
            finally{queenSingleOwner=previous;}
        };
        Hook_Fx.queenCutLine+=(orig,fx,line)=>
        {
            var q=fx.level?.boss as Queen;
            if(queenSingleReplay is {} local && SameNativeProxy(q,queenLineBoss))
            {
                // #8709 retains this separate object for #29873's local
                // damage roll. The authoritative warning is already drawn.
                local.Single=line;
                return;
            }
            if(SuppressReplicaBossArt(fx,q))return;
            orig(fx,line);
            if(!playingAuthoritativeBossArt && q!=null && line!=null)StartQueenLine(q,line);
        };
        Hook_Queen.doCutLineAttack+=(orig,q,line,width,power)=>
        {
            if(queenStrikeReplay is {} replay && SameNativeProxy(q,queenLineBoss) &&
               (SameNativeProxy(line,replay.Shape) || replay.Matches(line.centerX,line.centerY,line.angle)))
            {orig(q,line,width,power);return;}
            if(q._level?.fx is {} fx && SuppressReplicaBossArt(fx,q))
            {
                // A locally rolled split-screen pattern cannot also hit.
                // Keep #29873's own power, including boss-rush modifiers.
                if(SameNativeProxy(q,queenLineBoss))
                    foreach(var row in queenLines.Values)
                        if(row.Phase==0 && SameNativeProxy(row.Single,line))
                        {row.Power=power;row.Width=width;break;}
                return;
            }
            orig(q,line,width,power);
            if(_net is {IsAlive:true,DrivesCombat:true} n && queenLineOwner &&
               SameNativeProxy(q,queenLineBoss) && FindQueenLine(line) is {} source)
                SendQueenEdge(n,source,2,++source.Passes);
        };
        Hook_Queen.dispose+=(orig,q)=>
        {
            if(SameNativeProxy(q,queenLineBoss))ResetQueenCuts();
            orig(q);
        };
    }

    private void QueueQueenCut(BossFxPulse pulse)
    {
        if(queenEdges.Count<192)queenEdges.Enqueue((pulse,Environment.TickCount64+1500));
    }

    private void PlayQueenStrike(Queen q,QueenLine line,double width,object power)
    {
        var previous=queenStrikeReplay;
        queenStrikeReplay=line;
        try{q.doCutLineAttack(line.Shape,width,power);}
        finally{queenStrikeReplay=previous;}
    }

    private void ReceiveQueenEdge(NetNode n,Queen q,BossFxPulse p,long now)
    {
        int value=(int)p.B;
        if(p.Flags==1)
        {
            if(value is not (0 or 2 or 4 or 6) || p.Color<=queenLineSeen || queenLines.Count>=64 ||
               !BindQueenLines(n,q,p.Id,now))return;
            queenLineSeen=p.Color;
            var row=new QueenLine(p.Color,value,new CutLine
                {angle=p.A,centerX=p.X,centerY=p.Y,isActive=true},now);
            queenLines.Add(p.Color,row);
            bool prior=playingAuthoritativeBossArt;
            playingAuthoritativeBossArt=true;
            try{q._level.fx.queenCutLine(row.Shape);}
            finally{playingAuthoritativeBossArt=prior;}
            if(value==0)
            {
                queenSingleReplay=row;
                try{q.singleCutLineAttack(p.X,p.Y,p.A);}
                finally{queenSingleReplay=null;}
            }
            return;
        }
        if(!SameNativeProxy(queenLineBoss,q) || p.Id!=queenLineMob ||
           !queenLines.TryGetValue(p.Color,out var current) || current.Closed ||
           !current.Matches(p.X,p.Y,p.A))return;
        if(p.Flags==0){current.Closed=true;return;}
        if(value!=current.Passes+1 || current.Phase==0 && value!=1)return;
        current.Passes=value;
        if(current.Phase==0)return;
        // #29872 pc85..95 uses the local content table. Neither a hit,
        // a damage number, a width nor a target ever comes from the wire.
        var info=q.getOldSkillInfos("splitScreenTest".AsHaxeString());
        // V35 leaves this nullable CDB field empty or zero. @29872 casts it
        // to 0.0 and #8708 still tests the opponent's own radius.
        if(info?.props is not {} props || info.power is not {} power)return;
        double width=props.width.GetValueOrDefault();
        if(double.IsFinite(width) && width>=0)PlayQueenStrike(q,current,width,power);
    }

    private void TickQueenCuts(NetNode n,long now)
    {
        if(queenLines.Count==0 && queenEdges.Count==0)return;
        if(n!=bossFxNet || !CoopWorldScope.Matches(CurrentWorldScope,bossFxScope) ||
           me?._level is not {destroyed:false} level || CurrentNativeWorld(level).Generation!=bossFxGeneration ||
           !n.DrivesCombat && !CombatSourceOnThisFloor())
        {ResetQueenCuts();return;}
        if(queenLineBoss!=null && !CurrentQueenLines(n,now))ClearQueenLines();
        while(queenEdges.TryPeek(out var edge))
        {
            if(n.DrivesCombat || edge.Until<now){queenEdges.Dequeue();continue;}
            if(MobSync.ApiTryGetMobBySyncId(edge.Pulse.Id) is not Queen {destroyed:false,life:>0} q ||
               !SameNativeProxy(q._level,level) || !SameNativeProxy(level.boss,q))break;
            queenEdges.Dequeue();
            ReceiveQueenEdge(n,q,edge.Pulse,now);
        }
        if(queenLineBoss is not {} boss)return;
        foreach(var row in queenLines.Values.ToArray())
        {
            bool timeout=now-row.Born>(row.Phase==0?8000:45000);
            if(queenLineOwner)
            {
                if(row.Shape.isActive && !timeout)continue;
                SendQueenEdge(n,row,0,row.Passes);
            }
            else
            {
                if(row.Phase==0 && row.Passes==1 && !row.Played && !timeout)
                {
                    if(row.Power!=null && double.IsFinite(row.Width) && row.Width>=0)
                    {
                        row.Played=true;
                        PlayQueenStrike(boss,row,row.Width,row.Power);
                    }
                    // #29873 can cancel before the roll. Do not keep a
                    // cancelled warning alive waiting for a missing power.
                    else if(row.Single is {isActive:true})continue;
                }
                if(!row.Closed && !timeout)continue;
                row.Shape.isActive=false;
            }
            queenLines.Remove(row.Number);
        }
    }
}
