using System;
using System.Collections.Generic;
using System.Reflection;
using dc;
using dc.en;
using dc.pr;
using ModCore.Utilities;
using Serilog;

// The dc namespace exposes a Haxe `Type` class, which collides with System.Type on every
// reflection declaration in this file. An alias binds the name explicitly and takes precedence
// over both namespace imports, so `using dc;` can stay for Level.
using Type = System.Type;

namespace DeadCellsMultiplayerMod.Mobs.MobsSynchronization
{
    /// <summary>
    /// Client-side replica creation for mobs that exist only on the host.
    /// </summary>
    /// <remarks>
    /// MOBREG can only ever BIND a NetId to a mob the client already has. Level-bootstrap mobs are
    /// fine because both peers generate the same level, but anything the host spawns at runtime —
    /// malaise waves, summons, elite replacements — has no local counterpart, so the registration is
    /// dropped and the enemy is invisible to the second player.
    ///
    /// This builds the missing replica by runtime class name. The host's type signature is
    /// "typeId|RuntimeClass"; the runtime class is a real Haxe-backed type in the generated
    /// GameProxy assembly, so it can be resolved by name and constructed the same way the mod
    /// already constructs a GhostKing: (Level, int x, int y) then init().
    ///
    /// The spawned replica is a puppet like every other client mob — client AI stays locked and the
    /// host remains authoritative for position, HP, state and death. If construction fails for a
    /// type, that type is cached as unsupported so the failure costs one attempt, not one per packet.
    /// </remarks>
    public partial class MobsSynchronization
    {
        private static readonly Dictionary<string, Type?> s_clientSpawnTypeCache = new(StringComparer.Ordinal);
        private static long s_clientSpawnAttempts;
        private static long s_clientSpawnSucceeded;

        private static void TryInvokeNoArgMember(object target, string methodName)
        {
            try
            {
                var method = target.GetType().GetMethod(
                    methodName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);
                method?.Invoke(target, null);
            }
            catch
            {
            }
        }

        private static void TryInvokeLevelMember(object target, string methodName, Level level)
        {
            try
            {
                var method = target.GetType().GetMethod(
                    methodName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(Level) },
                    null);
                method?.Invoke(target, new object[] { level });
            }
            catch
            {
            }
        }

        /// <summary>
        /// Extracts the runtime class portion of a host type signature ("typeId|RuntimeClass").
        /// </summary>
        private static string ExtractRuntimeClassKey(string? typeSignature)
        {
            if (string.IsNullOrWhiteSpace(typeSignature))
                return string.Empty;

            var pipe = typeSignature.LastIndexOf('|');
            if (pipe >= 0 && pipe + 1 < typeSignature.Length)
                return typeSignature[(pipe + 1)..].Trim();

            return typeSignature.Trim();
        }

        private static Type? ResolveMobRuntimeType(string runtimeClass)
        {
            if (string.IsNullOrWhiteSpace(runtimeClass))
                return null;

            lock (s_clientSpawnTypeCache)
            {
                if (s_clientSpawnTypeCache.TryGetValue(runtimeClass, out var cached))
                    return cached;
            }

            Type? found = null;
            try
            {
                // Scoped to the assembly that already provided the Mob base type. A full
                // AppDomain scan with GetTypes() would force every type in every loaded assembly
                // to resolve, which is both slow and risky next to a Hashlink-backed proxy.
                found = FindMobTypeInAssembly(typeof(Mob).Assembly, runtimeClass);
            }
            catch
            {
                found = null;
            }

            lock (s_clientSpawnTypeCache)
            {
                s_clientSpawnTypeCache[runtimeClass] = found;
            }

            return found;
        }

        private static Type? FindMobTypeInAssembly(Assembly assembly, string runtimeClass)
        {
            try
            {
                foreach (var type in assembly.GetTypes())
                {
                    if (type.IsAbstract || !typeof(Mob).IsAssignableFrom(type))
                        continue;
                    if (!string.Equals(type.Name, runtimeClass, StringComparison.Ordinal))
                        continue;

                    return type;
                }
            }
            catch
            {
                // A partially-loaded assembly can throw on GetTypes; treat as no match.
            }

            return null;
        }

