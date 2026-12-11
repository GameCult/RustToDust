using System;
using System.Numerics;

namespace RustToDust.Core.Bots
{
    public sealed class BaselineBotBrain : IBotBrain
    {
        private readonly bool _disableScavenging;
        private PhysicalAimTracker _aimTracker;
        private float _scavengeCooldown;
        private string? _lastChassisId;
        private Vector3 _lastPos;
        private float _lastYaw;
        private bool _aimInitialized;

        private float _progressAnchorX;
        private float _progressAnchorZ;
        private float _progressTimer;
        private float _stuckTimer;
        private int _consecutiveStucks;
        private bool _unstuckScramble;
        private bool _unstuckSustainedClimb;
        private float _scrambleElapsedSec;
        private float _unstuckTimer;
        private float _unstuckTurnSign = 1f;
        private float _avoidTurnSign = 1f;
        private float _detourYaw;
        private float _detourTimer;
        private int? _chasedDropId;
        private float _dropChaseTimer;
        private int? _ignoredDropId;
        private float _ignoredDropTimer;
        private byte _hotGroupMask;

        public BaselineBotBrain(bool disableScavenging = false)
        {
            _disableScavenging = disableScavenging;
        }

        public string Id => "v0_baseline";

        public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
        {
            _aimTracker.Reset(0f);
            _scavengeCooldown = 0f;
            _lastChassisId = null;
            _lastPos = Vector3.Zero;
            _lastYaw = 0f;
            _aimInitialized = false;
            _progressAnchorX = 0f;
            _progressAnchorZ = 0f;
            _progressTimer = 0f;
            _stuckTimer = 0f;
            _consecutiveStucks = 0;
            _unstuckScramble = false;
            _unstuckSustainedClimb = false;
            _scrambleElapsedSec = 0f;
            _unstuckTimer = 0f;
            _unstuckTurnSign = (slotId & 1) == 0 ? 1f : -1f;
            _avoidTurnSign = (slotId & 1) == 0 ? 1f : -1f;
            _detourYaw = 0f;
            _detourTimer = 0f;
            _chasedDropId = null;
            _dropChaseTimer = 0f;
            _ignoredDropId = null;
            _ignoredDropTimer = 0f;
            _hotGroupMask = 0;
        }

        public BotDecision Decide(in BotObservation obs)
        {
            bool poseDiscontinuity = _aimInitialized &&
                (Vector3.DistanceSquared(obs.Self.Position, _lastPos) > 2.5f * 2.5f ||
                 MathF.Abs(MatchRules.NormalizeAngle(obs.Self.Yaw - _lastYaw)) > 0.25f);

            if (!_aimInitialized || obs.Self.InDropPod || poseDiscontinuity)
            {
                _aimTracker.Reset(obs.Self.Yaw);
                _aimInitialized = true;
                _lastChassisId = obs.Self.Chassis.Id;
                _progressAnchorX = obs.Self.Position.X;
                _progressAnchorZ = obs.Self.Position.Z;
                _progressTimer = 0f;
                _stuckTimer = 0f;
                _consecutiveStucks = 0;
                _unstuckTimer = 0f;
                _unstuckScramble = false;
                _unstuckSustainedClimb = false;
                _scrambleElapsedSec = 0f;
            }
            else if (!string.Equals(_lastChassisId, obs.Self.Chassis.Id, StringComparison.Ordinal))
            {
                _aimTracker.Reset(obs.Self.Yaw);
                _scavengeCooldown = 4.0f;
                _lastChassisId = obs.Self.Chassis.Id;
            }
            _lastPos = obs.Self.Position;
            _lastYaw = obs.Self.Yaw;

            if (obs.Self.InDropPod)
            {
                return DecideDropPod(in obs);
            }

            float dt = obs.Match.Dt;
            _scavengeCooldown = MathF.Max(0f, _scavengeCooldown - dt);
            if (_detourTimer > 0f)
            {
                _detourTimer = MathF.Max(0f, _detourTimer - dt);
            }
            if (_ignoredDropTimer > 0f)
            {
                _ignoredDropTimer = MathF.Max(0f, _ignoredDropTimer - dt);
                if (_ignoredDropTimer <= 0f)
                {
                    _ignoredDropId = null;
                }
            }

            int? equipCargoIndex = null;
            string? equipHardpointId = null;
            if (obs.Cargo.Length > 0)
            {
                var hps = obs.Self.Chassis.Hardpoints;
                for (int c = obs.Cargo.Length - 1; c >= 0 && equipCargoIndex is null; c--)
                {
                    var item = obs.Cargo[c];
                    for (int h = 0; h < hps.Length; h++)
                    {
                        var hp = hps[h];
                        if (!ChassisGrid.CanFit(hp, item))
                        {
                            continue;
                        }

                        ModuleSpec? mountedSpec = FindMountedSpec(obs.Mounted, hp.Id);
                        if (mountedSpec is null || MatchRules.IsBetterModule(item, mountedSpec))
                        {
                            equipCargoIndex = c;
                            equipHardpointId = hp.Id;
                            break;
                        }
                    }
                }
            }

            float safeLimit = MathF.Max(30f, obs.Match.SafeRingRadius - 25f);
            float selfX = obs.Self.Position.X;
            float selfZ = obs.Self.Position.Z;
            float ringDx = selfX - obs.Match.SafeRingCenterX;
            float ringDz = selfZ - obs.Match.SafeRingCenterZ;
            float distFromCenter = MathF.Sqrt(ringDx * ringDx + ringDz * ringDz);
            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            bool hasGoal = distFromCenter > safeLimit;

            BotVisibleContender? target = null;
            float bestEnemyDistSq = 320f * 320f;
            for (int i = 0; i < obs.VisibleContenders.Length; i++)
            {
                ref readonly var other = ref obs.VisibleContenders[i];
                float dx = other.Position.X - selfX;
                float dz = other.Position.Z - selfZ;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestEnemyDistSq)
                {
                    bestEnemyDistSq = d2;
                    target = other;
                }
            }

