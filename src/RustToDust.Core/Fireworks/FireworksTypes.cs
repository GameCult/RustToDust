using System;
using System.Numerics;

namespace RustToDust.Core.Fireworks
{
    /// <summary>
    /// All 10 pyrotechnic shell archetypes supported by the choreographer and client renderer.
    /// </summary>
    public enum FireworkShellKind : byte
    {
        Chrysanthemum = 0,
        Peony = 1,
        GoldenWillow = 2,
        Crossette = 3,
        SaturnRing = 4,
        Spiral = 5,
        StrobePalm = 6,
        CracklingDragonEggs = 7,
        GroundMine = 8,
        RomanCandleFan = 9
    }

    public enum SongSectionKind : byte
    {
        Intro = 0,
        Verse = 1,
        Buildup = 2,
        Chorus = 3,
        Bridge = 4,
        Finale = 5
    }

    public enum OnsetBand : byte
    {
        SubKick = 0,
        SnareMid = 1,
        HiHatHigh = 2,
        HarmonicStab = 3
    }

    public readonly record struct AudioOnset(
        float TimeSec,
        OnsetBand Band,
        float Strength,
        float StereoPan,
        float PitchNormalized);

    public readonly record struct SongSection(
        int SectionIndex,
        float StartSec,
        float EndSec,
        SongSectionKind Kind,
        int MotifId,
        float MeanEnergy,
        float HarmonicRatio);

    public readonly record struct BuildupDropEvent(
        float BuildupStartSec,
        float BreathStartSec,
        float DropTimeSec,
        float Intensity);

    public sealed class AudioAnalysisResult
    {
        public int SampleRate { get; }
        public float DurationSec { get; }
        public float FrameHopSec { get; }
        public float TempoBpm { get; }
        public float[] BeatTimesSec { get; }
        public AudioOnset[] Onsets { get; }
        public float[] HarmonicEnergy { get; }
        public float[] PercussiveEnergy { get; }
        public float[] TotalEnergy { get; }
        public float[] StereoPanCurve { get; }
        public float[] PitchContour { get; }
        public SongSection[] Sections { get; }
        public BuildupDropEvent[] BuildupDrops { get; }

        public AudioAnalysisResult(
            int sampleRate,
            float durationSec,
            float frameHopSec,
            float tempoBpm,
            float[] beatTimesSec,
            AudioOnset[] onsets,
            float[] harmonicEnergy,
            float[] percussiveEnergy,
            float[] totalEnergy,
            float[] stereoPanCurve,
            float[] pitchContour,
            SongSection[] sections,
            BuildupDropEvent[] buildupDrops)
        {
            SampleRate = sampleRate;
            DurationSec = durationSec;
            FrameHopSec = frameHopSec;
            TempoBpm = tempoBpm;
            BeatTimesSec = beatTimesSec ?? Array.Empty<float>();
            Onsets = onsets ?? Array.Empty<AudioOnset>();
            HarmonicEnergy = harmonicEnergy ?? Array.Empty<float>();
            PercussiveEnergy = percussiveEnergy ?? Array.Empty<float>();
            TotalEnergy = totalEnergy ?? Array.Empty<float>();
            StereoPanCurve = stereoPanCurve ?? Array.Empty<float>();
            PitchContour = pitchContour ?? Array.Empty<float>();
            Sections = sections ?? Array.Empty<SongSection>();
            BuildupDrops = buildupDrops ?? Array.Empty<BuildupDropEvent>();
        }
    }

    public readonly record struct FireworkColorRgb(float R, float G, float B);

    public readonly record struct FireworkPalette(
        string Name,
        FireworkColorRgb Primary,
        FireworkColorRgb Secondary,
        FireworkColorRgb Accent,
        int MotifId);

    public readonly record struct ShellEvent(
        int EventId,
        FireworkShellKind Kind,
        int LaunchSiteIndex,
        Vector3 LaunchPosition,
        Vector3 BurstPosition,
        Vector3 LaunchVelocity,
        float ShellGravity,
        float LaunchTime,
        float BurstTime,
        float Scale,
        FireworkPalette Palette,
        OnsetBand TriggerBand,
        SongSectionKind SectionKind,
        int MotifId,
        bool IsDropSalvo)
    {
        public float AnticipationSec => BurstTime - LaunchTime;

        public bool IsGroundEffect => Kind == FireworkShellKind.GroundMine || Kind == FireworkShellKind.RomanCandleFan;

        /// <summary>
        /// Deterministic ballistic ascent position shared identically by planner tests and Cut 3 renderer.
        /// Satisfies EvaluateAscentPosition(LaunchTime) == LaunchPosition and
        /// EvaluateAscentPosition(BurstTime) == BurstPosition.
        /// </summary>
        public Vector3 EvaluateAscentPosition(float timeSec)
        {
            float duration = BurstTime - LaunchTime;
            float dt = Math.Clamp(timeSec - LaunchTime, 0f, duration);
            return new Vector3(
                LaunchPosition.X + LaunchVelocity.X * dt,
                LaunchPosition.Y + LaunchVelocity.Y * dt - 0.5f * ShellGravity * dt * dt,
                LaunchPosition.Z + LaunchVelocity.Z * dt);
        }

        /// <summary>
        /// Deterministic ballistic ascent velocity at <paramref name="timeSec"/>.
        /// For apex-cresting aerial shells, Y velocity reaches 0 at <see cref="BurstTime"/>.
        /// </summary>
        public Vector3 EvaluateAscentVelocity(float timeSec)
        {
            float duration = BurstTime - LaunchTime;
            float dt = Math.Clamp(timeSec - LaunchTime, 0f, duration);
            return new Vector3(
                LaunchVelocity.X,
                LaunchVelocity.Y - ShellGravity * dt,
                LaunchVelocity.Z);
        }
    }

