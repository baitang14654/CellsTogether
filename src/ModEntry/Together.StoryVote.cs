using dc;
using Math=System.Math;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly StoryBallot storyPoll=new();
    private GameCinematic? watching;
    private long watchSerial,watchNext,reportNext;
    private SceneViewer viewer;
    private long watchInstance=>viewer.Instance;
    private long votedRound=>viewer.Vote;
    private StoryBallot.Tally watchTally=>viewer.Count;
    private dc.h2d.Object? watchTip;
    private string watchCaption="";
    private double watchHold;
    private long firstWatchReport;
    private bool watchLatched;

    private void CloseWatch(NetNode? n=null)
    {
        if(watchInstance>0 && n is {IsAlive:true} && actorEpoch==viewer.Actor)
        {
            if(n.IsHost)storyPoll.Leave(1,1,watchInstance);
            else n.SendTogether(SceneWire.End(viewer.Actor,viewer.Seat,watchInstance));
        }
        watchHold=0;
        watchLatched=false;
        watching=null;
        watchNext=firstWatchReport=0;
        viewer=default;
        HideWatchTip();
    }

    private void HideWatchTip()
    {
        if(watchTip!=null)try{watchTip.remove();}catch{}
        watchTip=null;
        watchCaption="";
    }

    private DisplayStamp voteDisplay;
    private void ShowWatchTip()
    {
        if(dc.ui.HUD.Class.ME?.root?.getScene() is not {} scene)return;
        string label=(votedRound==watchTally.Round?"已同意跳过":"按 F8 或长按跳过键同意")+
            $"    {watchTally.Yes} / {watchTally.Total}";
        var display=DisplayStamp.Read(scene);
        if(!display.Valid || label==watchCaption && watchTip?.parent==scene && voteDisplay==display)return;
        HideWatchTip();
        voteDisplay=display;
        double scale=display.View.Fit(280,28);
        var panel=watchTip=HudLayout.Place(scene,display.Width*.5,display.Height*.067,scale);
        var bg=new dc.h2d.Graphics(panel);
        FillRect(bg,-140,-14,280,28,0x0A1325,.94);
        DrawDiamond(bg,-127,0,3,0xDDB470);
        DrawDiamond(bg,127,0,3,0xDDB470);
        OverlayText(panel,label,0,-9,0xFFE1AD,.57,234,true);
        watchCaption=label;
    }

    private bool VotingOn(GameCinematic? cine)=>
        viewer.Active(actorEpoch,Environment.TickCount64) && cine is {destroyed:false} &&
        SameNativeProxy(watching,cine) && !IsRemoteKingTransitionActive;

    private bool AcceptWatch()
    {
        if(!VotingOn(me?._level?.game?.curCine))return false;
        if(viewer.Agree(actorEpoch,Environment.TickCount64))
        {
            watchNext=0;
            ShowWatchTip();
        }
        return true;
    }

    private void InstallWatchInput()
    {
        InstallGiantEntrance();
        dc.Hook_GameCinematic.update+=(orig,cine)=>
        {
            bool voting=VotingOn(cine);
            bool coop=_net is {IsAlive:true,HasRemote:true} && LobbySession._inActualRun &&
                !_localFakeDead && !IsRemoteKingTransitionActive && cine is {destroyed:false} &&
                cine is not dc.cine.LevelTransition && !IsModFakeDeathCine(cine) &&
                SameNativeProxy(me?._level?.game?.curCine,cine);
            // Native update can call onSkip on frame one, before either
            // participant has advertised the scene. Block *only* that option,
            // on this local instance, while the native timeline advances.
            // Never modify Main.options, the save, or a transport animation.
            if(!voting || cine.onSkip is not {} finish)
            {
                if(!coop){orig(cine);return;}
                // Give peers one round trip to announce a simultaneous cue.
                // A solo conversation still accepts the normal held binding.
                if(firstWatchReport>0 && watchTally.Round==0 &&
                   Environment.TickCount64-firstWatchReport<1100 && SameNativeProxy(watching,cine))
                    cine.skipFrames=0;
                if(!cine.allowAutoSkipOption){orig(cine);return;}
                cine.allowAutoSkipOption=false;
                try {orig(cine);}
                finally {if(!cine.destroyed)cine.allowAutoSkipOption=true;}
                return;
            }
            // A shared vote owns the held binding, but not the story clock.
            if(cine.skipTip is {} tip){tip.remove();cine.skipTip=null;}
            cine.skipFrames=0;
            if(!typing && LobbySession.IsSkipActionHeld(me?._level?.game?.controller))
            {
                // Retain native keyboard and controller bindings. A hold
                // contributes one vote, with the same 48 ticks as the game.
                watchHold+=Math.Max(0,cine.tmod);
                if(!watchLatched && watchHold>=48)watchLatched=AcceptWatch();
            }
            else{watchHold=0;watchLatched=false;}
            cine.onSkip=null;
            try{orig(cine);}
            finally{if(!cine.destroyed && cine.onSkip==null)cine.onSkip=finish;}
        };
    }

    private CombatSeat? WatchGroup(NetNode n)
    {
        if(!n.IsHost)return n.LocalSeat;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(assignments[id] is {} seat && seat.Contains(1))return seat;
        return null;
    }

    private void AcceptWatchTally(long seat,long instance,StoryBallot.Tally tally,long now)
    {
        if(watching!=null)viewer.Receive(seat,instance,tally,now);
    }

    private void ReceiveWatch(NetNode n,int sender,string[] p,long until)
    {
        long now=SceneWire.ReceivedAt(until,Environment.TickCount64);
        if(n.IsHost)
        {
            if(sender is >=2 and <=PartyLimits.MaxPlayers && assignments[sender] is {} group)
                SceneWire.Report(storyPoll,p,actorEpoch,group,sender,n.CombatPlayerLease(sender),observedTravelLeases[sender],now);
        }
        else if(n.LocalSeat is {} current && SceneWire.ReadScore(p,actorEpoch,current,sender,out var instance,out var tally))
            AcceptWatchTally(current.Epoch,instance,tally,now);
    }

    private void PublishWatch(NetNode n,long now)
    {
        if(!n.IsHost || now<reportNext)return;
        reportNext=now+180;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)storyPoll.Disconnect(id,n.CombatPlayerLease(id));
        int seen=0;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
        {
            if((seen&(1<<peer))!=0 || assignments[peer] is not {Count:>=2} group)continue;
            seen|=group.Mask;
            var count=storyPoll.Count(group,now);
            if(count.Round==0)continue;
            for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            {
                if(!group.Contains(id))continue;
                long instance=storyPoll.Instance(id);
                if(id==1)AcceptWatchTally(group.Epoch,instance,count,now);
                else n.SendTogetherTo(id,SceneWire.Score(actorEpoch,group.Epoch,instance,count));
            }
        }
    }

    private void TickWatch(NetNode n,GameCinematic? cine,long now)
    {
        if(n.HasRemote && actorEpoch>0 && !_localFakeDead && cine is {destroyed:false,onSkip:not null} &&
           StoryBallot.Supported(SkipKey(cine)) && CanShareSkip(cine) && WatchGroup(n) is {Count:>=2} group &&
           group.Contains(n.id) && group.World.SameGrid(CurrentNativeWorld(me?._level)))
        {
            if(!SameNativeProxy(watching,cine) || viewer.Actor!=actorEpoch || group.Epoch!=viewer.Seat)
            {
                CloseWatch(n);
                watching=cine;
                viewer=new(actorEpoch,group.Epoch,++watchSerial);
                firstWatchReport=now;
            }
            if(now>=watchNext)
            {
                watchNext=now+320;
                if(n.IsHost)storyPoll.Observe(group,1,1,SkipKey(cine),watchInstance,votedRound,now);
                else n.SendTogether(SceneWire.View(viewer.Actor,viewer.Seat,watchInstance,SkipKey(cine),votedRound));
            }
        }
        else if(watchInstance>0)CloseWatch(n);
        PublishWatch(n,now);
        if(!VotingOn(cine)){if(watchTip!=null)HideWatchTip();return;}
        if(!viewer.MayFinish(actorEpoch,now) || cine!.onSkip is not {} conclude)
        {
            ShowWatchTip();
            return;
        }
        // This is the local game's existing safe skip callback. Do not
        // run an arbitrary queue to completion or create a missing scene.
        Logger.Information("[Relay] Shared skip {Name} votes={Count}",SkipKey(cine),watchTally.Total);
        CloseWatch(n);
        conclude.Invoke();
        if(!cine.destroyed)cine.destroy();
    }
}
