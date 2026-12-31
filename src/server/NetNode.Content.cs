using DeadCellsMultiplayerMod;

public sealed partial class NetNode
{
    private readonly RoomContent roomContent=new(LobbySession.InstalledContentMask);
    // Preview for the waiting screen only. Generation always requires
    // the separately committed content mask and native world witnesses.
    private volatile int planPreview=-1;
    internal (int Mask,bool Split)? LobbyPlan =>
        planPreview is >=0 and var preview ? (preview & RoomDlc.All,(preview & 32)!=0) : null;

    internal void AnnounceLobbyPlan(bool split,bool force=false)
    {
        if(!IsHost || CommittedContent>=0 || !HasAnyConnection())return;
        int summary=SharedContent | (split?32:0);
        if(!force && planPreview==summary)return;
        planPreview=summary;
        SendRaw(FormattableString.Invariant($"ROOMPLAN|{summary}"));
    }

    private void ReceiveLobbyPlan(string payload)
    {
        if(IsHost || CommittedContent>=0 ||
           !int.TryParse(payload,System.Globalization.NumberStyles.None,
               System.Globalization.CultureInfo.InvariantCulture,out int preview) ||
           preview is <0 or >63 || !RoomDlc.Covers(roomContent.Installed,preview & RoomDlc.All) ||
           preview==planPreview)return;
        planPreview=preview;
        if(IsCurrentNetworkSession())LobbySession.RequestLobbyMenuRefresh();
    }

    internal int SharedContent=>roomContent.Shared;
    internal int CommittedContent=>roomContent.Frozen;

    internal int CommitContent(int? saved=null)
    {
        if(!IsHost)return -1;
        bool changed=roomContent.Frozen<0;
        int result=roomContent.Commit(saved);
        if(changed && result>=0)
        {
            _log.Information("[Relay] Frozen room DLC mask={Mask} ({List})",result,RoomDlc.Describe(result));
            // Launch descriptors carry the same value. This early, reliable
            // notification also covers a continue without a fresh seed packet.
            if(HasAnyConnection())SendRaw($"ROOMDLC|{result}");
        }
        return result;
    }

    internal bool ReceiveContent(int required)
    {
        if(IsHost || !RoomDlc.IsMask(required))return false;
        bool changed=roomContent.Frozen<0;
        if(roomContent.Commit(required)==required)
        {
            if(changed)_log.Information("[Relay] Accepted room DLC mask={Mask}",required);
            return true;
        }
        _log.Warning("[Relay] Cannot load room content {Mask}, installed={Own}",required,roomContent.Installed);
        if(IsCurrentNetworkSession())LobbySession.ContentRejected(required,roomContent.Installed);
        return false;
    }
}
