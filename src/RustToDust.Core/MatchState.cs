using System;
using System.Collections.Generic;

namespace RustToDust.Core
{
    public enum MatchPhase
    {
        Active,
        Victory,
        Defeat
    }

    public readonly record struct PlayerInput(
        float Throttle,
        float Steer,
        float AimWorldX,
        float AimWorldZ,
        bool Fire,
        bool InteractPickup,
        bool Brake,
        float AimWorldY = float.NaN,
        float VerticalThrottle = 0f);

    public enum WeaponVisualClass
    {
        KineticLight,
        Autocannon,
        Explosive,
        ThermalBeam
    }

    public enum HitTargetKind
    {
        Terrain,
        StaticCover,
        Contender,
        Spectator
    }

    public readonly record struct TracerEvent(
        float StartX,
        float StartY,
        float StartZ,
        float EndX,
        float EndY,
        float EndZ,
        uint ColorRgba,
        float Ttl,
        WeaponVisualClass WeaponClass = WeaponVisualClass.KineticLight,
        string WeaponId = "",
        int Id = 0);

    public readonly record struct HitFeedbackEvent(
        long EventId,
        float HitX,
        float HitY,
        float HitZ,
        float NormalX,
        float NormalY,
        float NormalZ,
        float SourceX,
        float SourceY,
        float SourceZ,
        HitTargetKind TargetKind,
        int TargetId,
        int CellX,
        int CellY,
        WeaponVisualClass WeaponClass,
        string WeaponId,
        bool IsAirburst,
        float Ttl);

    public readonly record struct ArenaBoxSpec(
        float X,
        float Y,
        float Z,
        float HalfX,
        float HalfY,
        float HalfZ,
        bool IsBoundary);

    public sealed class PlayerContactMemory
    {
        public bool VisibleToPlayer { get; set; }
        public float LastSeenAge { get; set; } = float.PositiveInfinity;
        public float LastSeenX { get; set; }
        public float LastSeenZ { get; set; }
        public bool HasEverBeenSeen { get; set; }
        public bool FaintHorizonPing { get; set; }
    }

    public sealed class GroundDrop
    {
        public GroundDrop(int id, float x, float z, ChassisSpec? chassis, ModuleSpec? module)
        {
            Id = id;
            X = x;
            Z = z;
            Chassis = chassis;
            Module = module;
        }

        public int Id { get; }
        public float X { get; }
        public float Z { get; }
        public ChassisSpec? Chassis { get; }
        public ModuleSpec? Module { get; }
        public bool PickedUp { get; set; }
    }

    public sealed class ContenderState
    {
        public ContenderState(int id, string name, bool isPlayer, ChassisGrid grid, float x, float z, float yaw)
        {
            Id = id;
            Name = name;
            IsPlayer = isPlayer;
            Grid = grid;
            X = x;
            Y = grid.Spec.HalfHeight + 0.1f;
            Z = z;
            Yaw = yaw;
            AimX = x + MathF.Sin(yaw) * 20f;
            AimY = Y;
            AimZ = z + MathF.Cos(yaw) * 20f;
        }

        public int Id { get; }
        public string Name { get; }
        public bool IsPlayer { get; }
        public ChassisGrid Grid { get; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Yaw { get; set; }
        public float AimX { get; set; }
        public float AimY { get; set; }
        public float AimZ { get; set; }
        public float Speed { get; set; }
        public int Kills { get; set; }
        public bool OverheatWarned { get; set; }

        public float ThrottleCmd { get; set; }
        public float SteerCmd { get; set; }
        public float VerticalThrottleCmd { get; set; }
        public float TargetHoverAltAgl { get; set; } = 3.0f;
        public bool FireCmd { get; set; }
        public bool BrakeCmd { get; set; }
        public float AiScavengeCooldown { get; set; }
        public int? AiTargetContenderId { get; set; }
        public bool AllWeaponsOutOfArc { get; set; }
        public int OutOfArcWeaponCount { get; set; }
        public int InArcWeaponCount { get; set; }
        public int DisabledWeaponCount { get; set; }

        public bool Alive => !Grid.IsDestroyed;
    }

