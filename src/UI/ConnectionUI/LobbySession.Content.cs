using System.Linq.Expressions;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static int installedContent;
    internal static int InstalledContentMask=>Volatile.Read(ref installedContent);

    internal static void RefreshContent()
    {
        int mask=0;
        var apps=RoomDlc.Apps;
        for(int i=0;i<apps.Length;i++)
            if(Steamworks.SteamApps.BIsDlcInstalled(new Steamworks.AppId_t((uint)apps[i])))mask|=1<<i;
#if TOGETHER_QA
        if(RoomDlc.Parse(Environment.GetEnvironmentVariable("QA_DLC_LIMIT")??"",out int limit))mask&=limit;
#endif
        Volatile.Write(ref installedContent,mask);
    }

    internal static int NativeWorldContentMask()=>
        NetRef is {IsAlive:true} session ? session.SharedContent : InstalledContentMask;

#if TOGETHER_QA
    internal static int QaHiddenDlc,QaVisibleDlc;
#endif

    internal static bool RoomFilterReady {get;private set;}

    internal static void InstallRoomContentFilter()
    {
        // The generic MDK reference omits platform-specific Steam types.
        // Bind the actual generated v35 proxy once, keeping a typed original
        // delegate on the hot path. A positive answer always comes from Steam.
        var hook=typeof(dc.User).Assembly.GetType("dc.steam.Hook__Api")?.GetEvent("isDlcInstalled");
        if(hook?.EventHandlerType is not {} handler)return;
        var args=handler.GetMethod("Invoke")!.GetParameters().Select(x=>Expression.Parameter(x.ParameterType)).ToArray();
        if(args.Length!=2 || args[1].Type!=typeof(int))return;
        var native=Expression.Invoke(args[0],args[1]);
        if(native.Type!=typeof(bool))return;
        Func<bool,int,bool> filter=(ok,id)=>
        {
            if(!ok || NetRef is not {IsAlive:true} n)return ok;
            bool allowed=RoomDlc.Allowed(ok,id,n.SharedContent);
#if TOGETHER_QA
            int bit=RoomDlc.Apps.IndexOf(id);
            if(bit>=0 && n.CommittedContent>=0)
            {
                if(!allowed)QaHiddenDlc|=1<<bit;
                else QaVisibleDlc|=1<<bit;
            }
#endif
            return allowed;
        };
        var body=Expression.Invoke(Expression.Constant(filter),native,args[1]);
        hook.AddEventHandler(null,Expression.Lambda(handler,body,args).Compile());
        RoomFilterReady=true;
    }

    internal static void ContentRejected(int wanted,int owned)
    {
        int missing=wanted&~owned;
        string reason=missing==0?"本局的 DLC 组合已经锁定。请返回大厅重新加入。":
            "本局已使用 "+RoomDlc.Describe(missing)+"。请安装相应的 DLC，或与房主在开局前一起进入房间。";
        MainThreadPump.EnqueueMainThreadCoalesced("ui:room-content",()=>
        {
            if(GetTitleScreen() is not {} screen)return;
            ShowConnectionErrorPopup(screen,"本局 DLC 不匹配",reason,()=>ShowMultiplayerMenu(screen));
        });
    }
}
