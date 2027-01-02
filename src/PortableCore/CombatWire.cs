using System.Globalization;
namespace DeadCellsMultiplayerMod;

// The only messages that may cross a delegated combat link. Room control,
// transitions, authentication, permanent progression and chat stay on CT1.
internal static class CombatWire
{
    private const int FromOwner=1, ToOwner=2, Both=3, PersonalFrame=4;
    internal const int RealtimeBytes = 1150;
    // FM| + long.MaxValue + |4|3|
    internal const int MoveBytes = RealtimeBytes - 27;
    internal const string Lift = "INTERELEVSTATE|";
    internal static int Direction(ReadOnlySpan<char> line)
    {
        int cut=line.IndexOf('|');
        if(cut<1)return 0;
        var verb=line[..cut];
        if(verb.SequenceEqual("CT1"))
        {
            line=line[(cut+1)..];
            int end=line.IndexOf('|');
            if(end<=0 || line.Length>508)return 0;
            return line[..end] switch
            {
                "banner" or "gardenFuse" or "zDoorState" or "tDoorState" => FromOwner,
                "bannerHit" or "gardenTap" => ToOwner,
                "vis" or "rvis" => PersonalFrame,
                "prewarn" or "fxBoss" or "bossFocus" or "teamStrike" or "choke" or "gripCancel" or "queenCancel" or "restore" or "roster" or "hpReceipt" or "guard" or "shieldOpen" or
                "orb" or "turned" or "miss" or "gone" or "sickles" => FromOwner,
                "qact" or "qprop" or "qarrow" => ToOwner,
                "repair" or "gripContact" or "queenContact" or "keeperContact" or "sickleBreak" or "mobControl" or "shieldStop" or "shieldParried" or "parry" or "winterAsk" => ToOwner,
                "winter" or "pylon" => Both,
                _=>0
            };
        }
        return verb switch
        {
            "MOBMOVE" or "MOBATK" or "MOBDIE" or "MOBREG"=>FromOwner,
            "MOBHIT" or "MOBDRAW"=>ToOwner,
            "MOBSTATE" or "MOBSTATE2" or "MOBEVENT" or "INTERELEVSTATE"=>Both,
            _=>0
        };
    }

