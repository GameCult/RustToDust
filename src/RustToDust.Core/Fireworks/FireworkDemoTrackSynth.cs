using System;

namespace RustToDust.Core.Fireworks
{
    public readonly record struct StereoPcmBuffer(
        int SampleRate,
        float[] Left,
        float[] Right,
        float DurationSec);

    /// <summary>
    /// Pure-C# deterministic ~36 s 44.1 kHz stereo procedural celebratory New Year's Eve demo track:
    /// 120 BPM (0.5 s/beat, 18 bars = 36.0 s):
    /// Intro (0-4s) -> Verse (4-10s) -> Buildup 1 (10-13.5s) -> Breath 1 (13.5-14s) ->
    /// Chorus Drop 1 [Motif B] (14-20s) -> Bridge (20-24s) -> Finale Buildup (24-27.5s) ->
    /// Breath 2 (27.5-28s) -> Grand Finale Drop [Motif B reprise] (28-36s).
    /// </summary>
    public static class FireworkDemoTrackSynth
    {
        public const int DefaultSampleRate = 44100;
        public const float DefaultDurationSec = 36.0f;
        public const float DemoTempoBpm = 120.0f;

        private const float TwoPi = 2f * MathF.PI;

        // Chord roots & triads in Hz (C4=261.63, D4=293.66, E4=329.63, F4=349.23, G4=392.00, A4=440.00, B4=493.88)
        private static readonly float[][] VerseChords =
        {
            new[] { 261.63f, 329.63f, 392.00f }, // C maj
            new[] { 196.00f, 246.94f, 293.66f }, // G maj
            new[] { 220.00f, 261.63f, 329.63f }, // A min
            new[] { 174.61f, 220.00f, 261.63f }  // F maj
        };

        private static readonly float[][] ChorusChords =
        {
            new[] { 349.23f, 440.00f, 523.25f }, // F maj
            new[] { 392.00f, 493.88f, 587.33f }, // G maj
            new[] { 329.63f, 392.00f, 493.88f }, // E min
            new[] { 261.63f, 329.63f, 392.00f }  // C maj
        };

        private static readonly float[][] BridgeChords =
        {
            new[] { 293.66f, 349.23f, 440.00f }, // D min
            new[] { 220.00f, 261.63f, 329.63f }, // A min
            new[] { 246.94f, 311.13f, 369.99f }, // B maj (contrasting harmonic color)
            new[] { 220.00f, 261.63f, 329.63f }  // A min
        };

        public static StereoPcmBuffer SynthesizeDemoTrack(int sampleRate = DefaultSampleRate)
        {
            if (sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleRate));
            }

            int totalSamples = (int)MathF.Round(DefaultDurationSec * sampleRate);
            var left = new float[totalSamples];
            var right = new float[totalSamples];

            // 1. Intro (0.0 - 4.0 s): warm pad + panning bell arpeggio + gentle kicks
            AddPadSection(left, right, sampleRate, 0.0f, 4.0f, VerseChords, amp: 0.22f, panSpeedHz: 0.25f);
            AddArpeggio(left, right, sampleRate, 0.0f, 4.0f, VerseChords, stepSec: 0.50f, amp: 0.20f, octaveMul: 2f, panSwing: 0.85f);
            AddKickPattern(left, right, sampleRate, 0.5f, 4.0f, intervalSec: 1.0f, amp: 0.32f);

            // 2. Verse (4.0 - 10.0 s): Motif A - full rhythm + melody + stereo swings
            AddPadSection(left, right, sampleRate, 4.0f, 10.0f, VerseChords, amp: 0.24f, panSpeedHz: 0.35f);
            AddArpeggio(left, right, sampleRate, 4.0f, 10.0f, VerseChords, stepSec: 0.25f, amp: 0.22f, octaveMul: 2f, panSwing: 0.80f);
            AddKickPattern(left, right, sampleRate, 4.0f, 10.0f, intervalSec: 0.50f, amp: 0.55f);
            AddSnarePattern(left, right, sampleRate, 4.5f, 10.0f, intervalSec: 1.00f, amp: 0.42f);
            AddHiHatPattern(left, right, sampleRate, 4.25f, 10.0f, intervalSec: 0.50f, amp: 0.22f, panSwing: 0.75f);

