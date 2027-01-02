using System;
using System.Globalization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<string,double> guestClocks=new(StringComparer.Ordinal);
    private readonly Dictionary<string,string> guestCooldowns=new(StringComparer.Ordinal);
    private string? lastClockSkills;
    private double lastClockUpload=-1;
    private long nextClockAt,nextClockSave;
    private bool dirtyClocks;

    // Main.update #5656 asks #682 before adding tmod. Do not try to undo a
    // running frame after timed doors, malaise or skill saves have seen it.
    private bool PersonalPause => _net is {IsAlive:true} && LobbySession._inActualRun &&
        (RoomEndingActive || _localFakeDead || _fakeDeathFlowInProgress || LocalMenuOpen || UsingCollector || ChoosingPerk ||
         activeForge is {destroyed:false} || IsRemoteKingTransitionActive || ResumingLevel ||
         IsRecoveryBarrierBlocking(_net) || IsJoinPlacementPending(_net));

    private void InstallIndividualTime()
    {
        dc.pr.Hook_Game.isGameTimeRunning+=(orig,g)=>
        {
            if(PersonalPause && SameNativeProxy(g,me?._level?.game))return false;
            return orig(g);
        };
        // #1527 uses this multiplier only for countdown, leaving other actors and attacks live.
        dc.tool.skill.Hook_OldSkill.getCooldownSpeed+=(orig,skill)=>
            skill.owner is dc.en.Hero owner && SameNativeProxy(owner,me) &&
            (PersonalPause || IsPersonalStory(owner._level?.game?.curCine)) ? 0.0 : orig(skill);
    }

    private bool PauseOwnMap(dc.pr.Level level)
    {
        if(!LocalMenuOpen || _localFakeDead || _net is not {IsAlive:true} n ||
           !SameNativeProxy(level,level.game?.curLevel) || !MayMergeNativeWorld(n))return false;
        long now=Environment.TickCount64;
        int members=1<<n.id,menus=0,down=0;
        var here=CurrentNativeWorld(level);
        if(!here.IsValid)return false;
        if(n.IsHost)
        {
            for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            {
                if(n.CombatPlayerLease(id)<=0)continue;
                if(!worldPeerWitnesses.TryGetValue(id,out var w) || now-w.At>3200 || w.World.Run!=here.Run)return false;
                if(!w.World.SameGrid(here))continue;
                members|=1<<id;
                if(w.Activity.HasFlag(PlayerActivity.Menu))menus|=1<<id;
                if(w.Activity.HasFlag(PlayerActivity.Downed))down|=1<<id;
            }
        }
        else
        {
            if(n.LocalSeat is not {} seat || now-lastSeatAt>3200 || !seat.World.SameGrid(here))return false;
            members=seat.Mask;
            menus=seatMenus;
            foreach(int id in _remoteDowned.Keys)if(id is >=1 and <=PartyLimits.MaxPlayers)down|=1<<id;
        }
        return TogetherRules.PauseOnlyMap(LocalMenuOpen,level.game?.curCine is {destroyed:false},
            !IsRemoteKingTransitionActive,n.id,members,menus,down);
    }

    private void RestorePersonalClock(PersonalRun? saved)
    {
        if(me?._level?.game?.data is not {} data)return;
        // Fresh mid-run participants start at zero. Legacy profiles retain
        // their native continue value. Only a personal restore may rebase it.
        double next=saved?.ResumeSeconds ?? (saved==null?0:data.gameTimeS);
        if(!PresenceWire.ValidTime(next))return;
        double prior=data.gameTimeS;
        data.gameTimeS=next;
        if(double.IsFinite(prior) && Math.Abs(next-prior)>.0001)ShiftSavedSkillCooldownsByDelta(next-prior);
        // Native #4591 stores absolute deadlines under the old item permanentId.
        // Re-key only the skills still in the saved slots. #4592 supplies the
        // correct frame rate and invokes the native onSetCooldown callback.
        if(saved?.ResumeCooldowns==null||!ActiveCooldown.Read(saved.ResumeCooldowns,out var skills)||
           me.activeSkillsManager is not {savedCooldowns:{} deadlines} manager||me.inventory is not {} gear)return;
        bool applied=false;
        foreach(var row in skills)
        {
            if(row.Slot>=gear.nbActives||gear.getActiveOn(row.Slot) is not {} item||
               !row.Matches(row.Slot,Kind(item),item.getRawItemLevel())||manager.getOldSkill(item)==null)continue;
            deadlines.set(item.permanentId,next+row.Milliseconds/1000.0);
            applied=true;
        }
        if(applied)manager.restoreItemCooldowns();
    }

    private string? CurrentSkillClocks()
    {
        if(me?.activeSkillsManager is not {} manager||me.inventory is not {} gear)return null;
        List<string>? rows=null;
        for(int slot=0;slot<gear.nbActives&&slot<8;slot++)
        {
            if(gear.getActiveOn(slot) is not {} item||manager.getOldSkill(item) is not {coolDownF:>0} skill)continue;
            var key=Kind(item);
            if(!PersonalProfile.Resource(key))continue;
            double ms=skill.framesToSec(skill.coolDownF)*1000;
            if(ms is not (>0 and <=3600000))continue;
            (rows??=[]).Add(new ActiveCooldown(slot,key,item.getRawItemLevel(),(int)Math.Ceiling(ms)).Wire);
        }
        return rows==null?null:string.Join(';',rows);
    }

    private void FlushPersonalClocks()
    {
        if(dirtyClocks && personalNet is {IsHost:true} && personalRoomSeed>0 &&
           personalRoomSlot==LobbySession.ResolveSaveSlotNumber(null) && StoreWorldPickups(null))dirtyClocks=false;
    }

    private void TickGameTimeSync(NetNode n)
    {
        if(personalNet!=n || actorEpoch<=0 || !LobbySession._inActualRun)return;
        long now=Environment.TickCount64;
        if(n.IsHost)
        {
            if(now>=nextClockSave && dirtyClocks && !IsRemoteKingTransitionActive && pendingFreshPersonalNet==null)
            {
                nextClockSave=now+30000;
                FlushPersonalClocks();
            }
            return;
        }
        if(!personalRestored || now<nextClockAt || me?._level?.game?.data is not {} data)return;
        double elapsed=data.gameTimeS;
        nextClockAt=now+500;
        if(!PresenceWire.ValidTime(elapsed)||elapsed<lastClockUpload)return;
        var skills=CurrentSkillClocks();
        if(elapsed==lastClockUpload&&skills==lastClockSkills)return;
        lastClockUpload=elapsed;
        lastClockSkills=skills;
        n.SendTogether(PresenceWire.Clock(actorEpoch,elapsed,skills));
    }

    private bool ReceiveGameTimeSync(NetNode n,int sender,string[] p)
    {
        if(p[0]!="gtime")return false;
        if(n==personalNet && PresenceWire.Time(p,n.IsHost,sender,actorEpoch,out double elapsed) &&
           personalPeers.TryGetValue(sender,out var peer) && peer.Lease>0 && n.CombatPlayerLease(sender)==peer.Lease &&
           (guestClocks.Count<64 || guestClocks.ContainsKey(peer.Key)) && elapsed>=guestClocks.GetValueOrDefault(peer.Key))
        {
            guestClocks[peer.Key]=elapsed;
            if(p.Length==4)guestCooldowns[peer.Key]=p[3];
            else guestCooldowns.Remove(peer.Key);
            dirtyClocks=true;
        }
        return true;
    }

    private void ShiftSavedSkillCooldownsByDelta(double deltaS)
    {
        try
        {
            var saved = me?.activeSkillsManager?.savedCooldowns;
            if (saved == null)
                return;

            var keys = saved.keys();
            if (keys == null)
                return;

            var updates = new List<(int Key, double Value)>();
            while (keys.hasNext())
            {
                var k = keys.next();
                var raw = saved.get(k);
                if (raw is double d && double.IsFinite(d))
                {
                    updates.Add((k, Math.Max(0.0, d + deltaS)));
                }
                else if (raw != null)
                {
                    try
                    {
                        var parsed = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                        if (double.IsFinite(parsed))
                            updates.Add((k, Math.Max(0.0, parsed + deltaS)));
                    }
                    catch
                    {
                    }
                }
            }

            for (var i = 0; i < updates.Count; i++)
                saved.set(updates[i].Key, updates[i].Value);
        }
        catch
        {
        }
    }
}
