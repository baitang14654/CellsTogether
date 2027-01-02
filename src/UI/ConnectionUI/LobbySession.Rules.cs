using System.Globalization;
using dc.pr;
using ModCore.Modules;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;

namespace DeadCellsMultiplayerMod;

internal static partial class LobbySession
{
    private static NetNode? rulePage;
    private static int fireChoice=25;

    private static string FireText(int value)=>value>0?$"友伤 {value}%":"友伤关闭";
    private static int LobbyCount(NetNode n)
    {
        RefreshPlayersDisplayFromNetwork();
        return Math.Clamp(n.IsHost?1+NetNode.ConnectedClientCount:_playersDisplay.Count,1,PartyLimits.MaxPlayers);
    }

    private static string LifeTitle(LifeClass kind)=>kind switch { LifeClass.Elite=>"精英",LifeClass.Boss=>"Boss",_=>"小怪" };
    private static string LifeText(RoomHealth rules,LifeClass kind,int players)
    {
        string title=LifeTitle(kind);
        return FormattableString.Invariant($"{title} {rules.Factor(kind,players):0.##} 倍");
    }

    private static void RuleSummary(NetNode n)
    {
        if(!n.IsHost && n.HostHealth==null)return;
        int players=LobbyCount(n);
        RoomHealth r=n.CombatRules;
        var kinds=Enum.GetValues<LifeClass>();
        bool automatic=kinds.All(k=>r.Override(k)==0);
        string mode=automatic?"默认联机血量":kinds.All(k=>r.Override(k)>0)?"固定血量":
            "固定血量  "+string.Join("、",kinds.Where(k=>r.Override(k)>0).Select(LifeTitle));
        UiInfo(mode+"   ·   "+FireText(r.FirePercent),0xF0D59C);
        UiInfo(string.Join("   ",kinds.Select(k=>LifeText(r,k,players))),0xE0E7F5);
    }

    private static void ShowPreparationRules(TitleScreen screen,NetNode n,string? error=null)
    {
        if(n!=NetRef || !n.IsAlive || !n.IsHost || _inActualRun || n.CommittedContent>=0)return;
        rulePage=n;
        int players=LobbyCount(n);
        var rules=n.CombatRules;
        if(rules.FirePercent>0)fireChoice=rules.FirePercent;
        bool Current()=>rulePage==n && NetRef==n && n.IsAlive && !_inActualRun && n.CommittedContent<0;
        void Apply(RoomHealth choice)
        {
            if(!Current())return;
            if(!n.TryPrepareRules(choice)){ShowPreparationRules(screen,n,"房间状态已更新，请重新选择");return;}
            ShowPreparationRules(screen,n);
        }
        void SetLife(LifeClass kind)
        {
            string value=rules.Factor(kind,players).ToString("0.##",CultureInfo.InvariantCulture);
            OpenTextInput(screen,"最终血量倍率  0.25 至 8   ·   输入 0 恢复默认",value,s=>
            {
                if(!Current())return;
                if(RoomHealth.Setting(s,out double factor))Apply(rules.Set(kind,factor));
                else ShowPreparationRules(screen,n,"请输入 0.25 至 8 的数值，最多两位小数。0 恢复默认。");
            },true);
        }
        void EditFire()
        {
            OpenTextInput(screen,"友伤百分比  1 至 100   ·   0 关闭",fireChoice.ToString(CultureInfo.InvariantCulture),s=>
            {
                if(!Current())return;
                if(int.TryParse(s.TrimEnd('%','％'),NumberStyles.None,CultureInfo.InvariantCulture,out int amount) && amount<=100)
                    Apply(rules with {FirePercent=amount});
                else ShowPreparationRules(screen,n,"请输入 0 至 100 的整数。");
            },true);
        }
        UiBegin();
        UiInfo($"准备游戏   ·   {players} 人   ·   同图人数变化时更新默认值",0x8EE4FF);
        UiInfo(error??"修改后使用固定倍率。开局后本局规则锁定。",error!=null?0xFF977F:0xB8C7DF);
        foreach(var kind in Enum.GetValues<LifeClass>())
        {
            bool auto=rules.Override(kind)==0;
            UiButton(LifeText(rules,kind,players)+(auto?"   ·   默认联机血量":"   ·   固定血量"),
                ()=>SetLife(kind),"修改最终倍率，输入 0 恢复自动计算",true,auto?0xD8EEFF:0xFFD491);
        }
        bool on=rules.FirePercent>0;
        UiButton(on?"友军伤害   ·   开启":"友军伤害   ·   关闭",
            ()=>Apply(rules with {FirePercent=on?0:fireChoice}),"开启后队友可能被击倒",true,on?0xFFAB88:0xBFD7DB);
        UiButton($"友伤倍率   ·   {fireChoice}%"+(on?"":"   ·   未启用"),EditFire,"输入百分比并开启友伤");
        UiButton("快捷倍率   ·   10 / 25 / 50 / 100 %",()=>Apply(rules with
            {FirePercent=!on?10:fireChoice switch {10=>25,25=>50,50=>100,_=>10}}),"切换并启用下一档");
        UiButton("恢复默认设置",()=>{fireChoice=25;Apply(new(0,0,Revision:rules.Revision));},"自动血量，关闭友伤");
        UiButton(GetText.Instance.GetString("Back"),()=>{rulePage=null;ShowHostStatusMenu(screen);},"返回准备界面");
        UiCommit(showLobby:true);
    }
}
