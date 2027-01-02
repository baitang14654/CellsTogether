using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Only the native paths that reach a winning credits sequence. Killing a boss,
// opening the options credits or finishing a training stage is not a win.
internal enum RoomEnding { King=1, Fountain, Collector, KingCollector, Queen, Dracula }
internal enum EndingStep { Offer=1, Play, Done, Advance, Stage, Ready }
internal readonly record struct EndingSignal(long Run,EndingStep Step,RoomEnding Story,int Source,long Serial,string Scope)
{
    // The vanilla Collector outro reads curLevel.slib["endingLight"].
    // The King's callbacks index live room entities (throne, rock pile, head).
    // Queen and Dracula use self-contained full-screen sequences.
    internal static string? SceneMap(RoomEnding story)=>story switch
    {
        RoomEnding.King or RoomEnding.Fountain=>"Throne",
        RoomEnding.Collector or RoomEnding.KingCollector=>"Observatory",
        _=>null
    };

    internal static bool MatchesArea(RoomEnding story,string? area)=>story switch
    {
        RoomEnding.King=>area=="Throne",
        RoomEnding.Fountain=>area=="Throne",
        RoomEnding.Collector or RoomEnding.KingCollector=>area=="Observatory",
        RoomEnding.Queen=>area=="QueenArena",
        RoomEnding.Dracula=>area=="DookuArena",
        _=>false
    };

    internal string Encode()=>FormattableString.Invariant($"victory|{Run}|{(int)Step}|{(int)Story}|{Source}|{Serial}|{Scope}");

    internal static bool TryRead(string[] p,long run,int sender,bool host,out EndingSignal value)
    {
        value=default;
        if(run<=0||p.Length!=7||p[0]!="victory"||!Positive(p[1],out var r)||r!=run||
           !Positive(p[2],out var verb)||verb>6||!Positive(p[3],out var kind)||kind>6||
           !Positive(p[4],out var peer)||peer>PartyLimits.MaxPlayers||!Positive(p[5],out var serial))return false;
        var step=(EndingStep)verb;
        if(host ? sender is <2 or >PartyLimits.MaxPlayers||step is not (EndingStep.Offer or EndingStep.Done or EndingStep.Ready)
                : sender!=1||step is not (EndingStep.Play or EndingStep.Advance or EndingStep.Stage))return false;
        if(step==EndingStep.Offer ? peer!=sender||p[6].Length is 0 or >128 : p[6]!="-")return false;
        value=new(run,step,(RoomEnding)kind,(int)peer,serial,p[6]);
        return true;
    }

    private static bool Positive(string s,out long value)=>
        long.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out value)&&value>0;

    internal bool ValidFor(CombatSeat seat,string scope)=>Step==EndingStep.Offer&&
        seat.Epoch==Serial&&seat.Contains(Source)&&MatchesArea(Story,seat.World.Map)&&CoopWorldScope.Matches(scope,Scope);
}

// Acks belong to physical connections, not reusable player numbers. A room may
// lose or replace any of the guests (including the winner) while credits roll.
internal sealed class EndingBarrier(long run,RoomEnding story,int source,long floor)
{
    private readonly long[] ready=new long[PartyLimits.Slots],finished=new long[PartyLimits.Slots];
    internal EndingSignal Signal(EndingStep step)=>new(run,step,story,source,floor,"-");

    internal bool Ready(int peer,long lease,EndingSignal signal)=>
        Record(ready,EndingStep.Ready,peer,lease,signal);
    internal bool Done(int peer,long lease,EndingSignal signal)=>
        Record(finished,EndingStep.Done,peer,lease,signal);

    private bool Record(long[] receipts,EndingStep step,int peer,long lease,EndingSignal signal)
    {
        if(peer is <2 or >PartyLimits.MaxPlayers||lease<=0||signal!=Signal(step))return false;
        receipts[peer]=lease;
        return true;
    }

    internal bool CanPlay(bool local,Func<int,long> connection)=>All(ready,local,connection);
    internal bool CanAdvance(bool local,Func<int,long> connection)=>All(finished,local,connection);
    private static bool All(long[] receipts,bool local,Func<int,long> connection)
    {
        if(!local)return false;
        for(int id=2;id<=PartyLimits.MaxPlayers;id++)
        {
            long lease=connection(id);
            if(lease>0&&lease!=receipts[id])return false;
        }
        return true;
    }
}
