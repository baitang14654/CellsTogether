using dc.en;
using dc.en.inter;
using dc.tool;
using dc.ui.pause;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private static readonly (string Id,string Label)[][] DebugActions =
    [
        [("Zombie","僵尸"),("Archer","弓箭手"),("Shield","盾兵"),("Grenader","投弹手"),("Fly","飞虫"),
         ("Scorpio","蝎子"),("WormZombie","下水道虫"),("SewerTtcl","钻地触手"),("Pitcher","投掷者"),("Runner","速跑者")],
        [("brutality","暴虐 +1"),("tactics","战术 +1"),("survival","生存 +1"),("AnyUp","三色卷轴"),
         ("BTUp","暴虐 / 战术"),("BSUp","暴虐 / 生存"),("TSUp","战术 / 生存")],
        [("StartSword","初始剑"),("Sword","平衡之刃"),("Bow","弓"),("Shield","盾"),
         ("FastGrenade","快手手雷"),("Grenade","手雷"),("PowerGrenade","强力手雷"),("StandardTurret","箭塔"),
         ("FireTurret","喷火塔"),("BearTrap","捕兽夹"),("QuickSword","迅捷之剑"),("DualBow","双发弓")]
    ];
    private long nextDebugNativeAction;

    private void BuildDebugActionDrawer(dc.h2d.Object root,DefaultPause ui,double x,double y)
    {
        int tab=System.Math.Clamp(debugActionTab,1,3);
        var rows=tab==3?DebugActions[2].Where(r=>dc.Data.Class.item?.byId?.get(r.Id.AsHaxeString())!=null).ToArray():DebugActions[tab-1];
        var panel=new dc.h2d.Object(root){x=x,y=y};
        DrawGothicPanel(new dc.h2d.Graphics(panel),372,75+(rows.Length+1)/2*29,30,accentColor:0xE3B254);
        var title=dc.Assets.Class.makeText("Debug 测试工具".AsHaxeString(),0xFFE494,false,panel);
        title.x=14;title.y=7;title.customScale=.64;title.onResize();
        AddInteractivePillButton(panel,264,4,96,22,"回到传送",0x253048,0x364868,0x6D8199,0xE2EBFF,.53,
            ()=>{debugActionTab=0;pauseUiRebuildRequested=true;});
        string[] names=["召唤怪物","卷轴","武器 / 道具"];
        for(int i=0;i<names.Length;i++)
        {
            int page=i+1;
            AddInteractivePillButton(panel,12+i*118,37,112,23,names[i],page==tab?0x4C3C24:0x253048,0x364868,0x6D8199,0xE2EBFF,.54,
                ()=>{debugActionTab=page;pauseUiRebuildRequested=true;});
        }
        for(int i=0;i<rows.Length;i++)
        {
            var (id,label)=rows[i];
            var control=AddInteractivePillButton(panel,12+i%2*177,67+i/2*29,171,24,label,0x203750,0x345270,0x6D8199,0xE2EBFF,.57,
                ()=>{if(ui==travelMenu && !ui.shouldClose)RunDebugNativeAction(tab,id);});
#if TOGETHER_QA
            Qa651UiControl("debug-action-"+tab+"-"+id,control);
#endif
        }
    }

    private bool RunDebugNativeAction(int tab,string id)
    {
        long now=Environment.TickCount64;
        if(tab is <1 or >3 || !DebugActions[tab-1].Any(row=>row.Id==id) || now<nextDebugNativeAction ||
           !CanExecuteDebugWarp(_net) || (me??dc.pr.Game.Class.ME?.hero) is not {destroyed:false,life:>0} hero ||
           hero._level is not {destroyed:false,map:{} map} level || level.game?.curLevel!=level)return false;
        nextDebugNativeAction=now+400;
        try
        {
            if(id=="brutality")return ApplyPersonalTiers(new(hero.brutalityTier+1,hero.tacticTier,hero.survivalTier));
            if(id=="tactics")return ApplyPersonalTiers(new(hero.brutalityTier,hero.tacticTier+1,hero.survivalTier));
            if(id=="survival")return ApplyPersonalTiers(new(hero.brutalityTier,hero.tacticTier,hero.survivalTier+1));
            int x=hero.cx,y=hero.cy;
            if(tab==1)
            {
                int sign=hero.dir<0?-1:1;
                bool ok=false;
                foreach(int dx in new[]{3,4,2,5,-3,-4,-2})
                {
                    int cell=x+dx*sign;
                    if(!IsNativeTeammateStand(level,cell,y,map.getRoomAt(hero.cx,hero.cy)?.id))continue;
                    x=cell;ok=true;break;
                }
                if(!ok){MultiplayerUI.PushSystemMessage("附近没有可安全生成怪物的位置。",3.0);return false;}
                int tier=1;
                var mob=Mob.Class.create(id.AsHaxeString(),level,x,y,1,Ref<int>.From(ref tier));
                if(mob==null || mob.destroyed)return false;
            }
            else
            {
                if(dc.Data.Class.item?.byId?.get(id.AsHaxeString())==null)
                {MultiplayerUI.PushSystemMessage("当前内容里没有这件物品。",3.0);return false;}
                var item=InventItem.Class.fromItem(id.AsHaxeString(),null);
                if(item?._itemData==null)return false;
                if(tab==3)item.setItemLevel(4);
                var drop=new ItemDrop(level,x,y,item,true,Ref<bool>.Null);
                drop.init();
            }
            Logger.Information("[Together][Debug] Native action type={Type} item={Id} at {X},{Y}",tab,id,x,y);
            return true;
        }
        catch(Exception e)
        {
            Logger.Warning(e,"[Together][Debug] Native action skipped ({Id})",id);
            MultiplayerUI.PushSystemMessage("这个测试动作未能完成。",3.0);return false;
        }
    }
}
