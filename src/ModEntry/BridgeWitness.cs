#if TOGETHER_QA
using dc.en.mob.boss;
using dc.tool.atk;

namespace DeadCellsMultiplayerMod;

public partial class ModEntry
{
    [ThreadStatic] private static Behemoth? touchingBridgeBoss;
    internal static void InstallBridgeWitness()
    {
        Hook_Behemoth.onTouch += (orig, b, e) =>
        {
            var saved = touchingBridgeBoss;
            touchingBridgeBoss = b;
            try { orig(b,e); }
            finally { touchingBridgeBoss = saved; }
        };
        Hook__AttackUtils.hit += (orig, attack, victim) =>
        {
            if (victim != me || attack?.source is not Behemoth b || Instance is not { Qa645Scenario: "boss651" } v)
            { orig(attack,victim); return; }
            int before = victim.life;
            string skill = b == touchingBridgeBoss ? "jump" :
                attack.hasTag(14) && attack.hasTag(9) ? "shockWave" :
                attack.hasTag(7) && attack.hasTag(0) ? "blazeArmor" : "cc";
            orig(attack,victim);
            long t = Environment.TickCount64;
            v.Logger.Information("[HH] contact skill={Skill} at={T} HP={Before}->{After} tags={T0}/{T7}/{T9}/{T14} jump={Jump} boss={BX:F1},{BY:F1} hero={X:F1},{Y:F1}",
                skill,t,before,victim.life,attack.hasTag(0),attack.hasTag(7),attack.hasTag(9),attack.hasTag(14),b.isJumping,
                b.cx+b.xr,b.cy+b.yr,victim.cx+victim.xr,victim.cy+victim.yr);
            if (victim.life < before)
            {
                v.qa651Frames.Enqueue(new("Bridge",$"hit-{skill}-{t}",t,t+600));
                v.qa651Frames.Enqueue(new("Bridge",$"hit-{skill}-{t}-late",t+95,t+750));
            }
        };
    }
}
#endif
