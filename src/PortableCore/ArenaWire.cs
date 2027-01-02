using System.Globalization;
using System.Numerics;

namespace DeadCellsMultiplayerMod;

// Native v35 entrances. These are identities, never positions to teleport to.
// Boss Rush uses several fights on a reused layout and has its own coordinator.
internal readonly record struct ArenaGate(string Event,int X,int Y)
{
    internal static string? Entrance(string? map)=>map switch
    {
        "Bridge"=>"roomBehemoth","BeholderPit"=>"roomBeholder",
        "TopClockTower"=>"roomBerserk","GardenerStage"=>"roomGardenerBoss",
        "DeathArena"=>"roomDeath","Throne"=>"roomKingsHand",
        "SwampHeart"=>"roomMamaTick","Giant"=>"roomGiant",
        "QueenArena"=>"roomQueen","Observatory"=>"roomCollectorBoss",
        "DookuArena"=>"roomDooku","DookuCastleHard"=>"roomMedusa",
        "Lighthouse"=>"entranceLighthouse",_=>null
    };
    internal static int TowerStep(string? evt)=>evt switch
    {
        "entranceLighthouse"=>1,"startAmazonSurvivalBossFight"=>2,
        "introduceAmazonTactic"=>3,"startAmazonTacticBossFight"=>4,
        "introduceAmazonBrutal"=>5,"startAmazonBrutalBossFight"=>6,_=>0
    };
    internal bool Matches(string? map)=>JoinReturnPoint.ValidCell(X,Y) &&
        (map=="Lighthouse" ? TowerStep(Event)>0 : Event!=null &&
        (Event==Entrance(map) || map=="Throne" && Event=="roomKingsHandAsKing"));
    internal bool Near(int x,int y)=>Math.Abs((long)x-X)<=12 && Math.Abs((long)y-Y)<=9;
    internal static bool Supported(NativeWorldWitness w)=>w.IsValid && w.Branch==0 && Entrance(w.Map)!=null;
    internal static bool CanFollow(bool free,bool sameWorld,bool alive,bool busy,bool requested,bool usable)=>
        free && sameWorld && alive && !busy && requested && usable;
}

// Compact recovery record for a live boss. The normal reliable mob registry
// still owns native ID binding, subordinate actors, effects and tombstones.
internal readonly record struct ArenaHealth(string Kind,int Life,int Max,int Basis,int X,int Y,
    int LandingX,int LandingY,string State)
{
    internal bool HasLanding=>JoinReturnPoint.ValidCell(LandingX,LandingY);

    // A roster update and the driver's next native mob sample travel on
    // separate clocks. Project the last observed progress onto the new bar
    // in the same grant; do not replace the underlying observation.
    internal ArenaHealth ForParty(int players,RoomHealth rules)
    {
        if(players is <1 or >PartyLimits.MaxPlayers || Basis<=0 || Max<=0 || Life<=0)return this;
        int cap=(int)Math.Clamp(Math.Round(Basis*rules.Factor(LifeClass.Boss,players)),1,int.MaxValue);
        if(cap==Max)return this;
        double fraction=ArenaFrame.Parse(this)?.Fraction ?? Life/(double)Max;
        int hp=Math.Clamp((int)Math.Round(fraction*cap),1,cap);
        return this with {Life=hp,Max=cap};
    }
    // With no driver left to suggest fresh ground, the checkpoint's
    // boss cell is only the origin of a new local room/terrain search.
    internal ArenaHealth RecoveryHint(bool held)=>held && !HasLanding ? this with {LandingX=X,LandingY=Y}:this;
    internal bool NearLanding(int x,int y)=>HasLanding && Math.Abs((long)x-LandingX)<=12 && Math.Abs((long)y-LandingY)<=6;
    internal int Percent=>Math.Clamp((int)Math.Ceiling(100d*Life/Math.Max(1,Max)),0,100);
    internal bool Valid=>Life>0 && Life<=Max && Basis>0 && JoinReturnPoint.ValidCell(X,Y) &&
        Max>=Math.Max(1,Math.Round(Basis*RoomHealth.Min)) && Max<=Basis*RoomHealth.MaxAutomaticBoss &&
        (HasLanding || LandingX==0 && LandingY==0) && ArenaFrame.Parse(this)!=null;
    internal bool Matches(string map)=>ArenaFrame.Biome(Kind)==map;
    internal ArenaHealth OpenBarriers()
    {
        if(ArenaFrame.Parse(this) is not {Gates:>0} data)return this;
        string doors=string.Join(',',data.Doors.Select(f=>(f with {Closed=false}).Wire));
        string walls=string.Join(',',data.Fields.Select(f=>(f with {Closed=false}).Wire));
        return this with {State=string.Join('.',State.Split('.').Select(s=>
            s.StartsWith("bf:",StringComparison.Ordinal)?"bf:"+walls:
            s.StartsWith("bd:",StringComparison.Ordinal)?"bd:"+doors:s))};
    }
    internal string Encode()=>FormattableString.Invariant($"{Kind}|{Life}|{Max}|{Basis}|{X}|{Y}|{LandingX}|{LandingY}|{State}");
    internal static ArenaHealth? Read(string[] p,int i)
    {
        if(p.Length!=i+9 || !int.TryParse(p[i+1],out int hp) || !int.TryParse(p[i+2],out int max) ||
           !int.TryParse(p[i+3],out int basis) || !int.TryParse(p[i+4],out int x) || !int.TryParse(p[i+5],out int y) ||
           !int.TryParse(p[i+6],out int ax) || !int.TryParse(p[i+7],out int ay))return null;
        var h=new ArenaHealth(p[i],hp,max,basis,x,y,ax,ay,p[i+8]);
        return h.Valid?h:null;
    }
}