            bool interactPickup = false;
            int? preferredSwapDropId = null;
            int? chasedDropId = null;
            bool inStarter = string.Equals(obs.Self.Chassis.Id, "jackal", StringComparison.OrdinalIgnoreCase);

            if (!hasGoal && !_disableScavenging && _scavengeCooldown <= 0f)
            {
                float scavengeRadius = (inStarter || CountMountedWeapons(obs.Mounted) < 2)
                    ? (obs.Match.MapKind == ArenaMapKind.Sion ? 340f : 260f)
                    : 140f;
                float scavengeRadiusSq = scavengeRadius * scavengeRadius;
                int currentUpgradeScore = Catalog.GetChassisUpgradeScore(obs.Self.Chassis);
                float selfHpRatio = obs.Self.MaxCoreHp > 0f ? obs.Self.CoreHp / obs.Self.MaxCoreHp : 1f;
                float selfDurability = 0.60f * selfHpRatio + 0.40f * obs.Self.TotalArmorRatio;

                BotVisibleDrop? bestDrop = null;
                float bestDropScore = float.PositiveInfinity;
                float bestDropDistSq = float.PositiveInfinity;

                for (int d = 0; d < obs.VisibleDrops.Length; d++)
                {
                    ref readonly var drop = ref obs.VisibleDrops[d];
                    if (_ignoredDropId == drop.DropId && _ignoredDropTimer > 0f)
                    {
                        continue;
                    }
                    if (drop.Chassis is not null && drop.ChassisUpgradeScore <= currentUpgradeScore)
                    {
                        continue;
                    }
                    if (drop.RepairKind != FieldRepairKind.None)
                    {
                        if (selfDurability >= 0.92f)
                        {
                            continue;
                        }
                        if (drop.RepairKind == FieldRepairKind.SlowPatch &&
                            obs.Self.ActiveHoTRemainingSec > 2.5f &&
                            selfDurability >= 0.65f)
                        {
                            continue;
                        }
                    }
                    if (obs.Match.MapKind == ArenaMapKind.Sion)
                    {
                        if (obs.World.IsPointBlocked(drop.X, drop.Z, 1.0f))
                        {
                            continue;
                        }
                        // Funnel inward on Sion: avoid chasing far-out perimeter drops when already outside central district
                        float dropRingDx = drop.X - obs.Match.SafeRingCenterX;
                        float dropRingDz = drop.Z - obs.Match.SafeRingCenterZ;
                        float dropR2 = dropRingDx * dropRingDx + dropRingDz * dropRingDz;
                        if (!drop.IsContested && distFromCenter > 300f && dropR2 > (distFromCenter + 25f) * (distFromCenter + 25f))
                        {
                            continue;
                        }
                    }

                    float dx = drop.X - selfX;
                    float dz = drop.Z - selfZ;
                    float d2 = dx * dx + dz * dz;
                    bool contestedOverride = drop.IsContested && selfDurability >= 0.65f;
                    if (!contestedOverride && d2 > scavengeRadiusSq)
                    {
                        continue;
                    }

                    float dist = MathF.Sqrt(d2);
                    float score;
                    if (drop.RepairKind == FieldRepairKind.InstantCoreKit)
                    {
                        score = dist * 0.38f;
                    }
                    else if (drop.RepairKind == FieldRepairKind.SlowPatch)
                    {
                        score = dist * 0.65f;
                    }
                    else if (inStarter && drop.Chassis is not null)
                    {
                        score = dist * 0.45f;
                    }
                    else
                    {
                        score = dist;
                    }
                    if (drop.IsContested)
                    {
                        score *= 0.80f;
                    }
                    if (score < bestDropScore)
                    {
                        bestDropScore = score;
                        bestDropDistSq = d2;
                        bestDrop = drop;
                    }
                }

                if (bestDrop.HasValue)
                {
                    var dropVal = bestDrop.Value;
                    bool pushScavenge;
                    if (!target.HasValue)
                    {
                        pushScavenge = true;
                    }
                    else
                    {
                        float enemyDist = MathF.Sqrt(bestEnemyDistSq);
                        float dropDist = MathF.Sqrt(bestDropDistSq);
                        if (dropVal.RepairKind != FieldRepairKind.None && selfDurability < 0.72f)
                        {
                            pushScavenge = dropDist < 65f || enemyDist > 45f;
                        }
                        else if (inStarter && dropVal.Chassis is not null)
                        {
                            pushScavenge = dropDist < enemyDist * 0.85f || enemyDist > 65f;
                        }
                        else
                        {
                            pushScavenge = enemyDist > 65f;
                        }
                    }

                    if (pushScavenge)
                    {
                        goalX = dropVal.X;
                        goalZ = dropVal.Z;
                        hasGoal = true;
                        chasedDropId = dropVal.DropId;
                    }

                    if (bestDropDistSq <= MatchState.PickupRadius * MatchState.PickupRadius)
                    {
                        interactPickup = true;
                        preferredSwapDropId = dropVal.DropId;
                        _scavengeCooldown = MathF.Max(_scavengeCooldown, 2.5f);
                    }
                }
            }

