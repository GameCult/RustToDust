using System;
using System.Collections.Generic;
using System.Numerics;

namespace RustToDust.Core.Fireworks
{
    /// <summary>
    /// Deterministic ballistic pyrotechnic show planner mapping <see cref="AudioAnalysisResult"/>
    /// to <see cref="FireworksShowPlan"/> across Sion's verified launch batteries and castle laser banks.
    /// </summary>
    public static class PyrotechnicChoreographer
    {
        public const float MinAerialAnticipationSec = 0.75f;
        public const float MaxAerialAnticipationSec = 2.20f;
        public const float MinGroundAnticipationSec = 0.20f;
        public const float MaxGroundAnticipationSec = 0.45f;
        public const float MinAerialAglMeters = 80f;
        public const float MaxAerialAglMeters = 240f;
        public const float StandardGravity = 9.81f;

        private static readonly (string Name, FireworkColorRgb Primary, FireworkColorRgb Secondary, FireworkColorRgb Accent)[] PaletteCatalog =
        {
            ("ImperialGoldCrimson", new(1.00f, 0.82f, 0.24f), new(0.95f, 0.16f, 0.22f), new(1.00f, 0.96f, 0.85f)),
            ("ValaisAzureSilver",   new(0.18f, 0.62f, 1.00f), new(0.86f, 0.93f, 1.00f), new(0.45f, 0.95f, 1.00f)),
            ("EmeraldChampagne",    new(0.16f, 0.92f, 0.48f), new(1.00f, 0.88f, 0.56f), new(0.72f, 1.00f, 0.82f)),
            ("RoyalVioletMagenta",  new(0.68f, 0.26f, 1.00f), new(1.00f, 0.20f, 0.68f), new(0.96f, 0.80f, 1.00f)),
            ("SunsetAmberRuby",     new(1.00f, 0.50f, 0.12f), new(0.92f, 0.10f, 0.28f), new(1.00f, 0.90f, 0.35f)),
            ("DiamondCyanGold",     new(0.12f, 0.92f, 0.96f), new(1.00f, 0.84f, 0.20f), new(1.00f, 1.00f, 1.00f))
        };

