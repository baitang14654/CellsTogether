using System.Globalization;

namespace DeadCellsMultiplayerMod;

// Sound packets only carry a short resource identifier. Never accept a path,
// a file extension, a native channel name or a request for continuous audio.
internal readonly record struct PartySound(long Run,long Seat,int Actor,int Serial,string Key,int X,int Y,int Gain,int Pitch)
{
    private static readonly string[] Folders=["hero","weapon","active","npc","inter","gpfeedback"];
    internal const int LifetimeMs=420;
    internal static string? Id(string? path)
    {
        if(path is not {Length:>9 and <=112} || !path.StartsWith("sfx/",StringComparison.Ordinal) ||
            !path.EndsWith(".wav",StringComparison.Ordinal))return null;
        int i=path.IndexOf('/',4);
        if(i<=4 || i>=path.Length-5)return null;
        int slot=Array.IndexOf(Folders,path[4..i]);
        if(slot<0)return null;
        string name=path[(i+1)..^4];
        // The same samples are used in menus. They require a live purchase
        // or recycling scope, never the general LevelAudio capture path.
        if(slot==4 && name is "pick_buy" or "pick_sell")return null;
        return Allowed(slot,name)?((char)('a'+slot))+name:null;
    }

    private static bool Allowed(int slot,ReadOnlySpan<char> name)
    {
        if(slot<0 || slot>=Folders.Length || name.Length is <2 or >76 ||
           name.Contains("loop",StringComparison.OrdinalIgnoreCase))return false;
        foreach(char c in name)
            if(!char.IsAsciiLetterOrDigit(c) && c!='_' && c!='-')return false;
        return slot switch
        {
            0 or 1=>true,
            2=>name is not ("active_error_l" or "active_error_r" or "active_cooldown" or "active_map_use"),
            3=>name.Length>=6 && (name[^5..^1] is "_hit" or "_atk") && char.IsAsciiDigit(name[^1]),
            4=>name is "rune_ping" or "gold_1" or "absorb" or "pick_active" or "pick_flask" or "pick_food" or "pick_spear" or "pick_weapon" or
                "pick_talisman" or "pick_key" or "pick_buy" or "pick_sell" or "pick_scroll_breakglass" or "pick_precious" or "pick_book" or "pick_blueprint",
            5=>name is "perc_yolo" || name.StartsWith("perk_perfectdodge",StringComparison.Ordinal),
            _=>false
        };
    }

    internal static string? Path(string? id)=>id is {Length:>=3 and <=77} && Allowed(id[0]-'a',id.AsSpan(1))?
        $"sfx/{Folders[id[0]-'a']}/{id[1..]}.wav":null;
    internal const string Purchase="epick_buy";
    internal static string? Recycled(string? path)=>path=="sfx/inter/pick_sell.wav"?"epick_sell":null;

    internal static bool Pickup(string key)=>key is "eabsorb" or "epick_active" or "epick_weapon" or "epick_talisman" or
        "epick_flask" or "epick_spear" or "epick_food" or "epick_book" or "epick_precious" or "epick_blueprint";
    // These sounds are derived locally from confirmed status or a live
    // shrine receipt. They cannot be requested by a standalone SFX packet.
    internal static bool FromState(string key)=>key is "erune_ping" or "ahero_die" or "fperc_yolo" or "epick_scroll_breakglass";
    internal bool Currency=>Key is "egold_1" or "eabsorb";
    internal bool Quiet=>Key.StartsWith("astep",StringComparison.Ordinal) ||
        Key.StartsWith("aarmor_step",StringComparison.Ordinal) || Key.StartsWith("aclimb",StringComparison.Ordinal);
    internal bool Valid(CombatSeat seat,long run,int actor)=>Run==run && Run>0 && Seat==seat.Epoch && Seat>0 &&
        Actor==actor && seat.Contains(Actor) && seat.Count>1 && seat.World.IsValid && Serial>0 &&
        X is >=0 and <=1200024 && Y is >=0 and <=1200024 && Gain is >=1 and <=150 && Pitch is >=45 and <=205 &&
        Key is {Length:>=3 and <=77} && Allowed(Key[0]-'a',Key.AsSpan(1));

    internal string Encode()=>FormattableString.Invariant($"sfx|{Run}|{Seat}|{Actor}|{Serial}|{Key}|{X}|{Y}|{Gain}|{Pitch}");
    internal static PartySound? Parse(string[] p,CombatSeat seat,long run,int sender,bool atHost,int local)
    {
        const NumberStyles style=NumberStyles.None;
        var inv=CultureInfo.InvariantCulture;
        if(p.Length!=10 || p[0]!="sfx" || !long.TryParse(p[1],style,inv,out long epoch) ||
            !long.TryParse(p[2],style,inv,out long group) || !int.TryParse(p[3],style,inv,out int who) ||
            !int.TryParse(p[4],style,inv,out int serial) || !int.TryParse(p[6],style,inv,out int x) ||
            !int.TryParse(p[7],style,inv,out int y) || !int.TryParse(p[8],style,inv,out int gain) ||
            !int.TryParse(p[9],style,inv,out int pitch) || who==local ||
            (atHost?local!=1 || sender!=who:sender!=1 || !seat.Contains(local)))return null;
        var sound=new PartySound(epoch,group,who,serial,p[5],x,y,gain,pitch);
        return !FromState(sound.Key) && sound.Valid(seat,run,who)?sound:null;
    }

    internal bool Near(double x,double y,double tiles)=>
        (X-x)*(X-x)+(Y-y)*(Y-y)<=tiles*tiles*24*24;

    internal double Volume(double x,double y,double setting)
    {
        if(!double.IsFinite(setting) || setting<=0 || !Near(x,y,32))return 0;
        double distance=Math.Sqrt((X-x)*(X-x)+(Y-y)*(Y-y))/24;
        double far=Currency?12:Quiet?17:32;
        double fade=Math.Clamp((far-distance)/(far-6),0,1);
        return Math.Min(1,setting)*Math.Min(1.15,Gain*.01)*fade*(Currency?.45:Quiet?.72:1);
    }
}

