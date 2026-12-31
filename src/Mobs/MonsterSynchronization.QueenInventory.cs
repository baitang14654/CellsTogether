using System.Runtime.CompilerServices;
using dc.en;
using dc.en.mob.boss;
using dc.tool.skill;
using HaxeProxy.Runtime;
using Math=System.Math;
using Offer=DeadCellsMultiplayerMod.ModEntry.QueenOffer;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    // Simulator: the Queen uses the original skill, timer and host AI.
    // Only the callbacks that would dereference a nonlocal item are
    // substituted while this exact skill is reserved. Its real callbacks
    // run on the machine that owns the grenade, turret or inventory.
    private sealed class QueenReservation(QueenDeviceWindup shell,Offer offer)
    {
        internal readonly QueenDeviceWindup Row=shell;
        internal readonly Offer Object=offer;
        internal readonly int Phase=shell.Boss.bossLevel;
        internal readonly HlFunc<bool> CanUse=shell.Skill.canUse;
        internal readonly HlAction Start=shell.Skill.dynOnChargeStart;
        internal readonly HlAction<double> Tick=shell.Skill.dynOnCharging;
        internal readonly bool Check=shell.Skill.interruptIfCannotUseAnymore;
        internal bool Sent;
    }
    private sealed record QueenChoice(QueenPick Pick,CombatSeat Seat,NetNode Net,long Lease,long Room,long Sequence,long At);
    private static readonly ConditionalWeakTable<Queen,QueenReservation> queenInventory=new();
    private static readonly ConditionalWeakTable<Queen,QueenChoice> queenChoices=new();

    private static bool ValidQueenReservation(QueenReservation r,bool committed=false)
    {
        var row=r.Row;
        var q=row.Boss;
        return !q.destroyed && q.life>0 && q.bossLevel==r.Phase && !q.get_isInCutScreenPhase() &&
            Environment.TickCount64-row.Started is >=0 and <=9500 && LobbySession.NetRef==row.Net &&
            IsHost(row.Net) && ModEntry.Instance is {} mod && mod.PassageRoom==row.Room &&
            mod.QueenReplySeat(row.Net,q)==row.Seat && mod.CurrentQueenOffer(r.Object,committed) &&
            SameOriginalSkill(QueenDeviceSkill(q,row.Name),row.Skill) && IsSameNativeEntity(row.Skill.owner,q) &&
            QueenFocus(q,row.Name)==null;
    }

    private static QueenReservation? ReserveQueenObject(Queen q,string name)
    {
        q=QueenKey(q);
        if(LobbySession.NetRef is not {DrivesCombat:true} net || !IsHost(net) ||
           queenInventory.TryGetValue(q,out _) || q.life<=0 || q.destroyed ||
           q.get_isInCutScreenPhase() || q.get_isInTutorialPhase() ||
           q.hasSkillCharging() || q.queuedSkill!=null || q.queuedOldSkill!=null ||
           QueenDeviceSkill(q,name) is not {chargeMaxF:>0} s || !s.isReady() ||
           !IsSameNativeEntity(s.owner,q) || QueenFocus(q,name)!=null ||
           ModEntry.Instance is not {} mod || mod.QueenReplySeat(net,q) is not {} seat ||
           mod.ChooseQueenObject(q,name) is not {} picked)return null;
        var row=new QueenDeviceWindup(q,s,name,net,seat,mod.PassageRoom,0,picked.Center)
        {ItemOwner=picked.Key.Peer,Visual=picked.Key.Visual,Observed=picked};
        if(name=="disableGrenade")row.GrenadeGroup=mod.QueenGrenadeGroup(picked.Key.Peer,picked.Center);
        var r=new QueenReservation(row,picked);
        if(!ValidQueenReservation(r))return null;
        queenInventory.Add(q,r);
        // #1130 PC356-359 gates a queued attack on this delegate. The
        // original #29937/#29954/#29961 read a local focus pointer.
        s.canUse=()=>ValidQueenReservation(r);
        s.interruptIfCannotUseAnymore=false;
        if(name is "disableGrenade" or "killPet")
        {
            s.dynOnChargeStart=()=>
            {
                FaceQueenDevice(q,picked.Center.X);
                QueenPropCharge(row);
            };
            s.dynOnCharging=row.Charging;
        }
        else if(name=="destroyTurret")
        {
            // #29955 falls back to the current direction if the local
            // pointer is empty. A remote tower can be behind the hero.
            s.dynOnChargeStart=()=>
            {
                FaceQueenDevice(q,picked.Center.X);
                r.Start.Invoke();
            };
            s.dynOnCharging=row.Charging;
        }
#if TOGETHER_QA
        mod.QaQueenPick(picked,"reserve");
#endif
        return r;
    }

    private static void FaceQueenDevice(Queen q,double x)
    {
        int dir=x<GetWorldX(q)?-1:1;
        if(dir==q.dir)return;
        q.onDirChange?.Invoke(dir);
        q.dir=dir;
    }

    private static void CancelQueenObject(Queen q,OldSkill? s)
    {
        q=QueenKey(q);
        if(!queenInventory.TryGetValue(q,out var r) || s!=null && !SameOriginalSkill(r.Row.Skill,s))return;
        queenInventory.Remove(q);
        r.Row.FinishEffects();
        var skill=r.Row.Skill;
        skill.canUse=r.CanUse;
        skill.interruptIfCannotUseAnymore=r.Check;
        skill.dynOnChargeStart=r.Start;
        skill.dynOnCharging=r.Tick;
        ModEntry.Instance?.EndQueenOffer(r.Object);
    }

    private static void AbortQueenObject(QueenReservation r)
    {
        var row=r.Row;
        var q=row.Boss;
        try
        {
            if(q.destroyed || q.life<=0 || !IsSameNativeEntity(row.Skill.owner,q))return;
            if(SameOriginalSkill(q.queuedOldSkill?.a,row.Skill))q.resetQueuedOldSkill();
            if(row.Skill.chargeF>0)row.Skill.interrupt();
            else if(r.Object.Guard>0 && LobbySession.NetRef==row.Net &&
                    ModEntry.Instance?.QueenReplySeat(row.Net,q)==row.Seat)
                TrySendHostMobAttack(q,QueenReply.Stop+row.Name,false,null,q.nemesisTarget??q.aTarget,null);
            if(row.Name=="killPet")q.stopHandSmoke();
        }
        finally{CancelQueenObject(q,row.Skill);}
    }

    private static bool TryQueenObjectCue(Queen q,string name,out int? stamp)
    {
        stamp=null;
        if(!queenInventory.TryGetValue(QueenKey(q),out var r) || r.Row.Name!=name)return false;
        if(!ValidQueenReservation(r))return true;
        stamp=r.Object.Marker;
        if(!r.Sent)
        {
            r.Sent=true;
            TrySendHostMobAttack(q,QueenPick.Prefix+name,false,r.Object.Key.Pack(),q.nemesisTarget??q.aTarget,null);
        }
        return true;
    }

    private static void ArmQueenInventory(Queen q,string raw,long seq)
    {
        if(!queenInventory.TryGetValue(QueenKey(q),out var r) || !r.Sent || r.Object.Guard!=0 ||
           seq is <=0 or >10000000 || raw!="@oldprep:"+r.Row.Name)return;
        r.Object.Guard=(int)seq;
    }

    private static bool CancelUnboundQueenObject(Queen q,OldMobSkill s)
    {
        if(IsHost(LobbySession.NetRef) && SameOriginalSkill(s,q.repelBulletSkill))
            ModEntry.Instance?.ConfirmQueenArrows(q);
        if(!queenInventory.TryGetValue(QueenKey(q),out var r) || !SameOriginalSkill(s,r.Row.Skill) ||
           ValidQueenReservation(r,true))return false;
        // Never play a committed kill on stale art or an offer the
        // equipment owner could not bind to this exact windup.
        AbortQueenObject(r);
        return true;
    }

    private static void FinishQueenObject(Queen q,OldMobSkill? s)
    {
        if(!queenInventory.TryGetValue(QueenKey(q),out var r) || !SameOriginalSkill(s,r.Row.Skill))return;
        var row=r.Row;
        try
        {
            var end=r.Object.Center;
            if(row.Name=="destroyTurret" && q.bossRushModifiers is {enabled:true,sliceOnEverySwordHit:true})
                q.singleCutLineAttack(end.X,end.Y,Math.PI*.5);
            if(QueenPoint.ReadIndexed(r.Object.Marker,q._level.map.wid,q._level.map.hei,out _,out int variant))
                MirrorQueenObject(row,end,variant);
#if TOGETHER_QA
            ModEntry.Instance?.QaQueenPick(r.Object,"finish");
#endif
        }
        finally{CancelQueenObject(q,s);}
    }

    private static bool VisitorGrenade(Queen q)
    {
        if(q.attackReceivedMemory?.grenade<=1 || ReserveQueenObject(q,"disableGrenade") is not {} r)
            return false;
        if(r.Row.Skill.prepare(null))return true;
        CancelQueenObject(q,r.Row.Skill);
        return false;
    }

    private static OldMobSkill? VisitorDefense(Queen q,OldMobSkill? native)
    {
        if(!IsHost(LobbySession.NetRef) || native!=null && !SameOriginalSkill(native,q.dispellAOESkill))
            return native;
        if(ReserveQueenObject(q,"killPet") is {} pet)return pet.Row.Skill;
        if(ReserveQueenObject(q,"destroyTurret") is not {} r)return native;
        var p=r.Object.Center;
        var s=r.Row.Skill;
        q._level.fx.secretHint(p.X,p.Y,16755200,1);
        q._level.fx.attackAnnounceFree(p.X,p.Y,null);
        // #8748 PC355-453 only dashes when the hero lies in between.
        if(q.nemesisTarget is {} h && (GetWorldX(q)<GetWorldX(h))!=(p.X<GetWorldX(h)) &&
           q.getOldSkillInfos(s.id)?.props?.range is int range && range is >=0 and <=32)
        {
            FaceQueenDevice(q,p.X);
            q.dashTo(p.X-q.dir*range*24);
        }
        return s;
    }

    private static bool TrackingQueenTower(Queen q,QueenReservation r)
    {
        if(r.Row.Name!="destroyTurret" || r.Sent || q.queuedOldSkill!=null || q.hasSkillCharging())return false;
        if(r.Object.Touch && Environment.TickCount64-r.Object.At<=250)
        {
            q.queueAttack(r.Row.Skill,false,null);
            q.move.stop();
#if TOGETHER_QA
            ModEntry.Instance?.QaQueenPick(r.Object,"touch");
#endif
        }
        else
        {
            int x=(int)(r.Object.Center.X/24);
            int dir=GetWorldX(q)>r.Object.Center.X?-1:1;
            if(q.get_mvWalk()?.curJump==null)q.move.@goto(x-dir,q.cy);
            if(Math.Abs(q.cx-x)>=1)FaceQueenDevice(q,r.Object.Center.X);
        }
        return true;
    }

    private static void InstallQueenInventory()
    {
        Hook_Queen.choseDefensiveMove+=(orig,q)=>VisitorDefense(q,orig(q))!;
        Hook_Queen.fixedUpdate+=(orig,q)=>
        {
            var active=QueenKey(q);
            if(watchingQueenDevice.TryGetValue(active,out var watch) && !CurrentQueenDevice(watch))
                CloseQueenDevice(watch,true);
            if(queenInventory.TryGetValue(active,out var r))
            {
                if(!ValidQueenReservation(r))AbortQueenObject(r);
                else if(!r.Sent && r.Row.Name=="destroyTurret" && !q.aiLocked())TrackingQueenTower(q,r);
                else if(!r.Sent && q.queuedOldSkill==null && Environment.TickCount64-r.Row.Started>2200)
                    AbortQueenObject(r);
            }
            orig(q);
        };
        Hook_Queen.behaviourAi+=(orig,q)=>
        {
            if(queenInventory.TryGetValue(QueenKey(q),out var r) && r.Row.Name=="destroyTurret" &&
               !r.Sent && ValidQueenReservation(r))return;
            orig(q);
        };
    }

    private static void RememberQueenPick(Queen q,ClientMobAttackIntent i,long seq,CombatSeat seat)
    {
        if(LobbySession.NetRef is not {} n || ModEntry.Instance is not {} mod ||
           !QueenPick.ReadVisual(i.Data,i.SkillId[QueenPick.Prefix.Length..],out var pick) ||
           !seat.Contains(pick.Peer) || seq is <=0 or >=10000000)return;
        queenChoices.Remove(q);
        queenChoices.Add(q,new(pick,seat,n,n.MobLease(seat.Owner),mod.PassageRoom,seq,Environment.TickCount64));
    }

    private static bool BindLocalQueenObject(QueenDeviceWindup row)
    {
        var q=row.Boss;
        if(!queenChoices.TryGetValue(q,out var choice))return true;
        queenChoices.Remove(q);
        if(choice.Sequence+1!=row.Sequence || choice.Pick.Skill!=row.Name || choice.Net!=row.Net ||
           choice.Lease!=row.Lease || choice.Room!=row.Room || choice.Seat!=row.Seat ||
           Environment.TickCount64-choice.At is <0 or >1200)return true;
        row.ItemOwner=choice.Pick.Peer;
        row.Visual=choice.Pick.Visual;
        if(row.ItemOwner!=row.Net.id)return true;
        if(ModEntry.Instance?.BindQueenObject(q,choice.Pick,row.Start,(int)row.Sequence) is not {} offer)return false;
        row.Held=offer;
        switch(offer.Device)
        {
            case Grenade grenade:q.focusedGrenade=grenade;break;
            case Active turret:q.focusedActive=turret;break;
            case Pet or dc.en.pet.PetMob:q.focusedPet=offer.Device;break;
            default:return false;
        }
        return true;
    }

    private static bool MatchingQueenObject(QueenDeviceWindup row)
    {
        var focus=QueenFocus(row.Boss,row.Name);
        return row.Held==null?focus==null:focus!=null && IsSameNativeEntity(row.Held.Device,focus) &&
            ModEntry.Instance?.CurrentQueenOffer(row.Held)==true;
    }

    private static bool PlaceQueenObject(QueenDeviceWindup row,QueenPoint end)
    {
        if(row.Held==null)return true;
        if(!MatchingQueenObject(row) || row.Held.Device is not {} item ||
           Math.Abs(GetWorldX(item)-end.X)>4*24 || Math.Abs(GetWorldY(item)-item.hei*.5-end.Y)>4*24)
            return false;
        // The original #29939/#29963 moves the held item while charging.
        // Align its final, already captured point for the terminal FX.
        if(item is not Active)item.setPosPixel(end.X,end.Y+item.hei*.5);
        return true;
    }

    private static void DropLocalQueenObject(QueenDeviceWindup row)
    {
        var q=row.Boss;
        if(row.Held is not {} offer)return;
        ModEntry.Instance?.EndQueenOffer(offer);
        if(q.destroyed || !SameOriginalSkill(row.Skill,QueenDeviceSkill(q,row.Name)) ||
           !IsSameNativeEntity(offer.Device,QueenFocus(q,row.Name)))return;
        // #29943 restores physics, #29967 restores gravity, animation
        // and AI. Call the interrupt before forgetting the live object.
        if(row.Skill.chargeF>0 && offer.Device is {destroyed:false} obj &&
           SameNativeMobLevel(q._level,obj._level) && IsSameNativeEntity(obj.parent,ModEntry.me))
            row.Skill.interrupt();
        if(row.Name=="disableGrenade")q.focusedGrenade=null;
        else if(row.Name=="destroyTurret")q.focusedActive=null;
        else if(row.Name=="killPet"){q.focusedPet=null;q.stopHandSmoke();}
    }
}
