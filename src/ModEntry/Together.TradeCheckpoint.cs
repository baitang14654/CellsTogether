using dc;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    // Never reuse a previous save or a different user's save. Snapshot the
    // exact slot before calling Main. Only a completed replacement of that
    // .dat, inside that user's full Save.save, can retire a journal.
    private sealed record TradeWrite(User Expected,TradeCheckpoint Check);
    [ThreadStatic] private static TradeWrite? pendingTradeWrite;
    [ThreadStatic] private static TradeCheckpoint? activeTradeWrite;

    private bool WriteTradeImage(NetNode n)
    {
        if(pendingTradeWrite!=null || _net!=n || personalNet!=n || !n.IsAlive || !n.IsHost ||
           _netRole!=NetRole.Host || !LobbySession._inActualRun || me?._level?.game is not {} game ||
           dc.Main.Class.ME is not {user:{} user} main || !SameNativeProxy(user,game.user) ||
           !SameNativeProxy(user.mainGame,game) || !SameNativeProxy(user.game,game))return false;
        try
        {
            var slot=SelectedNativeSlot(NetRole.Host);
            if(personalRoomSlot!=slot.Number)return false;
            string path=Path.GetFullPath(Path.Combine(slot.Root,NativeSlotName(slot.Number)));
            long run=actorEpoch;
            var check=new TradeCheckpoint(slot.Number,path);
            pendingTradeWrite=new(user,check);
            bool ok=main.writeSave();
            return check.Confirmed(ok,_net==n && n.IsAlive && personalNet==n && run==actorEpoch &&
                personalRoomSlot==slot.Number && SameNativeProxy(user,main.user) &&
                SameNativeProxy(me?._level?.game,game) && SameNativeProxy(user,game.user));
        }
        catch(Exception e)
        {
            Logger.Warning("[Together][Trade] Native checkpoint unavailable ({Error})",e.GetType().Name);
            return false;
        }
        finally {pendingTradeWrite=null;}
    }
}