// A fresh teammate status, including the first one on a late join, is a
// snapshot. Only subsequent changes within that floor have a sound.
internal sealed class PartyLifeSounds
{
    private long run,seat,stamp,episode;
    private bool down;
    internal string? Observe(long room,long group,long fallen,long now)
    {
        bool fresh=room>0 && group>0 && room==run && group==seat && now>=stamp && now-stamp<=4800;
        if(room!=run || group!=seat)episode=0;
        run=room;seat=group;stamp=now;
        if(fallen>0)
        {
            if(fallen<=episode)return null;
            episode=fallen;
            bool wasDown=down;
            down=true;
            return fresh && !wasDown?"ahero_die":null;
        }
        bool up=down;
        down=false;
        return fresh && up?"fperc_yolo":null;
    }
}

// Bounded per speaker, not one shared cooldown that lets a machine gun
// drown out another player's dodge. Never delay old sounds for a later frame.
internal sealed class SoundWindow
{
    private long run,seat,stamp;
    private int serial;
    private readonly long[] missingUntil=new long[5];
    private double budget;
    private readonly Dictionary<string,long> heard=new(StringComparer.Ordinal);
    private bool TakeSerial(int next,long now)
    {
        // Several actions share a tick. Unreliable delivery may put a shield
        // impact just ahead of a jump. Remember only short, still-open gaps.
        if(next<1)return false;
        if(next>serial)
        {
            int gap=next-serial;
            for(int i=missingUntil.Length-1;i>0;i--)
                missingUntil[i]=gap>i?now+100:missingUntil[i-gap];
            serial=next;
            return true;
        }
        int offset=serial-next;
        if(offset>=missingUntil.Length || missingUntil[offset]==0 || missingUntil[offset]<now)return false;
        missingUntil[offset]=0;
        return true;
    }
    internal bool Accept(PartySound value,long now)
    {
        if(run!=value.Run || seat!=value.Seat)
        {
            run=value.Run;seat=value.Seat;stamp=now;serial=0;budget=7;heard.Clear();Array.Clear(missingUntil);
        }
        if(now<stamp || !TakeSerial(value.Serial,now))return false;
        budget=Math.Min(7,budget+(now-stamp)*.020);
        stamp=now;
        // Reserve two slots for attacks and movement during a loot burst.
        if(budget<(value.Currency?3:1) || heard.TryGetValue(value.Key,out long previous) &&
           now-previous<(value.Currency?320:value.Quiet?68:32))return false;
        if(heard.Count>=48)heard.Clear();
        heard[value.Key]=now;
        budget--;
        return true;
    }
}
