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
        if (peer is <1 or >4) return;
        lastContact[peer]=Environment.TickCount64;
        if (silent.Remove(peer)) Logger.Information("[Together] Peer {Peer} traffic resumed",peer);
    }

    internal static bool SilentGhost(dc.Entity entity)
    {
        if (entity is not GhostKing ghost || Instance is not {} self) return false;
        int slot=Array.IndexOf(clients,ghost);
        return slot<0 || clientIds[slot]<=0 || self.silent.Contains(clientIds[slot]);
    }

    private void Pulse(NetNode n)
    {
        long now=Environment.TickCount64;
        if (now<nextPulse) return;
        nextPulse=now+750;
        n.SendTogether($"pulse|{Area}|{n.id}");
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
                if (peer==n.id || lastContact.TryAdd(peer,now)) continue;
                var age=now-lastContact[peer];
                if (age<6000 || !silent.Add(peer)) continue;
                Logger.Warning("[Together] Peer {Peer} silent for {Ms}ms in {Area}, suspending combat targeting",peer,age,Area);
                foreach (var key in displays.Keys.Where(k=>k.Peer==peer).ToArray())
                    if (displays.Remove(key,out var old)) old.Image?.remove();
                movement.Remove(peer);
                perkBusy.Remove(peer);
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
            if (_net is {IsAlive:true,IsHost:true} host && !IsRemoteKingTransitionActive)
            {
                SendShotGone(host,shot.Id,shot.NativeGrenadeBurst);
            }
        }
    }
}
