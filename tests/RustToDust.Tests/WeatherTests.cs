using System;
using System.Collections.Generic;
using System.Net;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class WeatherTests
    {
        private sealed class ProbeSensorBotBrain : IBotBrain
        {
            public string Id => "probe_sensor_bot";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public float LastObservedMaxSensorRange { get; private set; }
            public int LastVisibleContenderCount { get; private set; }
            public bool LastLosProbeResult { get; private set; }
            public float ProbeTargetX { get; set; }
            public float ProbeTargetY { get; set; }
            public float ProbeTargetZ { get; set; }

            public BotDecision Decide(in BotObservation obs)
            {
                LastObservedMaxSensorRange = obs.World.MaxSensorRangeMeters;
                LastVisibleContenderCount = obs.VisibleContenders.Length;
                LastLosProbeResult = obs.World.HasLineOfSight(
                    obs.Self.Position.X, obs.Self.Position.Y + 2f, obs.Self.Position.Z,
                    ProbeTargetX, ProbeTargetY + 2f, ProbeTargetZ);
                return new BotDecision(0f, 0f, obs.Self.AimX, obs.Self.AimZ, Fire: false, InteractPickup: false, Brake: true);
            }
        }

        [Fact]
        public void OpenMeteoParser_ParsesRealCapturedJson_WithLayersWmoAndUtcSolarAngles()
        {
            const string json = """
                {
                  "latitude": 46.23,
                  "longitude": 7.36,
                  "utc_offset_seconds": 7200,
                  "current": {
                    "time": "2026-07-15T14:00",
                    "temperature_2m": 21.4,
                    "relative_humidity_2m": 78,
                    "precipitation": 2.7,
                    "rain": 2.7,
                    "snowfall": 0.0,
                    "weather_code": 95,
                    "cloud_cover": 76,
                    "cloud_cover_low": 68,
                    "cloud_cover_mid": 55,
                    "cloud_cover_high": 42,
                    "wind_speed_10m": 8.4,
                    "wind_gusts_10m": 16.4,
                    "wind_direction_10m": 270,
                    "is_day": 1
                  }
                }
                """;

            Assert.True(SionWeatherParser.TryParseOpenMeteoJson(json, out WeatherState w));
            Assert.Equal(WeatherMode.LiveSion, w.Mode);
            Assert.Equal(WeatherSourceKind.OpenMeteo, w.Source);
            Assert.InRange(w.TemperatureC, 21.3f, 21.5f);
            Assert.Equal(95, w.WmoCode);
            Assert.InRange(w.CloudType, 0.90f, 1.0f); // WMO 95 thunderstorm tower
            Assert.Equal(1.0f, w.PrecipitationIntensity, 3);
            Assert.Equal(0.0f, w.RainMix, 3);
            Assert.True(w.SurfaceWetness >= 0.55f);
            Assert.Equal(0.0f, w.SnowCover, 3);
            Assert.InRange(w.WindSpeedMps, 10.3f, 10.5f); // 8.4 + 0.25*(16.4 - 8.4) = 10.4
            Assert.Equal(270f, w.WindDirectionDeg, 2);

            // 14:00 CEST (12:00 UTC) on July 15 in Sion must be bright daylight (> 55 deg)
            Assert.Equal(new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero), w.ObservedAtUtc);
            Assert.True(w.SolarElevationDeg > 55f, $"Expected Sion July noon elevation > 55 deg, got {w.SolarElevationDeg}");
        }

        [Fact]
        public void MeteoSwissSioCsvParser_HandlesDashNullsAndKmhToMpsConversion()
        {
            const string csv =
                "Station/Location;Date;tre200s0;rre150z0;sre000z0;gre000z0;ure200s0;pva200s0;dkl010z0;fu3010z0;fu3010z1\n" +
                "BER;202601150100;2.1;0.0;0;0;88;-;190;12.0;18.0\n" +
                "SIO;202601150100;-1.8;2.4;-;0;95;-;0;36.0;54.0\n";

            Assert.True(SionWeatherParser.TryParseMeteoSwissSioCsv(csv, out WeatherState w));
            Assert.Equal(WeatherMode.LiveSion, w.Mode);
            Assert.Equal(WeatherSourceKind.MeteoSwissSio, w.Source);
            Assert.InRange(w.TemperatureC, -1.85f, -1.75f);
            // 36 km/h = 10 m/s, gust 54 km/h = 15 m/s -> 10 + 0.25*(15-10) = 11.25 m/s
            Assert.InRange(w.WindSpeedMps, 11.20f, 11.30f);
            Assert.Equal(0f, w.WindDirectionDeg, 2);
            // Freezing precip -> Alpine snow
            Assert.True(w.RainMix >= 0.85f, $"Expected freezing precip RainMix >= 0.85, got {w.RainMix}");
            Assert.True(w.SnowCover >= 0.9f, $"Expected SnowCover >= 0.9, got {w.SnowCover}");
            // 01:00 UTC (02:00 CET) in Sion winter -> deep night (< -2 deg)
            Assert.True(w.SolarElevationDeg < -50f, $"Expected Sion 2 AM CET solar elevation < -50 deg, got {w.SolarElevationDeg}");
        }

        [Fact]
        public void WindBearingToWorldXZ_MatchesSionAxes()
        {
            var west = new WeatherState { WindDirectionDeg = 270f, WindSpeedMps = 10f };
            Vector2 wDir = west.ComputeWindDirXZ();
            Assert.InRange(wDir.X, 0.999f, 1.001f);
            Assert.InRange(wDir.Y, -0.001f, 0.001f);

            var north = new WeatherState { WindDirectionDeg = 0f, WindSpeedMps = 10f };
            Vector2 nDir = north.ComputeWindDirXZ();
            Assert.InRange(nDir.X, -0.001f, 0.001f);
            Assert.InRange(nDir.Y, 0.999f, 1.001f);
        }

        [Fact]
        public void StaleCache_45MinRule_HydratesFreshAndDiscardsStaleToClearAlpine()
        {
            DateTimeOffset now = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);
            WeatherState rain = WeatherPresets.RainStorm.Clone();
            rain.Mode = WeatherMode.LiveSion;
            rain.Source = WeatherSourceKind.OpenMeteo;
            rain.ObservedAtUtc = now.AddMinutes(-5);

            // 1. < 15 min: hydrates immediately without needing refresh
            string freshJson = SionLiveWeatherProvider.SerializeCacheJson(rain, now.AddMinutes(-10));
            Assert.True(SionLiveWeatherProvider.TryEvaluateCacheJson(freshJson, now, out var freshW, out bool freshNeedsRefresh, out _));
            Assert.False(freshNeedsRefresh);
            Assert.Equal(WeatherSourceKind.OpenMeteo, freshW.Source);
            Assert.Equal(rain.PrecipitationIntensity, freshW.PrecipitationIntensity, 3);

            // 2. 25 min old (<= 45 min): hydrates immediately AND flags background refresh
            rain.ObservedAtUtc = now.AddMinutes(-25);
            string midJson = SionLiveWeatherProvider.SerializeCacheJson(rain, now.AddMinutes(-25));
            Assert.True(SionLiveWeatherProvider.TryEvaluateCacheJson(midJson, now, out var midW, out bool midNeedsRefresh, out _));
            Assert.True(midNeedsRefresh);
            Assert.Equal(WeatherSourceKind.OpenMeteo, midW.Source);

            // 3. 46 min old (> 45 min): discards stale observation to ClearAlpine (FallbackClear)
            rain.ObservedAtUtc = now.AddMinutes(-46);
            string staleJson = SionLiveWeatherProvider.SerializeCacheJson(rain, now.AddMinutes(-46));
            Assert.True(SionLiveWeatherProvider.TryEvaluateCacheJson(staleJson, now, out var staleW, out bool staleNeedsRefresh, out _));
            Assert.True(staleNeedsRefresh);
            Assert.Equal(WeatherSourceKind.FallbackClear, staleW.Source);
            Assert.Equal(0f, staleW.PrecipitationIntensity, 3);
        }

        [Fact]
        public void DesertClimateIsolation_LiveSionNeverAppliesSwissRainOrSnowToDesert()
        {
            WeatherState presetDesert = WeatherPresets.ForMode(WeatherMode.LiveSion, ArenaMapKind.Desert);
            Assert.Equal(WeatherMode.Clear, presetDesert.Mode);
            Assert.Equal(0f, presetDesert.PrecipitationIntensity, 3);
            Assert.Equal(0f, presetDesert.SnowCover, 3);

            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var liveSnow = WeatherPresets.SnowSquall.Clone();
            liveSnow.Mode = WeatherMode.LiveSion;
            liveSnow.Source = WeatherSourceKind.OpenMeteo;
            state.SetWeather(liveSnow);

            Assert.Equal(WeatherMode.Clear, state.Weather.Mode);
            Assert.Equal(0f, state.Weather.SnowCover, 3);
            Assert.Equal(0f, state.Weather.PrecipitationIntensity, 3);
        }

        [Fact]
        public void Ruling1B_SionSolarAngles_NoonVs2AmCet_AndNightClearPreset()
        {
            WeatherState.ComputeSionSolarAnglesUtc(
                new DateTimeOffset(2026, 7, 15, 11, 30, 0, TimeSpan.Zero),
                out float noonElev,
                out float noonAz);
            Assert.InRange(noonElev, 60f, 68f);
            Assert.InRange(noonAz, 150f, 210f);

            WeatherState.ComputeSionSolarAnglesUtc(
                new DateTimeOffset(2026, 1, 15, 1, 0, 0, TimeSpan.Zero),
                out float nightElev,
                out _);
            Assert.True(nightElev < -2f, $"Expected 2 AM CET in Sion to be < -2 deg, got {nightElev}");

            WeatherState nightPreset = WeatherPresets.NightClear;
            Assert.Equal(WeatherMode.NightClear, nightPreset.Mode);
            Assert.True(nightPreset.SolarElevationDeg < -2f);
        }

        [Fact]
        public void Ruling2B_SensorRangeMultiplier_ScalesTargetingAndBotDetectionAuthoritatively()
        {
            Assert.Equal(1.00f, WeatherPresets.ClearAlpine.GetSensorRangeMultiplier(), 3);
            Assert.Equal(1.00f, WeatherPresets.NightClear.GetSensorRangeMultiplier(), 3);
            Assert.Equal(1.00f, WeatherPresets.GoldenHour.GetSensorRangeMultiplier(), 3);
            Assert.Equal(0.88f, WeatherPresets.StormBreak.GetSensorRangeMultiplier(), 3);
            Assert.Equal(0.72f, WeatherPresets.RainStorm.GetSensorRangeMultiplier(), 3);
            Assert.Equal(0.56f, WeatherPresets.OvercastFog.GetSensorRangeMultiplier(), 3);
            Assert.Equal(0.50f, WeatherPresets.SnowSquall.GetSensorRangeMultiplier(), 3);

            var extremeLive = new WeatherState
            {
                Mode = WeatherMode.LiveSion,
                ValleyFogDensity = 1.0f,
                PrecipitationIntensity = 1.0f,
                RainMix = 1.0f
            };
            Assert.InRange(extremeLive.GetSensorRangeMultiplier(), 0.45f, 1.00f);

            // 1. TargetSelector (Targeting.cs) rejects targets beyond BaseMaxTargetRangeM * mult
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var obs = state.Contenders[0];
            obs.X = 0f; obs.Z = 0f; obs.Y = 2f;
            var enemy = state.Contenders[1];
            enemy.X = 0f; enemy.Z = 310f; enemy.Y = 2f; // 310m away: in Clear (450m), out in OvercastFog (252m)

            var det = state.GetOrCreateObserverState(obs.Id);
            det.GetOrCreateContenderContactRef(enemy.Id).VisibleToPlayer = true;

            state.SetWeather(WeatherPresets.ClearAlpine);
            ulong enemySid = TargetStableIds.ForContender(enemy.Id);
            Assert.True(TargetSelector.IsValidVisibleHostile(state, obs.Id, det, enemySid, out _, out _));
            Assert.Equal(enemySid, TargetSelector.SelectNearest(state, obs.Id, det, new Vector3(obs.X, obs.Y, obs.Z)));
            Assert.Equal(enemySid, TargetSelector.SelectUnderReticle(state, obs.Id, det, new Vector3(0f, 2f, 0f), new Vector3(0f, 0f, 1f)));
            Assert.Equal(enemySid, TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), 0, +1));

            state.SetWeather(WeatherPresets.OvercastFog); // 450 * 0.56 = 252m
            Assert.Equal(252f, TargetLockState.GetEffectiveMaxTargetRangeM(state), 1);
            Assert.False(TargetSelector.IsValidVisibleHostile(state, obs.Id, det, enemySid, out _, out _));
            Assert.Equal(0UL, TargetSelector.SelectNearest(state, obs.Id, det, new Vector3(obs.X, obs.Y, obs.Z)));
            Assert.Equal(0UL, TargetSelector.SelectUnderReticle(state, obs.Id, det, new Vector3(0f, 2f, 0f), new Vector3(0f, 0f, 1f)));
            Assert.Equal(0UL, TargetSelector.CycleTarget(state, obs.Id, det, new Vector3(0f, 2f, 0f), 0, +1));

            // 2. ArenaSession (player + bot detection & IBotWorldQuery) enforces weather sensor range equally
            using var local = new LocalArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var session = local.Inner;
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                c.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, c.Grid.HitSequence + 1);
                c.RespawnsRemaining = 0;
                c.Lifecycle = ContenderLifecycle.Eliminated;
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                s.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, s.Grid.HitSequence + 1);
            }

            var botProbe = new ProbeSensorBotBrain { ProbeTargetX = 0f, ProbeTargetY = 2f, ProbeTargetZ = 0f };
            session.SetBotBrain(1, botProbe);

            float p0x = 0f, p0z = 0f, p1x = 0f, p1z = 300f;
            bool foundClearChord = false;
            for (int deg = 0; deg < 360; deg += 10)
            {
                float rad = deg * (MathF.PI / 180f);
                float ax = -MathF.Cos(rad) * 150f;
                float az = -MathF.Sin(rad) * 150f;
                float bx = MathF.Cos(rad) * 150f;
                float bz = MathF.Sin(rad) * 150f;
                float ay = session.State.Terrain.SampleHeight(ax, az) + 2.5f;
                float by = session.State.Terrain.SampleHeight(bx, bz) + 2.5f;
                if (!session.State.IsNearCoverBox(ax, az, 3f) &&
                    !session.State.IsNearCoverBox(bx, bz, 3f) &&
                    session.HasLineOfSight(ax, ay, az, bx, by, bz))
                {
                    p0x = ax; p0z = az; p1x = bx; p1z = bz;
                    foundClearChord = true;
                    break;
                }
            }
            Assert.True(foundClearChord, "Expected an unobstructed 300m chord across Desert");
            session.SetContenderPose(0, p0x, p0z, 0f);
            session.SetContenderPose(1, p1x, p1z, MathF.PI);
            botProbe.ProbeTargetX = p0x;
            botProbe.ProbeTargetY = session.State.Contenders[0].Y;
            botProbe.ProbeTargetZ = p0z;

            session.State.SetWeather(WeatherPresets.ClearDesert);
            session.Step();
            Assert.True(session.State.GetOrCreateObserverState(0).TryGetContenderContact(1, out var clearMem) && clearMem.VisibleToPlayer, "Clear weather should see rival at 300m");
            Assert.Equal(450f, botProbe.LastObservedMaxSensorRange, 1);
            Assert.True(botProbe.LastLosProbeResult, "Bot LOS probe at 300m should pass in Clear weather");
            Assert.True(botProbe.LastVisibleContenderCount >= 1);

            session.State.SetWeather(WeatherPresets.SnowSquall); // 450 * 0.50 = 225m
            session.Step();
            Assert.True(session.State.GetOrCreateObserverState(0).TryGetContenderContact(1, out var squallMem));
            Assert.False(squallMem.VisibleToPlayer, "SnowSquall (225m sensor) must hide rival at 300m");
            Assert.Equal(225f, botProbe.LastObservedMaxSensorRange, 1);
            Assert.False(botProbe.LastLosProbeResult, "Bot LOS probe at 300m must be clamped out in SnowSquall");
            Assert.Equal(0, botProbe.LastVisibleContenderCount);
        }

        [Fact]
        public void OfflineIsolation_DefaultConstructorsAndSimSessionsLaunchZeroNetworkIo()
        {
            using var provider = new SionLiveWeatherProvider();
            Assert.False(provider.NetworkEnabled);
            Assert.False(provider.TryTakeUpdatedWeather(out _));
            Assert.Null(provider.LatestWeather);

            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, mapKind: ArenaMapKind.Sion);
            Assert.Equal(WeatherMode.Clear, host.ConfiguredWeatherMode);
            Assert.Equal(WeatherMode.Clear, host.Session.State.Weather.Mode);
        }

        [Fact]
        public void TargetLock_MidLockWeatherDegradation_DropsLockAfterGracePeriod()
        {
            using var local = new LocalArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var session = local.Inner;
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                var c = session.State.Contenders[i];
                c.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, c.Grid.HitSequence + 1);
                c.RespawnsRemaining = 0;
                c.Lifecycle = ContenderLifecycle.Eliminated;
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                s.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, s.Grid.HitSequence + 1);
            }

            float p0x = 0f, p0z = 0f, p1x = 0f, p1z = 300f;
            bool foundClearChord = false;
            for (int deg = 0; deg < 360; deg += 10)
            {
                float rad = deg * (MathF.PI / 180f);
                float ax = -MathF.Cos(rad) * 150f;
                float az = -MathF.Sin(rad) * 150f;
                float bx = MathF.Cos(rad) * 150f;
                float bz = MathF.Sin(rad) * 150f;
                float ay = session.State.Terrain.SampleHeight(ax, az) + 2.5f;
                float by = session.State.Terrain.SampleHeight(bx, bz) + 2.5f;
                if (!session.State.IsNearCoverBox(ax, az, 3f) &&
                    !session.State.IsNearCoverBox(bx, bz, 3f) &&
                    session.HasLineOfSight(ax, ay, az, bx, by, bz))
                {
                    p0x = ax; p0z = az; p1x = bx; p1z = bz;
                    foundClearChord = true;
                    break;
                }
            }
            Assert.True(foundClearChord, "Expected an unobstructed 300m chord across Desert");
            session.SetContenderPose(0, p0x, p0z, MathF.Atan2(p1x - p0x, p1z - p0z));
            session.SetContenderPose(1, p1x, p1z, MathF.Atan2(p0x - p1x, p0z - p1z));
            session.State.SetWeather(WeatherPresets.ClearDesert);

            ulong rivalId = TargetStableIds.ForContender(1);
            var player = session.State.Contenders[0];
            var rival = session.State.Contenders[1];

            // Select and hold aim in Clear weather (450m max range >= 300m)
            session.Step();
            session.SetHumanInput(0, new PlayerInput(
                Throttle: 0f,
                Steer: 0f,
                AimWorldX: rival.X,
                AimWorldZ: rival.Z,
                Fire: false,
                InteractPickup: false,
                Brake: false,
                TargetOp: TargetSelectionOp.SelectNearest));
            session.Step();
            Assert.Equal(rivalId, player.TargetLock.LockedStableId);
            Assert.True(player.TargetLock.HasLiveLos);

            for (int t = 0; t < 45; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, rival.X, rival.Z, false, false, false));
                session.Step();
            }
            Assert.Equal(rivalId, player.TargetLock.LockedStableId);
            Assert.True(player.TargetLock.HasLiveLos);
            Assert.True(player.TargetLock.LockProgress > 0.5f);

            // Mid-lock weather degradation: SnowSquall drops max sensor range to 225m (< 300m)
            session.State.SetWeather(WeatherPresets.SnowSquall);
            for (int t = 0; t < 30; t++) // 0.50s < 1.50s grace
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, rival.X, rival.Z, false, false, false));
                session.Step();
            }
            Assert.False(player.TargetLock.HasLiveLos, "Target beyond 225m sensor range in SnowSquall should lose live LOS");
            Assert.Equal(rivalId, player.TargetLock.LockedStableId);
            Assert.True(player.TargetLock.LosLostGraceRemaining > 0f);

            // Elapse remaining grace period (> 1.50s total lost LOS)
            for (int t = 0; t < 75; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, rival.X, rival.Z, false, false, false));
                session.Step();
            }
            Assert.Equal(0UL, player.TargetLock.LockedStableId);
            Assert.Equal(TargetKind.None, player.TargetLock.Kind);
        }

        [Fact]
        public void GoldenHour_PresetAndHostSyncAndCliEnvLobbyWiring_WorkEndToEnd()
        {
            WeatherState preset = WeatherPresets.GoldenHour;
            Assert.Equal(WeatherMode.GoldenHour, preset.Mode);
            Assert.Equal(12f, preset.SolarElevationDeg);
            Assert.Equal(240f, preset.SolarAzimuthDeg);
            Assert.Equal(1.00f, preset.GetSensorRangeMultiplier(), 3);

            WeatherState forSion = WeatherPresets.ForMode(WeatherMode.GoldenHour, ArenaMapKind.Sion);
            WeatherState forDesert = WeatherPresets.ForMode(WeatherMode.GoldenHour, ArenaMapKind.Desert);
            Assert.Equal(WeatherMode.GoldenHour, forSion.Mode);
            Assert.Equal(WeatherMode.GoldenHour, forDesert.Mode);
            Assert.Equal(12f, forSion.SolarElevationDeg);
            Assert.Equal(240f, forSion.SolarAzimuthDeg);

            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                startInLobby: true);
            using var client = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                host.LocalPeerId,
                "GoldenPilot");

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = 0; i < 120 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(client.IsJoined, "Client failed to join Sion lobby for GoldenHour weather sync test");

            host.SetWeatherMode(WeatherMode.GoldenHour);
            for (int i = 0; i < 60 && client.ViewState.Weather.Mode != WeatherMode.GoldenHour; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.Equal(WeatherMode.GoldenHour, host.ConfiguredWeatherMode);
            Assert.Equal(WeatherMode.GoldenHour, client.ViewState.Weather.Mode);
            Assert.Equal(12f, client.ViewState.Weather.SolarElevationDeg);
            Assert.Equal(240f, client.ViewState.Weather.SolarAzimuthDeg);

            string repoRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(SionMapLoader.LocateSionDirectory(), "..", "..", ".."));
            string serverProgram = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "src", "RustToDust.Server", "Program.cs"));
            string mainCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "client", "Main.cs"));
            string lobbyBuilderCs = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "client", "LobbySurfaceBuilder.cs"));
            Assert.Contains("\"golden\"", serverProgram, StringComparison.Ordinal);
            Assert.Contains("WeatherMode.GoldenHour", serverProgram, StringComparison.Ordinal);
            Assert.Contains("\"golden\"", mainCs, StringComparison.Ordinal);
            Assert.Contains("WeatherMode.GoldenHour", mainCs, StringComparison.Ordinal);
            Assert.Contains("GOLDEN HOUR", lobbyBuilderCs, StringComparison.Ordinal);
            Assert.Contains("TimeOfDayMode.GoldenHour", lobbyBuilderCs, StringComparison.Ordinal);
        }

        [Fact]
        public void WeatherPresets_Resolve_All6x6Combinations_AndDesertIsolation()
        {
            WeatherMode[] weathers =
            {
                WeatherMode.LiveSion,
                WeatherMode.Clear,
                WeatherMode.StormBreak,
                WeatherMode.OvercastFog,
                WeatherMode.RainStorm,
                WeatherMode.SnowSquall
            };
            TimeOfDayMode[] tods =
            {
                TimeOfDayMode.Day,
                TimeOfDayMode.Live,
                TimeOfDayMode.Dawn,
                TimeOfDayMode.GoldenHour,
                TimeOfDayMode.Dusk,
                TimeOfDayMode.Night
            };

            DateTimeOffset summerNoonUtc = new(2026, 7, 15, 11, 30, 0, TimeSpan.Zero);
            WeatherState liveObs = WeatherPresets.RainStorm.Clone();
            liveObs.Mode = WeatherMode.LiveSion;
            liveObs.Source = WeatherSourceKind.OpenMeteo;

            foreach (WeatherMode w in weathers)
            {
                foreach (TimeOfDayMode tod in tods)
                {
                    WeatherState sion = WeatherPresets.Resolve(w, tod, ArenaMapKind.Sion, liveObs, summerNoonUtc);
                    Assert.Equal(w, sion.Mode);
                    Assert.Equal(tod, sion.TimeOfDay);
                    switch (tod)
                    {
                        case TimeOfDayMode.Day:
                            Assert.True(sion.SolarElevationDeg >= 25f);
                            break;
                        case TimeOfDayMode.Live:
                            Assert.True(sion.SolarElevationDeg > 55f);
                            break;
                        case TimeOfDayMode.Dawn:
                            Assert.Equal(7f, sion.SolarElevationDeg);
                            Assert.Equal(80f, sion.SolarAzimuthDeg);
                            break;
                        case TimeOfDayMode.GoldenHour:
                            Assert.Equal(12f, sion.SolarElevationDeg);
                            Assert.Equal(240f, sion.SolarAzimuthDeg);
                            break;
                        case TimeOfDayMode.Dusk:
                            Assert.Equal(1.5f, sion.SolarElevationDeg);
                            Assert.Equal(282f, sion.SolarAzimuthDeg);
                            break;
                        case TimeOfDayMode.Night:
                            Assert.Equal(-28f, sion.SolarElevationDeg);
                            Assert.Equal(15f, sion.SolarAzimuthDeg);
                            break;
                    }

                    WeatherState desert = WeatherPresets.Resolve(w, tod, ArenaMapKind.Desert, liveObs, summerNoonUtc);
                    Assert.Equal(tod, desert.TimeOfDay);
                    if (w == WeatherMode.LiveSion)
                    {
                        Assert.Equal(WeatherMode.Clear, desert.Mode);
                        Assert.Equal(0f, desert.PrecipitationIntensity, 3);
                        Assert.Equal(0f, desert.SnowCover, 3);
                    }
                    else
                    {
                        Assert.Equal(w, desert.Mode);
                    }
                }
            }

            Assert.Equal((WeatherMode.Clear, TimeOfDayMode.Night), WeatherPresets.NormalizeEnvironment(WeatherMode.NightClear, TimeOfDayMode.Day));
            Assert.Equal((WeatherMode.Clear, TimeOfDayMode.GoldenHour), WeatherPresets.NormalizeEnvironment(WeatherMode.GoldenHour, TimeOfDayMode.Day));
        }

        [Fact]
        public void ServerMatchHost_SetEnvironment_SyncsTimeOfDayAndPreservesAcrossLiveUpdates()
        {
            Assert.Equal(13, ServerMatchHost.ProtocolVersion);
            Assert.Equal("rtd-14a", JoinReqMsg.CurrentClientVersion);

            using var provider = new SionLiveWeatherProvider(enableNetwork: false);
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                allowClientReset: true,
                startInLobby: true);
            host.AttachLiveWeatherProvider(provider, takeOwnership: false);

            using var client = new RemoteArenaSession(
                new IPEndPoint(IPAddress.Loopback, host.BoundPort),
                host.LocalPeerId,
                "ClockPilot");

            long nowMs = new DateTimeOffset(2026, 7, 15, 11, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            for (int i = 0; i < 120 && !client.IsJoined; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);

            // Client requests LiveSion + Night (non-Live clock)
            Assert.True(client.RequestSetEnvironment(WeatherMode.LiveSion, TimeOfDayMode.Night));
            for (int i = 0; i < 80 && (host.ConfiguredTimeOfDayMode != TimeOfDayMode.Night || client.LobbyState?.SelectedTimeOfDayMode != (byte)TimeOfDayMode.Night); i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.Equal(WeatherMode.LiveSion, host.ConfiguredWeatherMode);
            Assert.Equal(TimeOfDayMode.Night, host.ConfiguredTimeOfDayMode);
            Assert.Equal(TimeOfDayMode.Night, client.ViewState.Weather.TimeOfDay);
            Assert.Equal(-28f, client.ViewState.Weather.SolarElevationDeg);

            // Live Sion observation arrives with daytime UTC solar angles -> must NOT overwrite Night!
            WeatherState noonLiveObs = WeatherPresets.RainStorm.Clone();
            noonLiveObs.Mode = WeatherMode.LiveSion;
            noonLiveObs.Source = WeatherSourceKind.OpenMeteo;
            noonLiveObs.SolarElevationDeg = 63f;
            noonLiveObs.SolarAzimuthDeg = 180f;
            provider.SeedUpdatedWeatherForTests(noonLiveObs);

            for (int i = 0; i < 60 && client.ViewState.Weather.PrecipitationIntensity < 0.5f; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.True(client.ViewState.Weather.PrecipitationIntensity >= 0.5f);
            Assert.Equal(TimeOfDayMode.Night, client.ViewState.Weather.TimeOfDay);
            Assert.Equal(-28f, client.ViewState.Weather.SolarElevationDeg);

            // Preset weather (RainStorm) + Live TimeOfDay refreshes solar angles on 10s cadence
            Assert.True(client.RequestSetEnvironment(WeatherMode.RainStorm, TimeOfDayMode.Live));
            for (int i = 0; i < 80 && host.ConfiguredTimeOfDayMode != TimeOfDayMode.Live; i++)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.Equal(WeatherMode.RainStorm, host.ConfiguredWeatherMode);
            Assert.Equal(TimeOfDayMode.Live, host.ConfiguredTimeOfDayMode);

            // Advance 11s into winter 01:00 UTC night and verify 10s solar clock tick updates RainStorm solar angles
            long winterNightMs = new DateTimeOffset(2026, 1, 15, 1, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            host.StepOnce(winterNightMs);
            for (int i = 0; i < 40; i++)
            {
                winterNightMs += 16;
                host.StepOnce(winterNightMs);
                client.PumpNetwork(winterNightMs);
                System.Threading.Thread.Sleep(2);
            }
            Assert.Equal(WeatherMode.RainStorm, client.ViewState.Weather.Mode);
            Assert.Equal(TimeOfDayMode.Live, client.ViewState.Weather.TimeOfDay);
            Assert.True(client.ViewState.Weather.SolarElevationDeg < -40f, $"Expected winter 01:00 UTC solar elevation < -40, got {client.ViewState.Weather.SolarElevationDeg}");
        }

        [Fact]
        public void LocalArenaSession_SoloLobby_DefersNavSwitchesConfigAndLaunches()
        {
            using var local = new LocalArenaSession(
                seed: 101,
                mapKind: ArenaMapKind.Sion,
                callsign: "SoloVanguard",
                squadSize: 3,
                startInLobby: true,
                weatherMode: WeatherMode.LiveSion,
                timeOfDayMode: TimeOfDayMode.Live);

            Assert.Equal(MatchPhase.Lobby, local.ViewState.Phase);
            Assert.False(local.Inner.State.HasNavigation);
            Assert.NotNull(local.LobbyState);
            Assert.Equal(0, local.LobbyState!.HostSlotId);
            Assert.Equal((byte)WeatherMode.LiveSion, local.LobbyState.SelectedWeatherMode);
            Assert.Equal((byte)TimeOfDayMode.Live, local.LobbyState.SelectedTimeOfDayMode);

            // Switch environment orthogonally
            Assert.True(local.RequestSetEnvironment(WeatherMode.StormBreak, TimeOfDayMode.Dusk));
            Assert.Equal(WeatherMode.StormBreak, local.ViewState.Weather.Mode);
            Assert.Equal(TimeOfDayMode.Dusk, local.ViewState.Weather.TimeOfDay);
            Assert.Equal(1.5f, local.ViewState.Weather.SolarElevationDeg);

            // Switch map/seed/squad -> deferred navigation still false, environment & callsign preserved
            Assert.True(local.RequestLobbyConfig(777, ArenaMapKind.Desert, squadSize: 2));
            Assert.False(local.Inner.State.HasNavigation);
            Assert.Equal(ArenaMapKind.Desert, local.ViewState.MapKind);
            Assert.Equal(777, local.ViewState.Seed);
            Assert.Equal(2, local.ViewState.SquadSize);
            Assert.Equal("SoloVanguard", local.LocalContender.Name);
            Assert.Equal(WeatherMode.StormBreak, local.ViewState.Weather.Mode);
            Assert.Equal(TimeOfDayMode.Dusk, local.ViewState.Weather.TimeOfDay);

            // Switch squad slot
            Assert.True(local.RequestLobbySquad(3));
            Assert.Equal(3, local.LobbyState!.Slots[0].SquadId);

            // Launch drop -> builds navigation once and enters Active phase
            Assert.True(local.RequestLobbyStart());
            Assert.True(local.Inner.State.HasNavigation);
            Assert.Equal(MatchPhase.Active, local.ViewState.Phase);
            Assert.Null(local.LobbyState);
        }
    }
}