        /// <summary>
        /// Finds a usable replica constructor.
        /// </summary>
        /// <remarks>
        /// Concrete mobs do NOT expose <c>dc.Entity</c>'s <c>(Level, int, int)</c> shape. The real
        /// signatures are <c>dc.en.Mob(Level, int x, int y, string kind, int dmgTier, int lifeTier)</c>
        /// and, for typical subclasses such as Zombie or MamaTick,
        /// <c>(Level, int x, int y, int dmgTier, int lifeTier)</c>. Only the base Entity declares the
        /// three-argument form, so demanding it matched essentially no real mob type and every
        /// dynamic spawn failed with "no_ctor" - which is why malaise/summoned enemies existed on the
        /// host only. Accept any constructor that begins with (Level, int, int) and whose remaining
        /// parameters can be defaulted, preferring the one with fewest extras.
        /// </remarks>
        private static string ExtractTypeIdKey(string? typeSignature)
        {
            if (string.IsNullOrWhiteSpace(typeSignature))
                return string.Empty;

            var pipe = typeSignature.IndexOf('|');
            if (pipe > 0)
                return typeSignature[..pipe].Trim();

            return typeSignature.Trim();
        }

        private static ConstructorInfo? ResolveMobReplicaConstructor(Type mobType)
        {
            ConstructorInfo? best = null;
            var bestExtraCount = int.MaxValue;

            ConstructorInfo[] ctors;
            try
            {
                ctors = mobType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
            catch
            {
                return null;
            }

            foreach (var ctor in ctors)
            {
                var parameters = ctor.GetParameters();
                if (parameters.Length < 3)
                    continue;
                if (parameters[0].ParameterType != typeof(Level))
                    continue;
                if (parameters[1].ParameterType != typeof(int) || parameters[2].ParameterType != typeof(int))
                    continue;

                var usable = true;
                for (var i = 3; i < parameters.Length; i++)
                {
                    var parameterType = parameters[i].ParameterType;
                    if (parameterType.IsValueType ||
                        parameterType == typeof(string) ||
                        parameterType == typeof(dc.String))
                    {
                        continue;
                    }

                    usable = false;
                    break;
                }

                if (!usable)
                    continue;

                var extraCount = parameters.Length - 3;
                if (extraCount >= bestExtraCount)
                    continue;

                bestExtraCount = extraCount;
                best = ctor;
            }

            return best;
        }

        private static object?[] BuildMobReplicaConstructorArgs(
            ConstructorInfo ctor,
            Level level,
            int cx,
            int cy,
            string? kindId)
        {
            var parameters = ctor.GetParameters();
            var args = new object?[parameters.Length];
            args[0] = level;
            args[1] = cx;
            args[2] = cy;

            var dmgTier = 1;
            var lifeTier = 1;
            try
            {
                if (level.map != null)
                {
                    if (level.map.mobDmgTier > 0)
                        dmgTier = level.map.mobDmgTier;
                    if (level.map.mobLifeTier > 0)
                        lifeTier = level.map.mobLifeTier;
                }
            }
            catch
            {
            }

            for (var i = 3; i < parameters.Length; i++)
            {
                // Tier/kind arguments only seed local stats and visuals. The replica's AI is locked
                // and the host overwrites life/maxLife on the first authoritative state, so defaults
                // never decide anything the second player can observe.
                var parameter = parameters[i];
                var parameterType = parameter.ParameterType;
                if (parameterType == typeof(dc.String))
                {
                    var resolvedKind = string.IsNullOrWhiteSpace(kindId) ? ctor.DeclaringType?.Name ?? string.Empty : kindId;
                    args[i] = resolvedKind.AsHaxeString();
                    continue;
                }
                if (parameterType == typeof(string))
                {
                    args[i] = string.IsNullOrWhiteSpace(kindId) ? ctor.DeclaringType?.Name ?? string.Empty : kindId;
                    continue;
                }
                if (parameter.HasDefaultValue)
                {
                    args[i] = parameter.DefaultValue;
                    continue;
                }
                if (parameterType == typeof(int) && parameter.Name != null)
                {
                    if (parameter.Name.IndexOf("life", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        args[i] = lifeTier;
                        continue;
                    }
                    if (parameter.Name.IndexOf("dmg", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        parameter.Name.IndexOf("damage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        parameter.Name.IndexOf("tier", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        args[i] = dmgTier;
                        continue;
                    }
                }

                args[i] = parameterType.IsValueType ? Activator.CreateInstance(parameterType) : null;
            }

            return args;
        }

        /// <summary>
        /// Creates a client replica for a host-only mob. Returns null when the type cannot be built.
        /// </summary>
        /// <param name="x">Host world position in PIXELS, as carried by MOBREG.</param>
        /// <param name="y">Host world position in PIXELS, as carried by MOBREG.</param>
        private static readonly HashSet<string> s_nonStandaloneClientReplicaTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "MariaCat",
            "AnimatedPaw",
            "WeakHomunculusHead",
            "ScreamerSword",
            "DookuMagmaBallSpr",
            "DookuBeastSpr",
            "TimeKeeperSword",
            "DeathChain",
            "DeathArenaSkySpr",
            "CollectorBomb"
        };

        internal static bool ShouldAllowClientReplicaSpawnCore(string? runtimeClass)
        {
            if (string.IsNullOrWhiteSpace(runtimeClass))
                return false;

            return !s_nonStandaloneClientReplicaTypes.Contains(runtimeClass.Trim());
        }

        internal static int ClampReplicaGridCoord(double pixel, int mapDimension)
        {
            if (!double.IsFinite(pixel))
                return mapDimension > 2 ? 1 : 0;

            var cell = (int)System.Math.Floor(pixel / PixelsPerCase);
            if (mapDimension <= 2)
                return System.Math.Max(0, cell);

            return System.Math.Clamp(cell, 1, mapDimension - 2);
        }

        // Native feet on the lower edge of cell 32 are (cy=32,yr=1).
        // setPosPixel(…,33*24) yields (33,0) inside the solid tile below.
        internal static bool FeetAtCellEdge(double y) =>
            double.IsFinite(y) && y>=PixelsPerCase && System.Math.Abs(y%PixelsPerCase)<0.00001;

        internal static bool ReplicaFloor(Level level,int cx,int cy,double y) =>
            FeetAtCellEdge(y) && level.map is {} map && cx>0 && cx<map.wid-1 && cy>0 &&
            cy<map.hei-1 && map.getGroundY(cx,cy-1)==cy-1;

        private static void PlaceReplicaFeet(Mob mob,double x,double y)
        {
            if(FeetAtCellEdge(y) && mob.hasGravity && mob._level is {map:{} map} level && x>=0 && x<map.wid*PixelsPerCase &&
               y>=0 && y<map.hei*PixelsPerCase)
            {
                int cx=(int)(x/PixelsPerCase),cy=(int)(y/PixelsPerCase);
                if(ReplicaFloor(level,cx,cy,y))
                {
                    mob.setPosCase(cx,cy-1,x/PixelsPerCase-cx,1.0);
                    return;
                }
            }
            mob.setPosPixel(x,y);
        }

        private static bool TrySelectBurrowReplicaCell(Level level,double x,double y,out int cx,out int cy)
        {
            cx=cy=0;
            if(level.map is not {} map || !double.IsFinite(x) || !double.IsFinite(y))return false;
            int homeX=ClampReplicaGridCoord(x,map.wid);
            // MOBREG carries feet in pixels, not a constructor cell. A grounded
            // actor whose feet are exactly on a collision-cell boundary otherwise
            // gets constructed INSIDE the floor and SewerTtcl destroys itself.
            int homeY=ClampReplicaGridCoord(y-0.02,map.hei);
            int? room=map.getRoomAt(homeX,homeY)?.id;
            ReadOnlySpan<int> deltas=[0,-1,1,-2,2];
            foreach(int dx in deltas)
                foreach(int dy in deltas)
                    if(ModEntry.IsNativeTeammateStand(level,homeX+dx,homeY+dy,room))
                    {cx=homeX+dx;cy=homeY+dy;return true;}
            return false;
        }

        private static Mob? TryCreateClientMobReplica(string? typeSignature, double x, double y,int shrineX=-1,int shrineY=-1)
        {
            System.Threading.Interlocked.Increment(ref s_clientSpawnAttempts);

            var runtimeClass = ExtractRuntimeClassKey(typeSignature);
            if (!ShouldAllowClientReplicaSpawnCore(runtimeClass))
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "non_standalone_helper");
                return null;
            }

            var mobType = ResolveMobRuntimeType(runtimeClass);
            // Maria's cat belongs to the local quest and has a script-owned spawn.
            if (mobType==typeof(dc.en.mob.MariaCat)) return null;
            // Bosses and mini-bosses (e.g. Medusa in RichterCastle, Dracula, Giant, Queen) require
            // room/sublevel markers and scripted arena init. Reflecting their ctor outside their
            // arena leaves a half-initialized Mob (null delayer/tw) in level.entities.
            if (Bosses.BossSyncHelpers.IsBossTypeSignature(typeSignature) ||
                Bosses.BossSyncHelpers.IsBossTypeSignature(runtimeClass) ||
                IsBossRelatedEntity(typeSignature) ||
                IsBossRelatedEntity(runtimeClass) ||
                (mobType != null && typeof(dc.en.mob.Boss).IsAssignableFrom(mobType)))
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "boss_script_owned");
                return null;
            }
            if (mobType == null)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "type_not_found");
                return null;
            }

            Level? level = null;
            try
            {
                level = ModCore.Modules.Game.Instance?.HeroInstance?._level;
            }
            catch
            {
                level = null;
            }

            if (level == null)
            {
                MobSyncTrace.LogClientSpawn(runtimeClass, false, "no_level");
                return null;
            }

            Mob? created = null;
            try
            {
                // Entity constructors take GRID CELL coordinates (see Entity.setPosCase versus
                // Entity.setPosPixel, and dc.level.Mob storing spawns as cx/cy), but MOBREG carries
                // world pixels. Feeding pixels straight in placed every replica 24x too far out,
                // usually outside the level entirely.
                var mapWid = 0;
                var mapHei = 0;
                try
                {
                    if (level.map != null)
                    {
                        mapWid = level.map.wid;
                        mapHei = level.map.hei;
                    }
                }
                catch
                {
                }
                var cx = ClampReplicaGridCoord(x, mapWid);
                var cy = ClampReplicaGridCoord(y, mapHei);
                if(ReplicaFloor(level,cx,cy,y))cy--;
                if(mobType==typeof(dc.en.mob.SewerTtcl) && !TrySelectBurrowReplicaCell(level,x,y,out cx,out cy))
                {
                    MobSyncTrace.LogClientSpawn(runtimeClass,false,"no_verified_burrow_anchor");
                    return null;
                }

                var typeId = ExtractTypeIdKey(typeSignature);
                var dmgTier = 1;
                var lifeTier = 1;
                try
                {
                    if (level.map != null)
                    {
                        if (level.map.mobDmgTier > 0) dmgTier = level.map.mobDmgTier;
                        if (level.map.mobLifeTier > 0) lifeTier = level.map.mobLifeTier;
                    }
                }
                catch
                {
                }

                // Prefer Dead Cells' native Mob.create factory first: it sets up subclass state,
                // sprites, and init() identically to Host spawns (e.g. Malaise waves, ImpAltar, summons).
                var createdViaFactory = false;
                var nativeShrine = ModEntry.Instance?.TryAttachClientShrineMob(level, typeId, cx, cy, out created,shrineX,shrineY) == true;
                if (nativeShrine && created == null)
                {
                    MobSyncTrace.LogClientSpawn(runtimeClass, false, "shrine_native_attach_failed");
                    return null; // Never fall through to constructing this native shrine's elite in pieces.
                }
                if (!nativeShrine && !string.IsNullOrWhiteSpace(typeId))
                {
                    try
                    {
                        var factory = Mob.Class.create;
                        if (factory != null)
                        {
                            var lt = lifeTier;
                            created = factory.Invoke(typeId.AsHaxeString(), level, cx, cy, dmgTier, HaxeProxy.Runtime.Ref<int>.From(ref lt));
                            createdViaFactory = created != null;
                        }
                    }
                    catch
                    {
                        if (created != null)
                        {
                            CleanupFailedClientMobReplica(level, created);
                            created = null;
                        }
                    }
                }

                if (created == null)
                {
                    var ctor = ResolveMobReplicaConstructor(mobType);
                    if (ctor == null)
                    {
                        MobSyncTrace.LogClientSpawn(runtimeClass, false, "no_ctor");
                        return null;
                    }

                    created = ctor.Invoke(BuildMobReplicaConstructorArgs(ctor, level, cx, cy, typeId)) as Mob;
                    if (created == null)
                    {
                        MobSyncTrace.LogClientSpawn(runtimeClass, false, "ctor_null");
                        return null;
                    }

                    // Call init() and set_level() only for reflection-constructed mobs; Mob.create already initializes them.
                    TryInvokeNoArgMember(created, "init");
                    TryInvokeLevelMember(created, "set_level", level);
                }


                // A normal SewerTtcl is not a boss helper. Its native factory can
                // register the actor before the replica's graphic initialization
                // finishes. Use the native initializer on the actual class, still
                // requiring all core timers and graphics before binding it.
                if(createdViaFactory && created is dc.en.mob.SewerTtcl {destroyed:false} burrow)
                {
                    try
                    {
                        if(!burrow.initDone)burrow.init();
                        if(!burrow.destroyed && burrow.cd!=null && burrow.delayer!=null && burrow.tw!=null &&
                            burrow.spr is null or {destroyed:true})burrow.initGfx();
                    }
                    catch(Exception e){Log.Debug(e,"[MobSpawn] Native delayed burrow initialization failed");}
                }

                // Verify init() actually populated core timers AND sprite before letting this
                // replica stay in level.entities; otherwise Entity.preUpdate/postUpdate crashes
                // with Null access .update or .posChanged on the very next frame.
                bool initOk;string failure="init_incomplete";
                try
                {
                    initOk=!created.destroyed && created.cd!=null && created.delayer!=null &&
                        created.tw!=null && created.spr is {destroyed:false};
                    if(!initOk && MobSyncTrace.Enabled)
                        failure=$"{(createdViaFactory?"factory":"replica")}_init_incomplete:cell={cx},{cy},feet={x:F1},{y:F1},destroyed={created.destroyed},initialized={created.initDone},cd={created.cd!=null},delayer={created.delayer!=null},tw={created.tw!=null},spr={created.spr!=null}";
                }
                catch { initOk=false; }
                if(!initOk)
                {
                    CleanupFailedClientMobReplica(level,created);
                    MobSyncTrace.LogClientSpawn(runtimeClass,false,failure);
                    return null;
                }

                // Land exactly on the host's position rather than the rounded cell, so the first
                // interpolation step starts from the authoritative point instead of dragging the
                // replica up to half a tile.
                try { PlaceReplicaFeet(created,x,y); } catch { }

                // The replica must never run its own AI; the host drives it like every other
                // client mob. Position is corrected by the normal authoritative stream.
                TryLockClientMobAiAuthority(created);

                System.Threading.Interlocked.Increment(ref s_clientSpawnSucceeded);
                MobSyncTrace.LogClientSpawn(runtimeClass, true, nativeShrine ? "shrine_native_attach" : "created");
                if(created is dc.en.mob.ShopMimic mimic)ModEntry.Instance?.AttachMimicRewards(mimic);
                return created;
            }
            catch (Exception ex)
            {
                if (created != null)
                    CleanupFailedClientMobReplica(level, created);
                MobSyncTrace.LogClientSpawn(runtimeClass, false, ex.GetType().Name);
                return null;
            }
        }

        private static void CleanupFailedClientMobReplica(Level level, Mob created)
        {
            try { created.destroyed = true; } catch { }
            try { level.unregisterEntity(created); } catch { }
            try { level.entities?.remove(created); } catch { }
            try { level.qTreeEntities?.remove(created); } catch { }
            try { level.entitiesGC?.remove(created); } catch { }
            try { level.savedEntities?.remove(created); } catch { }
        }
    }
}
