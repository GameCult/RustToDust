using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using RustToDust.Core.Fireworks;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests.Fireworks
{
    public sealed class FireworksDspAndChoreographyTests
    {
        private readonly ITestOutputHelper _output;

        public FireworksDspAndChoreographyTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Fft_Mel_And_Chroma_AccurateOnPureSineTones()
        {
            const int sr = 44100;
            const int n = FftDsp.DefaultFftSize;
            float[] hann = FftDsp.CreateHannWindow(n);
            var real = new float[n];
            var imag = new float[n];
            const float targetHz = 440.0f; // A4 -> pitch class 9 (C=0, C#=1, ..., A=9)

            for (int i = 0; i < n; i++)
            {
                real[i] = MathF.Sin(2f * MathF.PI * targetHz * i / sr) * hann[i];
            }

            FftDsp.FftInPlace(real, imag);
            var mag = new float[n / 2 + 1];
            FftDsp.ComputeMagnitudeSpectrum(real, imag, mag);

            int peakBin = 0;
            float peakVal = -1f;
            for (int b = 0; b < mag.Length; b++)
            {
                if (mag[b] > peakVal)
                {
                    peakVal = mag[b];
                    peakBin = b;
                }
            }

            int expectedBin = (int)MathF.Round(targetHz * n / sr);
            Assert.InRange(Math.Abs(peakBin - expectedBin), 0, 1);
            Assert.True(peakVal > 400f, $"Expected strong FFT peak, got {peakVal}");

            // Chroma projection should peak cleanly on pitch class 9 (A)
            var chromaProj = new FftDsp.ChromaProjector(sr, n, mag.Length);
            var chroma = new float[FftDsp.ChromaBins];
            chromaProj.ComputeChroma(mag, chroma);
            int maxPc = Array.IndexOf(chroma, chroma.Max());
            Assert.Equal(9, maxPc);
            Assert.True(chroma[9] > 0.90f, $"Expected A pitch class dominance >0.90, got {chroma[9]:F3}");

            // Mel/MFCC should produce 13 finite cepstral coefficients
            var mel = new FftDsp.MelFilterbank(sr, n, mag.Length);
            var logMel = new float[FftDsp.DefaultMelBands];
            var mfcc = new float[FftDsp.DefaultMfccCount];
            mel.ComputeMfcc(mag, logMel, mfcc);
            Assert.All(mfcc, c => Assert.True(float.IsFinite(c)));
        }

        [Fact]
        public void Hpss_SeparatesHarmonicToneAndPercussiveImpulse_Above85Percent()
        {
            const int sr = 44100;
            const int fftSize = FftDsp.DefaultFftSize;
            const int hopSize = FftDsp.DefaultHopSize;
            int totalSamples = (int)(2.5f * sr);
            var signal = new float[totalSamples];

            // Sustained harmonic sine wave at 440 Hz + 880 Hz
            for (int i = 0; i < totalSamples; i++)
            {
                float t = (float)i / sr;
                signal[i] = 0.45f * MathF.Sin(2f * MathF.PI * 440f * t)
                          + 0.25f * MathF.Sin(2f * MathF.PI * 880f * t);
            }

            // Plant sharp broadband percussive clicks at 0.75s and 1.75s (well away from edges)
            int[] clickSamples = { (int)(0.75f * sr), (int)(1.75f * sr) };
            foreach (int cs in clickSamples)
            {
                for (int k = 0; k < 48 && cs + k < totalSamples; k++)
                {
                    float env = MathF.Exp(-k / 8f);
                    // Deterministic broadband impulse
                    uint h = (uint)((k + 1) * 2654435761u);
                    float noise = ((h >> 8) / 8388608f) - 1f;
                    signal[cs + k] += 1.4f * noise * env;
                }
            }

            int numFrames = (totalSamples - fftSize) / hopSize + 1;
            int numBins = 512;
            float[] hann = FftDsp.CreateHannWindow(fftSize);
            var magSpec = new float[numFrames * numBins];
            var real = new float[fftSize];
            var imag = new float[fftSize];

            for (int t = 0; t < numFrames; t++)
            {
                Array.Clear(imag, 0, fftSize);
                int start = t * hopSize;
                for (int i = 0; i < fftSize; i++)
                {
                    real[i] = signal[start + i] * hann[i];
                }
                FftDsp.FftInPlace(real, imag);
                for (int b = 0; b < numBins; b++)
                {
                    magSpec[t * numBins + b] = MathF.Sqrt(real[b] * real[b] + imag[b] * imag[b]);
                }
            }

            HpssResult hpss = FftDsp.ComputeHpss(magSpec, numFrames, numBins, harmonicKernel: 17, percussiveKernel: 17, wienerPower: 2f);

            // Check harmonic isolation on 440 Hz bin during steady frames (around 1.25s, away from clicks)
            int bin440 = (int)MathF.Round(440f * fftSize / sr);
            int steadyFrame = (int)(1.25f * sr / hopSize);
            double hToneEnergy = 0, pToneEnergy = 0;
            for (int f = steadyFrame - 5; f <= steadyFrame + 5; f++)
            {
                for (int b = bin440 - 1; b <= bin440 + 1; b++)
                {
                    float hv = hpss.HarmonicMag[f * numBins + b];
                    float pv = hpss.PercussiveMag[f * numBins + b];
                    hToneEnergy += hv * hv;
                    pToneEnergy += pv * pv;
                }
            }
            double harmonicIsolation = hToneEnergy / (hToneEnergy + pToneEnergy + 1e-12);

            // Check percussive isolation on high broadband bins (3000..8000 Hz, where harmonic tone has zero energy) at click frame
            int clickFrame = (int)((0.75f * sr - fftSize * 0.5f) / hopSize);
            int binLo = (int)(3000f * fftSize / sr);
            int binHi = Math.Min(numBins - 1, (int)(8000f * fftSize / sr));
            double hClickEnergy = 0, pClickEnergy = 0;
            for (int f = clickFrame - 1; f <= clickFrame + 1; f++)
            {
                for (int b = binLo; b <= binHi; b++)
                {
                    float hv = hpss.HarmonicMag[f * numBins + b];
                    float pv = hpss.PercussiveMag[f * numBins + b];
                    hClickEnergy += hv * hv;
                    pClickEnergy += pv * pv;
                }
            }
            double percussiveIsolation = pClickEnergy / (hClickEnergy + pClickEnergy + 1e-12);

            _output.WriteLine($"HPSS isolation: harmonic={harmonicIsolation:P2}, percussive={percussiveIsolation:P2}");
            Assert.True(harmonicIsolation > 0.85, $"Expected >85% harmonic isolation, got {harmonicIsolation:P2}");
            Assert.True(percussiveIsolation > 0.85, $"Expected >85% percussive isolation, got {percussiveIsolation:P2}");
        }

        [Fact]
        public void OnsetDetection_AllFourBands_Within35MsAccuracy()
        {
            const int sr = 44100;
            int totalSamples = 5 * sr;
            var mono = new float[totalSamples];

            float kickTime = 1.00f;
            float snareTime = 2.00f;
            float hatTime = 3.00f;
            float stabTime = 4.00f;

            // SubKick at 1.00s (70 Hz boom)
            AddBurst(mono, sr, kickTime, 0.16f, lt => MathF.Sin(2f * MathF.PI * (55f + 50f * MathF.Exp(-lt * 30f)) * lt) * MathF.Exp(-lt * 16f));

            // SnareMid at 2.00s (600 Hz mid-band percussive crack)
            AddBurst(mono, sr, snareTime, 0.10f, lt =>
                (MathF.Sin(2f * MathF.PI * 320f * lt) + MathF.Sin(2f * MathF.PI * 840f * lt) + MathF.Sin(2f * MathF.PI * 1450f * lt))
                * 0.35f * MathF.Exp(-lt * 35f));

            // HiHatHigh at 3.00s (6-10 kHz crisp transient)
            AddBurst(mono, sr, hatTime, 0.05f, lt =>
                (MathF.Sin(2f * MathF.PI * 5200f * lt) + MathF.Sin(2f * MathF.PI * 7400f * lt) + MathF.Sin(2f * MathF.PI * 9600f * lt))
                * 0.35f * MathF.Exp(-lt * 60f));

            // HarmonicStab at 4.00s (sustained 0.65s C-major chord)
            AddBurst(mono, sr, stabTime, 0.65f, lt =>
                (MathF.Sin(2f * MathF.PI * 261.63f * lt) + MathF.Sin(2f * MathF.PI * 329.63f * lt) + MathF.Sin(2f * MathF.PI * 392.00f * lt))
                * 0.32f * (lt < 0.01f ? lt / 0.01f : MathF.Exp(-lt * 2.2f)));

            AudioAnalysisResult result = MusicalStructureAnalyzer.AnalyzeMono(mono, sr);

            AssertOnsetNear(result.Onsets, OnsetBand.SubKick, kickTime, 0.035f);
            AssertOnsetNear(result.Onsets, OnsetBand.SnareMid, snareTime, 0.035f);
            AssertOnsetNear(result.Onsets, OnsetBand.HiHatHigh, hatTime, 0.035f);
            AssertOnsetNear(result.Onsets, OnsetBand.HarmonicStab, stabTime, 0.035f);
        }

        [Fact]
        public void DemoTrack_Tempo_Sections_RecurringMotifs_And_BuildupBreathDrops()
        {
            StereoPcmBuffer track = FireworkDemoTrackSynth.SynthesizeDemoTrack();
            AudioAnalysisResult analysis = MusicalStructureAnalyzer.Analyze(track.Left, track.Right, track.SampleRate);
            FireworksShowPlan plan = PyrotechnicChoreographer.PlanShow(analysis, seed: 20260101);

            _output.WriteLine($"Tempo: {analysis.TempoBpm:F2} BPM, Beats: {analysis.BeatTimesSec.Length}, Onsets: {analysis.Onsets.Length}");
            _output.WriteLine($"Sections ({analysis.Sections.Length}): " +
                string.Join(" | ", analysis.Sections.Select(s => $"{s.Kind}[M{s.MotifId}] {s.StartSec:F1}-{s.EndSec:F1}s")));
            _output.WriteLine($"BuildupDrops ({analysis.BuildupDrops.Length}): " +
                string.Join(" | ", analysis.BuildupDrops.Select(d => $"Bld={d.BuildupStartSec:F1}s Br={d.BreathStartSec:F1}s Drop={d.DropTimeSec:F1}s")));

            // Tempo accuracy around 120 BPM
            Assert.InRange(analysis.TempoBpm, 115f, 125f);
            Assert.True(analysis.BeatTimesSec.Length >= 60, $"Expected >=60 beats in 36s @ 120 BPM, got {analysis.BeatTimesSec.Length}");

            // Multi-section segmentation covering entire track
            Assert.True(analysis.Sections.Length >= 4, $"Expected >=4 sections, got {analysis.Sections.Length}");
            Assert.Equal(0f, analysis.Sections[0].StartSec, precision: 3);
            Assert.Equal(track.DurationSec, analysis.Sections[^1].EndSec, precision: 2);

            // Recurring motif detection (Chorus 1 & Grand Finale share Motif B)
            var motifCounts = analysis.Sections.GroupBy(s => s.MotifId).ToDictionary(g => g.Key, g => g.Count());
            Assert.True(motifCounts.Values.Any(c => c >= 2), "Expected at least one recurring MotifId across sections.");

            // Recurring motifs share the exact same FireworkPalette
            foreach (var group in plan.SectionCues.GroupBy(c => c.MotifId))
            {
                FireworkPalette first = group.First().Palette;
                Assert.All(group, c => Assert.Equal(first, c.Palette));
            }

            // Buildup -> Breath -> Drop detection (planted at 14.0s and 28.0s)
            Assert.True(analysis.BuildupDrops.Length >= 2, $"Expected >=2 Buildup->Breath->Drop events, got {analysis.BuildupDrops.Length}");
            Assert.Contains(analysis.BuildupDrops, bd => MathF.Abs(bd.DropTimeSec - 14.0f) < 0.6f);
            Assert.Contains(analysis.BuildupDrops, bd => MathF.Abs(bd.DropTimeSec - 28.0f) < 0.6f);

            // Breath sky clearance: no non-salvo shell bursts inside any Breath window
            foreach (BuildupDropEvent bd in analysis.BuildupDrops)
            {
                var violations = plan.Shells
                    .Where(s => !s.IsDropSalvo && s.BurstTime >= bd.BreathStartSec && s.BurstTime < bd.DropTimeSec - 0.04f)
                    .ToArray();
                Assert.Empty(violations);

                // Synchronized multi-site Drop salvo at exact DropTimeSec
                var salvo = plan.Shells
                    .Where(s => s.IsDropSalvo && MathF.Abs(s.BurstTime - bd.DropTimeSec) < 0.001f)
                    .ToArray();
                Assert.True(salvo.Length >= 5, $"Expected >=5 simultaneous salvo shells at drop {bd.DropTimeSec:F2}s, got {salvo.Length}");
                Assert.True(salvo.Select(s => s.LaunchSiteIndex).Distinct().Count() >= 4, "Drop salvo should span multiple Sion launch sites.");
            }
        }

        [Fact]
        public void BallisticKinematics_ExactApexWithin1Mm_And_All10ShellKindsCovered()
        {
            StereoPcmBuffer track = FireworkDemoTrackSynth.SynthesizeDemoTrack();
            AudioAnalysisResult analysis = MusicalStructureAnalyzer.Analyze(track.Left, track.Right, track.SampleRate);
            FireworksShowPlan plan = PyrotechnicChoreographer.PlanShow(analysis, seed: 20260101);

            Assert.NotEmpty(plan.Shells);
            Assert.NotEmpty(plan.Lasers);

            // Verify chronological LaunchTime ordering
            for (int i = 1; i < plan.Shells.Length; i++)
            {
                Assert.True(plan.Shells[i].LaunchTime >= plan.Shells[i - 1].LaunchTime,
                    $"Shells not sorted by LaunchTime at index {i}.");
            }

            foreach (ShellEvent ev in plan.Shells)
            {
                Assert.True(ev.LaunchTime >= 0f, $"Shell {ev.EventId} has negative LaunchTime {ev.LaunchTime}");
                Assert.True(ev.BurstTime > ev.LaunchTime, $"Shell {ev.EventId} has BurstTime <= LaunchTime");
                Assert.True(ev.ShellGravity >= PyrotechnicChoreographer.StandardGravity - 1e-4f,
                    $"Shell {ev.EventId} gravity {ev.ShellGravity} < 9.81");

                Vector3 startEval = ev.EvaluateAscentPosition(ev.LaunchTime);
                Vector3 burstEval = ev.EvaluateAscentPosition(ev.BurstTime);

                float startErr = Vector3.Distance(startEval, ev.LaunchPosition);
                float burstErr = Vector3.Distance(burstEval, ev.BurstPosition);
                Assert.True(startErr < 0.001f, $"Shell {ev.EventId} LaunchPos error {startErr:F6}m >= 1mm");
                Assert.True(burstErr < 0.001f, $"Shell {ev.EventId} BurstPos error {burstErr:F6}m >= 1mm");

                if (!ev.IsGroundEffect)
                {
                    Assert.InRange(ev.AnticipationSec,
                        PyrotechnicChoreographer.MinAerialAnticipationSec - 1e-4f,
                        PyrotechnicChoreographer.MaxAerialAnticipationSec + 1e-4f);

                    float agl = ev.BurstPosition.Y - ev.LaunchPosition.Y;
                    Assert.InRange(agl,
                        PyrotechnicChoreographer.MinAerialAglMeters - 1e-3f,
                        PyrotechnicChoreographer.MaxAerialAglMeters + 1e-3f);

                    // Exact apex cresting: vertical velocity reaches 0 at BurstTime
                    float vyAtBurst = ev.EvaluateAscentVelocity(ev.BurstTime).Y;
                    Assert.True(MathF.Abs(vyAtBurst) < 0.01f,
                        $"Aerial shell {ev.EventId} ({ev.Kind}) vy at BurstTime = {vyAtBurst:F4} m/s (expected ~0 apex crest)");
                }
            }

            // All 10 FireworkShellKind archetypes must be exercised on the demo track
            var allKinds = Enum.GetValues<FireworkShellKind>();
            var observedKinds = plan.Shells.Select(s => s.Kind).Distinct().ToHashSet();
            _output.WriteLine($"Observed shell archetypes ({observedKinds.Count}/10): {string.Join(", ", observedKinds)}");
            foreach (FireworkShellKind kind in allKinds)
            {
                Assert.Contains(kind, observedKinds);
            }

            // Both Valere and Tourbillon laser banks + infinite beams present
            Assert.Contains(plan.Lasers, l => l.Site == LaserBankSite.Valere);
            Assert.Contains(plan.Lasers, l => l.Site == LaserBankSite.Tourbillon);
            Assert.Contains(plan.Lasers, l => l.IsInfiniteBeam);
        }

        [Fact]
        public void StereoPanRouting_And_PitchContourAltitude_WorkAsExpected()
        {
            const int sr = 44100;
            int totalSamples = 4 * sr;
            var left = new float[totalSamples];
            var right = new float[totalSamples];

            // 1.2s: hard-left low-pitched harmonic stab (180 Hz)
            AddBurst(left, sr, 1.20f, 0.50f, lt => MathF.Sin(2f * MathF.PI * 180f * lt) * 0.8f * MathF.Exp(-lt * 2.5f));
            // 2.6s: hard-right high-pitched harmonic stab (1600 Hz)
            AddBurst(right, sr, 2.60f, 0.50f, lt => MathF.Sin(2f * MathF.PI * 1600f * lt) * 0.8f * MathF.Exp(-lt * 2.5f));

            AudioAnalysisResult analysis = MusicalStructureAnalyzer.Analyze(left, right, sr);
            FireworksShowPlan plan = PyrotechnicChoreographer.PlanShow(analysis, seed: 777);

            int frameLeft = (int)(1.35f / analysis.FrameHopSec);
            int frameRight = (int)(2.75f / analysis.FrameHopSec);

            Assert.True(analysis.StereoPanCurve[frameLeft] < -0.75f,
                $"Expected hard-left pan < -0.75, got {analysis.StereoPanCurve[frameLeft]:F3}");
            Assert.True(analysis.StereoPanCurve[frameRight] > 0.75f,
                $"Expected hard-right pan > 0.75, got {analysis.StereoPanCurve[frameRight]:F3}");

            Assert.True(analysis.PitchContour[frameRight] > analysis.PitchContour[frameLeft] + 0.30f,
                $"Expected higher pitch contour for 1600 Hz ({analysis.PitchContour[frameRight]:F3}) vs 180 Hz ({analysis.PitchContour[frameLeft]:F3})");

            // Venue pan routing: Westmost (-1) -> RhoneSouthBarge (X=-120), Eastmost (+1) -> TourbillonRidge (X=275)
            int westSite = PyrotechnicChoreographer.PickLaunchSiteByPan(SionFireworksVenue.DefaultSion, -1.0f);
            int eastSite = PyrotechnicChoreographer.PickLaunchSiteByPan(SionFireworksVenue.DefaultSion, +1.0f);
            Assert.True(SionFireworksVenue.DefaultSion.LaunchSites[westSite].Position.X <
                        SionFireworksVenue.DefaultSion.LaunchSites[eastSite].Position.X);

            var leftShells = plan.Shells.Where(s => !s.IsGroundEffect && MathF.Abs(s.BurstTime - 1.20f) < 0.25f).ToArray();
            var rightShells = plan.Shells.Where(s => !s.IsGroundEffect && MathF.Abs(s.BurstTime - 2.60f) < 0.25f).ToArray();
            if (leftShells.Length > 0 && rightShells.Length > 0)
            {
                Assert.True(leftShells[0].LaunchPosition.X < rightShells[0].LaunchPosition.X,
                    "Hard-left event should launch further West than hard-right event.");
                float leftAgl = leftShells[0].BurstPosition.Y - leftShells[0].LaunchPosition.Y;
                float rightAgl = rightShells[0].BurstPosition.Y - rightShells[0].LaunchPosition.Y;
                Assert.True(rightAgl > leftAgl,
                    $"Higher pitch (1600 Hz, AGL={rightAgl:F1}m) should burst higher than lower pitch (180 Hz, AGL={leftAgl:F1}m).");
            }
        }

        [Fact]
        public void Determinism_IdenticalPcmAndSeed_YieldsBitIdenticalShowPlan()
        {
            StereoPcmBuffer trackA = FireworkDemoTrackSynth.SynthesizeDemoTrack();
            StereoPcmBuffer trackB = FireworkDemoTrackSynth.SynthesizeDemoTrack();

            Assert.Equal(trackA.Left, trackB.Left);
            Assert.Equal(trackA.Right, trackB.Right);

            AudioAnalysisResult analysisA = MusicalStructureAnalyzer.Analyze(trackA.Left, trackA.Right, trackA.SampleRate);
            AudioAnalysisResult analysisB = MusicalStructureAnalyzer.Analyze(trackB.Left, trackB.Right, trackB.SampleRate);

            Assert.Equal(analysisA.TempoBpm, analysisB.TempoBpm);
            Assert.Equal(analysisA.Onsets, analysisB.Onsets);
            Assert.Equal(analysisA.Sections, analysisB.Sections);
            Assert.Equal(analysisA.BuildupDrops, analysisB.BuildupDrops);

            FireworksShowPlan planA = PyrotechnicChoreographer.PlanShow(analysisA, seed: 424242);
            FireworksShowPlan planB = PyrotechnicChoreographer.PlanShow(analysisB, seed: 424242);

            Assert.Equal(planA.Shells, planB.Shells);
            Assert.Equal(planA.Lasers, planB.Lasers);
            Assert.Equal(planA.SectionCues, planB.SectionCues);
        }

        [Fact]
        public void Performance_36sDemoUnder600Ms_And_4MinTrackUnder1500Ms()
        {
            // Warm up JIT on a tiny buffer so measurements reflect warm runtime throughput
            var warmup = new float[44100];
            var warmAnalysis = MusicalStructureAnalyzer.AnalyzeMono(warmup, 44100);
            _ = PyrotechnicChoreographer.PlanShow(warmAnalysis, 1);

            // 1. 36s Demo Track (< 600 ms budget)
            StereoPcmBuffer demo = FireworkDemoTrackSynth.SynthesizeDemoTrack();
            var swDemo = Stopwatch.StartNew();
            AudioAnalysisResult demoAnalysis = MusicalStructureAnalyzer.Analyze(demo.Left, demo.Right, demo.SampleRate);
            FireworksShowPlan demoPlan = PyrotechnicChoreographer.PlanShow(demoAnalysis, 20260101);
            swDemo.Stop();

            // 2. Full 4-minute (240s) 44.1 kHz stereo track (< 1500 ms CI ceiling)
            int fourMinSamples = 240 * demo.SampleRate;
            var longLeft = new float[fourMinSamples];
            var longRight = new float[fourMinSamples];
            int chunk = demo.Left.Length;
            for (int off = 0; off < fourMinSamples; off += chunk)
            {
                int copy = Math.Min(chunk, fourMinSamples - off);
                Array.Copy(demo.Left, 0, longLeft, off, copy);
                Array.Copy(demo.Right, 0, longRight, off, copy);
            }

            var swFourMin = Stopwatch.StartNew();
            AudioAnalysisResult longAnalysis = MusicalStructureAnalyzer.Analyze(longLeft, longRight, demo.SampleRate);
            FireworksShowPlan longPlan = PyrotechnicChoreographer.PlanShow(longAnalysis, 20260101);
            swFourMin.Stop();

            _output.WriteLine($"36s demo Analyze+PlanShow: {swDemo.ElapsedMilliseconds} ms ({demoPlan.Shells.Length} shells)");
            _output.WriteLine($"240s (4-min) Analyze+PlanShow: {swFourMin.ElapsedMilliseconds} ms ({longPlan.Shells.Length} shells)");

#if DEBUG
            const long fourMinLimitMs = 4000;
#else
            const long fourMinLimitMs = 1500;
#endif
            Assert.True(swDemo.ElapsedMilliseconds < 600,
                $"36s demo track analysis+choreography took {swDemo.ElapsedMilliseconds} ms (limit < 600 ms).");
            Assert.True(swFourMin.ElapsedMilliseconds < fourMinLimitMs,
                $"4-min full-song analysis+choreography took {swFourMin.ElapsedMilliseconds} ms (limit < {fourMinLimitMs} ms).");
        }

        [Fact]
        public void NyeScheduleClock_BoundariesAndSecondsUntilMidnight()
        {
            Assert.False(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2026, 12, 31, 23, 54, 59)));
            Assert.True(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2026, 12, 31, 23, 55, 0)));
            Assert.True(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2026, 12, 31, 23, 59, 59)));
            Assert.True(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2027, 1, 1, 0, 0, 0)));
            Assert.True(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2027, 1, 1, 0, 30, 0)));
            Assert.False(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2027, 1, 1, 0, 30, 1)));
            Assert.False(NyeScheduleClock.IsNewYearsEveWindow(new DateTime(2026, 7, 4, 12, 0, 0)));

            Assert.Equal(300.0, NyeScheduleClock.SecondsUntilMidnight(new DateTime(2026, 12, 31, 23, 55, 0)), precision: 3);
            Assert.Equal(1.0, NyeScheduleClock.SecondsUntilMidnight(new DateTime(2026, 12, 31, 23, 59, 59)), precision: 3);
            Assert.Equal(0.0, NyeScheduleClock.SecondsUntilMidnight(new DateTime(2027, 1, 1, 0, 0, 0)), precision: 3);
            Assert.Equal(-60.0, NyeScheduleClock.SecondsUntilMidnight(new DateTime(2027, 1, 1, 0, 1, 0)), precision: 3);
            Assert.Equal(-1800.0, NyeScheduleClock.SecondsUntilMidnight(new DateTime(2027, 1, 1, 0, 30, 0)), precision: 3);
        }

        private static void AddBurst(float[] buf, int sr, float startSec, float durSec, Func<float, float> sampleFn)
        {
            int s0 = Math.Clamp((int)(startSec * sr), 0, buf.Length);
            int len = Math.Min((int)(durSec * sr), buf.Length - s0);
            float invSr = 1f / sr;
            for (int k = 0; k < len; k++)
            {
                buf[s0 + k] += sampleFn(k * invSr);
            }
        }

        private static void AssertOnsetNear(AudioOnset[] onsets, OnsetBand band, float expectedSec, float toleranceSec)
        {
            var bandOnsets = onsets.Where(o => o.Band == band).ToArray();
            Assert.NotEmpty(bandOnsets);
            float bestDiff = bandOnsets.Min(o => MathF.Abs(o.TimeSec - expectedSec));
            Assert.True(bestDiff <= toleranceSec,
                $"Expected {band} onset near {expectedSec:F3}s (±{toleranceSec * 1000:F0}ms), closest was {bestDiff * 1000:F1}ms away.");
        }
    }
}
