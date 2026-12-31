namespace DeadCellsMultiplayerMod;

internal static class CoopCombatScopeRules
{
    internal static bool SameBranch(NativeWorldWitness local,NativeWorldWitness other)=>
        local.IsValid && other.IsValid && local.Run==other.Run &&
        string.Equals(local.Map,other.Map,StringComparison.Ordinal) && local.Branch==other.Branch;

    internal static bool SiblingBranch(NativeWorldWitness local,NativeWorldWitness other)=>
        local.IsValid && other.IsValid && local.Run==other.Run &&
        string.Equals(local.Map,other.Map,StringComparison.Ordinal) && local.Branch!=other.Branch;

    internal static bool IsBehindFacing(double actorX,double originX,int facing)=>
        (facing is -1 or 1) && double.IsFinite(actorX) && double.IsFinite(originX) &&
        (actorX-originX)*facing < -8.0;

    // AmazonSurvival.initSkills (HL 7064): the missed first melee can chain into
    // an independently charged second strike. The replica must not complete
    // either windup before the host. Do not take ownership of jumps or ball throws.
    internal static bool IsAuthorityTimedAmazonMelee(bool survival,string skill) =>
        skill=="cc" || survival && skill=="cc2";

    internal enum GridCue { Other, Ignore, Prepare, Finish }
    // The original giant hand selects a pattern *before* starting its windup
    // (HandBase.startAction, HL 7770). Both boundaries need that same pattern.
    internal static GridCue HandGridCue(string skill) => skill switch
    {
        "@oldprep:shootGrid" => GridCue.Prepare,
        "@oldcc:shootGrid" => GridCue.Finish,
        "shootGrid" => GridCue.Ignore,
        _ => skill.EndsWith(":shootGrid",StringComparison.Ordinal) ? GridCue.Ignore : GridCue.Other
    };

    // Vanilla defaults a missing mode to false. Preserve the existing alternate
    // true mode once after an ordinary false return, never retry identical
    // arguments or catch exceptions after a native callback may have run.
    internal static bool PrepareDistinctNativeModes<T>(T skill,int? data,Func<T,bool?,int?,bool> prepare)=>
        prepare(skill,null,data) || prepare(skill,true,data);

    internal static int NativeFxCell(double x,double y) =>
        HashCode.Combine((int)Math.Floor(x/24.0),(int)Math.Floor(y/24.0));

    // Existing attack-data field; reserve a positive tag and preserve 1/4-pixel
    // native coordinates. This payload is only used by Beholder's plain dash.
    internal static bool TryPackNativeDash(double x,double y,out int packed)
    {
        packed=0;
        if(!double.IsFinite(x) || !double.IsFinite(y) || x<0 || y<0 || x>8191.75 || y>8191.75)return false;
        packed=(1<<30)|((int)Math.Round(x*4)<<15)|(int)Math.Round(y*4);
        return true;
    }

    internal static bool TryUnpackNativeDash(int? packed,int widthPx,int heightPx,out double x,out double y)
    {
        x=y=0;
        if(packed is not >=(1<<30) || widthPx<=0 || heightPx<=0)return false;
        int n=packed.Value;
        x=((n>>15)&0x7fff)/4.0;
        y=(n&0x7fff)/4.0;
        return x<widthPx && y<heightPx;
    }

    // Collector.hx:820-840 feeds integer target CELLS, not the Beholder's
    // quarter-pixel coordinates, into its original CollectorBomb callback.
    // Distinct positive tag on the existing skill data field (no new packet).
    internal static bool TryPackCollectorCell(double x,double y,out int packed)
    {
        packed=0;
        if(!double.IsFinite(x) || !double.IsFinite(y) || x!=Math.Truncate(x) || y!=Math.Truncate(y) ||
           x<0 || y<0 || x>16383 || y>32767)return false;
        packed=(1<<29)|((int)x<<15)|(int)y;
        return true;
    }
    internal static bool TryUnpackCollectorCell(int? payload,int width,int height,out int x,out int y)
    {
        x=y=0;
        if(payload is not (>=(1<<29) and <(1<<30)) || width<=0 || height<=0)return false;
        int bits=payload.Value;
        x=(bits>>15)&0x3fff; y=bits&0x7fff;
        return x<width && y<height;
    }