        public static FireworksShowPlan PlanShow(
            AudioAnalysisResult analysis,
            int seed = 20260101,
            SionFireworksVenue? venue = null)
        {
            if (analysis == null)
            {
                throw new ArgumentNullException(nameof(analysis));
            }

            SionFireworksVenue activeVenue = venue ?? SionFireworksVenue.DefaultSion;
            var rng = new SplitMix64((ulong)(uint)seed ^ 0x9E3779B97F4A7C15UL);

            // Build motif-consistent palettes & SectionCues
            var sectionCues = new SectionCue[analysis.Sections.Length];
            for (int i = 0; i < analysis.Sections.Length; i++)
            {
                SongSection sec = analysis.Sections[i];
                FireworkPalette palette = GetPaletteForMotif(sec.MotifId, seed);
                sectionCues[i] = new SectionCue(
                    sec.SectionIndex,
                    sec.StartSec,
                    sec.EndSec,
                    sec.Kind,
                    sec.MotifId,
                    palette,
                    sec.MeanEnergy);
            }

            var shells = new List<ShellEvent>(Math.Max(64, analysis.Onsets.Length + analysis.BuildupDrops.Length * 8));
            int nextShellId = 0;

            // Rate-limit per-band so dense percussion remains legible and grand
            var lastBurstPerBand = new float[4] { -10f, -10f, -10f, -10f };
            int bandCycleCounter = 0;

            for (int i = 0; i < analysis.Onsets.Length; i++)
            {
                AudioOnset onset = analysis.Onsets[i];

                // Breath sky clearance: suppress regular onset bursts during any Breath window before a Drop
                if (IsInBreathWindow(onset.TimeSec, analysis.BuildupDrops))
                {
                    continue;
                }

                // Skip regular onsets right on top of a Drop salvo (the Drop salvo owns that beat)
                if (IsNearDrop(onset.TimeSec, analysis.BuildupDrops, toleranceSec: 0.14f))
                {
                    continue;
                }

                SongSection section = FindSectionAt(analysis.Sections, onset.TimeSec);
                float minSpacing = GetMinBandSpacing(onset.Band, section.Kind);
                int bIdx = (int)onset.Band;
                if (onset.TimeSec - lastBurstPerBand[bIdx] < minSpacing)
                {
                    continue;
                }

                FireworkShellKind kind = ChooseShellArchetype(onset.Band, section.Kind, onset.Strength, bandCycleCounter++, ref rng);

                // Ensure LaunchTime >= 0 while strictly honoring aerial anticipation [0.75, 2.20]s
                if (!IsGroundKind(kind) && onset.TimeSec < MinAerialAnticipationSec)
                {
                    if (onset.TimeSec >= MinGroundAnticipationSec + 0.02f)
                    {
                        kind = onset.Band == OnsetBand.HiHatHigh
                            ? FireworkShellKind.RomanCandleFan
                            : FireworkShellKind.GroundMine;
                    }
                    else
                    {
                        continue;
                    }
                }
                else if (IsGroundKind(kind) && onset.TimeSec < MinGroundAnticipationSec)
                {
                    continue;
                }

                int siteIdx = PickLaunchSiteByPan(activeVenue, onset.StereoPan);
                FireworkPalette palette = GetPaletteForMotif(section.MotifId, seed);
                float scale = ComputeShellScale(onset.Strength, section.Kind, isDropSalvo: false);

                ShellEvent ev = CreateBallisticShell(
                    nextShellId++,
                    kind,
                    siteIdx,
                    activeVenue.LaunchSites[siteIdx].Position,
                    burstTime: onset.TimeSec,
                    pitchNormalized: onset.PitchNormalized,
                    scale: scale,
                    palette: palette,
                    triggerBand: onset.Band,
                    sectionKind: section.Kind,
                    motifId: section.MotifId,
                    isDropSalvo: false,
                    ref rng);

                shells.Add(ev);
                lastBurstPerBand[bIdx] = onset.TimeSec;
            }

            // Schedule escalating buildup fans + massive synchronized multi-site Drop salvos
            for (int d = 0; d < analysis.BuildupDrops.Length; d++)
            {
                BuildupDropEvent bd = analysis.BuildupDrops[d];
                SongSection dropSection = FindSectionAt(analysis.Sections, bd.DropTimeSec + 0.25f);
                FireworkPalette dropPalette = GetPaletteForMotif(dropSection.MotifId, seed);

                // Rising ground mines & roman candle fans during the Buildup (strictly before BreathStartSec)
                float buildupDur = bd.BreathStartSec - bd.BuildupStartSec;
                if (buildupDur >= 0.8f)
                {
                    int riserCount = Math.Clamp((int)(buildupDur * 1.5f), 2, 6);
                    for (int r = 0; r < riserCount; r++)
                    {
                        float frac = (float)r / riserCount;
                        float burstTime = bd.BuildupStartSec + frac * (buildupDur - 0.15f);
                        if (burstTime < MinGroundAnticipationSec) continue;

                        FireworkShellKind riserKind = (r & 1) == 0
                            ? FireworkShellKind.RomanCandleFan
                            : FireworkShellKind.GroundMine;
                        int siteIdx = r % activeVenue.LaunchSites.Length;
                        shells.Add(CreateBallisticShell(
                            nextShellId++,
                            riserKind,
                            siteIdx,
                            activeVenue.LaunchSites[siteIdx].Position,
                            burstTime: burstTime,
                            pitchNormalized: 0.25f + 0.65f * frac,
                            scale: 0.9f + 0.35f * frac,
                            palette: dropPalette,
                            triggerBand: OnsetBand.SnareMid,
                            sectionKind: SongSectionKind.Buildup,
                            motifId: dropSection.MotifId,
                            isDropSalvo: false,
                            ref rng));
                    }
                }

                // Massive synchronized Drop salvo: all launch sites burst simultaneously at bd.DropTimeSec!
                if (bd.DropTimeSec >= MinAerialAnticipationSec)
                {
                    FireworkShellKind[] salvoKinds =
                    {
                        FireworkShellKind.Chrysanthemum,
                        FireworkShellKind.SaturnRing,
                        FireworkShellKind.GoldenWillow,
                        FireworkShellKind.Crossette,
                        FireworkShellKind.CracklingDragonEggs
                    };

                    for (int sIdx = 0; sIdx < activeVenue.LaunchSites.Length; sIdx++)
                    {
                        FireworkShellKind kind = salvoKinds[(sIdx + d) % salvoKinds.Length];
                        float pitchNorm = 0.55f + 0.40f * ((sIdx % 3) * 0.5f);
                        shells.Add(CreateBallisticShell(
                            nextShellId++,
                            kind,
                            sIdx,
                            activeVenue.LaunchSites[sIdx].Position,
                            burstTime: bd.DropTimeSec,
                            pitchNormalized: pitchNorm,
                            scale: 1.45f + 0.35f * bd.Intensity,
                            palette: dropPalette,
                            triggerBand: OnsetBand.SubKick,
                            sectionKind: dropSection.Kind,
                            motifId: dropSection.MotifId,
                            isDropSalvo: true,
                            ref rng));
                    }

                    // Ground mines accenting the Drop on Valere & Tourbillon ridges
                    if (bd.DropTimeSec >= MinGroundAnticipationSec)
                    {
                        int valereIdx = Math.Min(2, activeVenue.LaunchSites.Length - 1);
                        int tourbIdx = activeVenue.LaunchSites.Length - 1;
                        shells.Add(CreateBallisticShell(
                            nextShellId++,
                            FireworkShellKind.GroundMine,
                            valereIdx,
                            activeVenue.LaunchSites[valereIdx].Position,
                            burstTime: bd.DropTimeSec,
                            pitchNormalized: 0.3f,
                            scale: 1.35f,
                            palette: dropPalette,
                            triggerBand: OnsetBand.SubKick,
                            sectionKind: dropSection.Kind,
                            motifId: dropSection.MotifId,
                            isDropSalvo: true,
                            ref rng));
                        shells.Add(CreateBallisticShell(
                            nextShellId++,
                            FireworkShellKind.RomanCandleFan,
                            tourbIdx,
                            activeVenue.LaunchSites[tourbIdx].Position,
                            burstTime: bd.DropTimeSec,
                            pitchNormalized: 0.4f,
                            scale: 1.35f,
                            palette: dropPalette,
                            triggerBand: OnsetBand.HiHatHigh,
                            sectionKind: dropSection.Kind,
                            motifId: dropSection.MotifId,
                            isDropSalvo: true,
                            ref rng));
                    }
                }
            }

            // Sort shells chronologically by LaunchTime, then BurstTime, then EventId
            shells.Sort((a, b) =>
            {
                int cmp = a.LaunchTime.CompareTo(b.LaunchTime);
                if (cmp != 0) return cmp;
                cmp = a.BurstTime.CompareTo(b.BurstTime);
                return cmp != 0 ? cmp : a.EventId.CompareTo(b.EventId);
            });

            // Plan synchronized Valere & Tourbillon LaserEvents
            LaserEvent[] lasers = PlanCastleLasers(analysis, activeVenue, seed);

            return new FireworksShowPlan(
                seed,
                analysis.DurationSec,
                analysis.TempoBpm,
                activeVenue,
                shells.ToArray(),
                lasers,
                sectionCues);
        }

