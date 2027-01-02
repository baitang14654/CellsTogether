namespace DeadCellsMultiplayerMod;

// One press is bound to the chosen native door on one verified grid. A second
// press after walking away gets a different token, even at the same door.
internal readonly record struct DoorConsent(long Room,long Seat,long Order,long Token,bool Shortcut,string Kind,string To,long Anchor=0)
{
    internal bool Valid => Room>0 && Seat>0 && Order>0 && Token>=0 &&
        (Shortcut?Anchor>0 && Anchor!=Token:Anchor==0) &&
        (Token==0 ? !Shortcut && Kind=="" && To=="" :
         NativeWorldRecipe.Name(Kind,64) && (To=="" || NativeWorldRecipe.Name(To,64)));

    internal bool Matches(long room,long seat,string kind,string to) =>
        Token>0 && Room==room && Seat==seat && Kind==kind && To==to;

    internal bool NewerThan(DoorConsent previous) =>
        Room!=previous.Room || Seat>previous.Seat || Seat==previous.Seat && Order>previous.Order;

    internal string Encode()=>Shortcut?
        FormattableString.Invariant($"{Room},{Seat},{Order},{Token},1,{Kind},{To},{Anchor}"):
        FormattableString.Invariant($"{Room},{Seat},{Order},{Token},0,{Kind},{To}");

    internal static bool Parse(string wire,out DoorConsent choice)
    {
        choice=default;
        if(wire.Length>236)return false;
        var p=wire.Split(',');
        long anchor=0;
        if(p.Length is not (7 or 8) || !long.TryParse(p[0],out var room) || !long.TryParse(p[1],out var seat) ||
           !long.TryParse(p[2],out var order) || !long.TryParse(p[3],out var token) ||
           (p.Length==7?p[4]!="0":p[4]!="1" || !long.TryParse(p[7],out anchor)))return false;
        choice=new(room,seat,order,token,p[4]=="1",p[5],p[6],anchor);
        return choice.Valid;
    }

    // A shortcut accepts one particular physical press. A different person
    // activating the same door later cannot inherit another player's F5.
    internal static bool Endorsed(ReadOnlySpan<long> tokens,ReadOnlySpan<long> anchors)
    {
        if(tokens.Length!=PartyLimits.Slots || anchors.Length!=PartyLimits.Slots)return false;
        bool physical=false;
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
        {
            if(anchors[id]==0)
            {
                physical|=tokens[id]>0;
                continue;
            }
            if(anchors[id]<0 || tokens[id]<=0 || anchors[id]==tokens[id])return false;
            bool found=false;
            for(int other=1;other<=PartyLimits.MaxPlayers;other++)
                if(anchors[other]==0 && tokens[other]==anchors[id])found=true;
            if(!found)return false;
        }
        return physical;
    }

    internal const int Lifetime=2000;
    internal static bool Fresh(long age)=>age is >=0 and <=Lifetime;
}

// A zero slot is absent, -1 may follow ONLY while downed, every living
// participant supplies their own positive token. A receipt is not a command
// to follow whoever currently occupies the host slot.
internal readonly record struct DoorReceipt(long Room,long Seat,string Kind,
    long One,long Two,long Three,long Four,long Five=0,long Six=0,long Seven=0,long Eight=0)
{
    internal static DoorReceipt Create(long room,long seat,string kind,ReadOnlySpan<long> tokens) =>
        tokens.Length!=PartyLimits.Slots ? default : new(room,seat,kind,
            tokens[1],tokens[2],tokens[3],tokens[4],tokens[5],tokens[6],tokens[7],tokens[8]);

    internal long Token(int id)=>id switch
    {
        1=>One,2=>Two,3=>Three,4=>Four,5=>Five,6=>Six,7=>Seven,8=>Eight,_=>0
    };

    internal bool Valid
    {
        get
        {
            if(Room<=0 || Seat<=0 || One==0 || !NativeWorldRecipe.Name(Kind,64))return false;
            bool guest=false,living=false;
            for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            {
                long token=Token(id);
                if(token< -1)return false;
                guest|=id>1 && token!=0;
                living|=token>0;
            }
            return living && guest;
        }
    }

    internal bool Agrees(int id,long room,long seat,long localToken,bool downed) =>
        Valid && Room==room && Seat==seat && (downed ? Token(id)==-1 : localToken>0 && Token(id)==localToken);

    internal string Encode()=>FormattableString.Invariant(
        $"{Room},{Seat},{Kind},{One},{Two},{Three},{Four},{Five},{Six},{Seven},{Eight}");

    internal static bool Parse(string wire,out DoorReceipt receipt)
    {
        receipt=default;
        if(wire.Length>64+20*(PartyLimits.MaxPlayers+2))return false;
        var p=wire.Split(',');
        if(p.Length!=3+PartyLimits.MaxPlayers || !long.TryParse(p[0],out var room) ||
           !long.TryParse(p[1],out var seat))return false;
        Span<long> tokens=stackalloc long[PartyLimits.Slots];
        for(int id=1;id<=PartyLimits.MaxPlayers;id++)
            if(!long.TryParse(p[2+id],out tokens[id]))return false;
        receipt=Create(room,seat,p[2],tokens);
        return receipt.Valid;
    }
}
