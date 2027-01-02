using dc.en;
using DeadCellsMultiplayerMod.Ghost.GhostBase;
namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<int,long> lastContact=[];
    private readonly HashSet<int> silent=[];
    private long nextPulse, nextTrace;
    private string traceArea="";
    private void Contact(int peer)
    {
        if (PresenceWire.Contact(peer,Environment.TickCount64,lastContact,silent)) Logger.Information("[Together] Peer {Peer} traffic resumed",peer);
    }

    // Native animation and combat callbacks may expose the same body through
    // a new proxy. A name, slot number or reused entity uid alone is not a match.
    private static int FindGhostSlot(dc.Entity body)
    {
        for (int i=0; i<clients.Length; i++)
            if (clients[i] is {} ghost && SameNativeProxy(ghost,body)) return i;
        return -1;
    }

    internal static bool SilentGhost(dc.Entity entity, bool forCombat=false)
    {
        if (entity is not KingSkin || Instance is not {} self) return false;
        int slot=FindGhostSlot(entity);
        if(slot<0)return entity is GhostKing;
        if(clientIds[slot] is not (>=1 and <=PartyLimits.MaxPlayers))return true;
        var peer=clientIds[slot];
        // The new roster may precede the frame that removes a departing ghost.
        if(forCombat && _net is {IsHost:false,LocalSeat:{} seat} && !seat.Contains(peer))return true;
        return self.silent.Contains(peer) || _net is {IsHost:true} n &&
            (self.observedTravelLeases[peer]!=n.CombatPlayerLease(peer) || !self.lastContact.ContainsKey(peer));
    }

    private void ClearPeerPresentation(int peer)
    {
        foreach (var key in displays.Keys.Where(k=>k.Peer==peer).ToArray())
            if (displays.Remove(key,out var old)) old.Remove();
        receivedPose.Remove(peer);
        MultiplayerModUI.lifeUI.MultiplayerUI.ShowPartyHint(peer,PartyHint.Clear);
        if(peer is >=1 and <=PartyLimits.MaxPlayers)
        {
            ForgetSignal(peer);
            rescueMarkers[peer]?.Close();
            rescueMarkers[peer]=null;
            farDownSeen[peer]=0;
        }
        movement.Remove(peer);
        perkBusy.Remove(peer);
        remoteScrollBusy.Remove(peer);
    }

    private void Pulse(NetNode n)
    {
        long now=Environment.TickCount64;
        if (now<nextPulse) return;
        nextPulse=now+750;
        n.SendTogether(PresenceWire.Pulse(Area,n.id));
        if (traceArea!=Area)
        {
            traceArea=Area;
            nextTrace=0;
        }
        if (n.IsHost)
        {
            RefreshOnline(n);
            foreach (var peer in online)
            {
                // Joining and generating the first level can take longer than
                // the inactivity window. Only age a real gameplay heartbeat.
                if (peer==n.id || !lastContact.TryGetValue(peer,out var contact)) continue;
                var age=now-contact;
                if (!PresenceWire.Suspend(peer,now,contact,silent)) continue;
                Logger.Warning("[Together] Peer {Peer} silent for {Ms}ms in {Area}, suspending combat targeting",peer,age,Area);
                ClearPeerPresentation(peer);
            }
        }
        if (now<nextTrace) return;
        nextTrace=now+5000;
        Logger.Information("[Together] Tick role={Role} map={Map} tile={X},{Y} peersSilent={Silent} shots={Shots} visuals={Visuals} panel={Panel} pose={Pose}",
            n.IsHost?"host":"guest",Area,me.cx,me.cy,silent.Count,projectiles.Count,displays.Count,panel!=null,me.spr?.groupName?.ToString());
    }

    private void ForgetEntity(dc.Entity entity)
    {
        registeredShots.Remove(entity);
        var now=Environment.TickCount64;
        foreach(var prediction in pendingParries.Values)
            if (prediction.Reflected==entity) prediction.Sample(now,last:true);
        if (devices.TryGetValue(entity,out var flying) && flying.ReflectedKind>0 &&
            _net is {IsAlive:true} flightNet && !IsRemoteKingTransitionActive)
        {
            PublishVisual(flightNet,flying,entity,now);
            flying.RetainUntil=now+145;
        }
        if (devices.TryGetValue(entity,out var visual) && !KeepReflectedVisual(visual,now))
        {
            devices.Remove(entity);
            if (_net is {IsAlive:true} n && !IsRemoteKingTransitionActive) EndVisual(n,visual);
        }
        if (projectiles.Remove(entity,out var shot) && shot.Id>0)
        {
            boundShots.Remove(shot.Id);
            // Level.unregisterEntity usually runs before UpdateShots can see
            // a destroyed release. No first physics tick means no shot ever
            // appeared on the wire. Don't send an orphan end marker.
            if(DiscardPendingArrow(shot,now))return;
            // A second speculative body must never claim the same id in
            // the interval between a local detonation and the remote finish.
            if(shot.NativeFuseBurst || shot.Blast!=null)shotLedger.End(shot.Id,now);
            if (_net is {IsAlive:true,LeadsEnemyActions:true} host && !shot.Finishing && !IsRemoteKingTransitionActive)
            {
                SendShotGone(host,shot.Id,shot.NativeFuseBurst,shot.Blast,shot.AirStepped?shot.Air:null);
            }
        }
    }
}