    internal static bool Scoped(string line)=>line.StartsWith("MOB",StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith(Lift,StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("CT1|",StringComparison.Ordinal) && Direction(line.AsSpan().TrimEnd())!=0;
    internal static bool RejectPlain(CombatSeat? seat,string line)=>seat is {Delegated:true} && Scoped(line);

    // A delegated owner acts as the simulator for gameplay commands. Personal
    // visuals still belong to the player whose body or prop is rendered.
    private static bool WorldDoor(ReadOnlySpan<char> body)=>
        body.StartsWith("CT1|zDoorState|",StringComparison.Ordinal) ||
        body.StartsWith("CT1|tDoorState|",StringComparison.Ordinal);

    internal static int DeliveredAs(CombatSeat seat,int from,string body)=>
        from==(WorldDoor(body)?seat.MapOwner:seat.Owner) && !Visual(body)?1:from;

    internal static string? Wrap(CombatSeat seat,int sender,string line,int dest=0)
    {
        if(seat.Count<=1)return null;
        for(int i=seat.HostedArena?1:2;i<=PartyLimits.MaxPlayers;i++)
            if((dest==0 || dest==i) && Allows(seat,sender,i,line.AsSpan().TrimEnd()))
                return FormattableString.Invariant($"FM|{seat.Epoch}|{sender}|{dest}|{line}");
        return null;
    }

    internal static bool Visual(ReadOnlySpan<char> body) =>
        body.StartsWith("CT1|vis|",StringComparison.Ordinal) || body.StartsWith("CT1|rvis|",StringComparison.Ordinal);

    private static bool Shot(ReadOnlySpan<char> body) =>
        body.StartsWith("CT1|orb|",StringComparison.Ordinal) || body.StartsWith("CT1|gone|",StringComparison.Ordinal) ||
        body.StartsWith("CT1|turned|",StringComparison.Ordinal) || body.StartsWith("CT1|miss|",StringComparison.Ordinal) ||
        body.StartsWith("CT1|parry|",StringComparison.Ordinal);

    internal static bool Motion(ReadOnlySpan<char> body) =>
        body.StartsWith("MOBMOVE|",StringComparison.Ordinal) || body.StartsWith("MOBATK|",StringComparison.Ordinal) || Shot(body);

    internal static bool Allows(CombatSeat seat,int from,int to,ReadOnlySpan<char> body)
    {
        if (seat.Count<=1 || from==to || !seat.Contains(from) || !seat.Contains(to)) return false;
        // MOBEVENT can encode a kill. The parked presenter may only publish
        // movement, attacks and their projectiles. A peer may request a parry.
        if(!seat.Delegated)
        {
            if(seat.MotionOwner<2 || seat.Contains(1) || !Motion(body))return false;
            if(!Shot(body))return from==seat.MotionOwner;
            if(Direction(body)==0)return false;
            var payload=body[4..];
            payload=payload[(payload.IndexOf('|')+1)..];
            int split=payload.IndexOf('|');
            var w=seat.World;
            if(split<=0 || split>=payload.Length-1 ||
                !payload[..split].SequenceEqual(CoopWorldScope.Encode(w.Map,w.Run,w.Seed,w.Branch,w.Layout)))return false;
            return body.StartsWith("CT1|parry|",StringComparison.Ordinal) ? to==seat.MotionOwner : from==seat.MotionOwner;
        }
        int kind=Direction(body);
        if(WorldDoor(body))return kind==FromOwner && from==seat.MapOwner;
        if(body.StartsWith(Lift,StringComparison.Ordinal))
        {
            // A passenger can request a stop. Only the car's simulator
            // may publish positions. Verify both actor and shaft layout.
            var data=body[Lift.Length..];
            if(data.Length is <15 or >240 || data[0]!='0'+from || data[1]!='|' ||
                data.Count('|')!=7 || (from!=seat.Owner && to!=seat.Owner))return false;
            var grid=seat.World;
            var scope=CoopWorldScope.Encode(grid.Map,grid.Run,grid.Seed,grid.Branch,grid.Layout);
            return scope.Length>0 && data[(data.LastIndexOf('|')+1)..].SequenceEqual(scope);
        }
        if (kind==PersonalFrame)
        {
            // Each player draws their own pose and devices, including the
            // two non-owning guests of a three-person floor. No one may
            // publish a different player's frames. Receivers also check
            // the layout and parse the entire visual before rendering it.
            var data=body[(body[4]=='v'?8:9)..];
            int cut=data.IndexOf('|');
            return cut is >0 and <110 && data.Length>cut+3 && data[cut+1]=='0'+from && data[cut+2]=='|';
        }
        return (from==seat.Owner || to==seat.Owner) && (kind & (from==seat.Owner ? FromOwner : ToOwner))!=0;
    }

    internal static bool Decode(string packet,out long epoch,out int from,out int dest,out string body,bool arena=false)
    {
        body="";
        if(!Header(packet,out epoch,out from,out dest,out int offset,arena))return false;
        body=packet[offset..].TrimEnd('\r','\n');
        return body.AsSpan().IndexOfAny('\r','\n','\0')<0 && Direction(body)!=0;
    }

    // Only replaceable positions and camera interest can be dropped if an
    // earlier write is in flight. In particular a full state is a keyframe.
    internal static bool Replaceable(string packet)
    {
        if(!Header(packet,out _,out _,out _,out int offset))return false;
        var body=packet.AsSpan(offset);
        return body.StartsWith("MOBMOVE|",StringComparison.Ordinal) ||
            body.StartsWith("MOBDRAW|",StringComparison.Ordinal);
    }

    private static bool Header(string packet,out long epoch,out int from,out int dest,out int offset,bool arena=false)
    {
        epoch=from=dest=offset=0;
        if(!packet.StartsWith("FM|",StringComparison.Ordinal) || packet.Length is <12 or >1_100_000)return false;
        int cut=packet.IndexOf('|',3);
        if(cut is <4 or >22 || cut+6>=packet.Length || packet[cut+2]!='|' || packet[cut+4]!='|' ||
            !long.TryParse(packet.AsSpan(3,cut-3),NumberStyles.None,CultureInfo.InvariantCulture,out epoch) || epoch<=0)return false;
        from=packet[cut+1]-'0';dest=packet[cut+3]-'0';
        if(from is <1 or >PartyLimits.MaxPlayers || dest is <0 or >PartyLimits.MaxPlayers || dest==from || !arena && (from==1 || dest==1))return false;
        offset=cut+5;
        return true;
    }
}
