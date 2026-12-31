using dc;
using dc.en;
using dc.en.mob.boss.death;
using dc.tool.atk;
using dc.tool.skill;
using DeadCellsMultiplayerMod.Ghost.GhostBase;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Death uses game.hero again on contact (#10735), in fixedUpdate, and
    // after endHeroChoke in the native skill (#30208). The pointer chosen
    // when the chain was spawned must remain the same across all three.
    private sealed record DeathPin(NetNode Net,Death Boss,Hero Body,GhostKing? Remote,int Player,long Lease);
    private static DeathPin? deathPin;
    [ThreadStatic] private static Death? executingDeath;
    [ThreadStatic] private static Death? replayDeath;
    [ThreadStatic] private static DeathChain? updatingChain;

    private static DeathPin? PinFor(Death boss) =>
        deathPin is {} pin && IsSameNativeEntity(pin.Boss,boss) ? pin : null;

    private static bool LivePin(DeathPin pin)
    {
        if(pin.Net!=LobbySession.NetRef || !IsHost(pin.Net) || pin.Boss.destroyed ||
           pin.Body.destroyed || !SameNativeMobLevel(pin.Body._level,pin.Boss._level))return false;
        if(pin.Remote==null)return pin.Player==pin.Net.id && IsSameNativeEntity(pin.Body,ModEntry.me) &&
            !ModEntry.IsEntityDownedForCombat(pin.Body) && pin.Body.life>0;
        return pin.Lease!=0 && pin.Net.MobLease(pin.Player)==pin.Lease &&
            TryGetSafeSpatialHeroProbe(pin.Remote,pin.Boss._level,out var body) && IsSameNativeEntity(body,pin.Body);
    }

    private static void WithDeathPin(DeathPin pin,Action action)
    {
        var level=pin.Boss._level;
        if(!LivePin(pin)){CancelDeathPin();return;}
        void Run()
        {
            if(!IsSameNativeEntity(level.game?.hero,pin.Body)){CancelDeathPin();return;}
            action();
        }
        if(pin.Remote==null){Run();return;}
        try { WithScopedGameHeroProbe(level,pin.Remote,Run); }
        finally { ScrubBossHeroProbeCaptures(pin.Boss,pin.Remote); }
    }

    internal static void CancelDeathPin()
    {
        if(deathPin is not {} pin)return;
        deathPin=null;
        var boss=pin.Boss;
        if(boss.destroyed || !boss.isChokingHero)return;
        // A departed target's proxy may have been retired. Never call
        // endHeroChoke on the next guest (or on the bystander hosting).
        if(pin.Remote==null && IsSameNativeEntity(pin.Body,ModEntry.me) &&
           IsSameNativeEntity(pin.Body,boss._level?.game?.hero) &&
           !ModEntry.IsEntityDownedForCombat(pin.Body))
            boss.endHeroChoke();
        else
        {
            boss.isChokingHero=false;
            boss.removeAllAffects(5);
            var links=boss.ultiChains;
            for(int i=(links?.length??0)-1;i>=0;i--)
                if(links!.getDyn(i) is DeathChain {destroyed:false} link)link.destroy();
            if(links is {length:>0})links.splice(0,links.length);
        }
        RemoveMobCooldownKey(boss,717225984);
        // Cancel the spent cast, including the six orbs. Otherwise the
        // next choice can immediately lock the survivor with fresh chains.
        if(boss.soulLevel>0)boss.resetSoulLevel();
        boss.resetMove();
        if(boss.forcedAction is DeathAction.None idle)
        {
            if(boss.nextAction is DeathAction.SoulUltimate)boss.nextAction=idle;
            if(boss.currentAction is DeathAction.SoulUltimate)boss.currentAction=idle;
        }
        if(boss.soulUltimate is {} skill && skill.chargeF>0)
        {
            // v35 #1506 deliberately ignores a normal interrupt on this
            // windup. A missing target voids the cast itself. Use #4960
            // so neither the area nor a late execute survives the lease.
            skill.resetCharge();
        }
        ModEntry.Instance?.DeathEnded(boss,false);
    }

    // During one fixedUpdate the native selector can promote a different
    // aTarget. Prefer that live target over the old nemesis. #10731 has
    // no parameter for it, so scope only the native choice, including the
    // four chain constructors in #10734, and restore the enclosing view.
    private static void ChooseDeathAction(Hook_Death.orig_chooseNextAction orig,Death boss)
    {
        var level=boss._level;
        if(!IsHost(LobbySession.NetRef) || boss.destroyed || PinFor(boss)!=null ||
           level?.game is not {} game || boss.aTarget is not {life:>0,destroyed:false} aimed ||
           ModEntry.IsEntityDownedForCombat(aimed) || !SameNativeMobLevel(aimed._level,level))
        {orig(boss);return;}
        Hero body;
        if(aimed is Hero local && IsSameNativeEntity(local,ModEntry.me))body=local;
        else if(aimed is GhostKing remote && TryGetSafeSpatialHeroProbe(remote,level,out var proxy))body=proxy;
        else {orig(boss);return;}
        var enclosing=game.hero;
        if(IsSameNativeEntity(enclosing,body)){orig(boss);return;}
        s_scopedGameHeroDepth++;
        try {game.hero=body;orig(boss);}
        finally
        {
            game.hero=enclosing;
            s_scopedGameHeroDepth--;
            if(aimed is GhostKing ghost)ScrubBossHeroProbeCaptures(boss,ghost);
        }
    }

    private static void UpdateDeathChain(Hook_DeathChain.orig_fixedUpdate orig,DeathChain chain)
    {
        if(!IsHost(LobbySession.NetRef) || chain.destroyed || chain.gameCine!=null)
        {orig(chain);return;}
        var before=updatingChain;
        updatingChain=chain;
        try
        {
            if(TryGetHybridHeroProbeGhost(chain.target,out var ghost) &&
               TryGetSafeSpatialHeroProbe(ghost,chain._level,out var probe) &&
               IsSameNativeEntity(chain.target,probe))
                WithScopedGameHeroProbe(chain._level,ghost,()=>orig(chain));
            else orig(chain);
        }
        finally { updatingChain=before; }
    }

    private static bool CatchDeathChain(Hook_Death.orig_onHeroCaughtByChain orig,Death boss)
    {
        var net=LobbySession.NetRef;
        if(net is not {IsAlive:true})return orig(boss);
        if(!net.DrivesCombat || PinFor(boss)!=null || updatingChain is not {destroyed:false} chain ||
           !SameNativeMobLevel(boss._level,chain._level) || boss._level.game?.hero is not {destroyed:false} hero ||
           !IsSameNativeEntity(hero,chain.target))return false;
        int peer=ResolveHostTargetUserId(hero,net.id);
        GhostKing? remote=null;
        long lease=0;
        if(peer==net.id)
        {
            if(!IsSameNativeEntity(hero,ModEntry.me) || hero.life<=0)return false;
        }
        else if(peer<=0 || (lease=net.MobLease(peer))==0 || !TryGetHybridHeroProbeGhost(hero,out remote) ||
                !TryGetSafeSpatialHeroProbe(remote,boss._level,out var probe) || !IsSameNativeEntity(hero,probe))
            return false;
        bool caught=orig(boss);
        if(caught && boss.isChokingHero)
        {
            deathPin=new(net,boss,hero,remote,peer,lease);
            ModEntry.Instance?.DeathCaught(net,boss,peer);
        }
        return caught;
    }

    private static void EndDeathChain(Hook_Death.orig_endHeroChoke orig,Death boss)
    {
        if(PinFor(boss) is not {} pin){orig(boss);return;}
        WithDeathPin(pin,()=>orig(boss));
        if(deathPin!=pin || boss.isChokingHero)return;
        deathPin=null;
        if(!IsSameNativeEntity(executingDeath,boss))ModEntry.Instance?.DeathEnded(boss,false);
    }

    private static bool IsDeathUltimate(Mob? mob,OldSkill? skill) =>
        mob is Death boss && skill!=null && ModEntry.SameNativeProxy(boss.soulUltimate,skill);

    // The native callback enumerates the entire level for the victim's
    // deployables. They belong to the local player in this process. Give
    // the scoped remote proxy empty views, restore each bucket in finally.
    private static void WithoutLocalPets(Death boss,Action action)
    {
        var classes=boss._level.entitiesByClass;
        int[] keys={Pet.Class.__eclids.getDyn(0),dc.en.pet.PetMob.Class.__eclids.getDyn(0),Active.Class.__eclids.getDyn(0)};
        var saved=new object?[keys.Length];
        int changed=0;
        try
        {
            for(int i=0;i<keys.Length;i++)
            {
                saved[i]=classes.get(keys[i]);
                classes.set(keys[i],ModCore.Utilities.ArrayUtils.CreateDyn().array);
                changed++;
            }
            action();
        }
        finally
        {
            for(int i=changed-1;i>=0;i--)
                if(saved[i]!=null)classes.set(keys[i],saved[i]);
                else classes.remove(keys[i]);
        }
    }

    private static void ExecuteDeathUltimate(Death boss,Action action)
    {
        if(IsSameNativeEntity(replayDeath,boss)){action();return;}
        if(PinFor(boss) is not {} pin || !boss.isChokingHero || executingDeath!=null)return;
        WithDeathPin(pin,()=>
        {
            executingDeath=boss;
            try
            {
                if(pin.Remote!=null)WithoutLocalPets(boss,action);
                else action();
                if(!boss.isChokingHero)ModEntry.Instance?.DeathEnded(boss,true);
                else CancelDeathPin();
            }
            finally { executingDeath=null; }
        });
    }

    internal static void PlayReplicaDeathUltimate(Death boss)
    {
        if(!IsClient(LobbySession.NetRef) || !boss.isChokingHero || replayDeath!=null)return;
        replayDeath=boss;
        try { boss.soulUltimate.execute(null); }
        finally { replayDeath=null; }
    }

    private static bool PermittedDeathExecute(Mob boss) =>
        IsSameNativeEntity(boss,executingDeath) || IsSameNativeEntity(boss,replayDeath);

    private static void UpdateReplicaDeathCharge(Hook_OldMobSkill.orig_update orig,OldMobSkill skill)
    {
        if(skill.chargeF<=0.010001)return;
        bool dynamicBefore=skill.hasDynamicCharge;
        skill.hasDynamicCharge=true;
        try { orig(skill); }
        finally { skill.hasDynamicCharge=dynamicBefore; }
    }
}
