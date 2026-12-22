using dc;
using dc.pr;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private sealed class HostContinueHandoff(NetNode net,int slot,string root,long started)
    {
        internal readonly NetNode Net=net;
        internal readonly int Slot=slot;
        internal readonly string Root=root;
        internal readonly long Started=started;
        internal bool Retried,EnteredNative,MissingUser;
    }
    private static HostContinueHandoff? hostContinueHandoff;
    private static NetNode? watchedClientContinue;
    private static long clientContinueSince;
    private static bool clientContinueWaitingTooLong;

    private static void NoteHostContinueDispatch()
    {
        if(NetRef is {IsAlive:true,IsHost:true} n)
            hostContinueHandoff=new(n,ResolveSaveSlotNumber(null),GetSaveRootPath(),Environment.TickCount64);
    }

    internal static void ObserveHostContinueNativeLoad(bool? result)
    {
        if(hostContinueHandoff is not {} h || h.Net!=NetRef ||
           h.Slot!=ResolveSaveSlotNumber(null) || h.Root!=GetSaveRootPath())return;
        h.EnteredNative=true;
        h.MissingUser=result==false;
        if(result.HasValue)_log?.Information("[NetMod][Continue] Native host selected slot={Slot} built={Built}",h.Slot,result.Value);
    }

    private static string? WaitingContinueHint=>clientContinueWaitingTooLong && watchedClientContinue==NetRef?
        "还没收到房主已加载的地图。请让房主确认联机存档后重新点继续；不会改读你的本地存档。":null;

    private static void TickContinueHandoff()
    {
        long now=Environment.TickCount64;
        if(hostContinueHandoff is {} h)
        {
            if(_role!=NetRole.Host || NetRef!=h.Net || !h.Net.IsAlive || _inActualRun ||
               h.Slot!=ResolveSaveSlotNumber(null) || h.Root!=GetSaveRootPath())
                hostContinueHandoff=null;
            else if(GetTitleScreen() is {} title && Main.Class.ME is {} main)
            {
                if(h.MissingUser || now-h.Started>28500)
                {
                    hostContinueHandoff=null;
                    ClearContinueLaunchGuard();
                    ModEntry.CancelResume();
                    _log?.Warning("[NetMod][Continue] Native host did not open selected slot {Slot}; did not substitute another save",h.Slot);
                    if(!main.isLoading)
                        ShowConnectionErrorPopup(title,"联机继续未启动","房主所选联机档尚未载入。没有读取其他槽，请确认档位后再点继续。",()=>ShowHostStatusMenu(title));
                }
                else if(!h.EnteredNative && !h.Retried && now-h.Started>=4600 && !main.isLoading &&
                    (Game.Class.ME==null || Game.Class.ME.destroyed))
                {
                    // A title rebuild can discard the native fade/launch callback. Retry
                    // only a dispatch the game never entered, with the same exact pinned slot.
                    h.Retried=true;
                    _log?.Information("[NetMod][Continue] Re-dispatching unentered native LoadSave for selected slot {Slot}",h.Slot);
                    main.launchGame(new LaunchMode.LoadSave(),null,0.8);
                }
            }
        }
        bool waiting=_role==NetRole.Client && !_inActualRun && NetRef is {IsAlive:true} &&
            _genArrived && RunLaunchCoordinator.GetPendingLaunchIntent().Action==PendingLaunchAction.LoadSave &&
            MatchingRunningWorld() is not {CanBootstrap:true};
        if(!waiting || watchedClientContinue!=NetRef)
        {
            bool refresh=clientContinueWaitingTooLong;
            watchedClientContinue=NetRef;
            clientContinueSince=waiting?now:0;
            clientContinueWaitingTooLong=false;
            if(refresh)RequestLobbyMenuRefresh();
            return;
        }
        if(clientContinueSince==0)clientContinueSince=now;
        if(!clientContinueWaitingTooLong && now-clientContinueSince>=26000)
        {
            clientContinueWaitingTooLong=true;
            _log?.Warning("[NetMod][Continue] Client remains safely in lobby: authoritative loaded world not ready");
            RequestLobbyMenuRefresh();
        }
    }
}
