using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RustToDust.Core.Fireworks
{
    /// <summary>
    /// Pre-playback full-song musical structure analyzer:
    /// 2048 Hann / 512 hop STFT, Fitzgerald (2010) HPSS, 4-band adaptive spectral-flux
    /// onset detection, autocorrelation tempo/beat grid (70-180 BPM), pooled ~4 Hz Chroma+MFCC
    /// Self-Similarity Matrix with band-diagonal Foote checkerboard novelty segmentation,
    /// recurring MotifId clustering, Buildup->Breath->Drop detection, stereo L/R panning,
    /// and melodic pitch contour extraction.
    /// </summary>
    public static class MusicalStructureAnalyzer
    {
        public static AudioAnalysisResult AnalyzeMono(ReadOnlySpan<float> mono, int sampleRate)
        {
            return Analyze(mono, mono, sampleRate);
        }

        public static AudioAnalysisResult Analyze(
            ReadOnlySpan<float> left,
            ReadOnlySpan<float> right,
            int sampleRate)
        {
            if (sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
            }

            int sampleCount = Math.Min(left.Length, right.Length);
            if (sampleCount == 0)
            {
                return new AudioAnalysisResult(
                    sampleRate, 0f, (float)FftDsp.DefaultHopSize / sampleRate, 120f,
                    Array.Empty<float>(), Array.Empty<AudioOnset>(),
                    Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>(),
                    Array.Empty<float>(), Array.Empty<float>(),
                    Array.Empty<SongSection>(), Array.Empty<BuildupDropEvent>());
            }

            const int fftSize = FftDsp.DefaultFftSize;
            const int hopSize = FftDsp.DefaultHopSize;
            float durationSec = (float)sampleCount / sampleRate;
            float frameHopSec = (float)hopSize / sampleRate;
            float binHz = (float)sampleRate / fftSize;

            int numFrames = sampleCount <= fftSize
                ? 1
                : (sampleCount - fftSize) / hopSize + 1;

            int fullBins = fftSize / 2 + 1;
            int analysisBins = Math.Min(fullBins, (int)MathF.Ceiling(12500f / binHz) + 1);

            // Copy inputs to managed arrays so STFT can safely parallelize when numFrames >= 256.
            var mono = new float[sampleCount];
            var leftArr = new float[sampleCount];
            var rightArr = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                float rawL = left[i];
                float rawR = right[i];
                float l = float.IsFinite(rawL) ? Math.Clamp(rawL, -16f, 16f) : 0f;
                float r = float.IsFinite(rawR) ? Math.Clamp(rawR, -16f, 16f) : 0f;
                leftArr[i] = l;
                rightArr[i] = r;
                mono[i] = 0.5f * (l + r);
            }

            float[] hann = FftDsp.CreateHannWindow(fftSize);
            var magSpec = new float[numFrames * analysisBins];
            var stereoPanCurve = new float[numFrames];

            // 1. STFT + per-frame stereo pan
            Action<int> computeFrame = t =>
            {
                int start = t * hopSize;
                Span<float> real = stackalloc float[fftSize];
                Span<float> imag = stackalloc float[fftSize];
                imag.Clear();

                double sumL2 = 0.0;
                double sumR2 = 0.0;
                int avail = Math.Min(fftSize, sampleCount - start);
                for (int i = 0; i < avail; i++)
                {
                    int idx = start + i;
                    float w = hann[i];
                    real[i] = mono[idx] * w;
                    float lv = leftArr[idx];
                    float rv = rightArr[idx];
                    sumL2 += lv * lv;
                    sumR2 += rv * rv;
                }
                for (int i = avail; i < fftSize; i++)
                {
                    real[i] = 0f;
                }

                float rmsL = (float)Math.Sqrt(sumL2 / fftSize);
                float rmsR = (float)Math.Sqrt(sumR2 / fftSize);
                stereoPanCurve[t] = Math.Clamp((rmsR - rmsL) / (rmsR + rmsL + 1e-6f), -1f, 1f);

                FftDsp.FftInPlace(real, imag);

                int rowOffset = t * analysisBins;
                for (int b = 0; b < analysisBins; b++)
                {
                    float re = real[b];
                    float im = imag[b];
                    magSpec[rowOffset + b] = MathF.Sqrt(re * re + im * im);
                }
            };

            if (numFrames >= 256)
            {
                Parallel.For(0, numFrames, computeFrame);
            }
            else
            {
                for (int t = 0; t < numFrames; t++)
                {
                    computeFrame(t);
                }
            }

            // 2. Fitzgerald (2010) 1D Median-Filter HPSS
            HpssResult hpss = FftDsp.ComputeHpssFromArray(magSpec, numFrames, analysisBins, harmonicKernel: 17, percussiveKernel: 17, wienerPower: 2f);

            // 3. Per-frame HPSS energy envelopes and melodic pitch contour
            var harmonicEnergy = new float[numFrames];
            var percussiveEnergy = new float[numFrames];
            var totalEnergy = new float[numFrames];
            var pitchContour = new float[numFrames];

            int pitchMinBin = Math.Clamp((int)MathF.Ceiling(100f / binHz), 1, analysisBins - 1);
            int pitchMaxBin = Math.Clamp((int)MathF.Floor(2400f / binHz), pitchMinBin, analysisBins - 1);
            float logMinPitch = MathF.Log2(100f);
            float logMaxPitch = MathF.Log2(2400f);
            float invLogPitchRange = 1f / (logMaxPitch - logMinPitch);

            for (int t = 0; t < numFrames; t++)
            {
                int row = t * analysisBins;
                float hSumSq = 0f;
                float pSumSq = 0f;
                float tSumSq = 0f;
                for (int b = 0; b < analysisBins; b++)
                {
                    float h = hpss.HarmonicMag[row + b];
                    float p = hpss.PercussiveMag[row + b];
                    float s = magSpec[row + b];
                    hSumSq += h * h;
                    pSumSq += p * p;
                    tSumSq += s * s;
                }
                harmonicEnergy[t] = MathF.Sqrt(hSumSq);
                percussiveEnergy[t] = MathF.Sqrt(pSumSq);
                totalEnergy[t] = MathF.Sqrt(tSumSq);

                // Melodic pitch contour from harmonic spectral centroid in [100..2400 Hz]
                float wSum = 0f;
                float fSum = 0f;
                for (int b = pitchMinBin; b <= pitchMaxBin; b++)
                {
                    float h = hpss.HarmonicMag[row + b];
                    float w = h * h;
                    wSum += w;
                    fSum += w * MathF.Log2(b * binHz);
                }

                if (wSum > 1e-6f)
                {
                    float meanLogHz = fSum / wSum;
                    pitchContour[t] = Math.Clamp((meanLogHz - logMinPitch) * invLogPitchRange, 0f, 1f);
                }
                else
                {
                    pitchContour[t] = 0.5f;
                }
            }

            // 4. 4-Band Adaptive Spectral-Flux Onset Detection
            float[] subFlux = ComputeBandFlux(hpss.PercussiveMag, numFrames, analysisBins, binHz, 20f, 140f);
            float[] snareFlux = ComputeBandFlux(hpss.PercussiveMag, numFrames, analysisBins, binHz, 140f, 2500f);
            float[] hatFlux = ComputeBandFlux(hpss.PercussiveMag, numFrames, analysisBins, binHz, 2500f, 12000f);
            float[] harmFlux = ComputeBandFlux(hpss.HarmonicMag, numFrames, analysisBins, binHz, 120f, 4000f);

            var allOnsets = new List<AudioOnset>(256);
            PickBandOnsets(subFlux, OnsetBand.SubKick, frameHopSec, fftSize, sampleRate, stereoPanCurve, pitchContour,
                minIntervalSec: 0.085f, stdMultiplier: 1.15f, floorRatio: 0.08f, allOnsets);
            PickBandOnsets(snareFlux, OnsetBand.SnareMid, frameHopSec, fftSize, sampleRate, stereoPanCurve, pitchContour,
                minIntervalSec: 0.085f, stdMultiplier: 1.20f, floorRatio: 0.08f, allOnsets);
            PickBandOnsets(hatFlux, OnsetBand.HiHatHigh, frameHopSec, fftSize, sampleRate, stereoPanCurve, pitchContour,
                minIntervalSec: 0.060f, stdMultiplier: 1.15f, floorRatio: 0.07f, allOnsets);
            PickBandOnsets(harmFlux, OnsetBand.HarmonicStab, frameHopSec, fftSize, sampleRate, stereoPanCurve, pitchContour,
                minIntervalSec: 0.110f, stdMultiplier: 1.25f, floorRatio: 0.09f, allOnsets);

            allOnsets.Sort((a, b) =>
            {
                int cmp = a.TimeSec.CompareTo(b.TimeSec);
                return cmp != 0 ? cmp : a.Band.CompareTo(b.Band);
            });

            // 5. Autocorrelation Tempo & Beat Grid (70-180 BPM)
            (float tempoBpm, float[] beatTimesSec) = EstimateTempoAndBeats(
                subFlux, snareFlux, hatFlux, numFrames, frameHopSec, durationSec);

            // 6. Buildup -> Breath -> Drop Detector
            BuildupDropEvent[] buildupDrops = DetectBuildupDrops(totalEnergy, percussiveEnergy, frameHopSec);

            // 7. Pooled ~4 Hz Chroma + MFCC SSM, Foote Checkerboard Novelty & Recurring MotifId Clustering
            SongSection[] sections = SegmentAndClusterSections(
                magSpec, hpss.HarmonicMag, harmonicEnergy, totalEnergy,
                numFrames, analysisBins, sampleRate, fftSize, frameHopSec, durationSec, buildupDrops);

            return new AudioAnalysisResult(
                sampleRate,
                durationSec,
                frameHopSec,
                tempoBpm,
                beatTimesSec,
                allOnsets.ToArray(),
                harmonicEnergy,
                percussiveEnergy,
                totalEnergy,
                stereoPanCurve,
                pitchContour,
                sections,
                buildupDrops);
        }

        private static float[] ComputeBandFlux(
            float[] spec,
            int numFrames,
            int numBins,
            float binHz,
            float minHz,
            float maxHz)
        {
            int bStart = Math.Clamp((int)MathF.Floor(minHz / binHz), 1, numBins - 1);
            int bEnd = Math.Clamp((int)MathF.Ceiling(maxHz / binHz), bStart, numBins - 1);
            var flux = new float[numFrames];

            for (int t = 1; t < numFrames; t++)
            {
                int curRow = t * numBins;
                int prevRow = (t - 1) * numBins;
                float sum = 0f;
                for (int b = bStart; b <= bEnd; b++)
                {
                    float diff = spec[curRow + b] - spec[prevRow + b];
                    if (diff > 0f)
                    {
                        sum += diff;
                    }
                }
                flux[t] = sum;
            }
            return flux;
        }

        private static void PickBandOnsets(
            float[] flux,
            OnsetBand band,
            float frameHopSec,
            int fftSize,
            int sampleRate,
            float[] stereoPanCurve,
            float[] pitchContour,
            float minIntervalSec,
            float stdMultiplier,
            float floorRatio,
            List<AudioOnset> output)
        {
            int n = flux.Length;
            if (n < 3)
            {
                return;
            }

            float maxFlux = 0f;
            for (int i = 0; i < n; i++)
            {
                if (flux[i] > maxFlux) maxFlux = flux[i];
            }
            if (maxFlux < 1e-4f)
            {
                return;
            }

            int halfWin = Math.Max(4, (int)MathF.Round(0.25f / frameHopSec));
            int minFrameGap = Math.Max(1, (int)MathF.Round(minIntervalSec / frameHopSec));
            float absFloor = maxFlux * floorRatio;
            float centerOffsetSec = (0.5f * fftSize) / sampleRate;

            int lastPickedFrame = -minFrameGap - 1;
            for (int t = 1; t < n - 1; t++)
            {
                float cur = flux[t];
                if (cur < absFloor)
                {
                    continue;
                }
                if (cur < flux[t - 1] || cur <= flux[t + 1])
                {
                    continue;
                }
                if (t - lastPickedFrame < minFrameGap)
                {
                    continue;
                }

                int wStart = Math.Max(0, t - halfWin);
                int wEnd = Math.Min(n - 1, t + halfWin);
                int count = wEnd - wStart + 1;
                float mean = 0f;
                for (int i = wStart; i <= wEnd; i++)
                {
                    mean += flux[i];
                }
                mean /= count;

                float varSum = 0f;
                for (int i = wStart; i <= wEnd; i++)
                {
                    float d = flux[i] - mean;
                    varSum += d * d;
                }
                float std = MathF.Sqrt(varSum / count);
                float threshold = MathF.Max(absFloor, mean + stdMultiplier * std);

                if (cur > threshold)
                {
                    // Parabolic peak refinement
                    float prev = flux[t - 1];
                    float next = flux[t + 1];
                    float denom = prev - 2f * cur + next;
                    float frac = MathF.Abs(denom) > 1e-6f ? Math.Clamp(0.5f * (prev - next) / denom, -0.5f, 0.5f) : 0f;
                    float timeSec = MathF.Max(0f, (t + frac) * frameHopSec + centerOffsetSec);
                    float strength = Math.Clamp(cur / maxFlux, 0f, 1f);

                    output.Add(new AudioOnset(
                        timeSec,
                        band,
                        strength,
                        stereoPanCurve[t],
                        pitchContour[t]));
                    lastPickedFrame = t;
                }
            }
        }

        private static (float TempoBpm, float[] BeatTimesSec) EstimateTempoAndBeats(
            float[] subFlux,
            float[] snareFlux,
            float[] hatFlux,
            int numFrames,
            float frameHopSec,
            float durationSec)
        {
            if (numFrames < 16 || durationSec < 1.0f)
            {
                return (120f, Array.Empty<float>());
            }

            float maxSub = MaxVal(subFlux) + 1e-6f;
            float maxSnare = MaxVal(snareFlux) + 1e-6f;
            float maxHat = MaxVal(hatFlux) + 1e-6f;

            var nov = new float[numFrames];
            float novMean = 0f;
            for (int t = 0; t < numFrames; t++)
            {
                float v = (subFlux[t] / maxSub) + 0.65f * (snareFlux[t] / maxSnare) + 0.25f * (hatFlux[t] / maxHat);
                nov[t] = v;
                novMean += v;
            }
            novMean /= numFrames;
            if (novMean < 1e-5f)
            {
                return (120f, Array.Empty<float>());
            }

            // Autocorrelation over lags covering 70..180 BPM
            int minLag = Math.Max(4, (int)MathF.Floor((60f / 180f) / frameHopSec));
            int maxLag = Math.Min(numFrames / 2, (int)MathF.Ceiling((60f / 70f) / frameHopSec));
            if (maxLag <= minLag)
            {
                return (120f, Array.Empty<float>());
            }

            var acf = new float[maxLag + 1];
            int bestLag = minLag;
            float bestScore = -1f;

            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double sum = 0.0;
                int limit = numFrames - lag;
                for (int t = 0; t < limit; t++)
                {
                    sum += nov[t] * nov[t + lag];
                }
                float raw = (float)(sum / Math.Max(1, limit));
                float bpm = 60f / (lag * frameHopSec);
                // Gentle Gaussian prior centered at 120 BPM to resolve octave ambiguity
                float z = (bpm - 120f) / 48f;
                float prior = MathF.Exp(-0.5f * z * z);
                float score = raw * (0.7f + 0.3f * prior);
                acf[lag] = score;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestLag = lag;
                }
            }

            float refinedLag = bestLag;
            if (bestLag > minLag && bestLag < maxLag)
            {
                float prev = acf[bestLag - 1];
                float cur = acf[bestLag];
                float next = acf[bestLag + 1];
                float denom = prev - 2f * cur + next;
                if (MathF.Abs(denom) > 1e-7f)
                {
                    refinedLag += Math.Clamp(0.5f * (prev - next) / denom, -0.5f, 0.5f);
                }
            }

            float beatPeriodSec = refinedLag * frameHopSec;
            float tempoBpm = Math.Clamp(60f / beatPeriodSec, 70f, 180f);
            beatPeriodSec = 60f / tempoBpm;

            // Phase alignment: choose starting offset maximizing novelty on beat grid
            int periodFrames = Math.Max(1, (int)MathF.Round(beatPeriodSec / frameHopSec));
            int bestPhase = 0;
            float bestPhaseScore = -1f;
            for (int p = 0; p < periodFrames && p < numFrames; p++)
            {
                float score = 0f;
                for (int t = p; t < numFrames; t += periodFrames)
                {
                    score += nov[t];
                }
                if (score > bestPhaseScore)
                {
                    bestPhaseScore = score;
                    bestPhase = p;
                }
            }

            float phaseSec = bestPhase * frameHopSec;
            var beats = new List<float>((int)(durationSec / beatPeriodSec) + 2);
            for (float bt = phaseSec; bt < durationSec; bt += beatPeriodSec)
            {
                beats.Add(bt);
            }

            return (tempoBpm, beats.ToArray());
        }

        private static BuildupDropEvent[] DetectBuildupDrops(
            float[] totalEnergy,
            float[] percussiveEnergy,
            float frameHopSec)
        {
            int n = totalEnergy.Length;
            if (n < 32)
            {
                return Array.Empty<BuildupDropEvent>();
            }

            // Smooth energy with ~0.22s box filter
            int smoothHalf = Math.Max(2, (int)MathF.Round(0.11f / frameHopSec));
            var smooth = new float[n];
            float peakEnergy = 0f;
            for (int t = 0; t < n; t++)
            {
                int a = Math.Max(0, t - smoothHalf);
                int b = Math.Min(n - 1, t + smoothHalf);
                float sum = 0f;
                for (int i = a; i <= b; i++) sum += totalEnergy[i];
                float avg = sum / (b - a + 1);
                smooth[t] = avg;
                if (avg > peakEnergy) peakEnergy = avg;
            }

            if (peakEnergy < 1e-5f)
            {
                return Array.Empty<BuildupDropEvent>();
            }

            int postFrames = Math.Max(4, (int)MathF.Round(0.85f / frameHopSec));
            int breathMinLookback = Math.Max(3, (int)MathF.Round(0.18f / frameHopSec));
            int breathMaxLookback = Math.Max(breathMinLookback + 2, (int)MathF.Round(1.40f / frameHopSec));
            int buildupLookback = Math.Max(12, (int)MathF.Round(3.50f / frameHopSec));
            int minDropGapFrames = Math.Max(16, (int)MathF.Round(4.0f / frameHopSec));

            var candidates = new List<(int DropFrame, int BreathStartFrame, int BuildupStartFrame, float Intensity)>();

            for (int t = breathMaxLookback + 4; t < n - postFrames; t++)
            {
                // Post-drop sustained high energy
                float postAvg = RangeMean(smooth, t, t + postFrames);
                if (postAvg < 0.45f * peakEnergy)
                {
                    continue;
                }

                // Require sharp upward onset right at t
                float preImmediate = RangeMean(smooth, Math.Max(0, t - breathMinLookback), Math.Max(0, t - 1));
                if (postAvg < preImmediate * 1.55f)
                {
                    continue;
                }

                // Locate the Breath dip immediately preceding t
                int searchA = Math.Max(0, t - breathMaxLookback);
                int searchB = Math.Max(searchA, t - 2);
                int minIdx = searchA;
                float minVal = smooth[searchA];
                for (int i = searchA + 1; i <= searchB; i++)
                {
                    if (smooth[i] < minVal)
                    {
                        minVal = smooth[i];
                        minIdx = i;
                    }
                }

                if (minVal > 0.45f * postAvg)
                {
                    continue;
                }

                // Expand BreathStart backward while still inside the low-energy trough
                float breathCeil = MathF.Max(minVal * 1.5f, 0.42f * postAvg);
                int breathStart = minIdx;
                while (breathStart > searchA && smooth[breathStart - 1] <= breathCeil)
                {
                    breathStart--;
                }

                // Check for a preceding Buildup with real energy before the Breath
                int buildupStart = Math.Max(0, breathStart - buildupLookback);
                if (breathStart - buildupStart < 8)
                {
                    continue;
                }
                float buildupMean = RangeMean(smooth, buildupStart, breathStart - 1);
                float buildupPerc = RangeMean(percussiveEnergy, buildupStart, breathStart - 1);
                if (buildupMean < minVal * 1.25f && buildupPerc < 1e-4f)
                {
                    continue;
                }

                // Snap DropFrame to the exact leading edge where raw energy surges out of the Breath trough
                float edgeThreshold = minVal + 0.45f * (postAvg - minVal);
                int dropEdge = t;
                for (int e = minIdx + 1; e <= t; e++)
                {
                    if (totalEnergy[e] >= edgeThreshold)
                    {
                        dropEdge = e;
                        break;
                    }
                }

                float contrast = Math.Clamp((postAvg - minVal) / (peakEnergy + 1e-6f), 0f, 1f);
                candidates.Add((dropEdge, breathStart, buildupStart, contrast));
            }

            if (candidates.Count == 0)
            {
                return Array.Empty<BuildupDropEvent>();
            }

            // Non-maximum suppression within minDropGapFrames
            var selected = new List<BuildupDropEvent>();
            int idx = 0;
            while (idx < candidates.Count)
            {
                int clusterStart = candidates[idx].DropFrame;
                var best = candidates[idx];
                idx++;
                while (idx < candidates.Count && candidates[idx].DropFrame - clusterStart < minDropGapFrames)
                {
                    if (candidates[idx].Intensity > best.Intensity)
                    {
                        best = candidates[idx];
                    }
                    idx++;
                }

                float buildupStartSec = best.BuildupStartFrame * frameHopSec;
                float breathStartSec = best.BreathStartFrame * frameHopSec;
                float dropTimeSec = best.DropFrame * frameHopSec;
                if (breathStartSec < dropTimeSec - 0.08f && buildupStartSec < breathStartSec)
                {
                    selected.Add(new BuildupDropEvent(buildupStartSec, breathStartSec, dropTimeSec, best.Intensity));
                }
            }

            return selected.ToArray();
        }

        private static SongSection[] SegmentAndClusterSections(
            float[] magSpec,
            float[] harmonicMag,
            float[] harmonicEnergy,
            float[] totalEnergy,
            int numFrames,
            int numBins,
            int sampleRate,
            int fftSize,
            float frameHopSec,
            float durationSec,
            BuildupDropEvent[] buildupDrops)
        {
            if (numFrames < 8 || durationSec < 2.0f)
            {
                return new[]
                {
                    new SongSection(0, 0f, durationSec, SongSectionKind.Chorus, 0, RangeMean(totalEnergy, 0, numFrames - 1), 0.5f)
                };
            }

            // Pool STFT frames into ~4 Hz super-frames
            int poolStep = Math.Max(1, (int)MathF.Round(0.25f / frameHopSec));
            int numPooled = Math.Max(1, (numFrames + poolStep - 1) / poolStep);
            float poolHopSec = poolStep * frameHopSec;

            var melBank = new FftDsp.MelFilterbank(sampleRate, fftSize, numBins);
            var chromaProj = new FftDsp.ChromaProjector(sampleRate, fftSize, numBins);

            var chromaFeats = new float[numPooled * FftDsp.ChromaBins];
            var mfccFeats = new float[numPooled * 12]; // C1..C12 (skip C0 loudness)

            var avgMag = new float[numBins];
            var avgHarm = new float[numBins];
            Span<float> logMel = stackalloc float[FftDsp.DefaultMelBands];
            Span<float> mfccFull = stackalloc float[FftDsp.DefaultMfccCount];
            Span<float> chromaVec = stackalloc float[FftDsp.ChromaBins];

            for (int p = 0; p < numPooled; p++)
            {
                int fStart = p * poolStep;
                int fEnd = Math.Min(numFrames, fStart + poolStep);
                int count = fEnd - fStart;
                float invCount = 1f / count;

                Array.Clear(avgMag, 0, numBins);
                Array.Clear(avgHarm, 0, numBins);
                for (int t = fStart; t < fEnd; t++)
                {
                    int row = t * numBins;
                    for (int b = 0; b < numBins; b++)
                    {
                        avgMag[b] += magSpec[row + b];
                        avgHarm[b] += harmonicMag[row + b];
                    }
                }
                for (int b = 0; b < numBins; b++)
                {
                    avgMag[b] *= invCount;
                    avgHarm[b] *= invCount;
                }

                chromaProj.ComputeChroma(avgHarm, chromaVec);
                melBank.ComputeMfcc(avgMag, logMel, mfccFull);

                int cRow = p * FftDsp.ChromaBins;
                for (int c = 0; c < FftDsp.ChromaBins; c++)
                {
                    chromaFeats[cRow + c] = chromaVec[c];
                }

                int mRow = p * 12;
                for (int m = 0; m < 12; m++)
                {
                    mfccFeats[mRow + m] = mfccFull[m + 1];
                }
            }

            // Standardize MFCC C1..C12 across track and build L2-normalized 24D combined features
            var mfccMean = new float[12];
            var mfccStd = new float[12];
            for (int m = 0; m < 12; m++)
            {
                float sum = 0f;
                for (int p = 0; p < numPooled; p++) sum += mfccFeats[p * 12 + m];
                float mean = sum / numPooled;
                mfccMean[m] = mean;

                float vSum = 0f;
                for (int p = 0; p < numPooled; p++)
                {
                    float d = mfccFeats[p * 12 + m] - mean;
                    vSum += d * d;
                }
                mfccStd[m] = MathF.Sqrt(vSum / numPooled) + 1e-4f;
            }

            const int featDim = 24;
            var features = new float[numPooled * featDim];
            Span<float> mStd = stackalloc float[12];
            for (int p = 0; p < numPooled; p++)
            {
                int fRow = p * featDim;
                int cRow = p * 12;
                int mRow = p * 12;

                float mNormSq = 0f;
                for (int m = 0; m < 12; m++)
                {
                    float v = (mfccFeats[mRow + m] - mfccMean[m]) / mfccStd[m];
                    mStd[m] = v;
                    mNormSq += v * v;
                }
                float invMNorm = mNormSq > 1e-8f ? 1f / MathF.Sqrt(mNormSq) : 0f;

                float totalNormSq = 0f;
                for (int c = 0; c < 12; c++)
                {
                    float v = chromaFeats[cRow + c] * 0.72f;
                    features[fRow + c] = v;
                    totalNormSq += v * v;
                }
                for (int m = 0; m < 12; m++)
                {
                    float v = mStd[m] * invMNorm * 0.28f;
                    features[fRow + 12 + m] = v;
                    totalNormSq += v * v;
                }
                if (totalNormSq > 1e-10f)
                {
                    float invTot = 1f / MathF.Sqrt(totalNormSq);
                    for (int d = 0; d < featDim; d++)
                    {
                        features[fRow + d] *= invTot;
                    }
                }
            }

            // Band-diagonal Foote checkerboard novelty on cosine SSM (half-width L)
            int halfKernel = Math.Clamp((int)MathF.Round(3.0f / poolHopSec), 4, 12);
            if (halfKernel * 2 + 2 >= numPooled)
            {
                halfKernel = Math.Max(2, numPooled / 4);
            }

            var novelty = new float[numPooled];
            float sigma = halfKernel * 0.5f;
            float invTwoSigmaSq = 1f / (2f * sigma * sigma);

            for (int i = halfKernel; i < numPooled - halfKernel; i++)
            {
                float acc = 0f;
                float weightSum = 0f;
                for (int u = -halfKernel; u <= halfKernel; u++)
                {
                    if (u == 0) continue;
                    int idxA = i + u;
                    int rowA = idxA * featDim;
                    for (int v = -halfKernel; v <= halfKernel; v++)
                    {
                        if (v == 0) continue;
                        int idxB = i + v;
                        int rowB = idxB * featDim;
                        float dot = 0f;
                        for (int d = 0; d < featDim; d++)
                        {
                            dot += features[rowA + d] * features[rowB + d];
                        }
                        float g = MathF.Exp(-(u * u + v * v) * invTwoSigmaSq);
                        float sign = (u * v > 0) ? 1f : -1f;
                        acc += sign * g * dot;
                        weightSum += g;
                    }
                }
                novelty[i] = weightSum > 1e-6f ? MathF.Max(0f, acc / weightSum) : 0f;
            }

            // Pick structural boundaries from Foote novelty + snap/anchor around detected drops
            float minSectionSec = durationSec < 60f ? 3.2f : 6.0f;
            int minGapPooled = Math.Max(3, (int)MathF.Round(minSectionSec / poolHopSec));

            float novMean = 0f;
            float novMax = 0f;
            for (int i = 0; i < numPooled; i++)
            {
                novMean += novelty[i];
                if (novelty[i] > novMax) novMax = novelty[i];
            }
            novMean /= numPooled;
            float novThreshold = MathF.Max(novMean * 1.15f, novMax * 0.22f);

            var boundarySecs = new List<float> { 0f };
            int lastB = 0;
            for (int i = halfKernel; i < numPooled - halfKernel; i++)
            {
                if (i - lastB < minGapPooled) continue;
                float cur = novelty[i];
                if (cur >= novThreshold && cur >= novelty[i - 1] && cur > novelty[i + 1])
                {
                    float sec = i * poolHopSec;
                    if (sec >= minSectionSec && durationSec - sec >= minSectionSec * 0.8f)
                    {
                        boundarySecs.Add(sec);
                        lastB = i;
                    }
                }
            }

            // Anchor detected Drop times and Buildup starts if not already near a boundary
            foreach (var drop in buildupDrops)
            {
                TryAddAnchorBoundary(boundarySecs, drop.DropTimeSec, minDistSec: 1.5f, durationSec);
                TryAddAnchorBoundary(boundarySecs, drop.BuildupStartSec, minDistSec: 2.0f, durationSec);
            }

            boundarySecs.Add(durationSec);
            boundarySecs.Sort();

            // Merge tiny sliver sections (< 2.2s)
            var mergedBounds = new List<float> { boundarySecs[0] };
            for (int i = 1; i < boundarySecs.Count; i++)
            {
                if (i == boundarySecs.Count - 1)
                {
                    mergedBounds.Add(boundarySecs[i]);
                }
                else if (boundarySecs[i] - mergedBounds[^1] >= 2.2f && durationSec - boundarySecs[i] >= 2.2f)
                {
                    mergedBounds.Add(boundarySecs[i]);
                }
            }

            int sectionCount = mergedBounds.Count - 1;
            var secChroma = new float[sectionCount][];
            var secMfcc = new float[sectionCount][];
            var secEnergy = new float[sectionCount];
            var secHarmRatio = new float[sectionCount];
            float trackMeanEnergy = RangeMean(totalEnergy, 0, numFrames - 1) + 1e-6f;
            float trackMaxSecEnergy = 1e-6f;

            for (int s = 0; s < sectionCount; s++)
            {
                float sStart = mergedBounds[s];
                float sEnd = mergedBounds[s + 1];
                int f0 = Math.Clamp((int)(sStart / frameHopSec), 0, numFrames - 1);
                int f1 = Math.Clamp((int)(sEnd / frameHopSec), f0, numFrames - 1);

                float eMean = RangeMean(totalEnergy, f0, f1);
                float hMean = RangeMean(harmonicEnergy, f0, f1);
                secEnergy[s] = eMean;
                secHarmRatio[s] = Math.Clamp(hMean / (eMean + 1e-6f), 0f, 1f);
                if (eMean > trackMaxSecEnergy) trackMaxSecEnergy = eMean;

                int p0 = Math.Clamp((int)(sStart / poolHopSec), 0, numPooled - 1);
                int p1 = Math.Clamp((int)(sEnd / poolHopSec), p0, numPooled - 1);
                var cMean = new float[12];
                var mMean = new float[12];
                int pCount = p1 - p0 + 1;
                for (int p = p0; p <= p1; p++)
                {
                    for (int k = 0; k < 12; k++)
                    {
                        cMean[k] += chromaFeats[p * 12 + k];
                        mMean[k] += (mfccFeats[p * 12 + k] - mfccMean[k]) / mfccStd[k];
                    }
                }
                NormalizeInPlace(cMean);
                NormalizeInPlace(mMean);
                secChroma[s] = cMean;
                secMfcc[s] = mMean;
            }

            // Recurring MotifId clustering via cosine similarity of section Chroma + MFCC
            var motifChromaProtos = new List<float[]>();
            var motifMfccProtos = new List<float[]>();
            var motifIds = new int[sectionCount];

            for (int s = 0; s < sectionCount; s++)
            {
                int bestMotif = -1;
                float bestSim = -1f;
                for (int m = 0; m < motifChromaProtos.Count; m++)
                {
                    float cSim = Dot(secChroma[s], motifChromaProtos[m]);
                    float mSim = Dot(secMfcc[s], motifMfccProtos[m]);
                    float combined = 0.72f * cSim + 0.28f * mSim;
                    if (combined > bestSim)
                    {
                        bestSim = combined;
                        bestMotif = m;
                    }
                }

                if (bestMotif >= 0 && bestSim >= 0.80f)
                {
                    motifIds[s] = bestMotif;
                }
                else
                {
                    int newId = motifChromaProtos.Count;
                    motifChromaProtos.Add(secChroma[s]);
                    motifMfccProtos.Add(secMfcc[s]);
                    motifIds[s] = newId;
                }
            }

            // Classify SongSectionKind
            var sections = new SongSection[sectionCount];
            for (int s = 0; s < sectionCount; s++)
            {
                float sStart = mergedBounds[s];
                float sEnd = mergedBounds[s + 1];
                float relEnergy = secEnergy[s] / trackMaxSecEnergy;

                SongSectionKind kind = ClassifySection(
                    s, sectionCount, sStart, sEnd, relEnergy, secHarmRatio[s],
                    secEnergy[s] / trackMeanEnergy, buildupDrops);

                sections[s] = new SongSection(
                    s, sStart, sEnd, kind, motifIds[s], secEnergy[s], secHarmRatio[s]);
            }

            return sections;
        }

        private static SongSectionKind ClassifySection(
            int index,
            int totalSections,
            float startSec,
            float endSec,
            float relEnergy,
            float harmRatio,
            float energyOverMean,
            BuildupDropEvent[] buildupDrops)
        {
            // Check if this section is a Buildup preceding a Drop
            for (int i = 0; i < buildupDrops.Length; i++)
            {
                var bd = buildupDrops[i];
                if (startSec <= bd.BreathStartSec && endSec >= bd.BuildupStartSec + 1.0f && endSec <= bd.DropTimeSec + 0.6f)
                {
                    return SongSectionKind.Buildup;
                }
            }

            if (index == totalSections - 1 && relEnergy >= 0.72f)
            {
                return SongSectionKind.Finale;
            }

            if (index == 0 && relEnergy < 0.72f)
            {
                return SongSectionKind.Intro;
            }

            // Check if this section begins right at a Drop
            for (int i = 0; i < buildupDrops.Length; i++)
            {
                if (MathF.Abs(startSec - buildupDrops[i].DropTimeSec) <= 0.75f)
                {
                    return index == totalSections - 1 ? SongSectionKind.Finale : SongSectionKind.Chorus;
                }
            }

            if (relEnergy >= 0.78f || energyOverMean >= 1.15f)
            {
                return SongSectionKind.Chorus;
            }

            if (index > 0 && index < totalSections - 1 && (relEnergy < 0.62f || harmRatio > 0.70f))
            {
                return SongSectionKind.Bridge;
            }

            return SongSectionKind.Verse;
        }

        private static void TryAddAnchorBoundary(List<float> bounds, float candidateSec, float minDistSec, float durationSec)
        {
            if (candidateSec < 2.0f || durationSec - candidateSec < 2.0f)
            {
                return;
            }
            for (int i = 0; i < bounds.Count; i++)
            {
                if (MathF.Abs(bounds[i] - candidateSec) < minDistSec)
                {
                    // Snap existing boundary closer to the exact musical event
                    if (bounds[i] > 0f && bounds[i] < durationSec)
                    {
                        bounds[i] = candidateSec;
                    }
                    return;
                }
            }
            bounds.Add(candidateSec);
        }

        private static float RangeMean(float[] arr, int start, int end)
        {
            if (arr.Length == 0 || end < start) return 0f;
            int a = Math.Clamp(start, 0, arr.Length - 1);
            int b = Math.Clamp(end, a, arr.Length - 1);
            float sum = 0f;
            for (int i = a; i <= b; i++) sum += arr[i];
            return sum / (b - a + 1);
        }

        private static float MaxVal(float[] arr)
        {
            float m = 0f;
            for (int i = 0; i < arr.Length; i++)
            {
                if (arr[i] > m) m = arr[i];
            }
            return m;
        }

        private static void NormalizeInPlace(float[] vec)
        {
            float sumSq = 0f;
            for (int i = 0; i < vec.Length; i++) sumSq += vec[i] * vec[i];
            if (sumSq > 1e-12f)
            {
                float inv = 1f / MathF.Sqrt(sumSq);
                for (int i = 0; i < vec.Length; i++) vec[i] *= inv;
            }
        }

        private static float Dot(float[] a, float[] b)
        {
            float sum = 0f;
            for (int i = 0; i < a.Length; i++) sum += a[i] * b[i];
            return sum;
        }
    }
}