            if (target.HasValue)
            {
                var tgt = target.Value;
                if (!hasGoal)
                {
                    float dist = MathF.Sqrt(bestEnemyDistSq);
                    if (dist > 75f)
                    {
                        goalX = tgt.Position.X;
                        goalZ = tgt.Position.Z;
                    }
                    else
                    {
                        float baseTangent = MathF.Atan2(selfZ - tgt.Position.Z, selfX - tgt.Position.X);
                        float tangentAngle = baseTangent + 0.7f * _avoidTurnSign;
                        float candX = tgt.Position.X + MathF.Cos(tangentAngle) * 52f;
                        float candZ = tgt.Position.Z + MathF.Sin(tangentAngle) * 52f;
                        if (obs.World.IsPointBlocked(candX, candZ, 2.5f) ||
                            obs.World.SampleTerrainNormal(candX, candZ).Ny < 0.72f)
                        {
                            tangentAngle = baseTangent - 0.7f * _avoidTurnSign;
                            candX = tgt.Position.X + MathF.Cos(tangentAngle) * 52f;
                            candZ = tgt.Position.Z + MathF.Sin(tangentAngle) * 52f;
                        }
                        goalX = candX;
                        goalZ = candZ;
                    }
                    hasGoal = true;
                }
            }
            else if (!hasGoal && obs.GunfirePings.Length > 0)
            {
                goalX = obs.GunfirePings[0].X;
                goalZ = obs.GunfirePings[0].Z;
                hasGoal = true;
            }
            else if (!hasGoal && obs.RadarGhosts.Length > 0)
            {
                float bestGhostSq = 420f * 420f;
                for (int g = 0; g < obs.RadarGhosts.Length; g++)
                {
                    ref readonly var ghost = ref obs.RadarGhosts[g];
                    if (ghost.IsSpectator || ghost.LastSeenAge > 5.0f)
                    {
                        continue;
                    }
                    float gdx = ghost.LastSeenX - selfX;
                    float gdz = ghost.LastSeenZ - selfZ;
                    float gd2 = gdx * gdx + gdz * gdz;
                    if (gd2 < bestGhostSq && gd2 > 10f * 10f)
                    {
                        bestGhostSq = gd2;
                        goalX = ghost.LastSeenX;
                        goalZ = ghost.LastSeenZ;
                        hasGoal = true;
                    }
                }
            }

            if (!hasGoal)
            {
                if (obs.Match.MapKind == ArenaMapKind.Sion)
                {
                    if (distFromCenter > 240f)
                    {
                        goalX = obs.Match.SafeRingCenterX;
                        goalZ = obs.Match.SafeRingCenterZ;
                    }
                    else
                    {
                        float maxPatrolR = MathF.Min(safeLimit * 0.45f, 180f);
                        float r = maxPatrolR * (0.4f + 0.6f * (0.5f + 0.5f * MathF.Sin(obs.Match.MatchTime * 0.11f + obs.Self.SlotId * 1.3f)));
                        float patrolAngle = obs.Self.SlotId * 1.05f + obs.Match.MatchTime * 0.14f;
                        for (int k = 0; k < 4; k++)
                        {
                            float ang = patrolAngle + k * 0.45f;
                            goalX = obs.Match.SafeRingCenterX + MathF.Cos(ang) * r;
                            goalZ = obs.Match.SafeRingCenterZ + MathF.Sin(ang) * r;
                            if (!obs.World.IsPointBlocked(goalX, goalZ, 5f))
                            {
                                break;
                            }
                        }
                    }
                }
                else
                {
                    float patrolAngle = obs.Self.SlotId * 0.9f + obs.Match.MatchTime * 0.12f;
                    float r = MathF.Min(safeLimit * 0.65f, 190f);
                    goalX = obs.Match.SafeRingCenterX + MathF.Cos(patrolAngle) * r;
                    goalZ = obs.Match.SafeRingCenterZ + MathF.Sin(patrolAngle) * r;
                }
            }

            if (chasedDropId.HasValue && chasedDropId == _chasedDropId)
            {
                _dropChaseTimer += dt;
                if (_dropChaseTimer >= 5.5f)
                {
                    _ignoredDropId = chasedDropId.Value;
                    _ignoredDropTimer = 15.0f;
                    _chasedDropId = null;
                    _dropChaseTimer = 0f;
                    hasGoal = false;
                }
            }
            else
            {
                _chasedDropId = chasedDropId;
                _dropChaseTimer = 0f;
            }

            float toGoalX = goalX - selfX;
            float toGoalZ = goalZ - selfZ;
            float goalDistSq = toGoalX * toGoalX + toGoalZ * toGoalZ;
            float desiredYaw = MathF.Atan2(toGoalX, toGoalZ);
            float pad = MathF.Max(obs.Self.Chassis.HalfWidth, obs.Self.Chassis.HalfLength) + 1.2f;

            if (!obs.Self.Chassis.IsVtol && goalDistSq > 4f * 4f)
            {
                if (_detourTimer > 0f && !target.HasValue)
                {
                    desiredYaw = IsHeadingPassable(obs.World, selfX, selfZ, _detourYaw, pad)
                        ? _detourYaw
                        : SteerAroundStaticObstacles(obs.World, selfX, selfZ, _detourYaw, pad, ref _avoidTurnSign);
                    _detourYaw = desiredYaw;
                }
                else
                {
                    desiredYaw = SteerAroundStaticObstacles(obs.World, selfX, selfZ, desiredYaw, pad, ref _avoidTurnSign);
                }
            }

            float yawError = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
            float steer = -Math.Clamp(yawError * 1.8f, -1f, 1f);
            float throttle = obs.Self.Speed < 3.0f
                ? (MathF.Abs(yawError) > 1.5f ? 0.55f : 0.95f)
                : (MathF.Abs(yawError) > 1.25f ? 0.35f : 0.85f);

            // Prevent high-speed orbiting around nearby GroundDrops or waypoints
            if ((chasedDropId.HasValue || !target.HasValue) && goalDistSq < 22f * 22f)
            {
                float goalDist = MathF.Sqrt(goalDistSq);
                if (MathF.Abs(yawError) > 0.65f)
                {
                    throttle = 0.22f;
                }
                else
                {
                    throttle = MathF.Min(throttle, Math.Clamp(goalDist * 0.045f, 0.28f, 0.75f));
                }
            }

