using dc.tool.mainSkills;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly TeamStatus?[] cards = new TeamStatus?[PartyLimits.Slots];
    private readonly long[] cardSeen = new long[PartyLimits.Slots];
    private readonly long[] cardRelayAfter = new long[PartyLimits.Slots];
    private readonly RescuePayment rescuePayment = new();
    private RescueTicket? lastRescue;
    private long nextTeamUpdate, nextTeamSend, confirmedDamage;
    private int rescues, gifts;
    private TeamStatus? lastCard;

    private void ResetTeamRun()
    {
        Array.Clear(cards);
        Array.Clear(cardSeen);
        Array.Clear(cardRelayAfter);
        ResetFriendlyFire();
        ResetBossFocus();
        ResetDeathCast();
        ResetDeathSickles();
        DropDrain(false);
        DropQueenHand(false);
        queenVisit=null;
        ResetTeamStrikes();
        rescuePayment.Reset();
        if (_net is {} net) net.PendingRescue = null;
        ResetSoloRescue();
        ResetGuidance();
        lastCard = null;
        lastRescue = null;
        nextTeamUpdate = nextTeamSend = confirmedDamage = rescues = gifts = 0;
    }

    private TeamStatus? RecentCard(int peer, long now) =>
        peer is >=1 and <=PartyLimits.MaxPlayers && now - cardSeen[peer] < 5200 ? cards[peer] : null;

    internal static bool MenuIndicator(int peer) =>
        Instance is {} inst && (inst.IsInMenu(peer) ||
        inst.RecentCard(peer,Environment.TickCount64)?.Activity.HasFlag(PlayerActivity.Menu)==true);

    // The activity bit remains authoritative for protection. A fresh body frame
    // only identifies the reason shown on an already busy teammate's plate.
    internal static string MenuLabel(int peer) =>
        Instance is {} inst && inst.displays.TryGetValue((peer,0),out var body) && body.InStory &&
        Environment.TickCount64-body.Updated is >=0 and <=750 && body.Scope==inst.CurrentWorldScope
            ? "剧情中" : "菜单中";

    internal static bool DownIndicator(int peer) =>
        Instance?.RecentCard(peer,Environment.TickCount64)?.Down > 0 || IsRemotePlayerDowned(peer);

    internal void CountDamage(NetNode n, int before, int after)
    {
        if (n == _net && n.IsAlive && LobbySession._inActualRun && before > 0 && after < before)
            confirmedDamage = TeamStatus.AddDamage(confirmedDamage, before, after);
    }

    private void TickTeamStatus(NetNode n, long now)
    {
        if (n.id is <1 or >PartyLimits.MaxPlayers || me is not {destroyed:false, _level.game.data.gameSeed:>0} hero) return;
        long down = _localFakeDead ? _localFakeDeadStartedTicks : 0;
        var activity = LocalActivity(n);
        if (now < nextTeamUpdate && lastCard?.Down == down && lastCard?.Activity == activity) return;
        nextTeamUpdate = now + 450;
        int flasks = -1;
        try
        {
            if (hero.mainSkillsManager?.getMainSkill(Heal.Class) is Heal heal)
                flasks = Math.Clamp(heal.get_healings(), 0, 99);
        }
        catch { } // The inventory may be changing during a level transition.
        var card = new TeamStatus(n.id, hero._level.game.data.gameSeed, activity, down,
            Math.Clamp(hero.curseCounter, 0, 9999), flasks, rescues, confirmedDamage, gifts);
        if (card == lastCard && now < nextTeamSend) return;
        if(lastCard?.Down>0 && down==0)MultiplayerUI.ShowPartyHint(n.id,PartyHint.Up);
        lastCard = card;
        nextTeamSend = now + 2000;
        n.SendTogether(card.Encode());
    }

    private void ReceiveTeamStatus(NetNode n, int sender, string[] p)
    {
        int run = me?._level?.game?.data?.gameSeed ?? 0;
        if (TeamStatus.Parse(p, n.IsHost, sender, run) is not {} card ||
            card.Player == n.id || n.IsHost && n.CombatPlayerLease(sender) == 0) return;
        long now = Environment.TickCount64;
        int peer = card.Player;
        bool edge = cards[peer]?.Down != card.Down || cards[peer]?.Activity != card.Activity;
        if (n.IsHost && !edge && now < cardRelayAfter[peer]) return;
        if (cards[peer]?.Down!=card.Down && (cards[peer]?.Down>0 || card.Down>0))
            ForgetManualRescue(peer);
        if (cards[peer]?.Down>0 && card.Down==0)
            MultiplayerUI.ShowPartyHint(peer,PartyHint.Up);
        ReceiveLifeSound(n,card,now);
        if (card.Down > 0 && n.PendingRescue is {} rescue &&
            peer == rescue.Ticket.Target && card.Down != rescue.Ticket.Down) DiscardRescue(n);
        cards[peer] = card;
        cardSeen[peer] = now;
        if (n.IsHost)
        {
            cardRelayAfter[peer] = now + 180;
            n.SendTogether(card.Encode());
        }
    }

    private CombatSeat? RescueGroup(NetNode n, int other)
    {
        if (other is <1 or >PartyLimits.MaxPlayers || n.id == other || !MayMergeNativeWorld(n) ||
            IsRecoveryBarrierBlocking(n)) return null;
        var group = n.IsHost ? assignments[other] : n.LocalSeat;
        if (group == null || !group.Contains(n.id) || !group.Contains(other) ||
            !group.World.SameGrid(CurrentNativeWorld(me?._level))) return null;
        if (!n.IsHost && Environment.TickCount64 - lastSeatAt > 3200) return null;
        if (n.IsHost && !ConfirmedSeatMember(n, group, other)) return null;
        return group;
    }

    private bool ConfirmedSeatMember(NetNode n, CombatSeat group, int peer) =>
        peer is >=2 and <=PartyLimits.MaxPlayers && assignments[peer] == group && observedTravelLeases[peer] != 0 &&
        n.CombatPlayerLease(peer) == observedTravelLeases[peer] &&
        worldPeerWitnesses.TryGetValue(peer, out var frame) && frame.World.SameGrid(group.World) &&
        Environment.TickCount64 - frame.At < 3200;

    private void SendRescue(NetNode n, RescueTicket ticket, RescueStep step)
    {
        int to = step == RescueStep.Ask ? ticket.Target : ticket.Helper;
        if (n.IsHost) n.SendTogetherTo(to, ticket.Encode(step));
        else n.SendTogether(ticket.Encode(step));
    }

    private bool RequestRescue(NetNode n, int target, int cost, out string? status)
    {
        status = null;
        long now = Environment.TickCount64;
        if (_localFakeDead || _reviveOnArrival || LocalMenuOpen || rescuePayment.Busy(now) ||
            n.PendingRescue is {Confirmed:true} approved && approved.Active(now)) return false;
        long lease = n.CombatPlayerLease(n.IsHost ? target : 1);
        if (lease <= 0 || personalNet != n || actorEpoch <= 0 || pendingFreshPersonalNet == n ||
            me is not {destroyed:false, _level:{destroyed:false} level} hero ||
            RecentCard(target, now) is not {Down:>0} card ||
            RescueGroup(n, target) is not {} group || group.World.Run != card.Run)
        {
            status = "等待确认队友所在区域，请靠近后重试。";
            return false;
        }
        var ticket = new RescueTicket(n.id, target, card.Run, group.Epoch, card.Down,
            System.Diagnostics.Stopwatch.GetTimestamp());
        if (!rescuePayment.Begin(ticket, cost, now)) return false;
        n.PendingRescue = new(n, ticket, now, lease, actorEpoch, group, hero.HashlinkPointer, level.HashlinkPointer);
        SendRescue(n, ticket, RescueStep.Ask);
#if TOGETHER_QA
        QaGuideHold(n,ticket,cost);
#endif
        return true;
    }

    private void DiscardRescue(NetNode n)
    {
        n.PendingRescue = null;
        rescuePayment.Reset();
    }

    // Process after the normal mailbox, world witness and seat refresh. A stalled
    // frame may dequeue Up before the witness that restores the original group.
    private void TickRescueReceipt(NetNode n, long now, RescueReceipt.HostSnapshot aidRoster=default)
    {
        if (n.PendingRescue is not {} receipt) return;
        var ticket = receipt.Ticket;
        var seat = n.IsHost ? assignments[ticket.Target] : n.LocalSeat;
        if(n.IsHost)
        {
            var current=seat;
            seat=receipt.HostReceiptSeat(aidRoster,current,now);
            // Only the original pair in a freshly verified host group can
            // bridge this change. SameScope still checks the old seat by
            // identity and the victim's original connection.
            if(seat!=null && !ReferenceEquals(current,seat) &&
               !ReferenceEquals(RescueGroup(n,ticket.Target),current))seat=null;
        }
        if (n != _net || !n.IsAlive || !LobbySession._inActualRun || !receipt.Active(now) ||
            personalNet != n || pendingFreshPersonalNet == n || IsRecoveryBarrierBlocking(n) ||
            !MayMergeNativeWorld(n) || IsRemoteKingTransitionActive || _reviveOnArrival ||
            me is not {destroyed:false, _level:{destroyed:false} level} hero ||
            level.game?.data?.gameSeed != ticket.Run ||
            !receipt.SameScope(n, n.id, n.CombatPlayerLease(receipt.Source), actorEpoch, seat,
                               hero.HashlinkPointer, level.HashlinkPointer, _localFakeDead))
        {
            DiscardRescue(n);
            return;
        }
        if (!receipt.Confirmed || RescueGroup(n, ticket.Target) == null) return;
        n.PendingRescue = null;
        if (!rescuePayment.Complete(ticket, RescueStep.Up, receipt.At, out int due)) return;
        rescues = Math.Min(9999, rescues + 1);
        nextTeamUpdate = 0;
        // A hit during the round trip may have reduced our life. Sending a
        // rescue must never undo that hit, kill us, or revive a downed hero.
        if (_localFakeDead || hero.life <= 0) return;
        MultiplayerUI.ShowPartyHint(ticket.Target,PartyHint.Up);
        int before = hero.life;
        hero.life = Math.Max(1, before - due);
        try { hero.setLifeAndRally(hero.life, 0); hero.updateLifeBar(); } catch { }
        MultiplayerUI.PushSystemMessage($"已救起队友，消耗 {before - hero.life} 生命值。", 4, 1);
#if TOGETHER_QA
        if(QaChainArena)CirLog("death-paid",new {down=ticket.Down,request=ticket.Request,due,before,after=hero.life});
#endif
        Logger.Information("[Relay] Rescue accepted target={Target} HP={Before}->{After}",ticket.Target,before,hero.life);
    }

    private bool ReceiveBloodRevive(NetNode n, int sender, string[] p, string body)
    {
        if (p[0] != "aid") return false;
        if (!RescueTicket.TryRead(p, n.IsHost, sender, n.id, out var step, out var ticket) ||
            !LobbySession._inActualRun || me is not {destroyed:false} hero ||
            hero._level?.game?.data?.gameSeed != ticket.Run) return true;
        int to = step == RescueStep.Ask ? ticket.Target : ticket.Helper;
        if (n.IsHost && to != n.id)
        {
            // Guests can rescue each other even when the host is on another level.
            if (assignments[sender] is {} seat && ticket.InGroup(seat) &&
                ConfirmedSeatMember(n, seat, sender) && ConfirmedSeatMember(n, seat, to))
                SendRescue(n, ticket, step);
            return true;
        }
        if (step != RescueStep.Ask)
        {
#if TOGETHER_QA
            QaGuideReply(n,ticket,step);
#endif
            if (n.PendingRescue is not {} receipt || receipt.Ticket != ticket || receipt.Confirmed) return true;
            long now = Environment.TickCount64;
            if (step == RescueStep.Up)
                receipt.Confirm(ticket, sender, body, now);
            else
            {
                n.PendingRescue = null;
                if (rescuePayment.Complete(ticket, step, now, out _))
                    MultiplayerUI.PushSystemMessage("队友已经起身或离开救援范围，未扣血。", 3, 1);
            }
            return true;
        }
        if (ticket == lastRescue)
        {
            SendRescue(n, ticket, RescueStep.Up);
            return true;
        }
        if (!_localFakeDead || _reviveOnArrival || _allDownedRestartQueued ||
            ticket.Down != _localFakeDeadStartedTicks ||
            !ticket.InGroup(RescueGroup(n, ticket.Helper)) ||
            !IsReviverPositionValidForLocalCorpse(n, ticket.Helper))
        {
            SendRescue(n, ticket, RescueStep.Cancel);
            return true;
        }
        ReviveLocalPlayer(n);
        if (!_localFakeDead && hero.life > 0)
        {
            lastRescue = ticket;
            SendRescue(n, ticket, RescueStep.Up);
            var name = TogetherRules.Clean(ResolveRemotePlayerDisplayName(n, ticket.Helper), 14);
            MultiplayerUI.PushSystemMessage($"{(name.Length == 0 ? "队友" : name)} 救起了你！", 4, 1);
        }
        else SendRescue(n, ticket, RescueStep.Cancel);
        return true;
    }
}
