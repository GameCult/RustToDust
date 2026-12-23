using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using GameCult.Einherjar;
using GameCult.Hamr;
using RustToDust.Core;
using RustToDust.Ymir.Einheri;

namespace RustToDust.Ymir.Hamr;

/// <summary>
/// Shared Godot-free GameCult.Hamr host adapter over <see cref="IHamrHostBackend"/> and
/// <see cref="RustToDustEinheriAdapter"/>. Owns no video muxing, file-IPC polling, or
/// bespoke steering; all session state and brain/intent execution is driven by <see cref="HamrSession"/>.
/// </summary>
public sealed class RustToDustHamrHost : IHamrHost, IHamrRichTelemetryHost, IDisposable
{
    private const int MaxBufferedCollisions = 128;
    private const int MaxBufferedEvents = 128;

    private readonly IHamrHostBackend _backend;
    private readonly string _sessionDir;
    private readonly string? _initialHull;
    private readonly float? _initialSpawnX;
    private readonly float? _initialSpawnZ;
    private readonly bool _headlessTelemetry;

    private RustToDustEinheriAdapter? _adapter;
    private readonly List<ContenderCollisionRecord> _collisionScratch = new(32);
    private readonly List<HamrCollisionEvent> _pendingCollisions = new(32);
    private readonly List<string> _pendingEvents = new(32);
    private readonly List<HamrDigestEventDto> _pendingStructuredEvents = new(32);

    private string _cameraMode = "chase";
    private Vector3 _freeCamPos;
    private bool _hasFreeCamPos;
    private bool _hasExplicitCameraOverride;
    private bool _disposed;

    public string SessionDir => _sessionDir;

    public bool QuitRequested { get; private set; }

    public int ExitCode { get; private set; }

    public IEinheri Actor => _adapter
        ?? throw new InvalidOperationException("Hamr actor is not bound to an active LocalArenaSession.");

    public SmartObjectOntology? Ontology => RustToDustAffordances.Ontology;

    public RustToDustHamrHost(
        IHamrHostBackend backend,
        string sessionDir,
        string? initialHull,
        float? initialSpawnX,
        float? initialSpawnZ,
        bool headlessTelemetry = false)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        if (string.IsNullOrWhiteSpace(sessionDir))
        {
            throw new ArgumentException("Session directory cannot be empty.", nameof(sessionDir));
        }

