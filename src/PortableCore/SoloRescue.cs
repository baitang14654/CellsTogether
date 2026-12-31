using System.Globalization;

namespace DeadCellsMultiplayerMod;

internal readonly record struct SoloUse(string Key, NativeWorldWitness Floor);

// A prompt is tied to the actual wallet, life and seat that were shown.
// Never spend automatically on death, on a key repeat, or after a room change.
internal readonly record struct SoloRescue(long ActorEpoch, long Seat, long Down, int Wallet)
{
    // Unknown or scripted maps must retain their original defeat rules.
    internal static bool AllowsMap(string map) => map is
        "PrisonStart" or "PrisonCourtyard" or "SewerShort" or "PrisonDepths" or "PrisonCorrupt" or
        "PrisonRoof" or "Ossuary" or "SewerDepths" or "StiltVillage" or "AncientTemple" or
        "Cemetery" or "ClockTower" or "Crypt" or "Cavern" or "Castle" or "Distillery" or
        "Astrolab" or "Greenhouse" or "Swamp" or "Tumulus" or "Cliff" or "BoatDock" or
        "Shipwreck" or "Bank" or "PurpleGarden" or "DookuCastle" or "DookuCastleHard";

    internal const int HoldMs = 2000;
    internal const int Minimum = 100;
    internal int Price => Wallet is >=Minimum and <=100_000_000 ?
        Math.Max(Minimum,(Wallet+2)/3) : 0;
    internal bool Valid => ActorEpoch>0 && Seat>0 && Down>0 && Price>0;
    internal string Encode(string action) =>
        FormattableString.Invariant($"solo|{action}|{ActorEpoch}|{Seat}|{Down}|{Wallet}");
    internal static SoloRescue? Read(string[] p)
    {
        if (p.Length!=6 || p[0]!="solo" || p[1] is not ("ask" or "ok" or "deny" or "used") ||
            !long.TryParse(p[2],NumberStyles.None,CultureInfo.InvariantCulture,out var run) ||
            !long.TryParse(p[3],NumberStyles.None,CultureInfo.InvariantCulture,out var seat) ||
            !long.TryParse(p[4],NumberStyles.None,CultureInfo.InvariantCulture,out var down) ||
            !int.TryParse(p[5],NumberStyles.None,CultureInfo.InvariantCulture,out var wallet)) return null;
        var request=new SoloRescue(run,seat,down,wallet);
        return request.Valid ? request : null;
    }
}