            // 3. Buildup 1 (10.0 - 13.5 s): accelerating snare roll + rising pitch sweep
            AddRiser(left, right, sampleRate, 10.0f, 13.5f, startHz: 180f, endHz: 1200f, amp: 0.30f);
            AddSnarePattern(left, right, sampleRate, 10.0f, 12.0f, intervalSec: 0.50f, amp: 0.44f);
            AddSnarePattern(left, right, sampleRate, 12.0f, 13.0f, intervalSec: 0.25f, amp: 0.52f);
            AddSnarePattern(left, right, sampleRate, 13.0f, 13.48f, intervalSec: 0.125f, amp: 0.60f);
            AddKickPattern(left, right, sampleRate, 10.0f, 13.2f, intervalSec: 0.50f, amp: 0.45f);
            // Breath 1 (13.5 - 14.0 s): intentionally quiet sky-clearing pause!

            // 4. Chorus Drop 1 (14.0 - 20.0 s): Motif B - massive high-energy celebratory drop
            AddPadSection(left, right, sampleRate, 14.0f, 20.0f, ChorusChords, amp: 0.36f, panSpeedHz: 0.50f);
            AddBrassStabs(left, right, sampleRate, 14.0f, 20.0f, ChorusChords, intervalSec: 1.00f, amp: 0.42f, panSwing: 0.90f);
            AddArpeggio(left, right, sampleRate, 14.0f, 20.0f, ChorusChords, stepSec: 0.25f, amp: 0.26f, octaveMul: 2f, panSwing: 0.92f);
            AddKickPattern(left, right, sampleRate, 14.0f, 20.0f, intervalSec: 0.50f, amp: 0.82f);
            AddSnarePattern(left, right, sampleRate, 14.5f, 20.0f, intervalSec: 1.00f, amp: 0.62f);
            AddHiHatPattern(left, right, sampleRate, 14.25f, 20.0f, intervalSec: 0.25f, amp: 0.30f, panSwing: 0.85f);

            // 5. Bridge (20.0 - 24.0 s): Motif C - contrasting atmospheric harmonic breakdown
            AddPadSection(left, right, sampleRate, 20.0f, 24.0f, BridgeChords, amp: 0.25f, panSpeedHz: 0.20f);
            AddArpeggio(left, right, sampleRate, 20.0f, 24.0f, BridgeChords, stepSec: 0.50f, amp: 0.22f, octaveMul: 1.5f, panSwing: 0.95f);
            AddKickPattern(left, right, sampleRate, 20.0f, 24.0f, intervalSec: 1.00f, amp: 0.30f);

            // 6. Finale Buildup (24.0 - 27.5 s): rising snare roll + pitch sweep + brass hits
            AddRiser(left, right, sampleRate, 24.0f, 27.5f, startHz: 220f, endHz: 1560f, amp: 0.34f);
            AddSnarePattern(left, right, sampleRate, 24.0f, 26.0f, intervalSec: 0.50f, amp: 0.48f);
            AddSnarePattern(left, right, sampleRate, 26.0f, 27.0f, intervalSec: 0.25f, amp: 0.56f);
            AddSnarePattern(left, right, sampleRate, 27.0f, 27.48f, intervalSec: 0.125f, amp: 0.64f);
            AddKickPattern(left, right, sampleRate, 24.0f, 27.2f, intervalSec: 0.50f, amp: 0.48f);
            // Breath 2 (27.5 - 28.0 s): dramatic half-second pause before Grand Finale!

            // 7. Grand Finale Drop (28.0 - 36.0 s): Motif B reprise at peak celebratory intensity
            AddPadSection(left, right, sampleRate, 28.0f, 35.8f, ChorusChords, amp: 0.40f, panSpeedHz: 0.55f);
            AddBrassStabs(left, right, sampleRate, 28.0f, 35.5f, ChorusChords, intervalSec: 1.00f, amp: 0.46f, panSwing: 0.95f);
            AddArpeggio(left, right, sampleRate, 28.0f, 35.0f, ChorusChords, stepSec: 0.25f, amp: 0.28f, octaveMul: 2f, panSwing: 0.95f);
            AddKickPattern(left, right, sampleRate, 28.0f, 35.0f, intervalSec: 0.50f, amp: 0.88f);
            AddSnarePattern(left, right, sampleRate, 28.5f, 35.0f, intervalSec: 1.00f, amp: 0.66f);
            AddHiHatPattern(left, right, sampleRate, 28.25f, 35.0f, intervalSec: 0.25f, amp: 0.34f, panSwing: 0.90f);