        private static ShellEvent CreateBallisticShell(
            int eventId,
            FireworkShellKind kind,
            int siteIndex,
            Vector3 launchPos,
            float burstTime,
            float pitchNormalized,
            float scale,
            FireworkPalette palette,
            OnsetBand triggerBand,
            SongSectionKind sectionKind,
            int motifId,
            bool isDropSalvo,
            ref SplitMix64 rng)
        {
            bool groundEffect = IsGroundKind(kind);
            float clampedPitch = Math.Clamp(pitchNormalized, 0f, 1f);

            float dy;
            float anticipation;
            float lateralSpread;

            if (groundEffect)
            {
                dy = 18f + 26f * clampedPitch + rng.NextFloat(-2f, 2f);
                float desiredT = MinGroundAnticipationSec + (MaxGroundAnticipationSec - MinGroundAnticipationSec) * clampedPitch;
                anticipation = MathF.Min(desiredT, MathF.Max(0.10f, burstTime));
                lateralSpread = kind == FireworkShellKind.RomanCandleFan ? 18f : 6f;
            }
            else
            {
                dy = Math.Clamp(
                    MinAerialAglMeters + (MaxAerialAglMeters - MinAerialAglMeters) * clampedPitch + rng.NextFloat(-8f, 8f),
                    MinAerialAglMeters,
                    MaxAerialAglMeters);
                float heightFrac = (dy - MinAerialAglMeters) / (MaxAerialAglMeters - MinAerialAglMeters);
                float desiredT = MinAerialAnticipationSec + (MaxAerialAnticipationSec - MinAerialAnticipationSec) * heightFrac;
                anticipation = Math.Clamp(desiredT, MinAerialAnticipationSec, MathF.Min(MaxAerialAnticipationSec, burstTime));
                lateralSpread = isDropSalvo ? 28f : 20f;
            }

            float launchTime = MathF.Max(0f, burstTime - anticipation);
            float flightTime = burstTime - launchTime;

            float offsetX = rng.NextFloat(-lateralSpread, lateralSpread);
            float offsetZ = rng.NextFloat(-lateralSpread, lateralSpread);
            var burstPos = new Vector3(
                launchPos.X + offsetX,
                launchPos.Y + dy,
                launchPos.Z + offsetZ);

            // Exact apex-cresting ballistic solver:
            // g = max(9.81, 2*dy / T^2); vy = dy / T + 0.5 * g * T
            // When 2*dy / T^2 >= 9.81 (always true for aerial dy in [80..240]m and T in [0.75..2.20]s),
            // vy == 2*dy/T and vy(BurstTime) == 0.0 exactly!
            float g = MathF.Max(StandardGravity, 2f * dy / (flightTime * flightTime));
            float vx = (burstPos.X - launchPos.X) / flightTime;
            float vy = (dy / flightTime) + 0.5f * g * flightTime;
            float vz = (burstPos.Z - launchPos.Z) / flightTime;

            return new ShellEvent(
                EventId: eventId,
                Kind: kind,
                LaunchSiteIndex: siteIndex,
                LaunchPosition: launchPos,
                BurstPosition: burstPos,
                LaunchVelocity: new Vector3(vx, vy, vz),
                ShellGravity: g,
                LaunchTime: launchTime,
                BurstTime: burstTime,
                Scale: scale,
                Palette: palette,
                TriggerBand: triggerBand,
                SectionKind: sectionKind,
                MotifId: motifId,
                IsDropSalvo: isDropSalvo);
        }

