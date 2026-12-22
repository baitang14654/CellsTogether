namespace DeadCellsMultiplayerMod.Interaction;

public readonly struct InterDoorEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly string Action;
    public readonly bool Broken;
    public readonly string LevelId;

    public InterDoorEvent(int userId, double x, double y, string action, bool broken, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Action = action ?? string.Empty;
        Broken = broken;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterElevatorEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly long Sequence;
    public readonly string LevelId;

    public InterElevatorEvent(int userId, double x, double y, long sequence, string levelId = "")
    {
        UserId = userId;
        X = x;
        Y = y;
        Sequence = sequence;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterElevatorStateEvent
{
    public readonly int UserId;
    public readonly double AnchorX;
    public readonly double AnchorY;
    public readonly long Sequence;
    public readonly double TargetY;
    public readonly double PlatformY;
    public readonly bool Moving;
    public readonly string LevelId;

    public InterElevatorStateEvent(
        int userId,
        double anchorX,
        double anchorY,
        long sequence,
        double targetY,
        double platformY,
        bool moving,
        string levelId = "")
    {
        UserId = userId;
        AnchorX = anchorX;
        AnchorY = anchorY;
        Sequence = sequence;
        TargetY = targetY;
        PlatformY = platformY;
        Moving = moving;
        LevelId = levelId ?? string.Empty;
    }
}

public enum InterActivatorKind : byte { Legacy, Plate, Button, RushTier }

internal static class InterActivatorAddress
{
    // Original BossRushTierHotel.setActivated f22389 compares exactly these three values.
    internal static bool IsTier(string? name) => name is "Brutality" or "Survival" or "Tactic";

    internal static string? Wire(InterActivatorKind kind,string? tier) => kind switch {
        InterActivatorKind.Legacy when string.IsNullOrEmpty(tier) => "",
        InterActivatorKind.Plate when string.IsNullOrEmpty(tier) => "p",
        InterActivatorKind.Button when string.IsNullOrEmpty(tier) => "b",
        InterActivatorKind.RushTier when IsTier(tier) => "t:"+tier,
        _ => null
    };

    internal static bool Decode(string tag,out InterActivatorKind kind,out string tier)
    {
        tier=string.Empty;
        switch(tag)
        {
            case "p": kind=InterActivatorKind.Plate; return true;
            case "b": kind=InterActivatorKind.Button; return true;
        }
        if(tag.StartsWith("t:",StringComparison.Ordinal) && IsTier(tag[2..]))
        { kind=InterActivatorKind.RushTier; tier=tag[2..]; return true; }
        kind=InterActivatorKind.Legacy; return false;
    }

    // An older sender didn't say what was operated. Absence of a discriminator
    // must never turn a latched button heartbeat into an unrelated plate pulse,
    // or the three native activated tier siblings into three player choices.
    internal static bool MayProject(InterActivatorKind requested,InterActivatorKind actual,
        bool legacyMixedKinds) => requested==InterActivatorKind.Legacy
        ? !legacyMixedKinds && actual is InterActivatorKind.Plate or InterActivatorKind.Button
        : requested==actual;
}

public readonly struct InterPressurePlateEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly long Sequence;
    public readonly string LevelId;
    public readonly InterActivatorKind Kind;
    public readonly string Tier;

    public InterPressurePlateEvent(int userId, double x, double y, long sequence, string levelId = "",
        InterActivatorKind kind=InterActivatorKind.Legacy,string tier="")
    {
        UserId = userId;
        X = x;
        Y = y;
        Sequence = sequence;
        LevelId = levelId ?? string.Empty;
        Kind=kind;
        Tier=tier ?? string.Empty;
    }
}

public readonly struct InterTreasureChestEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterTreasureChestEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterVineLadderEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterVineLadderEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterTeleportEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterTeleportEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct BossHeroTeleportEvent
{
    public readonly int UserId;
    public readonly double X;
    public readonly double Y;
    public readonly int Dir;

    public BossHeroTeleportEvent(int userId, double x, double y, int dir)
    {
        UserId = userId;
        X = x;
        Y = y;
        Dir = dir;
    }
}

// Hero.breakBreakableGround f2048: parameters are TILE contacts, not pixels.
internal readonly record struct NativeGroundCell(int X,int Y)
{
    internal static bool TryRead(double x,double y,out NativeGroundCell cell)
    {
        cell=default;
        if(!double.IsFinite(x) || !double.IsFinite(y) || x!=Math.Truncate(x) || y!=Math.Truncate(y) ||
            x<0 || x>int.MaxValue || y< -1 || y>int.MaxValue)return false;
        cell=new((int)x,(int)y);return true;
    }
    internal bool Matches(int left,int row,int width) =>
        width>=0 && (long)row==(long)Y+1 && X>=left && (long)X<=(long)left+width;
}

public readonly struct InterBreakableGroundEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string LevelId;

    public InterBreakableGroundEvent(double x, double y, string levelId = "")
    {
        X = x;
        Y = y;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterBossRuneUpdateCellsEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly bool Add;
    public readonly string LevelId;

    public InterBossRuneUpdateCellsEvent(double x, double y, bool add, string levelId = "")
    {
        X = x;
        Y = y;
        Add = add;
        LevelId = levelId ?? string.Empty;
    }
}

public readonly struct InterPortalEvent
{
    public readonly double X;
    public readonly double Y;
    public readonly string Action;
    public readonly string LevelId;

    public InterPortalEvent(double x, double y, string action, string levelId = "")
    {
        X = x;
        Y = y;
        Action = action ?? string.Empty;
        LevelId = levelId ?? string.Empty;
    }
}