    internal static bool MayConsiderBranchIntent(double x,double y,int heroCellX,int heroCellY,double scale)=>
        double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(scale) && scale>0 &&
        Math.Abs(x-(heroCellX+0.5)*scale)<=scale*15 &&
        Math.Abs(y-(heroCellY+0.5)*scale)<=scale*8;

    // Ranged weapons, turrets, owls, dashes and vertical drops inside a sublevel
    // can legitimately land well beyond 15x8 tiles from a sampled location beacon.
    internal static bool MayConsiderBranchCombatIntent(double x,double y,int heroCellX,int heroCellY,double scale)=>
        double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(scale) && scale>0 &&
        Math.Abs(x-(heroCellX+0.5)*scale)<=scale*36 &&
        Math.Abs(y-(heroCellY+0.5)*scale)<=scale*24;

    // Covers Tick's 20-tile native reveal radius plus peer motion between beacons.
    internal static bool MayConsiderBranchWakeIntent(double x,double y,int heroCellX,int heroCellY,double scale)=>
        double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(scale) && scale>0 &&
        Math.Abs(x-(heroCellX+0.5)*scale)<=scale*28 &&
        Math.Abs(y-(heroCellY+0.5)*scale)<=scale*18;

    // Parked host sublevel twins never move, while live guest mobs chase, teleport
    // and drop ledges across the sublevel. Accept hits within the level bounds and
    // a generous step envelope from the last verified position (or spawn origin).
    internal static bool MayConsiderBranchMobPosition(double hitX,double hitY,double lastX,double lastY,
        double scale,int mapWid,int mapHei)=>
        double.IsFinite(hitX) && double.IsFinite(hitY) && double.IsFinite(lastX) && double.IsFinite(lastY) &&
        double.IsFinite(scale) && scale>0 &&
        (mapWid<=0 || (hitX>=-scale && hitX<=(mapWid+1)*scale)) &&
        (mapHei<=0 || (hitY>=-scale && hitY<=(mapHei+1)*scale)) &&
        Math.Abs(hitX-lastX)<=scale*44 &&
        Math.Abs(hitY-lastY)<=scale*30;
}

// An old-style native skill can finish on the replica's own charge timer
// just before the authoritative finish event arrives. The second route
// represents the same swing, not a second hit or a new invulnerability window.
internal sealed class ReplicaMeleeAction
{
    private readonly long startedAt=Environment.TickCount64;
    internal bool IsExpired(long now)=>now-startedAt>6500;
    internal bool HasExecuted { get; private set; }
    internal long ExecutedAt { get; private set; }
    // A prepared next shot opens a new action sooner. If its prepare was
    // missed, never block a later legitimate shot for a full area timeout.
    internal bool HasRecentVolley(long now)=>HasExecuted && now-ExecutedAt is >=0 and <1100;
    internal static bool ShouldOpenNextArea(bool completed,bool prepared,long age,bool orderedWindup=false) =>
        completed && ((prepared && (orderedWindup || age>=360)) || age>6500);
    internal bool TryExecute(bool hostCommit=true)
    {
        if(!hostCommit || HasExecuted)return false;
        HasExecuted=true;
        ExecutedAt=Environment.TickCount64;
        return true;
    }
}


internal static class MobSyncPlainSkillPolicy
{
    // Collector.initSkills f7653 creates TWO different OldSkills using the
    // same original name: spinSkill at op155 and throwBombSkill at op351.
    internal const string CollectorSpin="throwBomb@spin", CollectorLob="throwBomb@lob";
    internal static bool IsCollectorAlias(string skill)=>skill is CollectorSpin or CollectorLob;
    internal static bool IsCollectorCommit(string skill)=>skill is "bigStomp" or "smallDash" or CollectorSpin or CollectorLob;
    internal static bool IsTimeKeeperCommit(string skill)=>skill is
        "front" or "bigFront" or "hook" or "shuriken" or "smokeBomb" or "levelUpRadius" or "dash";
    internal static bool IsBeholderCommit(string skill)=>skill is "dash" or "spikesShoot" or "shock";
    internal static bool IsQueenCommit(string skill)=>skill is "throwHero" or "parry";
}
