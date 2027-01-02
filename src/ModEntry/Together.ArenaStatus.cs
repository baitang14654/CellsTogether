using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    private readonly Dictionary<long,(ArenaNotice Notice,long At)> arenaNotices=new();
    private static string ArenaName(string map)=>map switch
    {
        "Bridge"=>"看守者","BeholderPit"=>"肿胀眼魔","TopClockTower"=>"时光守护者",
        "GardenerStage"=>"稻草人","DeathArena"=>"死神","Throne"=>"国王之手",
        "SwampHeart"=>"蜱虫之母","Giant"=>"巨人","QueenArena"=>"女王",
        "Observatory"=>"收藏家","DookuArena"=>"德古拉","DookuCastleHard"=>"美杜莎",
        "Lighthouse"=>"灯塔三侍从",_=>"首领"
    };

    private static string ArenaPeers(int mask)=>string.Join("、",Enumerable.Range(1,PartyLimits.MaxPlayers)
        .Where(id=>(mask&(1<<id))!=0).Select(id=>$"P{id}"));

    private void PublishArenaStatus(NetNode n,NativeWorldWitness world,ArenaBook book,ArenaView view,long now)
    {
        int members=view.Done?0:view.Entered;
        int down=members&view.Down;
        if(book.NextNotice>now && book.LastNotice==(members,down,view.Held) ||
           members==0 && book.LastNotice==default)return;
        book.LastNotice=(members,down,view.Held);
        book.NextNotice=now+1400;
        var notice=new ArenaNotice(actorEpoch,view.Id,view.Serial,world.Map,members,down,
            view.Held,view.Health?.Percent??0);
        PresentArenaStatus(n,notice,now);
        string wire=notice.Encode();
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            if(n.CombatPlayerLease(id)>0 && n.CombatPlayerLease(id)==observedTravelLeases[id])
                n.SendTogetherTo(id,wire);
    }

    private void PresentArenaStatus(NetNode n,ArenaNotice value,long now)
    {
        if(arenaNotices.TryGetValue(value.Id,out var old))
        {
            if(old.Notice.Revision>=value.Revision)return;
        }
        else if(arenaNotices.Count>=64)return;
        arenaNotices[value.Id]=(value,now);
        if(old.Notice.Entered!=value.Entered || old.Notice.Held!=value.Held || old.Notice.Down!=value.Down)
            pauseUiRebuildRequested=true;
        if(value.Held && value.Down!=0 && (!old.Notice.Held || old.Notice.Down==0) &&
           !_localFakeDead && !value.Includes(n.id) && Area!=value.Map)
        {
            string health=value.Percent>0?$"，首领剩余 {value.Percent}%":"";
            MultiplayerUI.PushSystemMessage(
                $"{ArenaPeers(value.Down)} 在{TravelName(value.Map)}倒地{health}。战斗暂停，抵达该地图后可增援。",9,1);
        }
    }

    private string? ArenaMemberLabel(int id,string map,long now)
    {
        if(!FreeRoutes)return null;
        foreach(var (v,at) in arenaNotices.Values)
            if(v.Map==map && v.Run==actorEpoch && v.Includes(id) && now-at<3800)
                return (v.Down&(1<<id))!=0?"待救援 · "+ArenaName(map):"挑战"+ArenaName(map);
        return null;
    }

    private void ArenaCountMessage(NetNode n,ArenaView old,ArenaView state)
    {
        int added=state.Paying&~old.Paying,removed=old.Paying&~state.Paying;
        string reason=added!=0?ArenaPeers(added)+" 参战":
            ArenaPeers(removed)+((removed&state.Down)!=0?" 倒地":" 离场");
        double mult=n.CombatRules.Factor(LifeClass.Boss,state.Players);
        double prior=n.CombatRules.Factor(LifeClass.Boss,old.Players);
        string bar=mult==prior || old.Players==0?$"×{mult:0.00}":$"×{prior:0.00} → ×{mult:0.00}";
        MultiplayerUI.PushSystemMessage($"{reason} · {old.Players} → {state.Players} 人 · 血量 {bar}",3,1);
    }
}
