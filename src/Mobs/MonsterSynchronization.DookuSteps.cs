using System.Runtime.CompilerServices;
using dc.en.mob.boss;
using dc.tool.skill;
using dc.libs.misc;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // #10958 and #10959 share #10962. It calls OldMobSkill.prepare
    // directly. There is no prepareOnOwnerTarget edge for these casts.
    // @29282 (tpLoad -> tpLoop -> fxDookuTp) and @29274 never inspect a
    // destination or Hero. Only @29285 / @29277 use tcx,tcy, synchronously.
    private sealed record DookuVeil(OldMobSkill Skill,Tween? Tween,int Generation,double At);
    private static readonly ConditionalWeakTable<Dooku,DookuVeil> dookuFades=new();

    private static void InstallDookuSteps()
    {
        Hook_Dooku.startATpAction+=(orig,b,s)=>
        {
            int before=b.tw?.tlist?.length??0;
            bool started=orig(b,s);
            if(started && !b.destroyed && b.life>0 && b.started &&
               b._level?.map?.id?.ToString()=="DookuArena" && b._level.game?.curCine is not {destroyed:false} &&
               s?.id?.ToString() is string id && id is ("teleport" or "shadowStep") &&
               LobbySession.NetRef is {IsAlive:true,HasRemote:true,DrivesCombat:true,LeadsResidentMotion:false} net &&
               MayPublishAttack(net,b))
            {
                TrySendHostMobAttack(b,OldSkillPreparePacketPrefix+id,false,null,b.aTarget);
#if TOGETHER_QA
                LogFade(b,s,"host",true,FindDookuTween(b,before)!=null);
#endif
            }
            return started;
        };
        Hook_Dooku.postUpdate+=(orig,b)=>
        {
            orig(b);
            if(!dookuFades.TryGetValue(b,out var fade))return;
            if(b.destroyed || b.life<=0 || fade.Generation!=s_levelIdentityGeneration ||
               !ReplicaDooku(b))
            {
                dookuFades.Remove(b);
                return;
            }
            // A host interruption or a late membership change must not leave
            // the sprite invisible after this one charge is over.
            if(fade.Skill.chargeF<=0 || b._level.ftime-fade.At>150)
                CloseDookuFade(b,true);
        };
    }

    // Match only the one native alpha setter created synchronously by
    // this specific skill. Do not finish other tweens or advance the actor.
    private static Tween? FindDookuTween(Dooku boss,int before)
    {
        if(boss.tw?.tlist is not {} list || before<0 || list.length-before is <=0 or >8)return null;
        Tween? found=null;
        for(int i=before;i<list.length;i++)
            if(list.getDyn(i) is Tween {done:false,@from:1.0,to:0.0} item)
            {
                if(found!=null)return null;
                found=item;
            }
        return found;
    }

    private static void CloseDookuFade(Dooku boss,bool restore)
    {
        if(!dookuFades.TryGetValue(boss,out var fade))return;
        dookuFades.Remove(boss);
        if(fade.Generation!=s_levelIdentityGeneration || boss.destroyed || boss.life<=0)return;
        // #2901 sets done without invoking an end action. On a short
        // replica wind-up @29285's reset to 1 must survive the next tick.
        if(fade.Tween is {done:false} tween)tween.endWithoutCallbacks();
        if(restore && boss.spr is {} sprite)sprite.alpha=1;
    }

    private static void PrepareDookuFade(Dooku b,OldMobSkill s)
    {
        if(!ReplicaDooku(b) || s.owner is not Dooku owner || !IsSameNativeEntity(owner,b) ||
           s.id?.ToString() is not ("teleport" or "shadowStep"))return;
        CloseDookuFade(b,true);
        int before=b.tw?.tlist?.length??0;
        bool ok=s.prepare(null);
        var tween=ok?FindDookuTween(b,before):null;
        if(ok)dookuFades.Add(b,new(s,tween,s_levelIdentityGeneration,b._level.ftime));
#if TOGETHER_QA
        LogFade(b,s,"guest",ok,tween!=null);
#endif
    }

#if TOGETHER_QA
    private static void LogFade(Dooku b,OldMobSkill s,string role,bool ok,bool tween)
    {
        var row=new {role,id=ApiTryGetSyncId(b),skill=s.id?.ToString(),ok,tween,at=Environment.TickCount64,
            charge=s.chargeF,group=b.spr?.groupName?.ToString(),x=b.cx,y=b.cy};
        Serilog.Log.Information("[DookuFadeQA] {Row}",System.Text.Json.JsonSerializer.Serialize(row));
    }
#endif
}