            if (!obs.Self.Chassis.IsVtol)
            {
                if (_unstuckTimer > 0f)
                {
                    _unstuckTimer = MathF.Max(0f, _unstuckTimer - dt);
                    if (_unstuckSustainedClimb)
                    {
                        _scrambleElapsedSec += dt;
                        if (_unstuckTimer > 2.20f)
                        {
                            throttle = -0.75f;
                            steer = _unstuckTurnSign * 0.65f;
                        }
                        else
                        {
                            throttle = 1.0f;
                            float fwdX = MathF.Sin(obs.Self.Yaw);
                            float fwdZ = MathF.Cos(obs.Self.Yaw);
                            float groundHere = obs.World.SampleTerrainHeight(selfX, selfZ);
                            float groundAhead = obs.World.SampleTerrainHeight(selfX + fwdX * 2.2f, selfZ + fwdZ * 2.2f);
                            bool climbingSlope = obs.Self.Velocity.Y > 0.06f || (groundAhead - groundHere) > 0.22f;
                            steer = climbingSlope
                                ? Math.Clamp(steer * 0.35f, -0.20f, 0.20f)
                                : Math.Clamp(steer * 0.50f, -0.35f, 0.35f);
                            if (climbingSlope && _unstuckTimer < 0.55f && _scrambleElapsedSec < 5.5f)
                            {
                                _unstuckTimer = 0.55f;
                            }
                        }
                        if (_unstuckTimer <= 0f)
                        {
                            _unstuckScramble = false;
                            _unstuckSustainedClimb = false;
                            _scrambleElapsedSec = 0f;
                        }
                    }
                    else
                    {
                        if (_unstuckTimer > 0.45f)
                        {
                            throttle = -0.90f;
                            steer = _unstuckTurnSign;
                        }
                        else
                        {
                            throttle = 0.90f;
                            steer = -_unstuckTurnSign;
                        }
                        if (_unstuckTimer <= 0f)
                        {
                            _unstuckScramble = false;
                        }
                    }
                }
                else if (goalDistSq > 10f * 10f)
                {
                    _progressTimer += dt;
                    if (obs.Self.Speed < 1.35f)
                    {
                        _stuckTimer += dt;
                    }
                    else if (_progressTimer >= 0.80f)
                    {
                        float pdx = selfX - _progressAnchorX;
                        float pdz = selfZ - _progressAnchorZ;
                        if (pdx * pdx + pdz * pdz < 1.6f * 1.6f)
                        {
                            _stuckTimer += _progressTimer;
                        }
                        else
                        {
                            _stuckTimer = MathF.Max(0f, _stuckTimer - 0.5f);
                            _consecutiveStucks = 0;
                        }
                        _progressAnchorX = selfX;
                        _progressAnchorZ = selfZ;
                        _progressTimer = 0f;
                    }
                    else
                    {
                        _stuckTimer = MathF.Max(0f, _stuckTimer - dt * 1.5f);
                    }

                    if (_stuckTimer >= 0.75f)
                    {
                        _stuckTimer = 0f;
                        _progressTimer = 0f;
                        _progressAnchorX = selfX;
                        _progressAnchorZ = selfZ;
                        _consecutiveStucks++;
                        float fwdX = MathF.Sin(obs.Self.Yaw);
                        float fwdZ = MathF.Cos(obs.Self.Yaw);
                        var (_, nyHere, _) = obs.World.SampleTerrainNormal(selfX, selfZ);
                        float groundHere = obs.World.SampleTerrainHeight(selfX, selfZ);
                        float groundAhead = obs.World.SampleTerrainHeight(selfX + fwdX * 3.0f, selfZ + fwdZ * 3.0f);
                        bool inSteepPit = nyHere < 0.84f || (groundAhead - groundHere) > 0.90f;

                        _unstuckScramble = _consecutiveStucks >= 2;
                        _unstuckSustainedClimb = _consecutiveStucks >= 2 && inSteepPit;
                        _scrambleElapsedSec = 0f;
                        _unstuckTimer = _unstuckSustainedClimb ? 2.50f : 1.25f;
                        // Keep wall-following direction consistent on first snag; flip on repeated snag.
                        // Only keep _consecutiveStucks latched while inside a steep pit/crater so flat-street
                        // building corners retain rapid reverse+detour cycling.
                        if (_consecutiveStucks >= 2)
                        {
                            if (!inSteepPit)
                            {
                                _unstuckTurnSign = -_unstuckTurnSign;
                                _avoidTurnSign = _unstuckTurnSign;
                                _consecutiveStucks = 0;
                            }
                            else if ((_consecutiveStucks & 1) == 0)
                            {
                                _unstuckTurnSign = -_unstuckTurnSign;
                                _avoidTurnSign = _unstuckTurnSign;
                            }
                        }
                        // Scan clear corridor with short RaycastStatic only on the stuck-recovery tick (catches trees/meshes)
                        float bestDetour = MatchRules.NormalizeAngle(obs.Self.Yaw + _unstuckTurnSign * 1.35f);
                        float eyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);
                        ReadOnlySpan<float> scanAngles = stackalloc float[] { 0.95f, 1.85f, -0.95f, -1.85f };
                        for (int sIdx = 0; sIdx < scanAngles.Length; sIdx++)
                        {
                            float cand = MatchRules.NormalizeAngle(obs.Self.Yaw + _unstuckTurnSign * scanAngles[sIdx]);
                            if (!IsHeadingPassable(obs.World, selfX, selfZ, cand, pad))
                            {
                                continue;
                            }
                            if (!obs.World.RaycastStatic(
                                new Vector3(selfX, eyeY, selfZ),
                                new Vector3(MathF.Sin(cand), 0f, MathF.Cos(cand)),
                                14f,
                                out _))
                            {
                                bestDetour = cand;
                                break;
                            }
                        }
                        _detourYaw = bestDetour;
                        _detourTimer = 2.6f;
                        if (chasedDropId.HasValue)
                        {
                            _ignoredDropId = chasedDropId.Value;
                            _ignoredDropTimer = 15.0f;
                        }
                        throttle = _unstuckSustainedClimb ? -0.75f : -0.90f;
                        steer = _unstuckSustainedClimb ? _unstuckTurnSign * 0.65f : _unstuckTurnSign;
                    }
                }
                else
                {
                    _stuckTimer = 0f;
                    _progressTimer = 0f;
                }
            }

