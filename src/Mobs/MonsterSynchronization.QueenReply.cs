using dc.en.mob.boss;
using dc.tool.skill;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serilog;
using Math=System.Math;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed class QueenReturn(Queen q,QueenLanding landing)
    {
        internal readonly Queen Boss=q;
        internal readonly QueenLanding Landing=landing;
        internal bool Lit,Placed,Spoke;
    }

    [ThreadStatic] private static QueenReturn? returningQueen;
    [ThreadStatic] private static Queen? talkingQueen;
    [ThreadStatic] private static bool? visitorKing;
    [ThreadStatic] private static int requestedLine,spokenLine;
    [ThreadStatic] private static WeakReference<Queen>? spokeQueen;
    [ThreadStatic] private static Queen? fallingSpeaker;
    [ThreadStatic] private static int reactionLine;
    [ThreadStatic] private static Queen? recoveringQueen;
    [ThreadStatic] private static QueenPoint? recoveringFrom;
    [ThreadStatic] private static Queen? completingTaunt;
    [ThreadStatic] private static Queen? queenShieldSpeaker;
    [ThreadStatic] private static (Queen Owner,string Action,double X,double Y,int Dir)? queenFloor;

    // #29887 and #29973 check cy itself, not a rounded pixel position.
    // The last cut may leave the replica without gravity even after the
    // host is back on the platform. Reconstruct the exact supported cell.
    private static bool QueenGround(Queen q,double x,double y,out int cx,out int edge)
    {
        cx=(int)(x/24);
        edge=(int)Math.Round(y/24);
        return Math.Abs(y-edge*24)<.001 && ReplicaFloor(q._level,cx,edge,edge*24);
    }

    private static void PlaceQueenFeet(Queen q,double x,double y)
    {
        if(QueenGround(q,x,y,out int cx,out int edge))q.setPosCase(cx,edge-1,x/24-cx,1);
        else PlaceReplicaFeet(q,x,y);
    }

    // These are the seven localization keys looked up at #8711 PC553..604.
    // Send only the chosen 1-based index. Each language uses its own text.
    private static readonly string[] QueenKeys=
    [
        "Is that all you got? || Queen taunt 1",
        "Hey, you left your liver here. || Queen taunt 2",
        "Pathetic... || Queen taunt 3",
        "Run away. Now. || Queen taunt 4",
        "Shall I send you back? || Queen taunt 5",
        "GIT GUD || Queen taunt king only 1",
        "GIT BETTER || Queen taunt king only 2"
    ];
    private static readonly string[] QueenReactions=
    [
        "Stop that! || Queen fall tp reaction 1",
        "You'll pay for that! || Queen fall tp reaction 2",
        "That was not pleasant. || Queen fall tp reaction 3",
        "What a clever use of your environment, you should be proud. || Queen fall tp reaction 4"
    ];

    private static int? CaptureQueenReturn(Queen q,Action execute)
    {
        var origin=new QueenPoint(GetWorldX(q),GetWorldY(q));
        var before=fallingSpeaker;
        int old=reactionLine;
        try
        {
            fallingSpeaker=q;
            reactionLine=0;
            execute();
            return origin.PackIndexed(reactionLine);
        }
        finally{fallingSpeaker=before;reactionLine=old;}
    }

    private static int ReadQueenLine(string[] keys,dc.String? text)
    {
        if(text==null || dc.Lang.Class.t is not {} lang)return 0;
        for(int i=0;i<keys.Length;i++)
        {
            var local=lang.get(keys[i].AsHaxeString(),null);
            if(local!=null && local.ToString()==text.ToString())return i+1;
        }
        return 0;
    }

    private static bool PrepareQueenTaunt(Queen q,Func<bool> prepare)
    {
        var prior=talkingQueen;
        var outfit=visitorKing;
        var selected=q.nemesisTarget;
        bool remote=selected is not dc.en.Hero || IsHybridHeroProbe(selected);
        try
        {
            talkingQueen=q;
            visitorKing=remote?QueenVisitorHasKingModel(q,selected):null;
            spokeQueen=null;
            spokenLine=0;
            // #29916 PC46 casts to Hero solely for hasSkin("king").
            // GhostKing is not a Hero and the spatial probe has no outfit.
            if(remote)q.nemesisTarget=ModEntry.me;
            bool started=prepare();
            if(started && spokenLine>0 && IsHost(LobbySession.NetRef))spokeQueen=new(q);
            return started;
        }
        finally
        {
            if(remote)q.nemesisTarget=selected;
            talkingQueen=prior;
            visitorKing=outfit;
        }
    }

    private static bool QueenVisitorHasKingModel(Queen q,dc.Entity? target)
    {
        if(TryGetHybridHeroProbeGhost(target,out var real))target=real;
        if(target is not {destroyed:false,life:>0} || !SameNativeMobLevel(target._level,q._level) ||
           LobbySession.NetRef is not {DrivesCombat:true} net ||
           ModEntry.Instance?.QueenReplySeat(net,q) is not {} seat)return false;
        int peer=ResolveHostTargetUserId(target,net.id);
        if(peer==net.id || !seat.Contains(peer) || net.MobLease(peer)<=0 ||
           !IsSameNativeEntity(target,RemoteDrainActor(peer)) || !net.TryGetRemoteSkin(peer,out var id) ||
           id is not {Length:>0 and <=128})return false;
        // #1973 checks the outfit's model, not the item or its head.
        try{return dc.Cdb.Class.getSkinInfo(id.AsHaxeString())?.model?.ToString()=="king";}
        catch{return false;}
    }

    private static void PrepareReplicaParry(Queen q,ClientMobAttackIntent i,long seq,double x,double y)
    {
        if(!TryResolveClientExecuteTargetEntity(q,i.TargetUserId,out var target) ||
           target is not {destroyed:false,life:>0} || !SameNativeMobLevel(q._level,target._level))return;
        EnsureDynamicBossSkill(q,"parry");
        if(q.parrySkill is not {} skill || !IsSameNativeEntity(skill.owner,q))return;
        PlaceQueenFeet(q,x,y);
        var start=skill.dynOnChargeStart;
        // Generic target selection gives Hero-only callbacks a safe local
        // fallback. #29921 instead reads the attacker's coordinates for
        // the opening dash and shield direction. Bind just that callback.
        skill.dynOnChargeStart=()=>
        {
            var old=q.nemesisTarget;
            q.nemesisTarget=target;
            try{start.Invoke();}
            finally{q.nemesisTarget=old;}
        };
        try
        {
            ModEntry.Instance?.ArmQueenGuard(q,seq);
            ProcessClientMobAttackIntent(q,i,seq);
        }
        finally{skill.dynOnChargeStart=start;}
    }

    private static int? TakeQueenLine(Queen q)
    {
        if(spokeQueen==null || !spokeQueen.TryGetTarget(out var speaker) || !IsSameNativeEntity(speaker,q))return null;
        spokeQueen=null;
        return spokenLine is >=1 and <=7?spokenLine:null;
    }

    private static Queen QueenKey(Queen q)=>
        ApiTryGetMobBySyncId(ApiTryGetSyncId(q)) is Queen canonical && IsSameNativeEntity(canonical,q)?canonical:q;

    private static CombatSeat? QueenReplicaSeat(Queen q,ClientMobAttackIntent i,long seq,double x,double y)
    {
        if(seq is <=0 or >int.MaxValue || i.RequiresTargetInArea || i.AttackDir is not (-1 or 1) ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false,LeadsResidentMotion:false} net ||
           ModEntry.Instance is not {PassageRoom:>0} mod ||
           mod.QueenReplySeat(net,q) is not {} seat || net.LocalSeat!=seat ||
           seat.Owner==net.id || net.MobLease(seat.Owner)<=0 || !seat.Contains(i.TargetUserId) ||
           q is not {spr:{destroyed:false},cd:{},delayer:{},_team:{},_level:{map:{} map,fx:{}} l} ||
           !SameNativeMobLevel(l,currentLevel) || !IsSameNativeEntity(q,l.boss) ||
           ApiTryGetSyncId(q)<=0 || !IsSameNativeEntity(q,ApiTryGetMobBySyncId(ApiTryGetSyncId(q))) ||
           !new QueenPoint(x,y).Inside(map.wid,map.hei))return null;
        return seat;
    }

    private static void ReceiveQueenReply(Queen source,ClientMobAttackIntent intent,long seq,double x,double y)
    {
        var q=QueenKey(source);
        string action=RootAttackSkill(intent.SkillId);
        if(QueenReplicaSeat(q,intent,seq,x,y) is not {} seat)return;
        if(intent.SkillId==QueenReply.ShieldFury)
        {
            // #8737 chooses one of the localised taunts. The deck and
            // shieldAnnoyanceLevel are private AI state (#8736).
            if(q.shieldTaunts is not {} lines ||
               !QueenReply.ValidShieldLine(intent.Data,lines.length) ||
               lines.getDyn(intent.Data.GetValueOrDefault()-1) is not dc.String line)return;
            q._level.fx.attackAnnounce(q);
            q.say(line,16715828,0,0);
#if TOGETHER_QA
            Log.Information("[QueenFuryQA] replay seq={Seq} line={Line}",seq,intent.Data);
#endif
            return;
        }
        if(intent.SkillId==QueenReply.Recovery)
        {
            if(seq>10000000 || !QueenLanding.Recovery(intent.Data,q._level.map.wid,q._level.map.hei,x,y,
                intent.AttackDir,out var rescue))return;
            // #8757 is a separate recovery before fallTp. Do not call
            // it here: the fall counter and immunity belong to the owner.
            var fx=q._level.fx;
            fx.entityTeleport(rescue.From.X,rescue.From.Y-q.hei*.5,(rescue.Cx+.5)*24,
                (rescue.Cy+.5)*24-24,12298734,Ref<bool>.Null,Ref<bool>.Null,Ref<bool>.Null);
            PlaceQueenFeet(q,x,y);
            q.dir=intent.AttackDir;
            q.colorBlink(13417215,.9,rescue.Line==1?.0625:.25);
            fx.petSpawn(q,13417215);
            return;
        }
        if(intent.SkillId.StartsWith(QueenPick.Prefix,StringComparison.Ordinal))
        {
            RememberQueenPick(q,intent,seq,seat);
            return;
        }
        if(QueenReply.Device(action) || intent.SkillId.StartsWith(QueenReply.Stop,StringComparison.Ordinal))
        {
            ReceiveQueenDevice(q,intent,seq,x,y,seat);
            return;
        }
        if(intent.SkillId=="@oldcc:fallTp")
        {
            if(QueenLanding.Read(intent.Data,q._level.map.wid,q._level.map.hei,x,y,out var landing))
                ReplayQueenReturn(q,intent,landing);
            return;
        }
        if(intent.SkillId=="@oldprep:taunt" && intent.Data is >=1 and <=7)
        {
            int before=requestedLine;
            try
            {
                requestedLine=intent.Data.Value;
                PlaceQueenFeet(q,x,y);
                ProcessClientMobAttackIntent(q,new(intent.SkillId,false,null,intent.TargetUserId,intent.AttackDir),seq);
            }
            finally{requestedLine=before;}
            return;
        }
        if(intent.Data is not (null or 0) || Math.Abs(GetWorldX(q)-x)>24*24 ||
           Math.Abs(GetWorldY(q)-y)>16*24)return;
        if(intent.SkillId=="@oldprep:parry")
        {
            PrepareReplicaParry(q,intent,seq,x,y);
            return;
        }
        if(intent.SkillId=="@oldprep:parryCounterAtk" &&
           q.parrySkill is {chargeF:>0} parry && IsSameNativeEntity(parry.owner,q))
        {
            // #8792 interrupts #29921 before preparing the counter. A
            // successful parry never has its own @oldexec:parry packet.
            MirrorQueenBlock(q,parry,intent.AttackDir);
        }
        if(intent.SkillId=="@oldcc:taunt")
        {
            // A stale local ground flag can cause #4976 to interrupt.
            // An emergency prepare at release is not a second speech.
            var prior=completingTaunt;
            try{completingTaunt=q;ProcessClientMobAttackIntent(q,intent,seq);}
            finally{completingTaunt=prior;}
            return;
        }
        if(action is "firewave" or "dispelAOE" or "stompAnswer" or "ccStrongComboA" or
            "ccStrongComboB" or "ccStrongOvershield" or "shockWave" or "parryCounterAtk" or "removeRoot")
        {
            // Both delayed fronts in @29887 and the wall in @29973 are
            // computed from the caster's cell *at the release*.
            PlaceQueenFeet(q,x,y);
            q.dir=intent.AttackDir;
            var prior=queenFloor;
            try
            {
                if(intent.SkillId=="@oldcc:"+action)queenFloor=(q,action,x,y,intent.AttackDir);
                ProcessClientMobAttackIntent(q,intent,seq);
            }
            finally{queenFloor=prior;}
            return;
        }
        ProcessClientMobAttackIntent(q,intent,seq);
    }

    private static void ReplayQueenReturn(Queen q,ClientMobAttackIntent i,QueenLanding landing)
    {
        EnsureDynamicBossSkill(q,"fallTp");
        if(q.fallTpSkill is not { } skill || q.middlePoint==null || q.lastStablePt==null ||
           q.move==null || q.tw==null || !IsSameNativeEntity(q,skill.owner) ||
           skill.id?.ToString()!="fallTp" || !TryResolveClientExecuteTargetEntity(q,i.TargetUserId,out var target) ||
           target.destroyed || !SameNativeMobLevel(q._level,target._level))return;
        var prior=returningQueen;
        var nemesis=q.nemesisTarget;
        try
        {
            if(clientCommittedArea.TryGetValue(q,out var book))book.Skills.Remove("fallTp");
            var clean=new ClientMobAttackIntent(i.SkillId,false,null,i.TargetUserId,i.AttackDir);
            NoteClientAttackCommit(q,clean);
            RegisterClientNetworkAttackExecuted(q);
            TryWakeMobForForcedSimulation(q);
            PlaceReplicaFeet(q,landing.From.X,landing.From.Y);
            q.aTarget=q.nemesisTarget=target;
            var hop=returningQueen=new(q,landing);
            // Direct #4957 from #8790. The authoritative @oldcc represents
            // the whole move for a zero-charge skill.
            skill.chargeF=0;
            ReplayHostCommittedFinish(skill,()=>skill.execute(null));
            // The host-only accumulated falls set CD -1524629504. Do not
            // seed that gameplay timer on a replica to display #29952.
            if(hop.Placed && !hop.Spoke && landing.Line is >=1 and <=4 &&
               dc.Lang.Class.t?.get(QueenReactions[landing.Line-1].AsHaxeString(),null) is {} reaction)
                q.say(reaction,16715828,0,0);
            q.dir=i.AttackDir;
            lock(Sync)clientQueuedOldSkillMarkers.Remove(q);
        }
        catch(Exception ex){HandleClientSkillReplayException(q,skill,"Queen.fallTp",ex);}
        finally{q.nemesisTarget=nemesis;returningQueen=prior;}
    }

    private static void InstallQueenReplies()
    {
        InstallQueenDeviceHooks();
        InstallQueenVisitors();
        Hook_OldMobSkill.execute+=(orig,s,a)=>
        {
            if(queenFloor is {} at && IsSameNativeEntity(s.owner,at.Owner) && s.id?.ToString()==at.Action &&
               !at.Owner.destroyed && IsClient(LobbySession.NetRef))
            {
                PlaceQueenFeet(at.Owner,at.X,at.Y);
                at.Owner.dir=at.Dir;
            }
            orig(s,a);
        };
        Hook_OldMobSkill.update+=(orig,s)=>
        {
            if(s.owner is not Queen q || s.chargeF<=0 || s.allowInAir || q.destroyed ||
               s.id?.ToString() is not {} name || !(QueenReply.Regular(name) || QueenReply.Device(name)) ||
               LobbySession.NetRef is not {DrivesCombat:false,LeadsResidentMotion:false} net ||
               !IsClient(net) || HasResidentBranchPresentation(q) || q.cd?.fastCheck is not {} timers ||
               timers.exists(39845888) || ModEntry.Instance?.QueenReplySeat(net,q)==null ||
               !IsSameNativeEntity(q,q._level.boss) || !QueenGround(q,GetWorldX(q),GetWorldY(q),out _,out _) ||
               !WaitForAuthoritativeCharge(q,name))
            {orig(s);return;}
            // #4976 PC20..31 tests the simulator's on-ground cooldown.
            // Replica motion does not maintain this timer after a cut.
            // Only bridge a verified *standing* windup for this tick.
            s.allowInAir=true;
            try{orig(s);}
            finally{s.allowInAir=false;}
        };
        Hook_Queen.tauntShieldFury+=(orig,q)=>
        {
            if(LobbySession.NetRef is not {LeadsResidentMotion:false,CombatPartySize:>1} net ||
               ModEntry.Instance?.QueenReplySeat(net,q) is not {} seat ||
               HasResidentBranchPresentation(q) || !SameNativeMobLevel(q._level,currentLevel) ||
               !IsSameNativeEntity(q,q._level.boss) || ApiTryGetSyncId(q)<=0 ||
               !IsSameNativeEntity(q,ApiTryGetMobBySyncId(ApiTryGetSyncId(q))))
            {orig(q);return;}
            if(IsClient(net) && !net.DrivesCombat && net.LocalSeat==seat && net.MobLease(seat.Owner)>0)return;
            if(!IsHost(net) || !net.DrivesCombat){orig(q);return;}
            var prior=queenShieldSpeaker;
            try{queenShieldSpeaker=q;orig(q);}
            finally{queenShieldSpeaker=prior;}
        };
        Hook_Queen.respawnOnLastStable+=(orig,q,immune)=>
        {
            if(LobbySession.NetRef is not {LeadsResidentMotion:false} net ||
               ModEntry.Instance?.QueenReplySeat(net,q) is not {} seat ||
               HasResidentBranchPresentation(q) || !SameNativeMobLevel(q._level,currentLevel) ||
               !IsSameNativeEntity(q,q._level.boss) || ApiTryGetSyncId(q)<=0 ||
               !IsSameNativeEntity(q,ApiTryGetMobBySyncId(ApiTryGetSyncId(q))))
            {orig(q,immune);return;}
            if(IsClient(net) && !net.DrivesCombat && net.LocalSeat==seat && net.MobLease(seat.Owner)>0)return;
            if(!IsHost(net) || !net.DrivesCombat){orig(q,immune);return;}
            var prior=recoveringQueen;
            var point=recoveringFrom;
            try
            {
                recoveringQueen=q;
                recoveringFrom=null;
                orig(q,immune);
                // A pending fatalFallRepop timer can make #8757 return
                // without firing. Only publish an observed teleport.
                if(recoveringFrom is {} from && !q.destroyed && ModEntry.Instance?.QueenReplySeat(net,q)==seat &&
                   from.PackIndexed(immune==.25?1:0) is int marker &&
                   QueenLanding.Recovery(marker,q._level.map.wid,q._level.map.hei,GetWorldX(q),GetWorldY(q),q.dir,out _))
                    TrySendHostMobAttack(q,QueenReply.Recovery,false,marker,q.nemesisTarget??q.aTarget,null);
            }
            finally{recoveringQueen=prior;recoveringFrom=point;}
        };
        dc.en.Hook_Hero.hasSkin+=(orig,h,model,item)=>
            visitorKing is bool king && talkingQueen!=null && item==null && model?.ToString()=="king" &&
            IsSameNativeEntity(h,ModEntry.me)?king:orig(h,model!,item!);
        dc.Hook_Entity.say+=(orig,e,text,color,x,y)=>
        {
            if(queenShieldSpeaker is {} shield && IsSameNativeEntity(shield,e) && color==16715828 &&
               text!=null && shield.shieldTaunts is {length:>0 and <=64} lines)
            {
                for(int i=0;i<lines.length;i++)
                {
                    if(lines.getDyn(i) is not dc.String native || native.ToString()!=text.ToString())continue;
                    TrySendHostMobAttack(shield,QueenReply.ShieldFury,false,i+1,shield.nemesisTarget??shield.aTarget);
#if TOGETHER_QA
                    Log.Information("[QueenFuryQA] owner line={Line}",i+1);
#endif
                    break;
                }
            }
            else if(talkingQueen is {} q && IsSameNativeEntity(q,e) && dc.Lang.Class.t is {} lang)
            {
                if(completingTaunt!=null && IsSameNativeEntity(completingTaunt,q))return;
                if(requestedLine is >=1 and <=7 && IsClient(LobbySession.NetRef))
                {
                    spokenLine=requestedLine;
                    text=lang.get(QueenKeys[spokenLine-1].AsHaxeString(),null)??text;
                }
                else spokenLine=ReadQueenLine(QueenKeys,text);
#if TOGETHER_QA
                ModEntry.Instance?.QaQueenLine(q,spokenLine);
#endif
            }
            else if(color==16715828 && e is Queen boss)
            {
                int line;
                if(fallingSpeaker!=null && IsSameNativeEntity(fallingSpeaker,boss))
                    line=reactionLine=ReadQueenLine(QueenReactions,text);
                else if(returningQueen is {} hop && IsSameNativeEntity(hop.Boss,boss))
                {
                    line=hop.Landing.Line;
                    if(hop.Spoke || line is <1 or >4)return;
                    text=dc.Lang.Class.t?.get(QueenReactions[line-1].AsHaxeString(),null)??text;
                    hop.Spoke=true;
                }
                else{orig(e,text!,color,x,y);return;}
#if TOGETHER_QA
                ModEntry.Instance?.QaQueenLine(boss,line);
#endif
            }
            orig(e,text!,color,x,y);
        };
        dc.Hook_Fx.entityTeleport+=(orig,fx,x,y,tx,ty,color,a,b,c)=>
        {
            if(recoveringQueen is {} rescue && color==12298734 && SameNativeMobLevel(fx.level,rescue._level) &&
               Math.Abs(x-GetWorldX(rescue))<=.25 && Math.Abs(y-(GetWorldY(rescue)-rescue.hei*.5))<=.25)
                recoveringFrom=new(x,y+rescue.hei*.5);
            if(returningQueen is {Lit:false} r && SameNativeMobLevel(fx.level,r.Boss._level) &&
               Math.Abs(x-r.Landing.From.X)<2 && Math.Abs(y-r.Landing.From.Y+r.Boss.hei*.5)<2)
            {
                tx=(r.Landing.Cx+.5)*24;
                ty=(r.Landing.Cy+.5)*24-24;
                r.Lit=true;
            }
            orig(fx,x,y,tx,ty,color,a,b,c);
#if TOGETHER_QA
            if(fx.level?.boss is Queen queen)
                ModEntry.Instance?.QaQueenTeleport(queen,x,y,tx,ty,color);
#endif
        };
        Hook_Queen.setPosCase+=(orig,q,cx,cy,xr,yr)=>
        {
            if(returningQueen is {Lit:true,Placed:false} r && IsSameNativeEntity(q,r.Boss))
            {
                r.Placed=true;
                cx=r.Landing.Cx;cy=r.Landing.Cy;xr=r.Landing.Xr;yr=1;
                q.lastStablePt.cx=cx;
                q.lastStablePt.cy=cy;
            }
            orig(q,cx,cy,xr,yr);
        };
    }
}