internal readonly record struct ArenaView(long Run,long Seat,long Id,long Serial,ArenaGate Gate,
    int Entered,int Active,int Paying,int Protected,int Down,bool Held,bool Done,bool Busy,ArenaHealth? Health)
{
    internal int Players=>BitOperations.PopCount((uint)Paying);
    internal bool Includes(int id)=>id is >=1 and <=PartyLimits.MaxPlayers && (Entered&(1<<id))!=0;
    internal bool Fighting(int id)=>id is >=1 and <=PartyLimits.MaxPlayers && (Active&(1<<id))!=0;
    internal bool Shielded(int id)=>id is >=1 and <=PartyLimits.MaxPlayers && (Protected&(1<<id))!=0;
    internal string Encode()=>FormattableString.Invariant(
        $"pit|{Run}|{Seat}|{Id}|{Serial}|{Gate.Event}|{Gate.X}|{Gate.Y}|{Entered}|{Active}|{Paying}|{Protected}|{Down}|{(Held?1:0)}|{(Done?1:0)}|{(Busy?1:0)}")+
        (Health is {} h?"|"+h.Encode():"");

    internal static ArenaView? Read(string[] p,int sender,long actor,CombatSeat? group,int local,long after)
    {
        if(sender!=1 || actor<=0 || group==null || !group.Contains(local) || !ArenaGate.Supported(group.World) ||
           p.Length is not (16 or 25) || p[0]!="pit" || !long.TryParse(p[1],out long run) || run!=actor ||
           !long.TryParse(p[2],out long seat) || seat!=group.Epoch ||
           !long.TryParse(p[3],out long id) || id<=0 || id!=group.Arena ||
           !long.TryParse(p[4],out long serial) || serial<=after ||
           !int.TryParse(p[6],out int x) || !int.TryParse(p[7],out int y) ||
           !int.TryParse(p[8],out int inside) || (inside&~group.Mask)!=0 ||
           !int.TryParse(p[9],out int active) || (active&~inside)!=0 ||
           !int.TryParse(p[10],out int counted) || (counted&~inside)!=0 || (active&~counted)!=0 ||
           !int.TryParse(p[11],out int shield) || (shield&~active)!=0 ||
           !int.TryParse(p[12],out int down) || (down&~inside)!=0 || (down&active)!=0 ||
           p[13] is not ("1" or "0") || p[14] is not ("1" or "0") || p[15] is not ("1" or "0") ||
           (p[13]=="1" || p[14]=="1") && active!=0 ||
           p[14]=="1" && (counted!=0 || p[13]=="1") ||
           active!=0 && (active&(1<<group.Owner))==0)return null;
        var gate=new ArenaGate(p[5],x,y);
        if(!gate.Matches(group.World.Map))return null;
        var h=ArenaHealth.Read(p,16);
        if(p.Length==25 && (h==null || !h.Value.Matches(group.World.Map) || p[15]=="1" && h.Value.HasLanding))return null;
        return new(run,seat,id,serial,gate,inside,active,counted,shield,down,p[13]=="1",p[14]=="1",p[15]=="1",h);
    }
}

internal readonly record struct ArenaRequest(long Serial,string Action,ArenaGate Gate,ArenaHealth? Health)
{
    internal string Encode(long run,long seat)=>FormattableString.Invariant($"ring|{run}|{seat}|{Serial}|{Action}")+
        (Action=="enter"?FormattableString.Invariant($"|{Gate.Event}|{Gate.X}|{Gate.Y}"):Health is {} h?"|"+h.Encode():"");

    internal static ArenaRequest? Read(string[] p,long actor,CombatSeat group,int peer,long prior)
    {
        if(p.Length<5 || p[0]!="ring" || !group.Contains(peer) || !ArenaGate.Supported(group.World) ||
           !long.TryParse(p[1],out long run) || run<=0 || run!=actor ||
           !long.TryParse(p[2],out long seat) || seat!=group.Epoch ||
           !long.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out long serial) || serial<=prior)return null;
        string action=p[4];
        if(action=="enter")
        {
            if(p.Length!=8 || !int.TryParse(p[6],out int x) || !int.TryParse(p[7],out int y))return null;
            var gate=new ArenaGate(p[5],x,y);
            return gate.Matches(group.World.Map)?new(serial,action,gate,null):null;
        }
        if(group.Arena<=0)return null;
        if(action=="health")
            return peer==group.Owner && ArenaHealth.Read(p,5) is {} h && h.Matches(group.World.Map) ? new(serial,action,default,h) : null;
        if(p.Length!=5 || action is not ("ready" or "attack" or "end" or "busy" or "open") ||
           action is "end" or "busy" or "open" && peer!=group.Owner)return null;
        return new(serial,action,default,null);
    }
}
