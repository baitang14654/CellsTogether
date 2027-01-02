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
         ("Scorpio","蝎子"),("WormZombie","化脓僵尸"),("SewerTtcl","钻地触手"),("Pitcher","投掷者"),("Runner","速跑者")],
        [("brutality","个人 · 暴虐 +1"),("tactics","个人 · 战术 +1"),("survival","个人 · 生存 +1"),("AnyUp","队伍 · 三色卷轴"),
         ("BTUp","队伍 · 暴虐 / 战术"),("BSUp","队伍 · 暴虐 / 生存"),("TSUp","队伍 · 战术 / 生存"),("AllUp","队伍 · 三属性各 +1")],
        [("StartSword","初始剑"),("QuickSword","均衡之刃"),("StartBow","初始弓"),("StartShield","初始盾"),
         ("FastGrenade","步兵手雷"),("StunningGrenade","眩晕手雷"),("ExplosiveGrenade","强力手雷"),("StandardTurret","切肉机"),
         ("FireTurret","喷火塔"),("RootTrap","捕兽夹"),("Shield","击晕盾"),("DualBow","多头弓")]
    ];
    private long nextDebugNativeAction;

    private void BuildDebugActionDrawer(dc.h2d.Object root,DefaultPause ui,double x,double y)
    {
        int tab=System.Math.Clamp(debugActionTab,1,3);
        var rows=tab==3?DebugActions[2].Where(r=>dc.Data.Class.item?.byId?.get(r.Id.AsHaxeString())!=null).ToArray():DebugActions[tab-1];
        var panel=new dc.h2d.Object(root){x=x,y=y};
        DrawGothicPanel(new dc.h2d.Graphics(panel),372,75+(rows.Length+1)/2*29,30,accentColor:0xE3B254);
        var title=dc.Assets.Class.makeText("Debug 测试工具".AsHaxeString(),0xFFE494,false,panel);
        HudLayout.CenterLine(title,14,0,230,30,21,0,false);
        AddPauseButton(panel,264,4,96,22,"回到传送",0x253048,0x364868,0x6D8199,0xE2EBFF,.53,
            ()=>{debugActionTab=0;pauseUiRebuildRequested=true;});
        string[] names=["召唤怪物","卷轴","武器 / 道具"];
        for(int i=0;i<names.Length;i++)
        {
            int page=i+1;
            var pageButton=AddPauseButton(panel,12+i*118,37,112,23,names[i],page==tab?0x4C3C24:0x253048,0x364868,0x6D8199,0xE2EBFF,.54,
                ()=>{debugActionTab=page;pauseUiRebuildRequested=true;});
#if TOGETHER_QA
            if(ClockRejoin && page==3)Qa651UiControl("clock-items",pageButton);
#endif
        }
        for(int i=0;i<rows.Length;i++)
        {
            var (id,label)=rows[i];
            var control=AddPauseButton(panel,12+i%2*177,67+i/2*29,171,24,label,0x203750,0x345270,0x6D8199,0xE2EBFF,.57,
                ()=>{if(ui==travelMenu && !ui.shouldClose)RunDebugNativeAction(tab,id);});
#if TOGETHER_QA
            Qa651UiControl("debug-action-"+tab+"-"+id,control);
#endif
        }
    }

    private bool RunDebugNativeAction(int tab,string id) => _net is {IsAlive:true,IsHost:false} guest
        ? RequestDebugAction(guest,tab,id) : PerformDebugNativeAction(tab,id);

    // A shared spawn is executed once by the actual map owner, near the actor.
    private bool PerformDebugNativeAction(int tab,string id,(int X,int Y)? origin=null)
    {
        long now=Environment.TickCount64;
        if(tab is <1 or >3 || !DebugActions[tab-1].Any(row=>row.Id==id) || now<nextDebugNativeAction ||
           origin==null && !CanExecuteDebugWarp(_net) || (me??dc.pr.Game.Class.ME?.hero) is not {destroyed:false,life:>0} hero ||
           hero._level is not {destroyed:false,map:{} map} level || !SameNativeProxy(level.game?.curLevel,level))return false;
        nextDebugNativeAction=now+400;
        try
        {
            if(id is "brutality" or "tactics" or "survival")
                return ScrollTiers(hero.inventory).Increase(id=="brutality"?'B':id=="tactics"?'T':'S') is {} next &&
                       ApplyPersonalTiers(next);
            int x=origin?.X??hero.cx,y=origin?.Y??hero.cy;
            if(tab==1)
            {
                int sign=hero.dir<0?-1:1;
                bool ok=false;
                foreach(int dx in new[]{3,4,2,5,-3,-4,-2})
                {
                    int cell=x+dx*sign;
                    if(!IsNativeTeammateStand(level,cell,y,map.getRoomAt(x,y)?.id))continue;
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
                if(tab==2)
                {
                    // Team test drops must have their own native pickup location.
                    // Do not overwrite a real shrine or reuse a committed receipt.
                    var room=map.getRoomAt(x,y)?.id;
                    bool available=false;
                    foreach(int dx in new[]{0,1,-1,2,-2,3,-3,4,-4})
                    {
                        int cx=x+dx;
                        if(!IsNativeTeammateStand(level,cx,y,room) || FindScroll(cx,y)!=null ||
                           worldPickups.Get(CurrentWorldScope,"scroll",cx,y)!=null)continue;
                        x=cx;available=true;break;
                    }
                    if(!available)
                    {
                        MultiplayerUI.PushSystemMessage("请换到附近空地再放队伍卷轴。",3);
                        return false;
                    }
                }
                if(tab==3)item.setItemLevel(4);
                var drop=new ItemDrop(level,x,y,item,true,Ref<bool>.Null);
                drop.init();
                if(tab==2)
                {
                    drop.cancelVelocities();drop.setPosCase(x,y,null,null);
                    MultiplayerUI.PushSystemMessage(id=="AllUp"?"已放置队伍卷轴。拾取后同图队友三属性各加 1 点。":
                        "已放置队伍卷轴。拾取后同图队友可各自选择。",3.5);
                }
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
