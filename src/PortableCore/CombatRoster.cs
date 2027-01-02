namespace DeadCellsMultiplayerMod;

// One allocation per distinct native grid. The game owns residency and
// readiness, callers pass the already filtered witnesses and live mask.
internal static class CombatRoster
{
    internal static void Assign(CombatSeat?[] assignments, CombatSeat?[] prior,
        NativeWorldWitness here, IReadOnlyDictionary<int,WorldPeerFrame> worldPeerWitnesses,
        int seen, int menus, int down, bool freeRoutes, ref long seatSerial,
        Func<NativeWorldWitness,bool> resident, Action<CombatSeat>? issued = null,
        Func<NativeWorldWitness,int,(long Id,int Driver)>? encounter=null)
    {
        int remaining=seen;
        for(int peer=2;peer<=PartyLimits.MaxPlayers;peer++)
        {
            if((seen & (1<<peer))==0){assignments[peer]=null;continue;}
            if((remaining & (1<<peer))==0)continue;
            var grid=worldPeerWitnesses[peer].World;
            int mask=here.SameGrid(grid)?2:0;
            for(int id=2;id<=PartyLimits.MaxPlayers;id++)
                if((remaining & (1<<id))!=0 && grid.SameGrid(worldPeerWitnesses[id].World))mask|=1<<id;
            remaining&=~mask;
            var previous=prior.FirstOrDefault(s=>s!=null && s.World.SameGrid(grid) && (s.Contains(s.Owner) || s.MotionOwner!=0));
            // Preserve the verified HP ledger for resident side rooms. An unloaded
            // floor gets a live player to drive its AI instead of a second game.
            bool parked=(mask&2)==0 && resident(grid);
            bool allow=!here.SameBranch(grid) && (freeRoutes || grid.Map==here.Map);
            int owner=CombatSeat.Elect(mask,previous?.MapOwner??0,parked || !allow);
            int motion=parked?CombatSeat.ElectMotion(mask,previous?.MotionOwner??0,menus|down):0;
            var battle=freeRoutes && (allow || (mask&2)!=0)
                ? encounter?.Invoke(grid,mask)??default : default;
            int survey=0;
            if(battle.Id>0)
            {
                int map=CombatSeat.Elect(mask,previous?.MapOwner??0,false);
                owner=battle.Driver is >=1 and <=PartyLimits.MaxPlayers && (mask&(1<<battle.Driver))!=0
                    ? battle.Driver : CombatSeat.Elect(mask,previous?.Owner??0,false);
                if(map>1 && map!=owner)survey=map;
                motion=0;
            }
            var seat=assignments[peer];
            if(seat==null || !seat.World.SameGrid(grid) || seat.Owner!=owner || seat.Mask!=mask || seat.MotionOwner!=motion || seat.Arena!=battle.Id || seat.MapDelegate!=survey)
            {
                seat=new CombatSeat(grid,++seatSerial,owner,mask){MotionOwner=motion,Arena=battle.Id,MapDelegate=survey};
                issued?.Invoke(seat);
            }
            for(int id=2;id<=PartyLimits.MaxPlayers;id++)
            {
                if(!seat.Contains(id))continue;
                assignments[id]=seat;
            }
        }
    }

    internal static CombatSeat? Accept(int sender, int local, string[] fields, long last, NativeWorldWitness here)
    {
        if (sender != 1 || CombatSeat.Parse(fields,local) is not {} seat ||
            seat.Epoch < last || !seat.World.SameGrid(here)) return null;
        return seat;
    }
}