        private static LaserEvent[] PlanCastleLasers(
            AudioAnalysisResult analysis,
            SionFireworksVenue venue,
            int seed)
        {
            var lasers = new List<LaserEvent>(analysis.Sections.Length * 2 + analysis.BuildupDrops.Length * 4);
            int nextId = 0;

            Vector3 valereToTourb = Vector3.Normalize(venue.TourbillonLaserOrigin - venue.ValereLaserOrigin);
            Vector3 tourbToValere = -valereToTourb;
            Vector3 skyUp = Vector3.UnitY;

            // Section-driven beams on both Valere and Tourbillon
            for (int i = 0; i < analysis.Sections.Length; i++)
            {
                SongSection sec = analysis.Sections[i];
                if (sec.EndSec - sec.StartSec < 0.25f) continue;

                FireworkPalette pal = GetPaletteForMotif(sec.MotifId, seed);
                (LaserPatternKind pattern, float spread, float sweepSpeed, float intensity, bool infinite) = sec.Kind switch
                {
                    SongSectionKind.Intro   => (LaserPatternKind.ConeSearch,          22f, 0.35f, 0.55f, false),
                    SongSectionKind.Verse   => (LaserPatternKind.FanSweep,            35f, 0.65f, 0.72f, false),
                    SongSectionKind.Buildup => (LaserPatternKind.CrossCastleBeam,     16f, 1.40f, 0.90f, false),
                    SongSectionKind.Chorus  => (LaserPatternKind.StrobePulse,         45f, 1.85f, 1.00f, true),
                    SongSectionKind.Bridge  => (LaserPatternKind.FanSweep,            28f, 0.45f, 0.62f, false),
                    SongSectionKind.Finale  => (LaserPatternKind.FinaleConvergence,   55f, 2.20f, 1.00f, true),
                    _                       => (LaserPatternKind.FanSweep,            30f, 0.60f, 0.70f, false)
                };

                Vector3 valDir = pattern == LaserPatternKind.CrossCastleBeam
                    ? Vector3.Normalize(valereToTourb + new Vector3(0f, 0.35f, 0f))
                    : Vector3.Normalize(new Vector3(0.20f, 0.92f, -0.34f));
                Vector3 tourbDir = pattern == LaserPatternKind.CrossCastleBeam
                    ? Vector3.Normalize(tourbToValere + new Vector3(0f, 0.35f, 0f))
                    : Vector3.Normalize(new Vector3(-0.20f, 0.92f, 0.34f));

                lasers.Add(new LaserEvent(
                    nextId++, LaserBankSite.Valere, pattern, sec.StartSec, sec.EndSec,
                    venue.ValereLaserOrigin, valDir, spread, sweepSpeed, intensity, pal.Primary, infinite));
                lasers.Add(new LaserEvent(
                    nextId++, LaserBankSite.Tourbillon, pattern, sec.StartSec, sec.EndSec,
                    venue.TourbillonLaserOrigin, tourbDir, spread, sweepSpeed, intensity, pal.Secondary, infinite));
            }

            // InfiniteSkywardBeam columns on every Drop
            for (int d = 0; d < analysis.BuildupDrops.Length; d++)
            {
                BuildupDropEvent bd = analysis.BuildupDrops[d];
                SongSection dropSec = FindSectionAt(analysis.Sections, bd.DropTimeSec + 0.25f);
                FireworkPalette pal = GetPaletteForMotif(dropSec.MotifId, seed);
                float endSec = MathF.Min(analysis.DurationSec, bd.DropTimeSec + 4.0f);

                lasers.Add(new LaserEvent(
                    nextId++, LaserBankSite.Valere, LaserPatternKind.InfiniteSkywardBeam,
                    bd.DropTimeSec, endSec, venue.ValereLaserOrigin, skyUp,
                    SpreadDegrees: 8f, SweepSpeedRadPerSec: 0.25f, Intensity: 1.0f, pal.Accent, IsInfiniteBeam: true));
                lasers.Add(new LaserEvent(
                    nextId++, LaserBankSite.Tourbillon, LaserPatternKind.InfiniteSkywardBeam,
                    bd.DropTimeSec, endSec, venue.TourbillonLaserOrigin, skyUp,
                    SpreadDegrees: 8f, SweepSpeedRadPerSec: 0.25f, Intensity: 1.0f, pal.Accent, IsInfiniteBeam: true));
            }

            lasers.Sort((a, b) =>
            {
                int cmp = a.StartTime.CompareTo(b.StartTime);
                if (cmp != 0) return cmp;
                cmp = a.EndTime.CompareTo(b.EndTime);
                return cmp != 0 ? cmp : a.EventId.CompareTo(b.EventId);
            });

            return lasers.ToArray();
        }