            float verticalThrottle = 0f;
            if (obs.Self.Chassis.IsVtol)
            {
                float groundH = obs.World.SampleTerrainHeight(selfX, selfZ);
                float currentAgl = obs.Self.Position.Y - obs.Self.Chassis.HalfHeight - groundH;
                float predictedAgl = currentAgl + obs.Self.Velocity.Y * 0.20f;
                float desiredAgl = !target.HasValue
                    ? MathF.Min(obs.Self.Chassis.HoverMaxAltitudeM * 0.6f, 22f)
                    : MathF.Min(obs.Self.Chassis.HoverMaxAltitudeM * 0.45f, 14f + 4f * MathF.Sin(obs.Match.MatchTime * 0.9f + obs.Self.SlotId));
                verticalThrottle = Math.Clamp((desiredAgl - predictedAgl) * 0.25f, -1f, 1f);
            }
            else if (_unstuckScramble && _unstuckTimer > 0f && _unstuckTimer <= (_unstuckSustainedClimb ? 2.20f : 0.45f) && throttle > 0.05f)
            {
                verticalThrottle = 1.0f;
            }

            // Engine thermal pacing: only ease throttle if engine is actually deep in thermal sag
            if (_unstuckTimer <= 0f && distFromCenter <= safeLimit && obs.Self.Speed > 6f)
            {
                bool engineOverheated = false;
                for (int m = 0; m < obs.Mounted.Length; m++)
                {
                    ref readonly var slot = ref obs.Mounted[m];
                    if (slot.Spec.Kind == HardpointKind.Engine && slot.CurrentPerformance < 0.50f)
                    {
                        engineOverheated = true;
                        break;
                    }
                }
                if (engineOverheated)
                {
                    throttle = MathF.Min(throttle, 0.55f);
                }
            }

