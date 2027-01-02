using dc.ui;
using dc.en.inter.npc;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private PerkSelect? localPerkPanel;
    internal bool ChoosingPerk => localPerkPanel is {destroyed:false};
    private long nextPerkNotice, nextPerkHint;
    private readonly Dictionary<int,long> perkBusy = [];

    private void InstallLocalPerks()
    {
        Hook_PerkMaster.onActivate += (orig,npc,hero,longPress) =>
        {
            if (_net?.IsAlive == true && me != null && !SameNativeProxy(hero,me)) return;
            orig(npc,hero,longPress);
        };
        // PerkSelect writes only to its local Hero. No perk ID or reset is broadcast.
        Hook_PerkSelect.update += (orig,ui) =>
        {
            if (me!=null && SameNativeProxy(ui.hero,me) && _net is {IsAlive:true} n)
            {
                localPerkPanel = ui;
                if (!n.IsHost && Environment.TickCount64 >= nextPerkNotice)
                {
                    n.SendTogether(PresenceWire.Perk(Area,true));
                    nextPerkNotice = Environment.TickCount64+400;
                }
            }
            orig(ui);
        };
        Hook_PerkSelect.onDispose += (orig,ui) =>
        {
            if (SameNativeProxy(ui,localPerkPanel))
            {
                localPerkPanel = null;
                nextPerkNotice = 0;
                if (_net is {IsHost:false,IsAlive:true} n) n.SendTogether(PresenceWire.Perk(Area,false));
            }
            orig(ui);
        };
    }

    internal bool WaitingForLocalPerks(NetNode n)
    {
        RefreshOnline(n);
        if (!TogetherCombat.WaitingOnPerks(ChoosingPerk,perkBusy,online,Environment.TickCount64))
            return false;
        if (Environment.TickCount64 >= nextPerkHint)
        {
            nextPerkHint = Environment.TickCount64+2500;
            MultiplayerUI.PushSystemMessage("等待队友选完变异后过门");
        }
        return true;
    }
}
