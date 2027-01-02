using dc;
using dc.en;
using MobSync=DeadCellsMultiplayerMod.Mobs.MobsSynchronization.MobsSynchronization;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<int,(AttackCue Cue,long Until)> pendingAttackCues=[];
    private readonly Dictionary<int,(int Serial,long Until)> seenAttackCues=[];
    private readonly Dictionary<int,long> hostNativeAttackCueAt=[];
    private int nativeAttackCueDepth,nativeAttackCueSerial;
    private bool replayingAttackCue;

    private void InstallAttackCues()
    {
        Hook_Fx.attackAnnounce += (orig,fx,entity) =>
            HandleNativeAttackCue(entity,()=>orig(fx,entity));
        Hook_Fx.attackAnnounceFree += (orig,fx,x,y,entity) =>
            HandleNativeAttackCue(entity,()=>orig(fx,x,y,entity));
        Hook_Fx.attackAnnounceOutOfScreen += (orig,fx,entity,x,y,viewport) =>
            HandleNativeAttackCue(entity,()=>orig(fx,entity,x,y,viewport));
    }

    private void HandleNativeAttackCue(Entity? entity,Action renderNative)
    {
        if (nativeAttackCueDepth!=0 || replayingAttackCue ||
            _net is not {IsAlive:true} n || !LobbySession._inActualRun ||
            !MultiplayerSettingsStorage.EnableMobsSync || IsRemoteKingTransitionActive ||
            entity is not Mob {destroyed:false,life:>0} mob || !SameNativeProxy(mob._level,me?._level) ||
            MobSync.ApiTryGetSyncId(mob)<=0)
        {
            renderNative();
            return;
        }
        int id=MobSync.ApiTryGetSyncId(mob);

        // The replica may skip charge preparation, or replay it late. Neither
        // simulates enough to author a reliable combat cue. Keep its vanilla FX for
        // all other entities, and use only the host's actual native warning here.
        if (!n.DrivesCombat)
        {
            // Host-resident side rooms simulate attacks locally while the
            // host keeps their HP ledger. That host cannot see these cues.
            if (MobSync.HasResidentBranchPresentation(mob))
            {
                nativeAttackCueDepth++;
                try { renderNative(); }
                finally { nativeAttackCueDepth--; }
            }
            return;
        }

        nativeAttackCueDepth++;
        try { renderNative(); }
        finally { nativeAttackCueDepth--; }

        var scope=CurrentWorldScope;
        var now=Environment.TickCount64;
        if(scope.Length==0 || (hostNativeAttackCueAt.TryGetValue(id,out var last) && now-last<85)) return;
        hostNativeAttackCueAt[id]=now;
        if (hostNativeAttackCueAt.Count>256)
            foreach(var pair in hostNativeAttackCueAt.Where(p=>now-p.Value>1200).ToArray())
                hostNativeAttackCueAt.Remove(pair.Key);
        int serial=++nativeAttackCueSerial;
        n.SendTogether($"prewarn|{scope}|{id}|{serial}");
#if TOGETHER_QA
        QaAttackWarning645(mob,serial,source:true,now,0);
#endif

    }

    private bool ReceiveAttackCue(NetNode n,int sender,string[] fields,long until)
    {
        if(fields[0]!="prewarn") return false;
        if(n.DrivesCombat || sender!=1 || IsRemoteKingTransitionActive ||
            !MultiplayerSettingsStorage.EnableMobsSync ||
            !AttackCue.TryRead(fields,CurrentWorldScope,out var cue)) return true;
        long now=Environment.TickCount64;
        // Waiting for a local sprite or camera shares the original receipt deadline.
        if(now>=until) return true;
        if(seenAttackCues.TryGetValue(cue.MobId,out var recent)&&cue.Serial<=recent.Serial) return true;
        if(pendingAttackCues.Count>=96 && !pendingAttackCues.ContainsKey(cue.MobId)) return true;
        seenAttackCues[cue.MobId]=(cue.Serial,now+1800);
        pendingAttackCues[cue.MobId]=(cue,until);
#if TOGETHER_QA
        QaAttackReceipt645(cue);
#endif

        return true;
    }

    private void TickAttackCues(NetNode n)
    {
        if(n.DrivesCombat || pendingAttackCues.Count==0 && seenAttackCues.Count==0) return;
        var now=Environment.TickCount64;
        var scope=CurrentWorldScope;
        foreach(var (id,entry) in pendingAttackCues)
        {
            if(now>=entry.Until || scope!=entry.Cue.Scope || IsRemoteKingTransitionActive)
            {
                pendingAttackCues.Remove(id);
                continue;
            }
            var mob=MobSync.ApiTryGetMobBySyncId(id);
            if(mob is not {destroyed:false,life:>0,spr:{destroyed:false},hidden:false} ||
                !SameNativeProxy(mob._level,me?._level) || !mob._isOnScreen() || mob._level.fx is not {} fx) continue;
            pendingAttackCues.Remove(id);
            replayingAttackCue=true;
            try
            {
                // Same native icon, anchor, lifetime and graphical settings. The
                // normal local camera owns visibility, not the host's camera.
                fx.attackAnnounce(mob);
#if TOGETHER_QA
                QaAttackWarning645(mob,entry.Cue.Serial,source:false,now,entry.Until);
#endif

            }
            finally { replayingAttackCue=false; }
        }
        foreach(var (id,entry) in seenAttackCues)
            if(now>=entry.Until && !pendingAttackCues.ContainsKey(id)) seenAttackCues.Remove(id);
    }

    private void ClearAttackCues()
    {
        pendingAttackCues.Clear();
        seenAttackCues.Clear();
        hostNativeAttackCueAt.Clear();
        replayingAttackCue=false;
    }
}