            float shooterYawRate = -steer * ComputeTurnRate(obs.Self.Chassis, obs.Self.LegIntegrity, obs.Mounted);
            float aiEyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);
            float maxFireRange = ComputeMaxWeaponRange(obs.Mounted);

            AimTrackerHelper.StepTrackedAim(
                ref _aimTracker,
                obs.Self.Chassis,
                obs.Self.CoreHp,
                obs.Self.MaxCoreHp,
                new Vector3(selfX, aiEyeY, selfZ),
                obs.Self.Yaw,
                obs.Self.Speed,
                shooterYawRate,
                target?.SlotId ?? -1,
                target?.AimPosition,
                target?.Velocity ?? Vector3.Zero,
                dt,
                out float aimX,
                out float aimY,
                out float aimZ,
                out bool wantFire,
                maxFireRange: maxFireRange);

            // Keep weapon groups in their optimal thermal plateau and ease engine throttle while firing hot
            byte fireGroupMask = 0;
            if (wantFire && target.HasValue)
            {
                float targetDist = MathF.Sqrt(bestEnemyDistSq);
                bool killPush = target.Value.CoreHpRatio < 0.35f;
                fireGroupMask = SelectCoolFireGroupMask(obs.Mounted, targetDist, killPush);
                if (fireGroupMask == 0)
                {
                    wantFire = false;
                }
                else if (_unstuckTimer <= 0f && obs.Self.MaxThermalRatio >= 0.58f)
                {
                    // Ease throttle during sustained hot fire to reduce engine waste heat without stalling movement.
                    throttle = MathF.Min(throttle, 0.38f);
                }
            }

            return new BotDecision(
                Throttle: throttle,
                Steer: steer,
                AimWorldX: aimX,
                AimWorldZ: aimZ,
                Fire: wantFire,
                Brake: false,
                AimWorldY: aimY,
                VerticalThrottle: verticalThrottle,
                InteractPickup: interactPickup,
                PreferredSwapDropId: preferredSwapDropId,
                EquipCargoIndex: equipCargoIndex,
                EquipHardpointId: equipHardpointId,
                ExtraSpreadRad: _aimTracker.DynamicSpreadRad,
                DiagnosticTargetContenderId: target?.SlotId,
                FireGroupMask: fireGroupMask);
        }

        private static bool IsHeadingPassable(
            IBotWorldQuery world,
            float selfX,
            float selfZ,
            float yaw,
            float pad)
        {
            float sinY = MathF.Sin(yaw);
            float cosY = MathF.Cos(yaw);

            float p0x = selfX + sinY * 4.5f;
            float p0z = selfZ + cosY * 4.5f;
            if (world.IsPointBlocked(p0x, p0z, pad) || world.SampleTerrainNormal(p0x, p0z).Ny < 0.75f)
            {
                return false;
            }

            float p1x = selfX + sinY * 9.5f;
            float p1z = selfZ + cosY * 9.5f;
            if (world.IsPointBlocked(p1x, p1z, pad) || world.SampleTerrainNormal(p1x, p1z).Ny < 0.75f)
            {
                return false;
            }

            float p2x = selfX + sinY * 16.5f;
            float p2z = selfZ + cosY * 16.5f;
            if (world.IsPointBlocked(p2x, p2z, pad) || world.SampleTerrainNormal(p2x, p2z).Ny < 0.74f)
            {
                return false;
            }

            return true;
        }

        private static float SteerAroundStaticObstacles(
            IBotWorldQuery world,
            float selfX,
            float selfZ,
            float desiredYaw,
            float pad,
            ref float avoidTurnSign)
        {
            if (IsHeadingPassable(world, selfX, selfZ, desiredYaw, pad))
            {
                return desiredYaw;
            }

            ReadOnlySpan<float> offsets = stackalloc float[] { 0.45f, 0.90f, 1.35f, 1.85f, 2.35f };
            float preferred = avoidTurnSign;
            for (int i = 0; i < offsets.Length; i++)
            {
                float off = offsets[i];
                float candA = MatchRules.NormalizeAngle(desiredYaw + preferred * off);
                if (IsHeadingPassable(world, selfX, selfZ, candA, pad))
                {
                    return candA;
                }
                float candB = MatchRules.NormalizeAngle(desiredYaw - preferred * off);
                if (IsHeadingPassable(world, selfX, selfZ, candB, pad))
                {
                    avoidTurnSign = -preferred;
                    return candB;
                }
            }
            return MatchRules.NormalizeAngle(desiredYaw + preferred * 1.45f);
        }

        private byte SelectCoolFireGroupMask(ReadOnlySpan<BotMountedSlot> mounted, float targetDist, bool killPush)
        {
            byte coolMask = 0;
            byte fallbackMask = 0;

            for (int g = 0; g < WeaponGroupRules.GroupCount; g++)
            {
                byte gBit = (byte)(1 << g);
                bool hasReadyInGroup = false;
                bool hasInRange = false;
                bool anyLockedInGroup = false;
                float groupMaxRatio = 0f;
                float groupMinPerf = 1f;

                for (int m = 0; m < mounted.Length; m++)
                {
                    ref readonly var slot = ref mounted[m];
                    if (!slot.IsOperational || slot.Spec.Kind != HardpointKind.Weapon)
                    {
                        continue;
                    }
                    if (slot.FireGroupMask == 0 || (slot.FireGroupMask & gBit) == 0)
                    {
                        continue;
                    }
                    if (slot.ThermalLocked || slot.CurrentPerformance <= 0.05f)
                    {
                        anyLockedInGroup = true;
                        continue;
                    }

                    hasReadyInGroup = true;
                    float stallThreshold = slot.Spec.OptimalTemp + slot.Spec.PlateauWidth * 0.6f;
                    float span = MathF.Max(15f, stallThreshold - ChassisGrid.AmbientTemp);
                    float ratio = Math.Clamp((slot.CurrentTemp - ChassisGrid.AmbientTemp) / span, 0f, 1.5f);
                    if (ratio > groupMaxRatio)
                    {
                        groupMaxRatio = ratio;
                    }
                    if (slot.CurrentPerformance < groupMinPerf)
                    {
                        groupMinPerf = slot.CurrentPerformance;
                    }
                    if (targetDist <= slot.Spec.WeaponRange * 1.06f)
                    {
                        hasInRange = true;
                    }
                }

                if (!hasReadyInGroup)
                {
                    if (anyLockedInGroup)
                    {
                        _hotGroupMask |= gBit;
                    }
                    else
                    {
                        _hotGroupMask = (byte)(_hotGroupMask & ~gBit);
                    }
                    continue;
                }

                bool isHot = (_hotGroupMask & gBit) != 0;
                if (anyLockedInGroup || groupMaxRatio >= 1.24f)
                {
                    isHot = true;
                }
                else if (groupMaxRatio <= 0.90f)
                {
                    isHot = false;
                }

                if (isHot)
                {
                    _hotGroupMask |= gBit;
                }
                else
                {
                    _hotGroupMask = (byte)(_hotGroupMask & ~gBit);
                }

                if (hasInRange)
                {
                    if (!isHot)
                    {
                        coolMask |= gBit;
                    }
                    else if (killPush && groupMinPerf > 0.30f)
                    {
                        fallbackMask |= gBit;
                    }
                }
            }

            return coolMask != 0 ? coolMask : fallbackMask;
        }

        private static float ComputeMaxWeaponRange(ReadOnlySpan<BotMountedSlot> mounted)
        {
            float bestReady = 0f;
            float bestAny = 165f;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (!m.IsOperational || m.Spec.Kind != HardpointKind.Weapon)
                {
                    continue;
                }
                if (m.Spec.WeaponRange > bestAny)
                {
                    bestAny = m.Spec.WeaponRange;
                }
                if (!m.ThermalLocked && m.CurrentPerformance > 0.05f && m.Spec.WeaponRange > bestReady)
                {
                    bestReady = m.Spec.WeaponRange;
                }
            }
            return bestReady > 0f ? bestReady : bestAny;
        }

        private static BotDecision DecideDropPod(in BotObservation obs)
        {
            if (obs.Self.PodPhase != OrbitalPodPhase.Freefall)
            {
                return HoldPodCourse(in obs);
            }

            Vector3 podPos = obs.Self.PodPosition;
            if (obs.Self.SquadSize > 1 && obs.Self.PodLastAgl > 140f)
            {
                for (int i = 0; i < obs.Allies.Length; i++)
                {
                    ref readonly var ally = ref obs.Allies[i];
                    if (!ally.IsSquadLeader || !ally.InDropPod || ally.PodPhase != OrbitalPodPhase.Freefall || ally.PodLastAgl <= 140f)
                    {
                        continue;
                    }

                    Vector2 fwd = ally.PodLookForward;
                    if (fwd.LengthSquared() < 1e-4f)
                    {
                        fwd = new Vector2(MathF.Sin(ally.PodYaw), MathF.Cos(ally.PodYaw));
                    }
                    else
                    {
                        fwd = Vector2.Normalize(fwd);
                    }
                    Vector2 right = new(-fwd.Y, fwd.X);
                    var (fwdOff, sideOff, _) = MatchState.GetSquadFormationOffset(obs.Self.SquadRank);
                    float relFwd = fwdOff - 8f;
                    float formWorldX = fwd.X * relFwd + right.X * sideOff;
                    float formWorldZ = fwd.Y * relFwd + right.Y * sideOff;

                    float tx = ally.PodPosition.X + formWorldX;
                    float tz = ally.PodPosition.Z + formWorldZ;
                    float fdx = tx - podPos.X;
                    float fdz = tz - podPos.Z;
                    float fDist = MathF.Sqrt(fdx * fdx + fdz * fdz);
                    if (fDist > 1.5f)
                    {
                        return new BotDecision(
                            Throttle: Math.Clamp(fDist * 0.08f, 0f, 1f),
                            Steer: 0f,
                            AimWorldX: tx,
                            AimWorldZ: tz,
                            Fire: false);
                    }

                    return HoldPodCourse(in obs);
                }
            }

            float goalX = obs.Match.SafeRingCenterX;
            float goalZ = obs.Match.SafeRingCenterZ;
            bool hasGoal = false;
            bool urgentSplit = false;
            float safeLimit = MathF.Max(40f, obs.Match.SafeRingRadius - 35f);
            float ringDx = podPos.X - obs.Match.SafeRingCenterX;
            float ringDz = podPos.Z - obs.Match.SafeRingCenterZ;
            float distFromCenter = MathF.Sqrt(ringDx * ringDx + ringDz * ringDz);

            if (obs.Self.SquadSize > 1)
            {
                bool tooCloseNow = IsTooCloseToSquadmate(in obs, podPos.X, podPos.Z, 15.5f, out float repulseX, out float repulseZ);
                float predX = podPos.X + obs.Self.PodVelocity.X * 0.65f;
                float predZ = podPos.Z + obs.Self.PodVelocity.Z * 0.65f;
                bool tooClosePred = !tooCloseNow && IsTooCloseToSquadmate(in obs, predX, predZ, 15.0f, out repulseX, out repulseZ, lookaheadSec: 0.65f);
                bool tooCloseToAlly = tooCloseNow || tooClosePred;

                float footRadius = OrbitalPodPreset.GetContender(obs.Match.MapKind).PodFootRadius;
                bool overInvalidBuilding = !obs.Self.AllowFlatRoofLanding && obs.World.IsPointBlocked(podPos.X, podPos.Z, footRadius);
                if (tooCloseToAlly || overInvalidBuilding)
                {
                    urgentSplit = tooCloseToAlly;
                    float seekX = tooCloseToAlly ? repulseX : podPos.X;
                    float seekZ = tooCloseToAlly ? repulseZ : podPos.Z;
                    var (cx, cz) = FindClearDropPoint(in obs, seekX, seekZ, 4.5f, 15.5f);
                    goalX = cx;
                    goalZ = cz;
                    hasGoal = true;
                }
            }

            if (!hasGoal && distFromCenter > safeLimit)
            {
                goalX = obs.Match.SafeRingCenterX;
                goalZ = obs.Match.SafeRingCenterZ;
                hasGoal = true;
            }
            else if (!hasGoal)
            {
                float bestSq = 180f * 180f;
                bool fullDurability = (obs.Self.MaxCoreHp <= 0f || obs.Self.CoreHp >= obs.Self.MaxCoreHp - 0.5f)
                    && obs.Self.TotalArmorRatio >= 0.995f;
                for (int i = 0; i < obs.VisibleDrops.Length; i++)
                {
                    ref readonly var d = ref obs.VisibleDrops[i];
                    if (d.RepairKind != FieldRepairKind.None && fullDurability)
                    {
                        continue;
                    }
                    if (obs.Self.SquadSize > 1 &&
                        (IsTooCloseToSquadmate(in obs, d.X, d.Z, 16.0f, out _, out _) ||
                         IsGroundDropClaimedBySquadmate(in obs, d.X, d.Z)))
                    {
                        continue;
                    }

                    float dx = d.X - podPos.X;
                    float dz = d.Z - podPos.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 < bestSq)
                    {
                        bestSq = d2;
                        goalX = d.X;
                        goalZ = d.Z;
                        hasGoal = true;
                    }
                }
            }

            if (hasGoal)
            {
                float dx = goalX - podPos.X;
                float dz = goalZ - podPos.Z;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                float minLen = urgentSplit ? 0.5f : 4f;
                if (len > minLen)
                {
                    float throttle = urgentSplit
                        ? Math.Clamp(len * 0.15f, 0.5f, 1.0f)
                        : Math.Clamp(len * 0.035f, 0.2f, 0.55f);
                    return new BotDecision(
                        Throttle: throttle,
                        Steer: 0f,
                        AimWorldX: goalX,
                        AimWorldZ: goalZ,
                        Fire: false);
                }
            }

            return HoldPodCourse(in obs);
        }

        private static BotDecision HoldPodCourse(in BotObservation obs)
        {
            Vector3 podPos = obs.Self.PodPosition;
            Vector2 fwd = obs.Self.PodLookForward;
            if (fwd.LengthSquared() < 1e-4f)
            {
                fwd = new Vector2(MathF.Sin(obs.Self.PodYaw), MathF.Cos(obs.Self.PodYaw));
            }
            else
            {
                fwd = Vector2.Normalize(fwd);
            }
            return new BotDecision(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: podPos.X + fwd.X * 10f,
                AimWorldZ: podPos.Z + fwd.Y * 10f,
                Fire: false);
        }

        private static bool IsTooCloseToSquadmate(
            in BotObservation obs,
            float x,
            float z,
            float minSepM,
            out float escapeX,
            out float escapeZ,
            float lookaheadSec = 0f)
        {
            escapeX = x;
            escapeZ = z;
            float minSepSq = minSepM * minSepM;
            bool any = false;
            int closeCount = 0;
            float sumRx = 0f;
            float sumRz = 0f;
            float singleOtherX = x;
            float singleOtherZ = z;

            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                float ox = ally.InDropPod ? ally.PodPosition.X + ally.PodVelocity.X * lookaheadSec : ally.Position.X;
                float oz = ally.InDropPod ? ally.PodPosition.Z + ally.PodVelocity.Z * lookaheadSec : ally.Position.Z;

                float dx = x - ox;
                float dz = z - oz;
                float d2 = dx * dx + dz * dz;
                if (d2 < minSepSq)
                {
                    float dist = MathF.Sqrt(d2);
                    float nx = dist > 0.1f ? dx / dist : MathF.Cos((obs.Self.SlotId + ally.SlotId + 1) * 2.1f);
                    float nz = dist > 0.1f ? dz / dist : MathF.Sin((obs.Self.SlotId + ally.SlotId + 1) * 2.1f);
                    float weight = MathF.Max(1f, minSepM - dist + 2f);
                    sumRx += nx * weight;
                    sumRz += nz * weight;
                    singleOtherX = ox;
                    singleOtherZ = oz;
                    closeCount++;
                    any = true;
                }
            }

            if (any)
            {
                float rLen = MathF.Sqrt(sumRx * sumRx + sumRz * sumRz);
                float rx = rLen > 1e-4f ? sumRx / rLen : MathF.Cos(obs.Self.SlotId * 2.1f);
                float rz = rLen > 1e-4f ? sumRz / rLen : MathF.Sin(obs.Self.SlotId * 2.1f);
                float anchorX = closeCount == 1 ? singleOtherX : x;
                float anchorZ = closeCount == 1 ? singleOtherZ : z;
                escapeX = anchorX + rx * (minSepM + 4.5f);
                escapeZ = anchorZ + rz * (minSepM + 4.5f);
            }
            return any;
        }

        private static bool IsGroundDropClaimedBySquadmate(in BotObservation obs, float dropX, float dropZ)
        {
            float selfDx = dropX - obs.Self.PodPosition.X;
            float selfDz = dropZ - obs.Self.PodPosition.Z;
            float selfDistSq = selfDx * selfDx + selfDz * selfDz;

            for (int i = 0; i < obs.Allies.Length; i++)
            {
                ref readonly var ally = ref obs.Allies[i];
                if (!ally.InDropPod)
                {
                    continue;
                }
                float odx = dropX - ally.PodPosition.X;
                float odz = dropZ - ally.PodPosition.Z;
                float otherDistSq = odx * odx + odz * odz;
                if (otherDistSq < selfDistSq - 1e-2f ||
                    (MathF.Abs(otherDistSq - selfDistSq) <= 1e-2f && ally.SlotId < obs.Self.SlotId))
                {
                    return true;
                }
            }
            return false;
        }

        private static (float X, float Z) FindClearDropPoint(
            in BotObservation obs,
            float targetX,
            float targetZ,
            float pad,
            float minSepM)
        {
            float maxB = obs.Match.ArenaHalfExtent - 28f;
            float bx = Math.Clamp(targetX, -maxB, maxB);
            float bz = Math.Clamp(targetZ, -maxB, maxB);
            if (!IsTooCloseToSquadmate(in obs, bx, bz, minSepM, out _, out _) &&
                !obs.World.IsPointBlocked(bx, bz, pad))
            {
                return (bx, bz);
            }

            float baseAngle = obs.Self.SlotId * 2.1f;
            float[] radii = { 16f, 24f, 34f, 46f, 60f };
            for (int rIdx = 0; rIdx < radii.Length; rIdx++)
            {
                float radius = radii[rIdx];
                for (int k = 0; k < 12; k++)
                {
                    float ang = baseAngle + k * (MathF.Tau / 12f);
                    float cx = Math.Clamp(targetX + MathF.Cos(ang) * radius, -maxB, maxB);
                    float cz = Math.Clamp(targetZ + MathF.Sin(ang) * radius, -maxB, maxB);
                    if (!IsTooCloseToSquadmate(in obs, cx, cz, minSepM, out _, out _) &&
                        !obs.World.IsPointBlocked(cx, cz, pad))
                    {
                        return (cx, cz);
                    }
                }
            }

            return (bx, bz);
        }

        private static ModuleSpec? FindMountedSpec(ReadOnlySpan<BotMountedSlot> mounted, string hardpointId)
        {
            for (int i = 0; i < mounted.Length; i++)
            {
                if (string.Equals(mounted[i].HardpointId, hardpointId, StringComparison.Ordinal))
                {
                    return mounted[i].Spec;
                }
            }
            return null;
        }

        private static int CountMountedWeapons(ReadOnlySpan<BotMountedSlot> mounted)
        {
            int count = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                if (mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    count++;
                }
            }
            return count;
        }

        private static float ComputeTurnRate(ChassisSpec spec, float legIntegrity, ReadOnlySpan<BotMountedSlot> mounted)
        {
            float bonus = 0f;
            float enginePerfSum = 0f;
            int engineCount = 0;
            for (int i = 0; i < mounted.Length; i++)
            {
                ref readonly var m = ref mounted[i];
                if (m.Spec.Kind == HardpointKind.Engine)
                {
                    bonus += m.Spec.TurnBonus * m.CurrentPerformance;
                    enginePerfSum += m.CurrentPerformance;
                    engineCount++;
                }
            }
            float baseFactor = engineCount > 0 ? Math.Clamp(enginePerfSum / engineCount, 0.35f, 1f) : 0.5f;
            return (spec.BaseTurnRate * baseFactor + bonus) * (0.5f + 0.5f * legIntegrity);
        }
    }
}
