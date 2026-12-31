using System.Runtime.CompilerServices;
using dc;
using dc.en;
using dc.en.mob.boss;
using dc.tool._Cooldown;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private const string BeastFinalCue="@beast:final";
    private const int BeastGrabLatch=1646264320, HeroControlS=255852544;
    private sealed record BeastHold(NetNode Net,Hero Body,CollisionMode Collision,CdInst? Control);
    private static readonly ConditionalWeakTable<DookuBeast,BeastHold> beastHolds=new();

    private static DookuBeast BeastKey(DookuBeast b) =>
        ApiTryGetSyncId(b) is >0 and var id && ApiTryGetMobBySyncId(id) is DookuBeast live &&
        IsSameNativeEntity(b,live)?live:b;

    private static CdInst? GripControl(Hero h) => h.cd?.fastCheck?.get(HeroControlS) as CdInst;

    private static void InstallBeastInterruption()
    {
        Hook_DookuBeast.onAnimEnd+=(orig,b,name)=>
        {
            // Remember the live body and which lock #29407 actually created.
            // The actor on this seat can be replaced before the last callback.
            if(name?.ToString()!="atkGrabCatch" || LobbySession.NetRef is not {IsAlive:true} net ||
               !IsSyncMob(b) || !SameNativeMobLevel(b._level,currentLevel) ||
               ModEntry.me is not {destroyed:false,life:>0} h ||
               !IsSameNativeEntity(h,b._level.game.hero) || h.collisionMode is not {} mode)
            {orig(b,name);return;}
            bool free=GripControl(h)==null;
            var key=BeastKey(b);
            beastHolds.Remove(key);
            orig(b,name);
            if(!b.destroyed && !h.destroyed && HasMobCooldownKey(b,BeastGrabLatch) &&
               b.dookuFist is {destroyed:false})
                beastHolds.AddOrUpdate(key,new(net,h,mode,free?GripControl(h):null));
        };
    }

    private static bool PreventBeastDeath(DookuBeast b,Func<bool> native)
    {
        bool saved=HandleClientBossTryToPreventDeath(native,b);
        // #8900 throws away @29408. #8944 will keep pulling the local hero
        // for the entire death scene unless the abandoned latch is retired.
        if(!saved || b.destroyed || b.life!=1 || b.onLastAnimEnd!=null || !b.aiLocked() ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:true} net || !IsSyncMob(b) ||
           !SameNativeMobLevel(b._level,currentLevel))return saved;
        CancelBeastGrip(b,0);
        // The victim may exist only on a different machine. Send even when
        // this seat saw a miss. Use the existing ordered, level-bound boss
        // event path, not a guess from a 1 HP snapshot or a predicted hit.
        if(TryGetMobSyncId(b,out int id) && TryGetCurrentLevelIdentityToken(out int identity))
            PublishHostMobAttack(net,b,BeastFinalCue,false,null,id,identity,net.id,
                GetWorldX(b),GetWorldY(b),NormalizeDir(b.dir));
        return saved;
    }

    private static void CancelBeastGrip(DookuBeast b,long sequence)
    {
        if(b.destroyed || !SameNativeMobLevel(b._level,currentLevel))return;
        bool latched=HasMobCooldownKey(b,BeastGrabLatch);
        if(latched || b.curAction is DookuBeastAction.Grab)b.onLastAnimEnd=null;
        var key=BeastKey(b);
        beastHolds.TryGetValue(key,out var hold);
        beastHolds.Remove(key);
        if(!latched)return;
        RemoveMobCooldownKey(b,BeastGrabLatch);
        var fist=b.dookuFist;
        if(fist is {destroyed:false})fist.parent?.removeChild(fist);
        b.dookuFist=null;
        if(hold==null || !ReferenceEquals(hold.Net,LobbySession.NetRef) ||
           hold.Body is not {destroyed:false,life:>0} h || ModEntry.IsEntityDownedForCombat(h) ||
           !IsSameNativeEntity(h,ModEntry.me) || !IsSameNativeEntity(h,b._level.game.hero) ||
           !SameNativeMobLevel(h._level,b._level))return;

        // Only the safe return from @29408, pcs 44..94. No stun, damage,
        // follow-up or platform destruction. #8900 already set host collision.
        if(sequence>0)h.collisionMode=hold.Collision;
        if(b.targetGrabPf is {destroyed:false,enabled:true} pf && SameNativeMobLevel(pf._level,b._level))
            h.setPosPixel(pf.get_pfCenterX(),pf.get_rFootY());
        h.spr?.get_anim()?.stopWithStateAnims();
        bool owned=hold.Control!=null && ModEntry.SameNativeProxy(hold.Control,GripControl(h));
        if(owned && b._level.game.curCine is not {destroyed:false})h.unlockControls();
#if TOGETHER_QA
        ModEntry.Instance?.QaBeastInterrupted(b,sequence,owned,GripControl(h)!=null);
#endif
    }
}
