using System.Runtime.CompilerServices;
using dc.en.mob;
using dc.tool.skill;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization;

public partial class MobsSynchronization
{
    private sealed record RailWindup(NetNode Net,CombatSeat Seat,long Lease,int Uid,
        ClientMobAttackIntent Packet,long Seq,long Until);
    private static readonly ConditionalWeakTable<AmazonBase,RailWindup> servantRails=new();

    private static void TrackServantRail(AmazonTactic archer,ClientMobAttackIntent packet,long seq)
    {
        var key=ServantRoomKey(archer);
        servantRails.Remove(key);
        if(packet.SkillId!="@oldprep:shoot" || seq<=0 || archer._level?.map is not {} map ||
           !LighthouseCue.ReadTarget(packet.Data,map.wid,map.hei,out _,out _,out _) ||
           LobbySession.NetRef is not {IsAlive:true,DrivesCombat:false,LocalSeat:{} seat} n ||
           !seat.Contains(packet.TargetUserId) || n.MobLease(seat.Owner)<=0)return;
        servantRails.AddOrUpdate(key,new(n,seat,n.MobLease(seat.Owner),archer.__uid,
            packet,seq,Environment.TickCount64+3600));
    }

    // #4976 may lose the floor or the charging reference for a single
    // tick after a leap. #27276 must never run without #27274's three
    // particles. Rebind only the actual, still-owned windup, once.
    private static bool FinishServantRail(AmazonTactic archer,OldMobSkill shot,long seq)
    {
        var actor=ServantRoomKey(archer);
        if(!servantRails.TryGetValue(actor,out var start))return false;
        servantRails.Remove(actor);
        if(start.Uid!=archer.__uid || start.Seq>=seq || start.Net!=LobbySession.NetRef ||
           start.Seat!=start.Net.LocalSeat || start.Lease!=start.Net.MobLease(start.Seat.Owner) ||
           start.Until<Environment.TickCount64 || archer.playingDeathAnim || archer.playingPotionAnim ||
           !archer.initDone || !IsSameNativeEntity(archer,shot.owner) ||
           !SameNativeMobLevel(archer._level,currentLevel))return false;
        if(archer.isChargingTargetedShoot && HasServantReticle(archer))return true;
        if(shot.chargeF>0 || !TryResolveClientExecuteTargetEntity(archer,start.Packet.TargetUserId,out var target))
            return false;
        return PrepareServantAim(archer,shot,"shoot",start.Packet,target);
    }

    private static bool HoldingServantDive(dc.en.Mob mob) =>
        mob is AmazonTactic {destroyed:false,initDone:true,life:>0,hasGravity:false,
            playingDeathAnim:false,playingPotionAnim:false} a &&
        IsClient(LobbySession.NetRef) && !HasResidentBranchPresentation(a) &&
        HasMobCooldownKey(a,2097152) && HasMobCooldownKey(a,-1738539008);

    // #7071 PC1573..1599 uses the local miss counter to pick cc vs cc2.
    // The chain-back callback lease is not permission for another windup.
    [ThreadStatic] private static OldMobSkill? servantBallCharge;

    private static bool LocalBallWindup(OldMobSkill s) =>
        s.owner is AmazonSurvival owner && s.id?.ToString() is ("cc" or "cc2") &&
        !SameOriginalSkill(servantBallCharge,s) && LobbySession.NetRef is {LocalSeat:{} seat} n &&
        IsClient(n) && IsSyncMob(owner) && TryGetMobSyncId(owner,out int id) &&
        LiveServantScene(owner,n,seat,id);

    // A real @oldprep from this actor has already passed the sequence gate.
    // #1515 must not reject it because the last local cooldown started
    // later. Restore on failure. Do not change the simulator's timers.
    private static bool BeginServantCharge(OldMobSkill skill,int? data,bool targeted)
    {
        double old=skill.coolDownF;
        if(skill.chargeF<=0 && old>0)skill.coolDownF=0;
        bool prepared=false;
        var prior=servantBallCharge;
        if(skill.owner is AmazonSurvival && skill.id?.ToString() is ("cc" or "cc2"))servantBallCharge=skill;
        try
        {
            prepared=targeted && TryExecuteClientOldSkillNativeLike(skill,data) || skill.prepare(data);
            return prepared;
        }
        finally
        {
            servantBallCharge=prior;
            if(!prepared && old>0 && skill.coolDownF==0)skill.coolDownF=old;
        }
    }
}
