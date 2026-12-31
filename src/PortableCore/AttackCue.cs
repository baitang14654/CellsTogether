namespace DeadCellsMultiplayerMod;

/// <summary>The host's native attack FX, not a prediction from the attack animation.</summary>
internal readonly record struct AttackCue(string Scope,int MobId,int Serial)
{
    internal const long LifetimeMs=320;

    internal static bool TryRead(string[] fields,string activeScope,out AttackCue cue)
    {
        cue=default;
        if(fields.Length!=4 || fields[0]!="prewarn" || !CoopWorldScope.Matches(activeScope,fields[1]) ||
            !int.TryParse(fields[2],out int id) || id is <1 or >10000000 ||
            !int.TryParse(fields[3],out int serial) || serial<=0) return false;
        cue=new(activeScope,id,serial);
        return true;
    }
}
