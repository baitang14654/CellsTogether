namespace DeadCellsMultiplayerMod;

// #9385 can replant a vacated cell. A delayed tap belongs to the prior
// body even if the grid and the boss are unchanged.
internal sealed class GardenPlants
{
    private readonly Dictionary<(int X,int Y),(int Uid,int Number)> live=new();
    internal int Register(int x,int y,int uid)
    {
        if(x<0 || y<0 || uid<=0)return 0;
        live.TryGetValue((x,y),out var last);
        if(last.Uid==uid)return last.Number;
        live[(x,y)]=(uid,last.Number+1);
        return last.Number+1;
    }

    internal int Birth(int x,int y,int uid)=>
        live.TryGetValue((x,y),out var v) && v.Uid==uid?v.Number:0;
}

internal readonly record struct GardenPlant(long Run,long Epoch,int Generation,int Boss,int X,int Y,int Birth)
{
    internal string Encode(bool owner)=>FormattableString.Invariant(
        $"{(owner?"gardenFuse":"gardenTap")}|{Run}|{Epoch}|{Generation}|{Boss}|{X}|{Y}|{Birth}");

    private bool CanReceive(CombatSeat s,int local,int sender,bool drives) =>
        Birth>0 && Run>0 && Boss>0 && X>=0 && Y>=0 && Epoch>0 &&
        s.MotionOwner==0 && s.Epoch==Epoch && s.World.Generation==Generation &&
        s.Contains(local) && s.Contains(sender) && sender!=local &&
        (local==s.Owner)==drives && (sender==s.Owner)!=drives;

    internal bool CanAwaitHoe(CombatSeat seat,int local) => CanReceive(seat,local,seat.Owner,false);

    internal bool Matches(string[] p,CombatSeat s,int local,int sender,bool drives) =>
        p.Length==8 && CanReceive(s,local,sender,drives) && string.Join('|',p)==Encode(!drives);
}
