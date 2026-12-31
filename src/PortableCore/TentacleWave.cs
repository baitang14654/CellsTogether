namespace DeadCellsMultiplayerMod;

internal readonly record struct TentacleWave(int Number, int Count, bool Sweep)
{
    internal bool Valid => Number is >=1 and <=32 && Count is >=1 and <=12;
    internal string Wire => FormattableString.Invariant($"{Number}:{Count}:{(Sweep?1:0)}");

    internal static TentacleWave Read(string token)
    {
        var p=token.Split(':');
        if (p.Length!=3 || !int.TryParse(p[0],out int id) || !int.TryParse(p[1],out int n) ||
            p[2] is not ("0" or "1")) return default;
        var wave = new TentacleWave(id,n,p[2]=="1");
        return wave.Valid ? wave : default;
    }
}
