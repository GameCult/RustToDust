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
        float AimWorldY = float.NaN);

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
        public bool FireCmd { get; set; }
        public bool BrakeCmd { get; set; }
        public float AiScavengeCooldown { get; set; }

        public bool Alive => !Grid.IsDestroyed;
    }

    public sealed class MatchState
    {
        public const int ContenderCount = 12;
        public const float ArenaHalfExtent = 772f;
        public const float PickupRadius = 7.0f;
        public const float ContactGhostDuration = 5.0f;
        public const float TouristHorizonMaxRange = 420f;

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

        public Dictionary<int, PlayerContactMemory> ContenderContacts { get; } = new();
        public Dictionary<int, PlayerContactMemory> SpectatorContacts { get; } = new();
        public int PlayerDetectedByCount { get; set; }

        public float? LastGunfireX { get; set; }
        public float? LastGunfireZ { get; set; }
        public float LastGunfireTime { get; set; } = -100f;

        public ContenderState Player => Contenders[0];

        public event Action<ContenderState>? ChassisSwapped;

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
                var contender = new ContenderState(i, name, i == 0, Catalog.CreateStarterBuggy(), x, z, yaw);
                contender.Y = Terrain.SampleHeight(x, z) + contender.Grid.Spec.HalfHeight + 0.15f;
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
            // 10 deterministic salvageable chassis wrecks scattered across canyons, passes, and salvage pads
            ChassisSpec[] chassisPool =
            {
                Catalog.Technical, Catalog.Technical,
                Catalog.Tank, Catalog.Tank,
                Catalog.Manticore, Catalog.Manticore,
                Catalog.Raptor, Catalog.Raptor,
                Catalog.Paladin, Catalog.Paladin
            };

            for (int i = 0; i < chassisPool.Length; i++)
            {
                float angle = (i / (float)chassisPool.Length) * MathF.Tau + 0.35f;
                float r = i >= 8 ? (55f + i * 10f) : (145f + (i % 4) * 90f);
                SpawnChassisDrop(MathF.Cos(angle) * r, MathF.Sin(angle) * r, chassisPool[i]);
            }

            // 24 ground salvage module drops spread across canyons, passes, and ruins
            ModuleSpec[] salvagePool =
            {
                Catalog.Autocannon, Catalog.Flak, Catalog.Recoilless, Catalog.TurboCore,
                Catalog.CopperRad, Catalog.WeldedPlate, Catalog.Mg762, Catalog.DieselCore,
                Catalog.Autocannon, Catalog.Flak, Catalog.Recoilless, Catalog.TurboCore,
                Catalog.CopperRad, Catalog.WeldedPlate, Catalog.Autocannon, Catalog.Recoilless,
                Catalog.Flak, Catalog.TurboCore, Catalog.CopperRad, Catalog.WeldedPlate,
                Catalog.Mg762, Catalog.Autocannon, Catalog.DieselCore, Catalog.CopperRad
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

        private static IReadOnlyList<ArenaBoxSpec> BuildBoundaryBoxes()
        {
            const float wallY = 12f;
            const float wallHalfH = 60f;
            const float wallHalfThick = 4f;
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