    public enum LaserBankSite : byte
    {
        Valere = 0,
        Tourbillon = 1
    }

    public enum LaserPatternKind : byte
    {
        FanSweep = 0,
        ConeSearch = 1,
        CrossCastleBeam = 2,
        StrobePulse = 3,
        InfiniteSkywardBeam = 4,
        FinaleConvergence = 5
    }

    public readonly record struct LaserEvent(
        int EventId,
        LaserBankSite Site,
        LaserPatternKind Pattern,
        float StartTime,
        float EndTime,
        Vector3 Origin,
        Vector3 TargetDirection,
        float SpreadDegrees,
        float SweepSpeedRadPerSec,
        float Intensity,
        FireworkColorRgb Color,
        bool IsInfiniteBeam);

    public readonly record struct SectionCue(
        int SectionIndex,
        float StartTime,
        float EndTime,
        SongSectionKind Kind,
        int MotifId,
        FireworkPalette Palette,
        float EnergyLevel);

    public readonly record struct LaunchSiteSpec(
        string Name,
        Vector3 Position,
        float PanAnchor);

    public sealed class SionFireworksVenue
    {
        public LaunchSiteSpec[] LaunchSites { get; }
        public Vector3 ValereLaserOrigin { get; }
        public Vector3 TourbillonLaserOrigin { get; }

        public SionFireworksVenue(
            LaunchSiteSpec[] launchSites,
            Vector3 valereLaserOrigin,
            Vector3 tourbillonLaserOrigin)
        {
            if (launchSites == null || launchSites.Length == 0)
            {
                throw new ArgumentException("At least one launch site is required.", nameof(launchSites));
            }
            LaunchSites = launchSites;
            ValereLaserOrigin = valereLaserOrigin;
            TourbillonLaserOrigin = tourbillonLaserOrigin;
        }

        /// <summary>
        /// Verified Sion world-space launch batteries (ordered West-to-East by X for stereo pan routing)
        /// and castle laser bank origins on Valere and Tourbillon.
        /// </summary>
        public static SionFireworksVenue DefaultSion { get; } = new SionFireworksVenue(
            launchSites: new[]
            {
                new LaunchSiteSpec("RhoneSouthBarge",        new Vector3(-120f,   8f,  110f), -0.95f),
                new LaunchSiteSpec("OldTownNorthBarge",      new Vector3(  40f,  18f, -185f), -0.35f),
                new LaunchSiteSpec("ValereRidge",            new Vector3( 155f, 112f, -238f),  0.15f),
                new LaunchSiteSpec("ValereTourbillonSaddle", new Vector3( 215f,  92f, -340f),  0.55f),
                new LaunchSiteSpec("TourbillonRidge",        new Vector3( 275f, 162f, -475f),  0.95f)
            },
            valereLaserOrigin: new Vector3(165f, 128f, -235f),
            tourbillonLaserOrigin: new Vector3(272f, 174f, -478f));
    }

    public sealed class FireworksShowPlan
    {
        public int Seed { get; }
        public float DurationSec { get; }
        public float TempoBpm { get; }
        public SionFireworksVenue Venue { get; }
        public ShellEvent[] Shells { get; }
        public LaserEvent[] Lasers { get; }
        public SectionCue[] SectionCues { get; }

        public FireworksShowPlan(
            int seed,
            float durationSec,
            float tempoBpm,
            SionFireworksVenue venue,
            ShellEvent[] shells,
            LaserEvent[] lasers,
            SectionCue[] sectionCues)
        {
            Seed = seed;
            DurationSec = durationSec;
            TempoBpm = tempoBpm;
            Venue = venue ?? throw new ArgumentNullException(nameof(venue));
            Shells = shells ?? Array.Empty<ShellEvent>();
            Lasers = lasers ?? Array.Empty<LaserEvent>();
            SectionCues = sectionCues ?? Array.Empty<SectionCue>();
        }
    }
}