        private static FireworkShellKind ChooseShellArchetype(
            OnsetBand band,
            SongSectionKind sectionKind,
            float strength,
            int cycle,
            ref SplitMix64 rng)
        {
            // Section + band choreography ensuring expressive variety across all 10 archetypes
            return band switch
            {
                OnsetBand.SubKick => sectionKind switch
                {
                    SongSectionKind.Intro or SongSectionKind.Bridge => (cycle % 2 == 0)
                        ? FireworkShellKind.Peony
                        : FireworkShellKind.GoldenWillow,
                    SongSectionKind.Buildup => (cycle % 2 == 0)
                        ? FireworkShellKind.GroundMine
                        : FireworkShellKind.SaturnRing,
                    SongSectionKind.Finale => (cycle % 3) switch
                    {
                        0 => FireworkShellKind.Chrysanthemum,
                        1 => FireworkShellKind.SaturnRing,
                        _ => FireworkShellKind.CracklingDragonEggs
                    },
                    _ => strength > 0.65f
                        ? ((cycle % 2 == 0) ? FireworkShellKind.Chrysanthemum : FireworkShellKind.SaturnRing)
                        : FireworkShellKind.Peony
                },
                OnsetBand.SnareMid => sectionKind switch
                {
                    SongSectionKind.Buildup => (cycle % 2 == 0)
                        ? FireworkShellKind.GroundMine
                        : FireworkShellKind.RomanCandleFan,
                    SongSectionKind.Chorus or SongSectionKind.Finale => (cycle % 3) switch
                    {
                        0 => FireworkShellKind.Crossette,
                        1 => FireworkShellKind.CracklingDragonEggs,
                        _ => FireworkShellKind.GroundMine
                    },
                    _ => (cycle % 2 == 0)
                        ? FireworkShellKind.Crossette
                        : FireworkShellKind.CracklingDragonEggs
                },
                OnsetBand.HiHatHigh => (cycle % 3) switch
                {
                    0 => FireworkShellKind.StrobePalm,
                    1 => FireworkShellKind.RomanCandleFan,
                    _ => FireworkShellKind.Spiral
                },
                OnsetBand.HarmonicStab => (cycle % 4) switch
                {
                    0 => FireworkShellKind.GoldenWillow,
                    1 => FireworkShellKind.Spiral,
                    2 => FireworkShellKind.SaturnRing,
                    _ => rng.NextFloat(0f, 1f) > 0.5f ? FireworkShellKind.Chrysanthemum : FireworkShellKind.Peony
                },
                _ => FireworkShellKind.Peony
            };
        }

