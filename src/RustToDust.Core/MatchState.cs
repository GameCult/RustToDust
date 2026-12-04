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
        bool Brake);

    public readonly record struct TracerEvent(
        float StartX,
        float StartY,
        float StartZ,
        float EndX,
        float EndY,
        float EndZ,
        uint ColorRgba,
        float Ttl);

    public readonly record struct ArenaBoxSpec(
        float X,
        float Y,
        float Z,
        float HalfX,
        float HalfY,
        float HalfZ,
        bool IsBoundary);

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
        public float AimZ { get; set; }
        public float Speed { get; set; }
        public int Kills { get; set; }
        public bool OverheatWarned { get; set; }

        public float ThrottleCmd { get; set; }
        public float SteerCmd { get; set; }
        public bool FireCmd { get; set; }
        public bool BrakeCmd { get; set; }
        public float AiScavengeCooldown { get; set; }

        public bool Alive => !Grid.IsDestroyed;
    }

    public sealed class MatchState
    {
        public const int ContenderCount = 8;
        public const float ArenaHalfExtent = 195f;
        public const float PickupRadius = 6.5f;

        private int _nextDropId = 1;

        public MatchState(int seed = 42)
        {
            Seed = seed;
            Rng = new Random(seed);
            Spectators = new SpectatorRing(seed + 101);
            Broadcast = new BroadcastFeed();
            var rawCover = BuildCoverBoxes();
            Terrain = TerrainField.Generate((ulong)seed, rawCover);
            ArenaCoverBoxes = SeatBoxesOnTerrain(rawCover, Terrain);
            ArenaBoundaryBoxes = BuildBoundaryBoxes();

            SpawnContenders();
            ScatterInitialLoot();
            Broadcast.EmitMatchStart(0f);
        }

        public int Seed { get; }
        public Random Rng { get; }
        public float Time { get; set; }
        public MatchPhase Phase { get; set; } = MatchPhase.Active;

        public TerrainField Terrain { get; }
        public List<ContenderState> Contenders { get; } = new();
        public SpectatorRing Spectators { get; }
        public List<GroundDrop> GroundDrops { get; } = new();
        public List<TracerEvent> Tracers { get; } = new();
        public BroadcastFeed Broadcast { get; }
        public IReadOnlyList<ArenaBoxSpec> ArenaCoverBoxes { get; }
        public IReadOnlyList<ArenaBoxSpec> ArenaBoundaryBoxes { get; }

        public float? LastGunfireX { get; set; }
        public float? LastGunfireZ { get; set; }
        public float LastGunfireTime { get; set; } = -100f;

        public ContenderState Player => Contenders[0];

        public event Action<ContenderState>? ChassisSwapped;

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

            if (nearest is null || nearest.Module is null)
            {
                return false;
            }

            if (!contender.Grid.TryAddCargo(nearest.Module))
            {
                return false;
            }

            nearest.PickedUp = true;
            return true;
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

            if (nearest is null || nearest.Chassis is null)
            {
                return false;
            }

            var oldChassis = contender.Grid.Spec;
            var overflow = contender.Grid.SwapChassis(nearest.Chassis);
            nearest.PickedUp = true;

            // Leave old hull behind and drop overflow modules around the swap site
            SpawnChassisDrop(contender.X - 2.2f, contender.Z - 2.2f, oldChassis);
            for (int i = 0; i < overflow.Count; i++)
            {
                SpawnModuleDrop(contender.X + 1.5f + i * 0.7f, contender.Z - 1.5f, overflow[i]);
            }

            contender.Y = Terrain.SampleHeight(contender.X, contender.Z) + contender.Grid.Spec.HalfHeight + 0.15f;
            Broadcast.EmitChassisSwap(Time, contender.Id, contender.Grid.Spec.Name);
            ChassisSwapped?.Invoke(contender);
            return true;
        }

        private void SpawnContenders()
        {
            // Spawn 8 contenders evenly around an inner ring (radius 95m, well inside SafeRadius = 150m)
            const float spawnRadius = 95f;
            for (int i = 0; i < ContenderCount; i++)
            {
                float angle = (i / (float)ContenderCount) * MathF.Tau;
                float x = MathF.Cos(angle) * spawnRadius;
                float z = MathF.Sin(angle) * spawnRadius;
                float yaw = MathF.Atan2(-x, -z);
                string name = i == 0 ? "Contender 01 (You)" : $"Contender {i + 1:00}";
                var contender = new ContenderState(i, name, i == 0, Catalog.CreateStarterBuggy(), x, z, yaw);
                contender.Y = Terrain.SampleHeight(x, z) + contender.Grid.Spec.HalfHeight + 0.15f;
                Contenders.Add(contender);
            }
        }

        private void ScatterInitialLoot()
        {
            // Deterministic chassis wrecks across arena ruins
            (ChassisSpec Spec, float X, float Z)[] chassisPlacements =
            {
                (Catalog.Technical, 45f, 35f),
                (Catalog.Technical, -52f, -28f),
                (Catalog.Tank, 12f, -68f),
                (Catalog.Manticore, -42f, 54f),
                (Catalog.Raptor, 64f, -40f),
                (Catalog.Paladin, 0f, 18f)
            };

            foreach (var (spec, x, z) in chassisPlacements)
            {
                SpawnChassisDrop(x, z, spec);
            }

            // Deterministic salvage module crates
            ModuleSpec[] salvagePool =
            {
                Catalog.Autocannon, Catalog.Flak, Catalog.Recoilless,
                Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate,
                Catalog.Autocannon, Catalog.Flak, Catalog.TurboCore,
                Catalog.WeldedPlate, Catalog.CopperRad, Catalog.Mg762
            };

            for (int i = 0; i < salvagePool.Length; i++)
            {
                float angle = (i / (float)salvagePool.Length) * MathF.Tau + 0.25f;
                float r = 24f + (i % 3) * 26f;
                SpawnModuleDrop(MathF.Cos(angle) * r, MathF.Sin(angle) * r, salvagePool[i]);
            }
        }

        private static IReadOnlyList<ArenaBoxSpec> BuildCoverBoxes()
        {
            // 16 deterministic ruin walls / cover blocks placed clear of the 95m spawn ring and (0,0) center wreck
            return new ArenaBoxSpec[]
            {
                new(28f, 1.8f, 16f, 4.5f, 1.8f, 1.4f, false),
                new(-28f, 1.8f, -16f, 4.5f, 1.8f, 1.4f, false),
                new(16f, 1.8f, -32f, 1.4f, 1.8f, 4.5f, false),
                new(-16f, 1.8f, 32f, 1.4f, 1.8f, 4.5f, false),
                new(58f, 2.2f, 18f, 3.2f, 2.2f, 3.2f, false),
                new(-58f, 2.2f, -18f, 3.2f, 2.2f, 3.2f, false),
                new(22f, 2.2f, 62f, 5.0f, 2.2f, 1.6f, false),
                new(-22f, 2.2f, -62f, 5.0f, 2.2f, 1.6f, false),
                new(72f, 1.6f, -52f, 2.8f, 1.6f, 2.8f, false),
                new(-72f, 1.6f, 52f, 2.8f, 1.6f, 2.8f, false),
                new(46f, 2.0f, -72f, 4.0f, 2.0f, 1.5f, false),
                new(-46f, 2.0f, 72f, 4.0f, 2.0f, 1.5f, false),
                new(118f, 2.4f, 24f, 3.5f, 2.4f, 3.5f, false),
                new(-118f, 2.4f, -24f, 3.5f, 2.4f, 3.5f, false),
                new(24f, 2.4f, -118f, 3.5f, 2.4f, 3.5f, false),
                new(-24f, 2.4f, 118f, 3.5f, 2.4f, 3.5f, false)
            };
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

        private static IReadOnlyList<ArenaBoxSpec> BuildBoundaryBoxes()
        {
            const float wallY = 2f;
            const float wallHalfH = 10f;
            const float wallHalfThick = 2f;
            const float span = ArenaHalfExtent + wallHalfThick;
            return new ArenaBoxSpec[]
            {
                new(0f, wallY, ArenaHalfExtent, span, wallHalfH, wallHalfThick, true),
                new(0f, wallY, -ArenaHalfExtent, span, wallHalfH, wallHalfThick, true),
                new(ArenaHalfExtent, wallY, 0f, wallHalfThick, wallHalfH, span, true),
                new(-ArenaHalfExtent, wallY, 0f, wallHalfThick, wallHalfH, span, true)
            };
        }
    }
}