    public sealed class MatchState
    {
        public const int ContenderCount = 12;
        public const float ArenaHalfExtent = 772f;
        public const float PickupRadius = 7.0f;
        public const float ContactGhostDuration = 5.0f;
        public const float TouristHorizonMaxRange = 420f;

        public const float SionInitialSafeRadius = 1150f;
        public const float SionMinSafeRadius = 120f;

        private int _nextDropId = 1;
        private long _nextHitEventId = 1;
        private int _nextTracerId = 1;

        public MatchState(int seed = 42, ArenaMapKind mapKind = ArenaMapKind.Desert)
        {
            Seed = seed;
            MapKind = mapKind;
            Rng = new Random(seed);
            Broadcast = new BroadcastFeed();

            if (mapKind == ArenaMapKind.Sion)
            {
                SionMap = SionMapLoader.Load();
                Terrain = TerrainField.LoadHeightmap(
                    SionMap.Metadata.SizeMeters,
                    SionMap.Metadata.GridRes,
                    SionMap.Heights,
                    SionMap.Metadata.MinY,
                    SionMap.Metadata.MaxY,
                    (ulong)seed);
                Spectators = new SpectatorRing(
                    seed + 101,
                    SpectatorRing.DefaultSpectatorCount,
                    initialRadius: SionInitialSafeRadius,
                    minRadius: SionMinSafeRadius,
                    arenaHalfExtent: Terrain.MapHalfExtent);
                ArenaCoverBoxes = Array.Empty<ArenaBoxSpec>();
                ArenaBoundaryBoxes = BuildBoundaryBoxes(
                    Terrain.MapHalfExtent + 4f,
                    SionMap.Metadata.MinY - 12f,
                    SionMap.Metadata.MaxY + 140f);
                SeatSpectatorsOnSion();
                SpawnContendersSion();
                ScatterInitialLootSion();
            }
            else
            {
                Spectators = new SpectatorRing(seed + 101);
                var rawCover = BuildCoverBoxes();
                Terrain = TerrainField.Generate((ulong)seed, rawCover);
                ArenaCoverBoxes = SeatBoxesOnTerrain(rawCover, Terrain);
                ArenaBoundaryBoxes = BuildBoundaryBoxes(ArenaHalfExtent, -48f, 72f);
                SpawnContenders();
                ScatterInitialLoot();
            }

            Broadcast.EmitMatchStart(0f, mapKind);
        }

        public int Seed { get; }
        public ArenaMapKind MapKind { get; }
        public SionMapData? SionMap { get; }
        public Random Rng { get; }
        public float Time { get; set; }
        public MatchPhase Phase { get; set; } = MatchPhase.Active;

        public TerrainField Terrain { get; }
        public List<ContenderState> Contenders { get; } = new();
        public SpectatorRing Spectators { get; }
        public List<GroundDrop> GroundDrops { get; } = new();
        public List<TracerEvent> Tracers { get; } = new();
        public List<HitFeedbackEvent> HitEvents { get; } = new();
        public BroadcastFeed Broadcast { get; }
        public IReadOnlyList<ArenaBoxSpec> ArenaCoverBoxes { get; }
        public IReadOnlyList<ArenaBoxSpec> ArenaBoundaryBoxes { get; }

        public Dictionary<int, PlayerContactMemory> ContenderContacts { get; } = new();
        public Dictionary<int, PlayerContactMemory> SpectatorContacts { get; } = new();
        public int PlayerDetectedByCount { get; set; }

        public float? LastGunfireX { get; set; }
        public float? LastGunfireZ { get; set; }
        public float LastGunfireTime { get; set; } = -100f;

        public ContenderState Player => Contenders[0];

        public event Action<ContenderState>? ChassisSwapped;