        _sessionDir = Path.GetFullPath(sessionDir);
        Directory.CreateDirectory(_sessionDir);
        _initialHull = string.IsNullOrWhiteSpace(initialHull) ? null : initialHull.Trim();
        _initialSpawnX = initialSpawnX;
        _initialSpawnZ = initialSpawnZ;
        _headlessTelemetry = headlessTelemetry;
        _backend.LogInfo($"[Hamr] SessionDir={_sessionDir} hull={_initialHull ?? "(default)"} headless_telemetry={_headlessTelemetry}");
    }

    public bool SetupSession()
    {
        if (_backend.Session is not LocalArenaSession local)
        {
            _backend.LogError("[Hamr] Expected LocalArenaSession.");
            RequestQuit(1);
            return false;
        }

        ConfigureInitialActorPose(local);
        BindAdapter(local);
        ApplyDefaultCamera(local);
        return true;
    }

    public void RebindAfterReset()
    {
        if (_backend.Session is LocalArenaSession resetLocal)
        {
            ConfigureInitialActorPose(resetLocal);
            BindAdapter(resetLocal);
            ApplyDefaultCamera(resetLocal);
        }
    }

    public void ReleaseAdapter()
    {
        if (_adapter is not null)
        {
            _adapter.Dispose();
            _adapter = null;
        }
    }

    public void ApplyDevOp(HamrDevOp op)
    {
        if (op is null)
        {
            return;
        }

        if (op.Reset)
        {
            _pendingCollisions.Clear();
            _pendingStructuredEvents.Clear();
            AddEvent("dev_op:reset");
            _backend.ResetSession();
            RebindAfterReset();
        }

        if (_backend.Session is not LocalArenaSession local)
        {
            return;
        }

        ContenderState player = local.LocalContender;
        bool needPoseRefresh = false;
        bool teleportApplied = false;

        string? swapArchetype = !string.IsNullOrWhiteSpace(op.SwapArchetype)
            ? op.SwapArchetype
            : (string.Equals(op.CustomOp, "swap_hull", StringComparison.OrdinalIgnoreCase)
                ? op.CustomPayload
                : null);

        if (!string.IsNullOrWhiteSpace(swapArchetype))
        {
            string trimmed = swapArchetype.Trim();
            if (Catalog.TryGetChassisSpecOrExemplar(trimmed, out ChassisSpec spec))
            {
                ApplyHullWithDefaultLoadout(player, spec);
                needPoseRefresh = true;
                AddEvent($"dev_op:swap_archetype:{spec.Id}");
            }
            else
            {
                _backend.LogError($"[Hamr] Unknown swap_archetype '{trimmed}'.");
                AddEvent($"dev_op:unknown_archetype:{trimmed}");
            }
        }

        if (op.Teleport is { Length: 2 or 3 } tp)
        {
            float tx = tp[0];
            float tz = tp.Length == 3 ? tp[2] : tp[1];
            bool validY = tp.Length == 2 || float.IsFinite(tp[1]);
            if (float.IsFinite(tx) && float.IsFinite(tz) && validY)
            {
                float? hoverAgl = null;
                if (player.Grid.Spec.IsVtol)
                {
                    if (tp.Length == 3)
                    {
                        float groundY = local.ViewState.Terrain.SampleHeight(tx, tz);
                        hoverAgl = MathF.Max(0f, tp[1] - player.Grid.Spec.HalfHeight - groundY);
                    }
                    else
                    {
                        hoverAgl = MatchRules.VtolDefaultHoverAgl;
                    }
                }

                local.Inner.SetContenderPose(player.Id, tx, tz, player.Yaw, hoverAgl);
                teleportApplied = true;
                AddEvent($"dev_op:teleport:{tx:F1},{tz:F1}");
            }
        }
        if (!teleportApplied && needPoseRefresh)
        {
            float? hoverAgl = player.Grid.Spec.IsVtol ? MatchRules.VtolDefaultHoverAgl : null;
            local.Inner.SetContenderPose(player.Id, player.X, player.Z, player.Yaw, hoverAgl);
        }
    }

    public void SetCamera(float? yawDeg, float? pitchDeg, string? mode)
    {
        if (!string.IsNullOrWhiteSpace(mode))
        {
            string normalized = mode.Trim().ToLowerInvariant().Replace('-', '_');
            _cameraMode = normalized switch
            {
                "topdown" or "top_down" => "top_down",
                "orbit" => "orbit",
                "free" => "free",
                _ => "chase"
            };
            if (_cameraMode == "free" && !_hasFreeCamPos)
            {
                _freeCamPos = _backend.CurrentCameraPosition;
                _hasFreeCamPos = true;
            }
            else if (_cameraMode != "free")
            {
                _hasFreeCamPos = false;
            }
        }

        _hasExplicitCameraOverride = yawDeg.HasValue || pitchDeg.HasValue;

        float yawRad = yawDeg.HasValue && float.IsFinite(yawDeg.Value)
            ? DegToRad(yawDeg.Value)
            : _backend.CameraYaw;
        float pitchRad = pitchDeg.HasValue && float.IsFinite(pitchDeg.Value)
            ? Math.Clamp(DegToRad(pitchDeg.Value), DegToRad(-78f), DegToRad(62f))
            : _backend.CameraPitch;

        _backend.ApplyCameraState(yawRad, pitchRad, resetRig: false);
    }

    public bool TryComputeCameraOverride(
        ContenderState player,
        Vector3 posInterp,
        out Vector3 camPos,
        out Vector3 lookDir)
    {
        switch (_cameraMode)
        {
            case "top_down":
            {
                float yaw = _backend.CameraYaw;
                Vector3 offset = new(-MathF.Sin(yaw) * 10f, 55f, -MathF.Cos(yaw) * 10f);
                camPos = posInterp + offset;
                lookDir = NormalizeOrFallback(posInterp - camPos, -Vector3.UnitY);
                return true;
            }

            case "orbit":
            {
                float yaw = _backend.CameraYaw;
                float pitch = Math.Clamp(_backend.CameraPitch, DegToRad(-78f), DegToRad(62f));
                float dist = MathF.Max(14f, player.Grid.Spec.HalfLength * 4.5f);
                float cosP = MathF.Cos(pitch);
                float sinP = MathF.Sin(pitch);
                Vector3 backDir = NormalizeOrFallback(
                    new Vector3(-MathF.Sin(yaw) * cosP, MathF.Max(0.15f, sinP), -MathF.Cos(yaw) * cosP),
                    -Vector3.UnitZ);
                camPos = posInterp + backDir * dist;
                if (_backend.Session is LocalArenaSession local)
                {
                    float minTerrainY = local.ViewState.Terrain.SampleHeight(camPos.X, camPos.Z) + 1.5f;
                    if (camPos.Y < minTerrainY)
                    {
                        camPos.Y = minTerrainY;
                    }
                }
                lookDir = NormalizeOrFallback(posInterp + Vector3.UnitY * 1.0f - camPos, Vector3.UnitZ);
                return true;
            }

            case "free":
            {
                if (!_hasFreeCamPos)
                {
                    _freeCamPos = _backend.CurrentCameraPosition;
                    _hasFreeCamPos = true;
                }
                camPos = _freeCamPos;
                float yaw = _backend.CameraYaw;
                float pitch = Math.Clamp(_backend.CameraPitch, DegToRad(-78f), DegToRad(62f));
                float cosP = MathF.Cos(pitch);
                lookDir = NormalizeOrFallback(
                    new Vector3(MathF.Sin(yaw) * cosP, -MathF.Sin(pitch), MathF.Cos(yaw) * cosP),
                    Vector3.UnitZ);
                return true;
            }

            default:
                camPos = default;
                lookDir = default;
                return false;
        }
    }

    public void SyncPauseState(bool paused)
    {
        _backend.SyncPauseState(pausedRenderAlpha: 1f);
    }

    public void FlushRender()
    {
        if (_headlessTelemetry)
        {
            return;
        }
        _backend.FlushRender(alpha: 1f);
    }

    public string? CaptureFramePng(string outPath)
    {
        if (_headlessTelemetry)
        {
            return null;
        }

        HamrCameraOverride? cameraOverride = null;
        if (_backend.Session is LocalArenaSession local)
        {
            ContenderState player = local.LocalContender;
            var pos = new Vector3(player.X, player.Y, player.Z);
            if (TryComputeCameraOverride(player, pos, out Vector3 camPos, out Vector3 lookDir))
            {
                cameraOverride = new HamrCameraOverride(camPos, lookDir);
            }
        }

        return _backend.CaptureFramePng(outPath, in cameraOverride);
    }

    public void CollectAfterPhysicsStep()
    {
        if (_backend.Session is not LocalArenaSession local)
        {
            return;
        }

        _collisionScratch.Clear();
        local.Inner.CollectContenderCollisionHits(local.LocalContenderId, _collisionScratch, maxEvents: 32);
        for (int i = 0; i < _collisionScratch.Count && _pendingCollisions.Count < MaxBufferedCollisions; i++)
        {
            ContenderCollisionRecord c = _collisionScratch[i];
            _pendingCollisions.Add(new HamrCollisionEvent
            {
                OtherHandle = c.OtherStableId,
                Kind = c.Kind,
                ApproachSpeed = c.ApproachSpeed,
                Impulse = c.Impulse,
                Point = new[] { c.PointX, c.PointY, c.PointZ },
                SimTimeS = Math.Round(c.SimTimeSec, 4)
            });
        }

        if (!_headlessTelemetry)
        {
            UpdateChaseCameraAutoTrack(local);
        }
    }

    public HamrContactDescriptor? DescribeSelf()
    {
        if (_backend.Session is not LocalArenaSession local)
        {
            return null;
        }

        ContenderState player = local.LocalContender;
        ChassisGrid grid = player.Grid;
        ChassisSpec spec = grid.Spec;

        int weaponCount = 0;
        float maxRange = 0f;
        for (int i = 0; i < grid.Mounted.Count; i++)
        {
            ModuleSpec mod = grid.Mounted[i].Spec;
            if (mod.Kind == HardpointKind.Weapon)
            {
                weaponCount++;
                if (mod.WeaponRange > maxRange)
                {
                    maxRange = mod.WeaponRange;
                }
            }
        }

        var tags = BuildChassisTags(spec);
        return new HamrContactDescriptor
        {
            DisplayName = string.IsNullOrWhiteSpace(spec.Name) ? spec.Id : spec.Name,
            Category = "chassis",
            Tags = tags,
            Stats = new Dictionary<string, float>(5)
            {
                ["max_speed"] = MathF.Round(spec.MaxSpeed, 2),
                ["core_hp"] = MathF.Round(grid.CoreHp, 2),
                ["armor_ratio"] = MathF.Round(grid.TotalArmorRatio(), 3),
                ["weapons"] = weaponCount,
                ["max_range"] = MathF.Round(maxRange, 1)
            }
        };
    }

    public HamrContactDescriptor? DescribeContact(ulong handleId)
    {
        if (_backend.Session is not LocalArenaSession local)
        {
            return null;
        }

        MatchState state = local.ViewState;

        if (handleId >= RustToDustEinheriAdapter.DropHandleBase && handleId < RustToDustEinheriAdapter.PodHandleBase)
        {
            int dropId = (int)(handleId - RustToDustEinheriAdapter.DropHandleBase);
            var drops = state.GroundDrops;
            for (int i = 0; i < drops.Count; i++)
            {
                GroundDrop d = drops[i];
                if (d.Id != dropId || d.PickedUp)
                {
                    continue;
                }

                if (d.Chassis is { } chSpec)
                {
                    var tags = BuildChassisTags(chSpec);
                    bool isUpgrade = Catalog.GetChassisUpgradeScore(chSpec) >
                                     Catalog.GetChassisUpgradeScore(local.LocalContender.Grid.Spec);
                    tags.Add(isUpgrade ? "upgrade" : "non_upgrade");
                    if (d.IsSalvagedWreck)
                    {
                        tags.Add("wreck");
                    }
                    if (d.IsContested)
                    {
                        tags.Add("contested");
                    }

                    return new HamrContactDescriptor
                    {
                        DisplayName = string.IsNullOrWhiteSpace(chSpec.Name) ? chSpec.Id : chSpec.Name,
                        Category = "chassis",
                        Tags = tags,
                        Stats = new Dictionary<string, float>(2)
                        {
                            ["max_speed"] = MathF.Round(chSpec.MaxSpeed, 2),
                            ["core_hp"] = MathF.Round(ComputeChassisMaxCoreHp(chSpec), 2)
                        }
                    };
                }

                if (d.Module is { } modSpec)
                {
                    bool isWeapon = modSpec.Kind == HardpointKind.Weapon;
                    var tags = new List<string>(4) { modSpec.Kind.ToString().ToLowerInvariant() };
                    if (modSpec.IsImperial)
                    {
                        tags.Add("imperial");
                    }
                    if (d.IsContested)
                    {
                        tags.Add("contested");
                    }

                    var stats = new Dictionary<string, float>(3);
                    if (isWeapon)
                    {
                        stats["damage"] = MathF.Round(modSpec.WeaponDamage, 2);
                        stats["range"] = MathF.Round(modSpec.WeaponRange, 1);
                        stats["cooldown"] = MathF.Round(modSpec.FireCooldown, 3);
                    }
                    else
                    {
                        if (modSpec.CoolingPower > 0f) stats["cooling"] = MathF.Round(modSpec.CoolingPower, 2);
                        if (modSpec.ThrustBonus > 0f) stats["thrust"] = MathF.Round(modSpec.ThrustBonus, 2);
                        if (modSpec.ArmorBonus > 0f) stats["armor"] = MathF.Round(modSpec.ArmorBonus, 2);
                    }

                    return new HamrContactDescriptor
                    {
                        DisplayName = string.IsNullOrWhiteSpace(modSpec.Name) ? modSpec.Id : modSpec.Name,
                        Category = isWeapon ? "weapon" : "module",
                        Tags = tags,
                        Stats = stats
                    };
                }

                if (d.RepairKind != FieldRepairKind.None)
                {
                    bool isNano = d.RepairKind == FieldRepairKind.InstantCoreKit;
                    var tags = new List<string>(2) { isNano ? "nanokit" : "patch" };
                    if (d.IsContested)
                    {
                        tags.Add("contested");
                    }

                    return new HamrContactDescriptor
                    {
                        DisplayName = isNano ? "Instant Core Nanokit" : "Field Repair Patch",
                        Category = "repair",
                        Tags = tags
                    };
                }

                return null;
            }
            return null;
        }

        if (TargetStableIds.TryDecode(handleId, out TargetKind kind, out int entityId))
        {
            if (kind == TargetKind.Contender && (uint)entityId < (uint)state.Contenders.Count)
            {
                ContenderState c = state.Contenders[entityId];
                ChassisSpec cSpec = c.Grid.Spec;
                var tags = BuildChassisTags(cSpec);
                tags.Add(state.AreAllies(local.LocalContenderId, c.Id) ? "ally" : "hostile");
                if (c.IsHuman)
                {
                    tags.Add("human");
                }

                return new HamrContactDescriptor
                {
                    DisplayName = string.IsNullOrWhiteSpace(cSpec.Name) ? cSpec.Id : cSpec.Name,
                    Category = "combatant",
                    Tags = tags,
                    Stats = new Dictionary<string, float>(2)
                    {
                        ["max_speed"] = MathF.Round(cSpec.MaxSpeed, 2),
                        ["core_hp"] = MathF.Round(c.Grid.CoreHp, 2)
                    }
                };
            }

            if (kind == TargetKind.Spectator)
            {
                var specs = state.Spectators.Spectators;
                for (int i = 0; i < specs.Count; i++)
                {
                    SpectatorState sp = specs[i];
                    if (sp.Id != entityId)
                    {
                        continue;
                    }

                    ChassisSpec spSpec = sp.Grid.Spec;
                    var tags = BuildChassisTags(spSpec);
                    tags.Add("spectator");
                    tags.Add(sp.Stance.ToString().ToLowerInvariant());
                    float maxSpeed = sp.MaxSpeed > 0f ? sp.MaxSpeed : spSpec.MaxSpeed;

                    return new HamrContactDescriptor
                    {
                        DisplayName = string.IsNullOrWhiteSpace(spSpec.Name) ? spSpec.Id : spSpec.Name,
                        Category = "combatant",
                        Tags = tags,
                        Stats = new Dictionary<string, float>(2)
                        {
                            ["max_speed"] = MathF.Round(maxSpeed, 2),
                            ["core_hp"] = MathF.Round(sp.Grid.CoreHp, 2)
                        }
                    };
                }
            }
            return null;
        }

        if (handleId >= RustToDustEinheriAdapter.StructureHandleBase &&
            handleId < RustToDustEinheriAdapter.HoldRingObjectiveHandle)
        {
            int bIdx = (int)(handleId - RustToDustEinheriAdapter.StructureHandleBase);
            if (state.SionMap is { } sionMap && (uint)bIdx < (uint)sionMap.Buildings.Count)
            {
                SionBuildingAabb b = sionMap.Buildings[bIdx];
                return new HamrContactDescriptor
                {
                    DisplayName = $"Building #{bIdx}",
                    Category = "structure",
                    Tags = new List<string> { "breachable", "building" },
                    Stats = new Dictionary<string, float>(2)
                    {
                        ["width_m"] = MathF.Round(b.HalfX * 2f, 1),
                        ["height_m"] = MathF.Round(b.HalfY * 2f, 1)
                    }
                };
            }
            return null;
        }

        if (handleId == RustToDustEinheriAdapter.HoldRingObjectiveHandle)
        {
            return new HamrContactDescriptor
            {
                DisplayName = "Safe Ring Center",
                Category = "objective",
                Tags = new List<string> { "safe_ring", "hold_ring" },
                Stats = new Dictionary<string, float>(1)
                {
                    ["safe_radius"] = MathF.Round(state.Spectators.SafeRadius, 1)
                }
            };
        }

        if (handleId == ArenaSession.StadiumFootballStableId)
        {
            return new HamrContactDescriptor
            {
                DisplayName = "Stadium Football",
                Category = "objective",
                Tags = new List<string> { "football", "stadium" }
            };
        }

        return null;
    }

    public void DrainStructuredEvents(List<HamrDigestEventDto> eventsOut)
    {
        if (_pendingStructuredEvents.Count == 0)
        {
            return;
        }
        eventsOut.AddRange(_pendingStructuredEvents);
        _pendingStructuredEvents.Clear();
    }

    public void RecordSimEvents(IReadOnlyList<ISimEvent> events, int startIndex = 0)
    {
        int clampedStart = Math.Max(0, startIndex);
        if (clampedStart < events.Count)
        {
            if (clampedStart == 0)
            {
                _backend.BufferRenderEvents(events);
            }
            else
            {
                var slice = new List<ISimEvent>(events.Count - clampedStart);
                for (int i = clampedStart; i < events.Count; i++)
                {
                    slice.Add(events[i]);
                }
                _backend.BufferRenderEvents(slice);
            }
        }

        LocalArenaSession? local = _backend.Session;
        MatchState? state = local?.ViewState;
        ContenderState? self = local?.LocalContender;
        int localId = local?.LocalContenderId ?? -1;
        double simTimeS = state is not null ? Math.Round(state.Time, 4) : 0.0;
        Vector3 selfPos = self is not null
            ? new Vector3(self.X, self.Y, self.Z)
            : Vector3.Zero;
        Vector3 selfFwd = self is not null
            ? new Vector3(MathF.Sin(self.Yaw), 0f, MathF.Cos(self.Yaw))
            : Vector3.UnitZ;

        for (int i = clampedStart; i < events.Count; i++)
        {
            switch (events[i])
            {
                case BroadcastLineEvent b:
                    AddEvent($"broadcast:{b.Text}");
                    break;
                case ContenderEliminatedEvent e:
                    AddEvent($"eliminated:victim={e.VictimId},killer={e.KillerId}");
                    if (state is not null && self is not null)
                    {
                        bool isDeath = e.VictimId == localId;
                        ulong subjHandle = isDeath
                            ? (e.KillerId >= 0
                                ? (e.IsSpectatorKiller
                                    ? TargetStableIds.ForSpectator(e.KillerId)
                                    : TargetStableIds.ForContender(e.KillerId))
                                : 0UL)
                            : TargetStableIds.ForContender(e.VictimId);
                        TryComputeEntityBearingAndDistance(
                            state,
                            selfPos,
                            selfFwd,
                            isDeath ? e.KillerId : e.VictimId,
                            isDeath && e.IsSpectatorKiller,
                            out float? bearingDeg,
                            out float? distM);
                        AddStructuredEvent(new HamrDigestEventDto
                        {
                            SimTimeS = simTimeS,
                            Kind = isDeath ? "death" : "kill",
                            SubjectHandle = subjHandle,
                            BearingDeg = bearingDeg,
                            DistanceM = distM,
                            Detail = $"victim={e.VictimId},killer={e.KillerId}"
                        });
                    }
                    break;
                case SpectatorDestroyedEvent s:
                    AddEvent($"spectator_destroyed:spec={s.SpectatorId},killer={s.KillerContenderId}");
                    if (state is not null && self is not null)
                    {
                        TryComputeEntityBearingAndDistance(
                            state,
                            selfPos,
                            selfFwd,
                            s.SpectatorId,
                            isSpectator: true,
                            out float? bearingDeg,
                            out float? distM);
                        AddStructuredEvent(new HamrDigestEventDto
                        {
                            SimTimeS = simTimeS,
                            Kind = "kill",
                            SubjectHandle = TargetStableIds.ForSpectator(s.SpectatorId),
                            BearingDeg = bearingDeg,
                            DistanceM = distM,
                            Detail = $"spectator={s.SpectatorId},killer={s.KillerContenderId}"
                        });
                    }
                    break;
                case ContenderLoadoutEvent l:
                    AddEvent($"loadout:contender={l.ContenderId},chassis={l.ChassisId}");
                    if (l.ContenderId == localId)
                    {
                        AddStructuredEvent(new HamrDigestEventDto
                        {
                            SimTimeS = simTimeS,
                            Kind = "loadout_changed",
                            SubjectHandle = TargetStableIds.ForContender(l.ContenderId),
                            Detail = l.ChassisId
                        });
                    }
                    break;
                case OverheatAlertEvent o when o.IsOverheating:
                    AddEvent($"overheat:contender={o.ContenderId}");
                    if (o.ContenderId == localId)
                    {
                        AddStructuredEvent(new HamrDigestEventDto
                        {
                            SimTimeS = simTimeS,
                            Kind = "overheat",
                            SubjectHandle = TargetStableIds.ForContender(o.ContenderId),
                            Detail = $"contender={o.ContenderId}"
                        });
                    }
                    break;
                case WallBreachEvent w:
                    AddEvent($"wall_breach:bldg={w.BuildingId},zone={w.ZoneIndex}");
                    if (self is not null)
                    {
                        var toHit = new Vector3(w.HitX - selfPos.X, 0f, w.HitZ - selfPos.Z);
                        float? bearingDeg = toHit.LengthSquared() > 1e-4f
                            ? MathF.Round(HamrWindowAccumulator.ComputeBearingDeg(selfFwd, toHit, leftHanded: false), 1)
                            : null;
                        AddStructuredEvent(new HamrDigestEventDto
                        {
                            SimTimeS = simTimeS,
                            Kind = "wall_breach",
                            SubjectHandle = RustToDustEinheriAdapter.StructureHandleBase + (uint)w.BuildingId,
                            BearingDeg = bearingDeg,
                            DistanceM = MathF.Round(toHit.Length(), 1),
                            Detail = $"bldg={w.BuildingId},zone={w.ZoneIndex}"
                        });
                    }
                    break;
                case StadiumGoalEvent g:
                    AddEvent($"stadium_goal:scorer={g.ScorerContenderId},sign={g.GoalSign}");
                    if (self is not null)
                    {
                        var toGoal = new Vector3(g.GoalX - selfPos.X, 0f, g.GoalZ - selfPos.Z);
                        float? bearingDeg = toGoal.LengthSquared() > 1e-4f
                            ? MathF.Round(HamrWindowAccumulator.ComputeBearingDeg(selfFwd, toGoal, leftHanded: false), 1)
                            : null;
                        AddStructuredEvent(new HamrDigestEventDto
                        {
                            SimTimeS = simTimeS,
                            Kind = "objective_scored",
                            SubjectHandle = ArenaSession.StadiumFootballStableId,
                            BearingDeg = bearingDeg,
                            DistanceM = MathF.Round(toGoal.Length(), 1),
                            Detail = $"scorer={g.ScorerContenderId},sign={g.GoalSign}"
                        });
                    }
                    break;
                case MatchStartedEvent:
                    AddEvent("match_started");
                    break;
                case MatchResetEvent:
                    AddEvent("match_reset");
                    break;
            }
        }
    }

    public void DrainCollisions(List<HamrCollisionEvent> destination)
    {
        if (_pendingCollisions.Count == 0)
        {
            return;
        }
        destination.AddRange(_pendingCollisions);
        _pendingCollisions.Clear();
    }

    public void DrainEvents(List<string> destination)
    {
        if (_pendingEvents.Count == 0)
        {
            return;
        }
        destination.AddRange(_pendingEvents);
        _pendingEvents.Clear();
    }

    public void RequestQuit(int exitCode)
    {
        QuitRequested = true;
        ExitCode = exitCode;
        Dispose();
        _backend.RequestQuit(exitCode);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ReleaseAdapter();
    }

    private void BindAdapter(LocalArenaSession local)
    {
        ReleaseAdapter();
        _adapter = new RustToDustEinheriAdapter(local.Inner, local.LocalContenderId, takeExternalControl: true);
    }

    private void ConfigureInitialActorPose(LocalArenaSession local)
    {
        ContenderState player = local.LocalContender;
        bool hullChanged = false;
        if (_initialHull is not null)
        {
            if (Catalog.TryGetChassisSpecOrExemplar(_initialHull, out ChassisSpec spec))
            {
                ApplyHullWithDefaultLoadout(player, spec);
                hullChanged = true;
            }
            else
            {
                _backend.LogError($"[Hamr] Unknown --hull '{_initialHull}', keeping '{player.Grid.Spec.Id}'.");
            }
        }

        if (hullChanged || _initialSpawnX.HasValue || _initialSpawnZ.HasValue)
        {
            float targetX = _initialSpawnX ?? player.X;
            float targetZ = _initialSpawnZ ?? player.Z;
            float? hoverAgl = player.Grid.Spec.IsVtol ? MatchRules.VtolDefaultHoverAgl : null;
            local.Inner.SetContenderPose(player.Id, targetX, targetZ, player.Yaw, hoverAgl);
        }
    }

    private void ApplyDefaultCamera(LocalArenaSession local)
    {
        ContenderState player = local.LocalContender;
        float initPitch = ComputeDefaultChasePitch(player);
        _cameraMode = "chase";
        _hasFreeCamPos = false;
        _hasExplicitCameraOverride = false;
        _backend.ApplyCameraState(player.Yaw, initPitch, resetRig: true);
    }

    private float ComputeDefaultChasePitch(ContenderState player) =>
        player.Grid.Spec.IsVtol
            ? DegToRad(5f)
            : (_backend.MapKind == ArenaMapKind.Sion ? DegToRad(5f) : DegToRad(12f));

    private void UpdateChaseCameraAutoTrack(LocalArenaSession local)
    {
        if (_cameraMode != "chase" || _hasExplicitCameraOverride || _adapter is null)
        {
            return;
        }

        ContenderState player = local.LocalContender;
        if (player.IsInDropPod || !player.Alive || player.WaitingForRespawn)
        {
            return;
        }
        float targetYaw = player.Yaw;
        float targetPitch = ComputeDefaultChasePitch(player);

        if (_adapter.HasActiveAimTarget)
        {
            Vector3 aimPos = _adapter.LastAimWorldPos;
            float eyeY = MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec);
            float dx = aimPos.X - player.X;
            float dy = aimPos.Y - eyeY;
            float dz = aimPos.Z - player.Z;
            float horizDist = MathF.Sqrt(dx * dx + dz * dz);
            if (float.IsFinite(dx) && float.IsFinite(dy) && float.IsFinite(dz) && horizDist > 0.25f)
            {
                targetYaw = MathF.Atan2(dx, dz);
                float aimPitchDown = MathF.Atan2(-dy, horizDist);
                targetPitch = Math.Clamp(aimPitchDown, DegToRad(5f), DegToRad(22f));
            }
        }

        if (!float.IsFinite(targetYaw))
        {
            targetYaw = 0f;
        }
        if (!float.IsFinite(targetPitch))
        {
            targetPitch = ComputeDefaultChasePitch(player);
        }

        float curYaw = float.IsFinite(_backend.CameraYaw) ? _backend.CameraYaw : targetYaw;
        float curPitch = float.IsFinite(_backend.CameraPitch) ? _backend.CameraPitch : targetPitch;
        float yawDelta = WrapAngleRad(targetYaw - curYaw);
        float pitchDelta = targetPitch - curPitch;
        if (MathF.Abs(yawDelta) <= 1e-4f && MathF.Abs(pitchDelta) <= 1e-4f &&
            float.IsFinite(_backend.CameraYaw) && float.IsFinite(_backend.CameraPitch))
        {
            return;
        }

        float alpha = 1f - MathF.Exp(-6.0f * ArenaSession.FixedDt);
        float newYaw = WrapAngleRad(curYaw + yawDelta * alpha);
        float newPitch = curPitch + pitchDelta * alpha;
        _backend.ApplyCameraState(newYaw, newPitch, resetRig: false);
    }

    private static float DegToRad(float degrees) => degrees * (MathF.PI / 180f);

    private static Vector3 NormalizeOrFallback(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    private static float WrapAngleRad(float angle)
    {
        if (!float.IsFinite(angle))
        {
            return 0f;
        }
        return MathF.IEEERemainder(angle, MathF.Tau);
    }

    private void AddEvent(string message)
    {
        if (_pendingEvents.Count < MaxBufferedEvents)
        {
            _pendingEvents.Add(message);
        }
    }

    private void AddStructuredEvent(HamrDigestEventDto ev)
    {
        if (_pendingStructuredEvents.Count < MaxBufferedEvents)
        {
            _pendingStructuredEvents.Add(ev);
        }
    }

    private static List<string> BuildChassisTags(ChassisSpec spec)
    {
        var tags = new List<string>(4);
        string mobility = spec.Mobility.ToString().ToLowerInvariant();
        tags.Add(mobility);
        if (spec.IsVtol && mobility != "vtol")
        {
            tags.Add("vtol");
        }
        if (spec.IsWalker && mobility != "walker")
        {
            tags.Add("walker");
        }
        if (!string.IsNullOrWhiteSpace(spec.VehicleClass))
        {
            string vc = spec.VehicleClass.Trim().ToLowerInvariant();
            if (!tags.Contains(vc))
            {
                tags.Add(vc);
            }
        }
        return tags;
    }

    private static float ComputeChassisMaxCoreHp(ChassisSpec spec)
    {
        int activeCount = 0;
        for (int i = 0; i < spec.Mask.Length; i++)
        {
            if (spec.Mask[i])
            {
                activeCount++;
            }
        }
        return 100f + activeCount * 8f + spec.BaseCellArmor * 2.5f;
    }

    private static void TryComputeEntityBearingAndDistance(
        MatchState state,
        Vector3 selfPos,
        Vector3 selfFwd,
        int entityId,
        bool isSpectator,
        out float? bearingDeg,
        out float? distanceM)
    {
        bearingDeg = null;
        distanceM = null;
        if (entityId < 0)
        {
            return;
        }

        float tx, tz;
        if (isSpectator)
        {
            var specs = state.Spectators.Spectators;
            SpectatorState? found = null;
            for (int i = 0; i < specs.Count; i++)
            {
                if (specs[i].Id == entityId)
                {
                    found = specs[i];
                    break;
                }
            }
            if (found is null)
            {
                return;
            }
            tx = found.X;
            tz = found.Z;
        }
        else if ((uint)entityId < (uint)state.Contenders.Count)
        {
            ContenderState c = state.Contenders[entityId];
            tx = c.X;
            tz = c.Z;
        }
        else
        {
            return;
        }

        var delta = new Vector3(tx - selfPos.X, 0f, tz - selfPos.Z);
        float lenSq = delta.LengthSquared();
        distanceM = MathF.Round(MathF.Sqrt(lenSq), 1);
        if (lenSq > 1e-4f)
        {
            bearingDeg = MathF.Round(HamrWindowAccumulator.ComputeBearingDeg(selfFwd, delta, leftHanded: false), 1);
        }
    }

    private static void ApplyHullWithDefaultLoadout(ContenderState player, ChassisSpec spec)
    {
        player.Grid.SwapChassis(spec);
        if (Catalog.TryGetPackage(spec.Id) is { } pkg)
        {
            var existing = new List<MountedModule>(player.Grid.Mounted);
            for (int i = 0; i < existing.Count; i++)
            {
                player.Grid.TryJettisonMounted(existing[i].HardpointId, out _);
            }
            foreach (var kv in pkg.DefaultLoadout)
            {
                if (Catalog.TryGetModule(kv.Value, out var mod))
                {
                    player.Grid.TryMount(mod, kv.Key);
                }
            }
            WeaponGroupRules.GenerateWeaponGroups(player.Grid);
        }
        player.LoadoutVersion++;
    }
}
