using dc;
using dc.en;
using dc.en.inter;
using dc.hl.types;
using dc.pr;
using dc.tool.atk;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using HaxeProxy.Runtime;
using ModCore.Events;
using ModCore.Events.Interfaces.Game.Hero;
using Serilog;
using System.Reflection;

namespace DeadCellsMultiplayerMod.Interaction;

public partial class InteractionSync
{
    // A nearby object may precede the exact one, even in a different (trigger) list.
    // Counts alone cannot detect a destroyed entity being replaced in the same frame.
    // Retry a stale lookup once before accepting an approximate match. Normal polling
    // and exact live matches never need a second scan of the level's entity array.
    private static T? FindClosestInteraction<T>(Level level, double x, double y, double radius,
        bool includeTriggers = false, bool refreshOnMiss = false, bool square = false,
        Func<T, (double X, double Y)>? anchor = null) where T : Entity
    {
        if (!IsFinitePosition(x, y)) return null;
        for (int pass = 0; ; pass++)
        {
            bool stale = false;
            T? nearest = null;
            double best = square ? double.PositiveInfinity : radius * radius;
            Consider(GetInteractionCandidates<T>(level));
            if (includeTriggers && best != 0) Consider(GetInteractionTriggerCandidates<T>(level));
            if (pass != 0 || best == 0 || (!stale && !(refreshOnMiss && nearest == null)))
                return nearest;
            RebuildInteractionCache(level);

            void Consider(IReadOnlyList<T>? list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    try
                    {
                        if (item == null || item.destroyed || !ModEntry.SameNativeProxy(item._level,level))
                        {
                            stale = true;
                            continue;
                        }
                        var (px, py) = anchor == null ? GetEntityPixelPos(item) : anchor(item);
                        double dx = px - x, dy = py - y;
                        if (square && (System.Math.Abs(dx) >= radius || System.Math.Abs(dy) >= radius)) continue;
                        double distance = dx * dx + dy * dy;
                        if (distance < best)
                        {
                            best = distance;
                            nearest = item;
                            if (best == 0) return;
                        }
                    }
                    catch
                    {
                        // A proxy may disappear while reading it. Other candidates remain valid.
                        stale = true;
                    }
                }
            }
        }
    }

    private static object? TryGetLevelTriggers(Level level)
    {
        try
        {
            var fromProperty = LevelTriggersProperty?.GetValue(level);
            if (fromProperty != null)
                return fromProperty;
            return LevelTriggersField?.GetValue(level);
        }
        catch
        {
            return null;
        }
    }

    private static int GetTriggerArrayLength(object? triggers)
    {
        if (triggers is ArrayObj ao)
            return ao.length;
        if (triggers is ArrayDyn ad)
            return ad.get_length();
        return 0;
    }

    private static T? GetTriggerAt<T>(object? triggers, int i) where T : class
    {
        if (triggers is ArrayObj ao)
            return ao.getDyn(i) as T;
        if (triggers is ArrayDyn ad)
            return ad.getDyn(i) as T;
        return null;
    }

    private static LevelInteractionCache GetInteractionCache(Level level)
    {
        var entityCount = level.entities?.length ?? 0;
        var triggerCount = GetTriggerArrayLength(TryGetLevelTriggers(level));
        if (!ModEntry.SameNativeProxy(_cachedInteractionLevel,level) ||
            entityCount != _cachedInteractionEntityCount ||
            triggerCount != _cachedInteractionTriggerCount)
        {
            RebuildInteractionCache(level);
        }

        return CachedInteractionLevelData;
    }

    private static void RebuildInteractionCache(Level? level)
    {
        CachedInteractionLevelData.Clear();
        _cachedInteractionLevel = level;
        _cachedInteractionEntityCount = -1;
        _cachedInteractionTriggerCount = -1;

        if (level == null)
            return;

        var entities = level.entities;
        _cachedInteractionEntityCount = entities?.length ?? 0;
        if (entities != null)
        {
            for (var i = 0; i < entities.length; i++)
            {
                switch (entities.getDyn(i))
                {
                    case Door door:
                        CachedInteractionLevelData.Doors.Add(door);
                        break;
                    case Elevator elevator:
                        CachedInteractionLevelData.Elevators.Add(elevator);
                        break;
                    case VineLadder vineLadder:
                        CachedInteractionLevelData.VineLadders.Add(vineLadder);
                        break;
                    case Teleport teleport:
                        CachedInteractionLevelData.Teleports.Add(teleport);
                        break;
                    case Portal portal:
                        CachedInteractionLevelData.Portals.Add(portal);
                        break;
                    case PressurePlate pressurePlate:
                        CachedInteractionLevelData.PressurePlates.Add(pressurePlate);
                        break;
                    case dc.en.inter.button.Button button:
                        CachedInteractionLevelData.Buttons.Add(button);
                        break;
                    case TreasureChest treasureChest:
                        CachedInteractionLevelData.TreasureChests.Add(treasureChest);
                        break;
                    case SwitchBossRune switchBossRune:
                        CachedInteractionLevelData.SwitchBossRunes.Add(switchBossRune);
                        break;
                }
            }
        }

        var triggers = TryGetLevelTriggers(level);
        var triggerCount = GetTriggerArrayLength(triggers);
        _cachedInteractionTriggerCount = triggerCount;
        for (var i = 0; i < triggerCount; i++)
        {
            switch (GetTriggerAt<Entity>(triggers, i))
            {
                case Elevator elevator:
                    CachedInteractionLevelData.TriggerElevators.Add(elevator);
                    break;
                case Teleport teleport:
                    CachedInteractionLevelData.TriggerTeleports.Add(teleport);
                    break;
                case Portal portal:
                    CachedInteractionLevelData.TriggerPortals.Add(portal);
                    break;
                case dc.en.inter.button.Button button:
                    CachedInteractionLevelData.TriggerButtons.Add(button);
                    break;
            }
        }
    }

    private static IReadOnlyList<T>? GetInteractionCandidates<T>(Level level) where T : Entity
    {
        var cache = GetInteractionCache(level);
        if (typeof(T) == typeof(Door))
            return (IReadOnlyList<T>)(object)cache.Doors;
        if (typeof(T) == typeof(Elevator))
            return (IReadOnlyList<T>)(object)cache.Elevators;
        if (typeof(T) == typeof(VineLadder))
            return (IReadOnlyList<T>)(object)cache.VineLadders;
        if (typeof(T) == typeof(Teleport))
            return (IReadOnlyList<T>)(object)cache.Teleports;
        if (typeof(T) == typeof(Portal))
            return (IReadOnlyList<T>)(object)cache.Portals;
        if (typeof(T) == typeof(PressurePlate))
            return (IReadOnlyList<T>)(object)cache.PressurePlates;
        if (typeof(T) == typeof(dc.en.inter.button.Button))
            return (IReadOnlyList<T>)(object)cache.Buttons;
        if (typeof(T) == typeof(TreasureChest))
            return (IReadOnlyList<T>)(object)cache.TreasureChests;
        if (typeof(T) == typeof(SwitchBossRune))
            return (IReadOnlyList<T>)(object)cache.SwitchBossRunes;
        return null;
    }

    private static IReadOnlyList<T>? GetInteractionTriggerCandidates<T>(Level level) where T : Entity
    {
        var cache = GetInteractionCache(level);
        if (typeof(T) == typeof(Elevator))
            return (IReadOnlyList<T>)(object)cache.TriggerElevators;
        if (typeof(T) == typeof(Teleport))
            return (IReadOnlyList<T>)(object)cache.TriggerTeleports;
        if (typeof(T) == typeof(Portal))
            return (IReadOnlyList<T>)(object)cache.TriggerPortals;
        if (typeof(T) == typeof(dc.en.inter.button.Button))
            return (IReadOnlyList<T>)(object)cache.TriggerButtons;
        return null;
    }

}