        public long AllocateHitEventId() => _nextHitEventId++;
        public int AllocateTracerId() => _nextTracerId++;

        public static WeaponVisualClass ClassifyWeaponVisual(string weaponId) => weaponId switch
        {
            "autocannon" => WeaponVisualClass.Autocannon,
            "flak" or "recoilless" => WeaponVisualClass.Explosive,
            "gilded_lance" or "touring_plasma" or "aegis_pd" => WeaponVisualClass.ThermalBeam,
            _ => WeaponVisualClass.KineticLight
        };

        public static bool IsContactOnRadar(PlayerContactMemory? mem)
        {
            if (mem is null)
            {
                return false;
            }
            return mem.VisibleToPlayer || mem.FaintHorizonPing || (mem.HasEverBeenSeen && mem.LastSeenAge <= ContactGhostDuration);
        }

        public PlayerContactMemory GetOrCreateContenderContact(int contenderId)
        {
            if (!ContenderContacts.TryGetValue(contenderId, out var mem))
            {
                mem = new PlayerContactMemory();
                ContenderContacts[contenderId] = mem;
            }
            return mem;
        }

        public PlayerContactMemory GetOrCreateSpectatorContact(int spectatorId)
        {
            if (!SpectatorContacts.TryGetValue(spectatorId, out var mem))
            {
                mem = new PlayerContactMemory();
                SpectatorContacts[spectatorId] = mem;
            }
            return mem;
        }

        public GroundDrop SpawnModuleDrop(float x, float z, ModuleSpec module)
        {
            var drop = new GroundDrop(_nextDropId++, x, z, null, module);
            GroundDrops.Add(drop);
            return drop;
        }

        public GroundDrop SpawnChassisDrop(float x, float z, ChassisSpec chassis)
        {
            var drop = new GroundDrop(_nextDropId++, x, z, chassis, null);
            GroundDrops.Add(drop);
            return drop;
        }

        public bool TryEquipCargo(int cargoIndex, string hardpointId) =>
            TryEquipCargo(0, cargoIndex, hardpointId);

        public bool TryEquipCargo(int contenderId, int cargoIndex, string hardpointId)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return false;
            }

            var displaced = new List<ModuleSpec>();
            bool ok = contender.Grid.TryEquipFromCargo(cargoIndex, hardpointId, displaced);
            if (!ok)
            {
                return false;
            }

            for (int i = 0; i < displaced.Count; i++)
            {
                SpawnModuleDrop(contender.X + 1.5f, contender.Z + 1.5f, displaced[i]);
            }
            return true;
        }

