using HaxeProxy.Runtime;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private sealed class MarkerView(SignalMarker signal,long down=0,int distance=0)
    {
        internal readonly SignalMarker Signal=signal;
        internal readonly long Down=down;
        internal readonly int Distance=distance;
        internal dc.h2d.Object? Plate,Pointer;
        internal dc.h2d.col.Point? Origin;
        internal DisplayStamp Display;

        internal void Close()
        {
            try {Plate?.remove();} catch { }
            Plate=Pointer=null;
            Origin=null;
        }

        internal void Build(dc.h2d.Object root)
        {
            Close();
            int color=Down>0 ? 0xFF9389 : SignalMarker.Tint(Signal.Signal);
            Plate=new dc.h2d.Object(root);
            Origin=new dc.h2d.col.Point(Ref<double>.Null,Ref<double>.Null);
            var bg=new dc.h2d.Graphics(Plate);
            FillRect(bg,-43,-12,86,24,0x070A12,.94);
            FillRect(bg,-41,-10,82,20,0x151E30,.96);
            FillRect(bg,-41,-10,3,20,color,1);
            if(Down>0)
            {
                FillRect(bg,-35,-1,8,2,color,1);
                FillRect(bg,-32,-4,2,8,color,1);
                OverlayText(Plate,$"P{Signal.Player}",-14,-10,color,.48,21,true);
                OverlayText(Plate,$"{Distance}格",19,-10,0xFFECD2,.49,37,true);
            }
            else
            {
                OverlayText(Plate,$"P{Signal.Player}",-22,-11,color,.50,24,true);
                OverlayText(Plate,Signal.Signal.Label(),14,-12,0xFFECD2,.55,45,true);
            }
            var tip=new dc.h2d.Graphics(Plate);
            Pointer=tip;
            for(int i=0;i<4;i++)
                FillRect(tip,-6+1.5*i,2*i,12-3*i,2,color,1);
        }
    }

    private readonly MarkerView?[] signalMarkers=new MarkerView?[PartyLimits.Slots];

    private void ClearSignalMarkers()
    {
        ClearRescueMarkers();
        foreach(var item in signalMarkers)item?.Close();
        Array.Clear(signalMarkers);
    }

    private void ForgetSignal(int peer)
    {
        signalMarkers[peer]?.Close();
        signalMarkers[peer]=null;
    }

    private void ForgetManualRescue(int peer)
    {
        if(signalMarkers[peer] is {Signal.Signal:QuickSignal.Rescue})ForgetSignal(peer);
    }

    private void MarkRally(NetNode n,int player,QuickSignal signal,Location place,bool rescueCall)
    {
        try
        {
            if(RescueGroup(n,player) is not {} group || group.World.Map!=place.Map ||
               group.World.Branch!=place.Branch || actorEpoch<=0 || !JoinReturnPoint.ValidCell(place.X,place.Y))return;
            long now=Environment.TickCount64;
            // A downed sender already has an anchor-bound pointer. Do not
            // keep a second positional arrow to resurface after the revive.
            signalMarkers[player]=rescueCall?null:
                new MarkerView(new SignalMarker(player,signal,actorEpoch,group.Epoch,place.X,place.Y,now));
            // The validated rally already arrived. Never echo a new network
            // packet or play this sound in unrelated rooms.
            if(!LocalMenuOpen && AllowPartyMix(me._level) && pendingSounds.Count<20)
            {
                int pitch=signal switch {QuickSignal.Danger=>124,QuickSignal.Rescue=>113,QuickSignal.Wait=>86,_=>100};
                var cue=new PartySound(actorEpoch,group.Epoch,player,int.MaxValue-++localCueSerial,
                    "erune_ping",place.X*24+12,place.Y*24+6,55,pitch);
                if(cue.Valid(group,actorEpoch,player))pendingSounds.Enqueue((cue,now));
            }
        }
        catch(Exception error){WarnPartyAudio(error);}
    }

    private void TickSignalMarkers(NetNode n)
    {
        try
        {
            long now=Environment.TickCount64;
            UpdateRescuePointers(n,now);
            if(nextRescueScan==0 && signalMarkers[1]==null && signalMarkers[2]==null &&
               signalMarkers[3]==null && signalMarkers[4]==null)return;
            var group=ListeningGroup(n,now);
            if(group==null || me?._level is not {destroyed:false,scroller:not null} level ||
               dc.ui.HUD.Class.ME?.root is not {} hud || hud.getScene() is not {} scene)
            {ClearSignalMarkers();return;}
            var display=DisplayStamp.Read(scene);
            if(!display.Valid)return;
            double scale=display.View.Scale;
            Span<SignalPlacement> placed=stackalloc SignalPlacement[PartyLimits.MaxGuests];
            Span<PlayerLabelBounds> labels=stackalloc PlayerLabelBounds[PartyLimits.MaxPlayers];
            int labelCount=0;
            foreach(var b in GhostHero.LabelBounds)
                labels[labelCount++]=new(level.toGlobalX((int)Math.Floor(b.Left)),level.toGlobalY((int)Math.Floor(b.Top)),
                    level.toGlobalX((int)Math.Ceiling(b.Right)),level.toGlobalY((int)Math.Ceiling(b.Bottom)));
            int count=0;
            for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            {
                var item=rescueMarkers[id] ?? signalMarkers[id];
                if(item==null)continue;
                var mark=item.Signal;
                bool body=item.Down>0;
                if(body)signalMarkers[id]?.Close();
                if(body ? mark.Room!=actorEpoch || mark.Seat!=group.Epoch || !group.Contains(id) ||
                           RecentCard(id,now)?.Down!=item.Down || !_remoteDowned.ContainsKey(id)
                        : !mark.Visible(actorEpoch,group,n.id,now))
                {
                    item.Close();
                    if(body)rescueMarkers[id]=null;else signalMarkers[id]=null;
                    continue;
                }
                if(LocalMenuOpen || typing || wheel!=null || !AllowPartyMix(level) ||
                   SignalPlacement.Fit(display.Width,display.Height,scale,level.toGlobalX(mark.X*24+12),
                       level.toGlobalY(mark.Y*24-25),placed[..count],labels[..labelCount]) is not {} pos)
                {item.Close();continue;}
                if(item.Plate?.parent!=hud || item.Display!=display){item.Build(hud);item.Display=display;}
                placed[count++]=pos;
                var origin=item.Origin!;
                origin.x=display.Left+pos.X;origin.y=display.Top+pos.Y;
                hud.globalToLocal(origin);
                var plate=item.Plate!;
                double nextX=Math.Round(origin.x),nextY=Math.Round(origin.y);
                // Field writes through the proxy skip Heaps' setters. Reuse a
                // plate at the same distance, but refresh its world transform
                // after moving the camera (including a spectate switch).
                if(plate.x!=nextX || plate.y!=nextY || plate.scaleX!=scale || plate.scaleY!=scale)
                {
                    plate.x=nextX;plate.y=nextY;
                    plate.scaleX=plate.scaleY=scale;
                    plate.posChanged=true;
                }
                plate.alpha=body?1:Math.Clamp((SignalMarker.Lifetime-(now-mark.Seen))/450d,0,1);
                var pointer=item.Pointer!;
                double x=-Math.Sin(pos.Angle),y=Math.Cos(pos.Angle);
                double radius=1/Math.Max(Math.Abs(x)/45d,Math.Abs(y)/14d);
                // At the screen edge the plate can stay fixed while its tip turns.
                if(pointer.x!=x*radius || pointer.y!=y*radius || pointer.rotation!=pos.Angle)
                {
                    pointer.x=x*radius;pointer.y=y*radius;pointer.rotation=pos.Angle;
                    pointer.posChanged=true;
                }
            }
        }
        catch(Exception error)
        {
            ClearSignalMarkers();
            Logger.Warning(error,"[Relay] Could not display a party signal");
        }
        finally
        {
            // A fallback must survive a missing HUD, expired seat, failed render
            // or an occluded marker. Never show two arrows to the same body.
            foreach (var (peer,cine) in _remoteDownedCines)
                if (peer is >= 1 and <= PartyLimits.MaxPlayers)
                    cine.SetRescuePlateVisible(rescueMarkers[peer]?.Plate is {parent:not null,visible:true,alpha:>0});
        }
    }
}