        public static int PickLaunchSiteByPan(SionFireworksVenue venue, float stereoPan)
        {
            float pan = Math.Clamp(stereoPan, -1f, 1f);
            int bestIdx = 0;
            float bestDist = float.MaxValue;
            for (int i = 0; i < venue.LaunchSites.Length; i++)
            {
                float d = MathF.Abs(venue.LaunchSites[i].PanAnchor - pan);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        public static FireworkPalette GetPaletteForMotif(int motifId, int seed)
        {
            int idx = (int)((uint)(motifId * 3 + seed) % (uint)PaletteCatalog.Length);
            var entry = PaletteCatalog[idx];
            return new FireworkPalette(entry.Name, entry.Primary, entry.Secondary, entry.Accent, motifId);
        }

        private static bool IsGroundKind(FireworkShellKind kind) =>
            kind == FireworkShellKind.GroundMine || kind == FireworkShellKind.RomanCandleFan;

        private static bool IsInBreathWindow(float timeSec, BuildupDropEvent[] drops)
        {
            for (int i = 0; i < drops.Length; i++)
            {
                if (timeSec >= drops[i].BreathStartSec && timeSec < drops[i].DropTimeSec - 0.04f)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsNearDrop(float timeSec, BuildupDropEvent[] drops, float toleranceSec)
        {
            for (int i = 0; i < drops.Length; i++)
            {
                if (MathF.Abs(timeSec - drops[i].DropTimeSec) <= toleranceSec)
                {
                    return true;
                }
            }
            return false;
        }

        private static SongSection FindSectionAt(SongSection[] sections, float timeSec)
        {
            for (int i = 0; i < sections.Length; i++)
            {
                if (timeSec >= sections[i].StartSec && timeSec <= sections[i].EndSec)
                {
                    return sections[i];
                }
            }
            return sections.Length > 0
                ? sections[^1]
                : new SongSection(0, 0f, 1f, SongSectionKind.Chorus, 0, 0.5f, 0.5f);
        }

        private static float GetMinBandSpacing(OnsetBand band, SongSectionKind kind)
        {
            float scale = kind switch
            {
                SongSectionKind.Intro or SongSectionKind.Bridge => 1.55f,
                SongSectionKind.Finale => 0.72f,
                SongSectionKind.Chorus => 0.85f,
                _ => 1.0f
            };

            float baseGap = band switch
            {
                OnsetBand.SubKick      => 0.42f,
                OnsetBand.SnareMid     => 0.36f,
                OnsetBand.HiHatHigh    => 0.28f,
                OnsetBand.HarmonicStab => 0.48f,
                _                      => 0.40f
            };
            return baseGap * scale;
        }

        private static float ComputeShellScale(float strength, SongSectionKind kind, bool isDropSalvo)
        {
            float baseScale = 0.75f + 0.55f * Math.Clamp(strength, 0f, 1f);
            float sectionMul = kind switch
            {
                SongSectionKind.Intro   => 0.82f,
                SongSectionKind.Bridge  => 0.88f,
                SongSectionKind.Chorus  => 1.18f,
                SongSectionKind.Finale  => 1.32f,
                _                       => 1.00f
            };
            return Math.Clamp(baseScale * sectionMul * (isDropSalvo ? 1.25f : 1.0f), 0.60f, 2.00f);
        }

        private struct SplitMix64
        {
            private ulong _state;

            public SplitMix64(ulong seed)
            {
                _state = seed;
            }

            public ulong NextU64()
            {
                ulong z = (_state += 0x9E3779B97F4A7C15UL);
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }

            public float NextFloat(float min, float max)
            {
                float u = (NextU64() >> 40) * (1f / 16777216f);
                return min + (max - min) * u;
            }
        }
    }
}