        public GroundDrop? FindNearestInteractableDrop(int contenderId = 0)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return null;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return null;
            }

            GroundDrop? nearest = null;
            float bestDistSq = PickupRadius * PickupRadius;

            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || (d.Module is null && d.Chassis is null))
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    nearest = d;
                }
            }

            return nearest;
        }

        public bool TryInteractNearestDrop(int contenderId = 0)
        {
            var nearest = FindNearestInteractableDrop(contenderId);
            if (nearest is null)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (nearest.Module is not null)
            {
                return ExecuteModuleDropPickup(contenderId, contender, nearest);
            }
            if (nearest.Chassis is not null)
            {
                return ExecuteChassisDropSwap(contender, nearest);
            }
            return false;
        }

        public bool TryPickupNearbyModule(int contenderId = 0)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return false;
            }

            GroundDrop? nearest = null;
            float bestDistSq = PickupRadius * PickupRadius;

            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || d.Module is null)
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    nearest = d;
                }
            }

            return nearest is not null && ExecuteModuleDropPickup(contenderId, contender, nearest);
        }

        public bool TrySwapNearbyChassis(int contenderId = 0)
        {
            if (contenderId < 0 || contenderId >= Contenders.Count)
            {
                return false;
            }

            var contender = Contenders[contenderId];
            if (!contender.Alive)
            {
                return false;
            }

            GroundDrop? nearest = null;
            float bestDistSq = PickupRadius * PickupRadius;

            for (int i = 0; i < GroundDrops.Count; i++)
            {
                var d = GroundDrops[i];
                if (d.PickedUp || d.Chassis is null)
                {
                    continue;
                }

                float dx = d.X - contender.X;
                float dz = d.Z - contender.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    nearest = d;
                }
            }

            return nearest is not null && ExecuteChassisDropSwap(contender, nearest);
        }

        private bool ExecuteModuleDropPickup(int contenderId, ContenderState contender, GroundDrop drop)
        {
            if (drop.Module is null)
            {
                return false;
            }

            if (!contender.Grid.TryQuickBoltOrCargo(drop.Module, out string? boltedHardpointId))
            {
                return false;
            }

            drop.PickedUp = true;
            if (boltedHardpointId is not null)
            {
                Broadcast.EmitQuickBolt(Time, contenderId, drop.Module.Name, boltedHardpointId);
            }
            return true;
        }

        private bool ExecuteChassisDropSwap(ContenderState contender, GroundDrop drop)
        {
            if (drop.Chassis is null)
            {
                return false;
            }

            var oldChassis = contender.Grid.Spec;
            var overflow = contender.Grid.SwapChassis(drop.Chassis);
            drop.PickedUp = true;

            SpawnChassisDrop(contender.X - 2.2f, contender.Z - 2.2f, oldChassis);
            for (int i = 0; i < overflow.Count; i++)
            {
                SpawnModuleDrop(contender.X + 1.5f + i * 0.7f, contender.Z - 1.5f, overflow[i]);
            }

            contender.TargetHoverAltAgl = contender.Grid.Spec.IsVtol ? 10.0f : 3.0f;
            contender.VerticalThrottleCmd = 0f;
            contender.Y = Terrain.SampleHeight(contender.X, contender.Z) + contender.Grid.Spec.HalfHeight +
                          (contender.Grid.Spec.IsVtol ? contender.TargetHoverAltAgl : 0.15f);
            contender.AiScavengeCooldown = 4.0f;
            Broadcast.EmitChassisSwap(Time, contender.Id, contender.Grid.Spec.Name);
            ChassisSwapped?.Invoke(contender);
            return true;
        }

        private void SpawnContenders()
        {
            var aiRoster = new List<ChassisSpec>(Catalog.AllChassis);
            for (int k = aiRoster.Count - 1; k > 0; k--)
            {
                int j = Rng.Next(k + 1);
                (aiRoster[k], aiRoster[j]) = (aiRoster[j], aiRoster[k]);
            }

            // Spawn 12 contenders (player + 11 AI) spread across r ~ 240..460m (well inside SafeRadius = 560m)
            for (int i = 0; i < ContenderCount; i++)
            {
                float angle = (i / (float)ContenderCount) * MathF.Tau + (float)(Rng.NextDouble() - 0.5) * 0.16f;
                float baseR = 250f + (float)Rng.NextDouble() * 195f;
                float x = MathF.Cos(angle) * baseR;
                float z = MathF.Sin(angle) * baseR;

                // Nudge radially inside [240, 460] if landing on a steep mesa cliff edge
                for (int step = 0; step < 8; step++)
                {
                    var (_, ny, _) = Terrain.SampleNormal(x, z);
                    if (ny >= 0.88f)
                    {
                        break;
                    }
                    float r = 245f + ((baseR - 245f + step * 28f) % 210f);
                    x = MathF.Cos(angle) * r;
                    z = MathF.Sin(angle) * r;
                }

                float yaw = MathF.Atan2(-x, -z);
                string name = i == 0 ? "Contender 01 (You)" : $"Contender {i + 1:00}";
                var grid = i == 0
                    ? Catalog.CreateStarterBuggy()
                    : Catalog.CreateWithDefaultLoadout(aiRoster[(i - 1) % aiRoster.Count]);
                var contender = new ContenderState(i, name, i == 0, grid, x, z, yaw);
                if (grid.Spec.IsVtol)
                {
                    contender.TargetHoverAltAgl = 10f;
                }
                contender.Y = Terrain.SampleHeight(x, z) + contender.Grid.Spec.HalfHeight +
                              (grid.Spec.IsVtol ? contender.TargetHoverAltAgl : 0.15f);
                contender.AimY = contender.Y;
                Contenders.Add(contender);
                if (i > 0)
                {
                    ContenderContacts[i] = new PlayerContactMemory();
                }
            }

            for (int i = 0; i < Spectators.Spectators.Count; i++)
            {
                SpectatorContacts[Spectators.Spectators[i].Id] = new PlayerContactMemory();
            }
        }

        private void ScatterInitialLoot()
        {
            // 14 deterministic salvageable chassis wrecks covering all non-starter vehicles in the 15-vehicle roster
            var chassisPool = new List<ChassisSpec>(Catalog.AllChassis.Count);
            for (int i = 0; i < Catalog.AllChassis.Count; i++)
            {
                var c = Catalog.AllChassis[i];
                if (!string.Equals(c.Id, Catalog.Jackal.Id, StringComparison.OrdinalIgnoreCase))
                {
                    chassisPool.Add(c);
                }
            }

            for (int i = 0; i < chassisPool.Count; i++)
            {
                float angle = (i / (float)chassisPool.Count) * MathF.Tau + 0.35f;
                float r = i >= chassisPool.Count - 3 ? (55f + (i % 3) * 18f) : (135f + (i % 4) * 85f);
                SpawnChassisDrop(MathF.Cos(angle) * r, MathF.Sin(angle) * r, chassisPool[i]);
            }

            // 26 ground salvage module drops spread across canyons, passes, and ruins (including 1x1 Wide-Arc PD!)
            ModuleSpec[] salvagePool =
            {
                Catalog.Autocannon, Catalog.Flak, Catalog.PointDefenseFlak, Catalog.Recoilless,
                Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate, Catalog.Mg762,
                Catalog.DieselCore, Catalog.PointDefenseFlak, Catalog.Autocannon, Catalog.Flak,
                Catalog.Recoilless, Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate,
                Catalog.Autocannon, Catalog.PointDefenseFlak, Catalog.Recoilless, Catalog.Flak,
                Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate, Catalog.Mg762,
                Catalog.Autocannon, Catalog.ImperialAegisPd
            };

            for (int i = 0; i < salvagePool.Length; i++)
            {
                float angle = (i / (float)salvagePool.Length) * MathF.Tau + 0.19f;
                float r = 75f + (i % 5) * 95f;
                SpawnModuleDrop(MathF.Cos(angle) * r, MathF.Sin(angle) * r, salvagePool[i]);
            }
        }

        private static IReadOnlyList<ArenaBoxSpec> BuildCoverBoxes()
        {
            // 36 deterministic ruin walls / cover blocks spaced >= 90m apart across the 1.5km valley
            var boxes = new List<ArenaBoxSpec>(36);

            // Inner plaza ring (4 blocks at r = 68m)
            for (int i = 0; i < 4; i++)
            {
                float a = (i / 4f) * MathF.Tau + 0.35f;
                bool rot = i % 2 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 68f, 2.0f, MathF.Sin(a) * 68f,
                    rot ? 5.2f : 1.6f, 2.0f, rot ? 1.6f : 5.2f, false));
            }

            // Inner-mid ruins (8 blocks at r = 175m)
            for (int i = 0; i < 8; i++)
            {
                float a = (i / 8f) * MathF.Tau + 0.15f;
                bool bunker = i % 3 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 175f, 2.3f, MathF.Sin(a) * 175f,
                    bunker ? 3.8f : (i % 2 == 0 ? 5.8f : 1.8f),
                    2.3f,
                    bunker ? 3.8f : (i % 2 == 0 ? 1.8f : 5.8f),
                    false));
            }

            // Mid-valley pass ruins (12 blocks at r = 335m)
            for (int i = 0; i < 12; i++)
            {
                float a = (i / 12f) * MathF.Tau + 0.22f;
                bool bunker = i % 2 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 335f, 2.4f, MathF.Sin(a) * 335f,
                    bunker ? 4.0f : 6.0f, 2.4f, bunker ? 4.0f : 1.8f, false));
            }

            // Outer rim ruins (12 blocks at r = 515m)
            for (int i = 0; i < 12; i++)
            {
                float a = (i / 12f) * MathF.Tau + 0.08f;
                bool tall = i % 3 == 0;
                boxes.Add(new ArenaBoxSpec(
                    MathF.Cos(a) * 515f, tall ? 2.8f : 2.2f, MathF.Sin(a) * 515f,
                    tall ? 3.6f : 5.6f, tall ? 2.8f : 2.2f, tall ? 3.6f : 1.8f, false));
            }

            return boxes;
        }

        private static IReadOnlyList<ArenaBoxSpec> SeatBoxesOnTerrain(IReadOnlyList<ArenaBoxSpec> raw, TerrainField terrain)
        {
            var seated = new ArenaBoxSpec[raw.Count];
            for (int i = 0; i < raw.Count; i++)
            {
                var b = raw[i];
                float minY = terrain.SampleHeight(b.X, b.Z);
                minY = MathF.Min(minY, terrain.SampleHeight(b.X - b.HalfX, b.Z - b.HalfZ));
                minY = MathF.Min(minY, terrain.SampleHeight(b.X + b.HalfX, b.Z - b.HalfZ));
                minY = MathF.Min(minY, terrain.SampleHeight(b.X - b.HalfX, b.Z + b.HalfZ));
                minY = MathF.Min(minY, terrain.SampleHeight(b.X + b.HalfX, b.Z + b.HalfZ));
                seated[i] = b with { Y = minY + b.HalfY };
            }
            return seated;
        }

        private void SeatSpectatorsOnSion()
        {
            for (int i = 0; i < Spectators.Spectators.Count; i++)
            {
                var spec = Spectators.Spectators[i];
                float pad = MathF.Max(spec.Grid.Spec.HalfWidth, spec.Grid.Spec.HalfLength) + 2.0f;
                (float sx, float sz) = FindClearSionPoint(spec.X, spec.Z, pad, minNy: 0.76f, maxSearchRadius: 220f);
                spec.X = sx;
                spec.Z = sz;
                spec.Y = Terrain.SampleHeight(sx, sz) + spec.Grid.Spec.HalfHeight + 0.15f;
                spec.Yaw = MathF.Atan2(-sx, -sz);
            }
        }

        private void SpawnContendersSion()
        {
            var aiRoster = new List<ChassisSpec>(Catalog.AllChassis);
            for (int k = aiRoster.Count - 1; k > 0; k--)
            {
                int j = Rng.Next(k + 1);
                (aiRoster[k], aiRoster[j]) = (aiRoster[j], aiRoster[k]);
            }

            // Player starts in the open Sion Old Town / Rhone plaza facing Basilique de Valere & Chateau de Tourbillon.
            var playerGrid = Catalog.CreateStarterBuggy();
            float playerPad = MathF.Max(playerGrid.Spec.HalfWidth, playerGrid.Spec.HalfLength) + 2.0f;
            (float px, float pz) = FindClearSionPoint(-60f, 360f, playerPad, minNy: 0.84f, maxSearchRadius: 120f);
            float pYaw = MathF.Atan2(150f - px, -260f - pz);
            var player = new ContenderState(0, "Contender 01 (You)", true, playerGrid, px, pz, pYaw);
            player.Y = Terrain.SampleHeight(px, pz) + playerGrid.Spec.HalfHeight + 0.15f;
            player.AimY = player.Y;
            Contenders.Add(player);

            for (int i = 1; i < ContenderCount; i++)
            {
                var spec = aiRoster[(i - 1) % aiRoster.Count];
                var grid = Catalog.CreateWithDefaultLoadout(spec);
                float pad = MathF.Max(spec.HalfWidth, spec.HalfLength) + 2.0f;
                float minNy = spec.IsVtol ? 0f : 0.84f;

                float candX;
                float candZ;
                if (i <= 2)
                {
                    // Put two visible rivals along the Old Town avenue ahead of the player so action is immediate.
                    float fwdX = MathF.Sin(pYaw);
                    float fwdZ = MathF.Cos(pYaw);
                    float rightX = -fwdZ;
                    float rightZ = fwdX;
                    float dist = i == 1 ? 105f : 175f;
                    float lat = i == 1 ? -18f : 28f;
                    candX = px + fwdX * dist + rightX * lat;
                    candZ = pz + fwdZ * dist + rightZ * lat;
                }
                else
                {
                    float angle = ((i - 3) / (float)(ContenderCount - 3)) * MathF.Tau + (float)(Rng.NextDouble() - 0.5) * 0.25f;
                    float r = 240f + (float)Rng.NextDouble() * 680f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }

                (float x, float z) = FindClearSionPoint(candX, candZ, pad, minNy, maxSearchRadius: 280f, avoidContenders: true);
                float yaw = MathF.Atan2(-x, -z);
                var contender = new ContenderState(i, $"Contender {i + 1:00}", false, grid, x, z, yaw);
                if (spec.IsVtol)
                {
                    contender.TargetHoverAltAgl = 10f;
                }
                contender.Y = Terrain.SampleHeight(x, z) + spec.HalfHeight +
                              (spec.IsVtol ? contender.TargetHoverAltAgl : 0.15f);
                contender.AimY = contender.Y;
                Contenders.Add(contender);
                ContenderContacts[i] = new PlayerContactMemory();
            }

            for (int i = 0; i < Spectators.Spectators.Count; i++)
            {
                SpectatorContacts[Spectators.Spectators[i].Id] = new PlayerContactMemory();
            }
        }

        private void ScatterInitialLootSion()
        {
            var chassisPool = new List<ChassisSpec>(Catalog.AllChassis.Count);
            for (int i = 0; i < Catalog.AllChassis.Count; i++)
            {
                var c = Catalog.AllChassis[i];
                if (!string.Equals(c.Id, Catalog.Jackal.Id, StringComparison.OrdinalIgnoreCase))
                {
                    chassisPool.Add(c);
                }
            }

            var p = Player;
            float pYaw = p.Yaw;
            for (int i = 0; i < chassisPool.Count; i++)
            {
                float pad = MathF.Max(chassisPool[i].HalfWidth, chassisPool[i].HalfLength) + 3.5f;
                float candX;
                float candZ;
                if (i >= chassisPool.Count - 3)
                {
                    int localIdx = i - (chassisPool.Count - 3);
                    float localAng = pYaw + (localIdx - 1) * 0.65f;
                    float localR = 26f + localIdx * 10f;
                    candX = p.X + MathF.Sin(localAng) * localR;
                    candZ = p.Z + MathF.Cos(localAng) * localR;
                }
                else
                {
                    float angle = (i / (float)(chassisPool.Count - 3)) * MathF.Tau + 0.35f;
                    float r = 180f + (i % 4) * 190f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                (float dx, float dz) = FindClearSionPoint(candX, candZ, pad, minNy: 0.84f, maxSearchRadius: 240f);
                SpawnChassisDrop(dx, dz, chassisPool[i]);
            }

            ModuleSpec[] salvagePool =
            {
                Catalog.Autocannon, Catalog.Flak, Catalog.PointDefenseFlak, Catalog.Recoilless,
                Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate, Catalog.Mg762,
                Catalog.DieselCore, Catalog.PointDefenseFlak, Catalog.Autocannon, Catalog.Flak,
                Catalog.Recoilless, Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate,
                Catalog.Autocannon, Catalog.PointDefenseFlak, Catalog.Recoilless, Catalog.Flak,
                Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate, Catalog.Mg762,
                Catalog.Autocannon, Catalog.ImperialAegisPd
            };

            for (int i = 0; i < salvagePool.Length; i++)
            {
                float candX;
                float candZ;
                if (i < 2)
                {
                    float ang = pYaw + (i == 0 ? -0.4f : 0.4f);
                    candX = p.X + MathF.Sin(ang) * 20f;
                    candZ = p.Z + MathF.Cos(ang) * 20f;
                }
                else
                {
                    float angle = (i / (float)salvagePool.Length) * MathF.Tau + 0.19f;
                    float r = 130f + (i % 5) * 180f;
                    candX = MathF.Cos(angle) * r;
                    candZ = MathF.Sin(angle) * r;
                }
                (float mx, float mz) = FindClearSionPoint(candX, candZ, pad: 2.5f, minNy: 0.84f, maxSearchRadius: 220f);
                SpawnModuleDrop(mx, mz, salvagePool[i]);
            }
        }

        private (float X, float Z) FindClearSionPoint(
            float targetX,
            float targetZ,
            float pad,
            float minNy,
            float maxSearchRadius = 240f,
            bool avoidContenders = false)
        {
            float maxB = Terrain.MapHalfExtent - 28f;
            float baseX = Math.Clamp(targetX, -maxB, maxB);
            float baseZ = Math.Clamp(targetZ, -maxB, maxB);

            bool IsValid(float cx, float cz)
            {
                if (MathF.Abs(cx) > maxB || MathF.Abs(cz) > maxB)
                {
                    return false;
                }
                if (SionMap is not null && SionMap.IsInsideAnyBuildingXz(cx, cz, pad))
                {
                    return false;
                }
                if (minNy > 0f && Terrain.SampleNormal(cx, cz).Ny < minNy)
                {
                    return false;
                }
                if (avoidContenders)
                {
                    for (int k = 0; k < Contenders.Count; k++)
                    {
                        float dx = cx - Contenders[k].X;
                        float dz = cz - Contenders[k].Z;
                        if (dx * dx + dz * dz < 22f * 22f)
                        {
                            return false;
                        }
                    }
                }
                return true;
            }

            if (IsValid(baseX, baseZ))
            {
                return (baseX, baseZ);
            }

            for (float r = 8f; r <= maxSearchRadius; r += 8f)
            {
                for (int a = 0; a < 16; a++)
                {
                    float ang = (a / 16f) * MathF.Tau;
                    float cx = Math.Clamp(baseX + MathF.Cos(ang) * r, -maxB, maxB);
                    float cz = Math.Clamp(baseZ + MathF.Sin(ang) * r, -maxB, maxB);
                    if (IsValid(cx, cz))
                    {
                        return (cx, cz);
                    }
                }
            }

            // Fallback without minNy slope filter if tightly boxed in
            if (minNy > 0f)
            {
                return FindClearSionPoint(baseX, baseZ, pad, minNy: 0f, maxSearchRadius: maxSearchRadius + 160f, avoidContenders: false);
            }

            return (baseX, baseZ);
        }

        private static IReadOnlyList<ArenaBoxSpec> BuildBoundaryBoxes(float halfExtent, float minY, float maxY)
        {
            float wallY = 0.5f * (minY + maxY);
            float wallHalfH = MathF.Max(60f, 0.5f * (maxY - minY));
            const float wallHalfThick = 4f;
            float span = halfExtent + wallHalfThick;
            return new ArenaBoxSpec[]
            {
                new(0f, wallY, halfExtent, span, wallHalfH, wallHalfThick, true),
                new(0f, wallY, -halfExtent, span, wallHalfH, wallHalfThick, true),
                new(halfExtent, wallY, 0f, wallHalfThick, wallHalfH, span, true),
                new(-halfExtent, wallY, 0f, wallHalfThick, wallHalfH, span, true)
            };
        }
    }
}