            // Soft-clip master bus + short fade-out at end
            int fadeSamples = Math.Min(totalSamples, (int)(0.4f * sampleRate));
            for (int i = 0; i < totalSamples; i++)
            {
                float fade = 1f;
                int remain = totalSamples - 1 - i;
                if (remain < fadeSamples)
                {
                    fade = (float)remain / fadeSamples;
                }
                left[i] = MathF.Tanh(left[i] * 0.92f) * fade;
                right[i] = MathF.Tanh(right[i] * 0.92f) * fade;
            }

            return new StereoPcmBuffer(sampleRate, left, right, DefaultDurationSec);
        }

        private static void AddPadSection(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float[][] chords, float amp, float panSpeedHz)
        {
            int s0 = Math.Clamp((int)(startSec * sr), 0, left.Length);
            int s1 = Math.Clamp((int)(endSec * sr), s0, left.Length);
            float invSr = 1f / sr;
            float chordDur = 1.5f;

            for (int i = s0; i < s1; i++)
            {
                float t = i * invSr;
                float local = t - startSec;
                int cIdx = ((int)(local / chordDur)) % chords.Length;
                float[] triad = chords[cIdx];

                float env = 1f;
                if (local < 0.08f) env = local / 0.08f;
                else if (endSec - t < 0.12f) env = (endSec - t) / 0.12f;

                float sample = 0f;
                for (int n = 0; n < triad.Length; n++)
                {
                    float f = triad[n];
                    sample += MathF.Sin(TwoPi * f * t) * 0.45f
                            + MathF.Sin(TwoPi * (f * 2f) * t) * 0.18f;
                }
                sample *= (amp / triad.Length) * env;

                float pan = 0.5f * MathF.Sin(TwoPi * panSpeedHz * local);
                ApplyStereo(left, right, i, sample, pan);
            }
        }

        private static void AddBrassStabs(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float[][] chords, float intervalSec, float amp, float panSwing)
        {
            int stepIdx = 0;
            for (float onset = startSec; onset < endSec - 0.05f; onset += intervalSec)
            {
                float[] triad = chords[stepIdx % chords.Length];
                float pan = ((stepIdx & 1) == 0 ? -1f : 1f) * panSwing * 0.7f;
                int s0 = Math.Clamp((int)(onset * sr), 0, left.Length);
                int durSamples = Math.Min((int)(0.42f * sr), left.Length - s0);
                float invSr = 1f / sr;

                for (int k = 0; k < durSamples; k++)
                {
                    float lt = k * invSr;
                    float attack = lt < 0.012f ? lt / 0.012f : 1f;
                    float decay = MathF.Exp(-lt * 6.5f);
                    float env = attack * decay;

                    float v = 0f;
                    for (int n = 0; n < triad.Length; n++)
                    {
                        float f = triad[n];
                        v += MathF.Sin(TwoPi * f * lt) * 0.55f
                           + MathF.Sin(TwoPi * f * 2f * lt) * 0.30f
                           + MathF.Sin(TwoPi * f * 3f * lt) * 0.15f;
                    }
                    ApplyStereo(left, right, s0 + k, v * (amp / triad.Length) * env, pan);
                }
                stepIdx++;
            }
        }

        private static void AddArpeggio(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float[][] chords, float stepSec, float amp, float octaveMul, float panSwing)
        {
            int stepIdx = 0;
            for (float onset = startSec; onset < endSec - 0.02f; onset += stepSec)
            {
                float[] triad = chords[(stepIdx / 4) % chords.Length];
                float freq = triad[stepIdx % triad.Length] * octaveMul;
                float pan = MathF.Sin(stepIdx * 0.85f) * panSwing;

                int s0 = Math.Clamp((int)(onset * sr), 0, left.Length);
                int durSamples = Math.Min((int)(stepSec * 0.85f * sr), left.Length - s0);
                float invSr = 1f / sr;

                for (int k = 0; k < durSamples; k++)
                {
                    float lt = k * invSr;
                    float env = (lt < 0.006f ? lt / 0.006f : 1f) * MathF.Exp(-lt * 10f);
                    float v = (MathF.Sin(TwoPi * freq * lt) + 0.32f * MathF.Sin(TwoPi * freq * 2f * lt)) * amp * env;
                    ApplyStereo(left, right, s0 + k, v, pan);
                }
                stepIdx++;
            }
        }

        private static void AddRiser(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float startHz, float endHz, float amp)
        {
            int s0 = Math.Clamp((int)(startSec * sr), 0, left.Length);
            int s1 = Math.Clamp((int)(endSec * sr), s0, left.Length);
            float dur = MathF.Max(0.01f, endSec - startSec);
            float invSr = 1f / sr;
            float phase = 0f;

            for (int i = s0; i < s1; i++)
            {
                float frac = (i - s0) * invSr / dur;
                float freq = startHz * MathF.Pow(endHz / startHz, frac);
                phase += TwoPi * freq * invSr;
                if (phase > TwoPi) phase -= TwoPi;

                float saw = (phase / MathF.PI) - 1f;
                float v = (0.55f * MathF.Sin(phase) + 0.45f * saw) * amp * (0.25f + 0.75f * frac);
                float pan = -0.8f + 1.6f * frac;
                ApplyStereo(left, right, i, v, pan);
            }
        }

        private static void AddKickPattern(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float intervalSec, float amp)
        {
            for (float onset = startSec; onset < endSec - 0.01f; onset += intervalSec)
            {
                int s0 = Math.Clamp((int)(onset * sr), 0, left.Length);
                int durSamples = Math.Min((int)(0.18f * sr), left.Length - s0);
                float invSr = 1f / sr;
                float phase = 0f;

                for (int k = 0; k < durSamples; k++)
                {
                    float lt = k * invSr;
                    float freq = 48f + 95f * MathF.Exp(-lt * 34f);
                    phase += TwoPi * freq * invSr;
                    float env = MathF.Exp(-lt * 18f);
                    float v = MathF.Sin(phase) * amp * env;
                    left[s0 + k] += v;
                    right[s0 + k] += v;
                }
            }
        }

        private static void AddSnarePattern(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float intervalSec, float amp)
        {
            uint hitIndex = 0;
            for (float onset = startSec; onset < endSec - 0.01f; onset += intervalSec)
            {
                int s0 = Math.Clamp((int)(onset * sr), 0, left.Length);
                int durSamples = Math.Min((int)(0.14f * sr), left.Length - s0);
                float invSr = 1f / sr;
                float prevNoise = 0f;

                for (int k = 0; k < durSamples; k++)
                {
                    float lt = k * invSr;
                    float env = MathF.Exp(-lt * 24f);
                    float body = MathF.Sin(TwoPi * 210f * lt) * MathF.Exp(-lt * 36f) * 0.45f;
                    float white = HashNoise((uint)(s0 + k) ^ (hitIndex * 2654435761u));
                    // Mid-band emphasized snare snap
                    float bandNoise = (white - 0.35f * prevNoise) * 0.65f;
                    prevNoise = white;
                    float v = (body + bandNoise) * amp * env;
                    left[s0 + k] += v;
                    right[s0 + k] += v;
                }
                hitIndex++;
            }
        }

        private static void AddHiHatPattern(
            float[] left, float[] right, int sr,
            float startSec, float endSec, float intervalSec, float amp, float panSwing)
        {
            uint hitIndex = 0;
            for (float onset = startSec; onset < endSec - 0.01f; onset += intervalSec)
            {
                int s0 = Math.Clamp((int)(onset * sr), 0, left.Length);
                int durSamples = Math.Min((int)(0.055f * sr), left.Length - s0);
                float invSr = 1f / sr;
                float prev1 = 0f;
                float prev2 = 0f;
                float pan = ((hitIndex & 1) == 0 ? -panSwing : panSwing);

                for (int k = 0; k < durSamples; k++)
                {
                    float lt = k * invSr;
                    float env = MathF.Exp(-lt * 65f);
                    float white = HashNoise((uint)(s0 + k + 7919) ^ (hitIndex * 2246822519u));
                    // 2nd-order high-pass difference -> energy concentrated in 4-12 kHz
                    float hp = white - 2f * prev1 + prev2;
                    prev2 = prev1;
                    prev1 = white;
                    float v = hp * 0.35f * amp * env;
                    ApplyStereo(left, right, s0 + k, v, pan);
                }
                hitIndex++;
            }
        }

        private static void ApplyStereo(float[] left, float[] right, int idx, float monoSample, float pan)
        {
            float p = Math.Clamp(pan, -1f, 1f);
            float gainL = MathF.Sqrt(0.5f * (1f - p));
            float gainR = MathF.Sqrt(0.5f * (1f + p));
            left[idx] += monoSample * gainL;
            right[idx] += monoSample * gainR;
        }

        private static float HashNoise(uint x)
        {
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return ((x & 0x00FFFFFFu) / 8388608f) - 1f;
        }
    }
}
