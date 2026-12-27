using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace RustToDust.Core.Audio
{
    public enum ProceduralCueId
    {
        FootstepHeavyThud,
        FootstepMedStep,
        FootstepLightStep,
        LoopEngineWheeled,
        LoopEngineTracked,
        LoopEngineHover,
        LoopRotorVtol,
        LoopMechServo,
        ImpactRicochet,
        ImpactArmorCrunch,
        ImpactCore,
        ImpactExplosion,
        UiHitArmor,
        UiHitCore,
        UiHitKill,
        UiOverheatAlarm,
        UiPickupModule,
        UiPickupImperial,
        UiPickupRepairHot,
        UiPickupRepairInstant,
        PodRetroBurnLoop,
        PodSlamImpact,
        PodPetalBlow,
        UiDropWaveKlaxon,
        LoopWeatherWind,
        LoopWeatherRain,
        WaterSplash,
        ComponentDestroyed,
        PropMetalCrunch,
        PropWoodSplinter,
        PropStoneShatter,
        BuildingCollapseGroan,
        BuildingCollapseImpact,
        VuvuzelaBlast,
        StadiumGoalHorn,
        FireworkMortarThump,
        FireworkBurstBoom,
        FireworkCrackleBurst,
        FireworkAscentWhistle
    }

    public sealed record PcmClipData(
        string Key,
        ProceduralCueId CueId,
        bool IsLoop,
        int SampleRate,
        float[] Samples,
        byte[] Pcm16Bytes,
        int DrySampleCount);

    public readonly record struct WavPcmInfo(
        int SampleRate,
        int Channels,
        int BitsPerSample,
        byte[] PcmBytes,
        float[] FloatSamples);

    public static class WavFileReader
    {
        public static WavPcmInfo ReadMonoOrStereo16(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            return Parse(raw, path);
        }

        public static WavPcmInfo Parse(ReadOnlySpan<byte> raw, string sourceLabel = "<memory>")
        {
            if (raw.Length < 44)
            {
                throw new InvalidDataException($"WAV '{sourceLabel}' too short ({raw.Length} bytes).");
            }
            if (Encoding.ASCII.GetString(raw[0..4]) != "RIFF" ||
                Encoding.ASCII.GetString(raw[8..12]) != "WAVE")
            {
                throw new InvalidDataException($"WAV '{sourceLabel}' missing RIFF/WAVE header.");
            }

            int offset = 12;
            bool hasFmt = false;
            bool hasData = false;
            int audioFormat = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            byte[] pcmBytes = Array.Empty<byte>();

            while (offset + 8 <= raw.Length)
            {
                string chunkId = Encoding.ASCII.GetString(raw.Slice(offset, 4));
                int chunkSize = BitConverter.ToInt32(raw.Slice(offset + 4, 4));
                int dataStart = offset + 8;
                if (chunkSize < 0 || dataStart + chunkSize > raw.Length)
                {
                    throw new InvalidDataException($"WAV '{sourceLabel}' has invalid chunk '{chunkId}' size {chunkSize}.");
                }

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16)
                    {
                        throw new InvalidDataException($"WAV '{sourceLabel}' fmt chunk too small ({chunkSize}).");
                    }
                    audioFormat = BitConverter.ToUInt16(raw.Slice(dataStart, 2));
                    channels = BitConverter.ToUInt16(raw.Slice(dataStart + 2, 2));
                    sampleRate = BitConverter.ToInt32(raw.Slice(dataStart + 4, 4));
                    bitsPerSample = BitConverter.ToUInt16(raw.Slice(dataStart + 14, 2));
                    hasFmt = true;
                }
                else if (chunkId == "data")
                {
                    pcmBytes = raw.Slice(dataStart, chunkSize).ToArray();
                    hasData = true;
                }

                int paddedSize = chunkSize + (chunkSize & 1);
                offset = dataStart + paddedSize;
            }

            if (!hasFmt || !hasData)
            {
                throw new InvalidDataException($"WAV '{sourceLabel}' missing fmt or data chunk.");
            }
            if (audioFormat != 1 || bitsPerSample != 16)
            {
                throw new InvalidDataException($"WAV '{sourceLabel}' must be 16-bit PCM (got fmt={audioFormat}, bits={bitsPerSample}).");
            }

            int sampleCount = pcmBytes.Length / 2;
            var floats = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short s = BitConverter.ToInt16(pcmBytes, i * 2);
                floats[i] = s / 32768f;
            }

            return new WavPcmInfo(sampleRate, channels, bitsPerSample, pcmBytes, floats);
        }
    }

    /// <summary>
    /// Pure-C# deterministic 44.1 kHz mono PCM synthesizer with a cleanly separable
    /// <c>wetMixMode</c> room/saturation post-stage. Zero Godot dependency so xUnit
    /// and headless client tests validate the exact same waveforms.
    /// </summary>
    public static class PcmSynth
    {
        public const int SampleRate = 44100;
        private const float MaxSafePeak = 0.92f;

        private static readonly (ProceduralCueId Cue, string Key)[] AllCues =
        {
            (ProceduralCueId.FootstepHeavyThud, "footstep_heavy_thud"),
            (ProceduralCueId.FootstepMedStep, "footstep_med_step"),
            (ProceduralCueId.FootstepLightStep, "footstep_light_step"),
            (ProceduralCueId.LoopEngineWheeled, "loop_engine_wheeled"),
            (ProceduralCueId.LoopEngineTracked, "loop_engine_tracked"),
            (ProceduralCueId.LoopEngineHover, "loop_engine_hover"),
            (ProceduralCueId.LoopRotorVtol, "loop_rotor_vtol"),
            (ProceduralCueId.LoopMechServo, "loop_mech_servo"),
            (ProceduralCueId.ImpactRicochet, "impact_ricochet"),
            (ProceduralCueId.ImpactArmorCrunch, "impact_armor_crunch"),
            (ProceduralCueId.ImpactCore, "impact_core"),
            (ProceduralCueId.ImpactExplosion, "impact_explosion"),
            (ProceduralCueId.UiHitArmor, "ui_hit_armor"),
            (ProceduralCueId.UiHitCore, "ui_hit_core"),
            (ProceduralCueId.UiHitKill, "ui_hit_kill"),
            (ProceduralCueId.UiOverheatAlarm, "ui_overheat_alarm"),
            (ProceduralCueId.UiPickupModule, "ui_pickup_module"),
            (ProceduralCueId.UiPickupImperial, "ui_pickup_imperial"),
            (ProceduralCueId.UiPickupRepairHot, "ui_pickup_repair_hot"),
            (ProceduralCueId.UiPickupRepairInstant, "ui_pickup_repair_instant"),
            (ProceduralCueId.PodRetroBurnLoop, "pod_retro_burn"),
            (ProceduralCueId.PodSlamImpact, "pod_slam"),
            (ProceduralCueId.PodPetalBlow, "pod_petal_pop"),
            (ProceduralCueId.UiDropWaveKlaxon, "ui_drop_wave"),
            (ProceduralCueId.LoopWeatherWind, "loop_weather_wind"),
            (ProceduralCueId.LoopWeatherRain, "loop_weather_rain"),
            (ProceduralCueId.WaterSplash, "water_splash"),
            (ProceduralCueId.ComponentDestroyed, "component_destroyed"),
            (ProceduralCueId.PropMetalCrunch, "prop_metal_crunch"),
            (ProceduralCueId.PropWoodSplinter, "prop_wood_splinter"),
            (ProceduralCueId.PropStoneShatter, "prop_stone_shatter"),
            (ProceduralCueId.BuildingCollapseGroan, "building_collapse_groan"),
            (ProceduralCueId.BuildingCollapseImpact, "building_collapse_impact"),
            (ProceduralCueId.VuvuzelaBlast, "vuvuzela_blast"),
            (ProceduralCueId.StadiumGoalHorn, "stadium_goal_horn"),
            (ProceduralCueId.FireworkMortarThump, "firework_mortar"),
            (ProceduralCueId.FireworkBurstBoom, "firework_boom"),
            (ProceduralCueId.FireworkCrackleBurst, "firework_crackle"),
            (ProceduralCueId.FireworkAscentWhistle, "firework_whistle")
        };

        public static IReadOnlyList<(ProceduralCueId Cue, string Key)> CueRegistry => AllCues;

        public static Dictionary<string, PcmClipData> SynthesizeAll(bool wetMixMode = true)
        {
            var dict = new Dictionary<string, PcmClipData>(AllCues.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < AllCues.Length; i++)
            {
                var clip = Synthesize(AllCues[i].Cue, wetMixMode);
                dict[clip.Key] = clip;
            }
            return dict;
        }

        public static PcmClipData Synthesize(ProceduralCueId cue, bool wetMixMode = true)
        {
            GenerateDry(cue, out float[] dry, out bool isLoop, out string key);
            int dryLen = dry.Length;

            float[] finalSamples;
            if (wetMixMode)
            {
                finalSamples = ApplyWetRoomStage(dry, isLoop);
            }
            else
            {
                finalSamples = dry;
                ClampNormalizePeak(finalSamples, MaxSafePeak);
            }

            byte[] pcmBytes = FloatToPcm16(finalSamples);
            return new PcmClipData(key, cue, isLoop, SampleRate, finalSamples, pcmBytes, dryLen);
        }

        public static float[] ApplyWetRoomStage(ReadOnlySpan<float> dry, bool isLoop)
        {
            if (isLoop)
            {
                return ApplyWetRoomLoop(dry);
            }

            const int tailSamples = (int)(0.20f * SampleRate);
            int outLen = dry.Length + tailSamples;
            var wet = new float[outLen];

            // Early reflections (11ms, 19ms, 29ms, 43ms)
            ReadOnlySpan<int> tapDelays = stackalloc int[] { 485, 838, 1279, 1896 };
            ReadOnlySpan<float> tapGains = stackalloc float[] { 0.30f, -0.24f, 0.19f, -0.14f };

            // 4-comb Schroeder/Moorer diffused room tail with one-pole damping
            ReadOnlySpan<int> combDelays = stackalloc int[] { 1327, 1621, 1949, 2269 };
            ReadOnlySpan<float> combGains = stackalloc float[] { 0.72f, 0.69f, 0.66f, 0.63f };

            var combBuf0 = new float[combDelays[0]];
            var combBuf1 = new float[combDelays[1]];
            var combBuf2 = new float[combDelays[2]];
            var combBuf3 = new float[combDelays[3]];
            int idx0 = 0, idx1 = 0, idx2 = 0, idx3 = 0;
            float lp0 = 0f, lp1 = 0f, lp2 = 0f, lp3 = 0f;

            const int apDelay = 347;
            var apBuf = new float[apDelay];
            int apIdx = 0;

            for (int i = 0; i < outLen; i++)
            {
                float d = i < dry.Length ? dry[i] : 0f;

                float early = 0f;
                for (int t = 0; t < tapDelays.Length; t++)
                {
                    int srcIdx = i - tapDelays[t];
                    if (srcIdx >= 0 && srcIdx < dry.Length)
                    {
                        early += dry[srcIdx] * tapGains[t];
                    }
                }

                float c0 = combBuf0[idx0];
                lp0 = lp0 * 0.42f + c0 * 0.58f;
                combBuf0[idx0] = d + lp0 * combGains[0];
                idx0 = (idx0 + 1) % combDelays[0];

                float c1 = combBuf1[idx1];
                lp1 = lp1 * 0.42f + c1 * 0.58f;
                combBuf1[idx1] = d + lp1 * combGains[1];
                idx1 = (idx1 + 1) % combDelays[1];

                float c2 = combBuf2[idx2];
                lp2 = lp2 * 0.42f + c2 * 0.58f;
                combBuf2[idx2] = d + lp2 * combGains[2];
                idx2 = (idx2 + 1) % combDelays[2];

                float c3 = combBuf3[idx3];
                lp3 = lp3 * 0.42f + c3 * 0.58f;
                combBuf3[idx3] = d + lp3 * combGains[3];
                idx3 = (idx3 + 1) % combDelays[3];

                float combSum = (c0 + c1 + c2 + c3) * 0.25f;

                // Allpass diffusion
                float apOut = apBuf[apIdx];
                float apIn = combSum + apOut * 0.45f;
                apBuf[apIdx] = apIn;
                float diffused = apOut - apIn * 0.45f;
                apIdx = (apIdx + 1) % apDelay;

                float mixed = d * 0.92f + early * 0.46f + diffused * 0.44f;
                wet[i] = MathF.Tanh(mixed * 1.12f);
            }

            // Smooth 16ms cosine fade on very end of tail so no abrupt cut
            int fadeLen = Math.Min(tailSamples, (int)(0.016f * SampleRate));
            int fadeStart = outLen - fadeLen;
            for (int i = 0; i < fadeLen; i++)
            {
                float g = 0.5f * (1f + MathF.Cos(MathF.PI * (i + 1) / fadeLen));
                wet[fadeStart + i] *= g;
            }

            ClampNormalizePeak(wet, MaxSafePeak);
            return wet;
        }

        private static float[] ApplyWetRoomLoop(ReadOnlySpan<float> dry)
        {
            int len = dry.Length;
            var wet = new float[len];

            // Circular early reflections + 2-tap circular diffusion preserve exact periodicity at wrap (sample N-1 -> 0)
            ReadOnlySpan<int> taps = stackalloc int[] { 331, 617, 1019, 1511 };
            ReadOnlySpan<float> gains = stackalloc float[] { 0.16f, -0.12f, 0.09f, -0.06f };

            float lp = 0f;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < len; i++)
                {
                    float d = dry[i];
                    float room = 0f;
                    for (int t = 0; t < taps.Length; t++)
                    {
                        int src = (i - taps[t] + len) % len;
                        room += dry[src] * gains[t];
                    }
                    lp = lp * 0.65f + room * 0.35f;
                    float mixed = d * 0.90f + room * 0.55f + lp * 0.40f;
                    wet[i] = MathF.Tanh(mixed * 1.08f);
                }
            }

            ClampNormalizePeak(wet, MaxSafePeak);
            return wet;
        }

        private static void GenerateDry(ProceduralCueId cue, out float[] buf, out bool isLoop, out string key)
        {
            switch (cue)
            {
                case ProceduralCueId.FootstepHeavyThud:
                    key = "footstep_heavy_thud";
                    isLoop = false;
                    buf = GenFootstep(durSec: 0.38f, fStart: 88f, fEnd: 32f, clackFreq: 380f, clackMix: 0.22f, gravelMix: 0.34f, seed: 101u);
                    break;
                case ProceduralCueId.FootstepMedStep:
                    key = "footstep_med_step";
                    isLoop = false;
                    buf = GenFootstep(durSec: 0.30f, fStart: 112f, fEnd: 40f, clackFreq: 520f, clackMix: 0.28f, gravelMix: 0.28f, seed: 102u);
                    break;
                case ProceduralCueId.FootstepLightStep:
                    key = "footstep_light_step";
                    isLoop = false;
                    buf = GenFootstep(durSec: 0.24f, fStart: 135f, fEnd: 48f, clackFreq: 690f, clackMix: 0.36f, gravelMix: 0.22f, seed: 103u);
                    break;
                case ProceduralCueId.LoopEngineWheeled:
                    key = "loop_engine_wheeled";
                    isLoop = true;
                    buf = GenLoopWheeled();
                    break;
                case ProceduralCueId.LoopEngineTracked:
                    key = "loop_engine_tracked";
                    isLoop = true;
                    buf = GenLoopTracked();
                    break;
                case ProceduralCueId.LoopEngineHover:
                    key = "loop_engine_hover";
                    isLoop = true;
                    buf = GenLoopHover();
                    break;
                case ProceduralCueId.LoopRotorVtol:
                    key = "loop_rotor_vtol";
                    isLoop = true;
                    buf = GenLoopVtol();
                    break;
                case ProceduralCueId.LoopMechServo:
                    key = "loop_mech_servo";
                    isLoop = true;
                    buf = GenLoopServo();
                    break;
                case ProceduralCueId.ImpactRicochet:
                    key = "impact_ricochet";
                    isLoop = false;
                    buf = GenRicochet();
                    break;
                case ProceduralCueId.ImpactArmorCrunch:
                    key = "impact_armor_crunch";
                    isLoop = false;
                    buf = GenArmorCrunch();
                    break;
                case ProceduralCueId.ImpactCore:
                    key = "impact_core";
                    isLoop = false;
                    buf = GenCoreImpact();
                    break;
                case ProceduralCueId.ImpactExplosion:
                    key = "impact_explosion";
                    isLoop = false;
                    buf = GenExplosion();
                    break;
                case ProceduralCueId.UiHitArmor:
                    key = "ui_hit_armor";
                    isLoop = false;
                    buf = GenUiHitArmor();
                    break;
                case ProceduralCueId.UiHitCore:
                    key = "ui_hit_core";
                    isLoop = false;
                    buf = GenUiHitCore();
                    break;
                case ProceduralCueId.UiHitKill:
                    key = "ui_hit_kill";
                    isLoop = false;
                    buf = GenUiHitKill();
                    break;
                case ProceduralCueId.UiOverheatAlarm:
                    key = "ui_overheat_alarm";
                    isLoop = false;
                    buf = GenUiOverheatAlarm();
                    break;
                case ProceduralCueId.UiPickupModule:
                    key = "ui_pickup_module";
                    isLoop = false;
                    buf = GenUiPickupModule();
                    break;
                case ProceduralCueId.UiPickupImperial:
                    key = "ui_pickup_imperial";
                    isLoop = false;
                    buf = GenUiPickupImperial();
                    break;
                case ProceduralCueId.UiPickupRepairHot:
                    key = "ui_pickup_repair_hot";
                    isLoop = false;
                    buf = GenUiPickupRepairHot();
                    break;
                case ProceduralCueId.UiPickupRepairInstant:
                    key = "ui_pickup_repair_instant";
                    isLoop = false;
                    buf = GenUiPickupRepairInstant();
                    break;
                case ProceduralCueId.PodRetroBurnLoop:
                    key = "pod_retro_burn";
                    isLoop = true;
                    buf = GenPodRetroBurnLoop();
                    break;
                case ProceduralCueId.PodSlamImpact:
                    key = "pod_slam";
                    isLoop = false;
                    buf = GenPodSlamImpact();
                    break;
                case ProceduralCueId.PodPetalBlow:
                    key = "pod_petal_pop";
                    isLoop = false;
                    buf = GenPodPetalBlow();
                    break;
                case ProceduralCueId.UiDropWaveKlaxon:
                    key = "ui_drop_wave";
                    isLoop = false;
                    buf = GenUiDropWaveKlaxon();
                    break;
                case ProceduralCueId.LoopWeatherWind:
                    key = "loop_weather_wind";
                    isLoop = true;
                    buf = GenLoopWeatherWind();
                    break;
                case ProceduralCueId.LoopWeatherRain:
                    key = "loop_weather_rain";
                    isLoop = true;
                    buf = GenLoopWeatherRain();
                    break;
                case ProceduralCueId.WaterSplash:
                    key = "water_splash";
                    isLoop = false;
                    buf = GenWaterSplash();
                    break;
                case ProceduralCueId.ComponentDestroyed:
                    key = "component_destroyed";
                    isLoop = false;
                    buf = GenComponentDestroyed();
                    break;
                case ProceduralCueId.PropMetalCrunch:
                    key = "prop_metal_crunch";
                    isLoop = false;
                    buf = GenPropMetalCrunch();
                    break;
                case ProceduralCueId.PropWoodSplinter:
                    key = "prop_wood_splinter";
                    isLoop = false;
                    buf = GenPropWoodSplinter();
                    break;
                case ProceduralCueId.PropStoneShatter:
                    key = "prop_stone_shatter";
                    isLoop = false;
                    buf = GenPropStoneShatter();
                    break;
                case ProceduralCueId.BuildingCollapseGroan:
                    key = "building_collapse_groan";
                    isLoop = false;
                    buf = GenBuildingCollapseGroan();
                    break;
                case ProceduralCueId.BuildingCollapseImpact:
                    key = "building_collapse_impact";
                    isLoop = false;
                    buf = GenBuildingCollapseImpact();
                    break;
                case ProceduralCueId.VuvuzelaBlast:
                    key = "vuvuzela_blast";
                    isLoop = false;
                    buf = GenVuvuzelaBlast();
                    break;
                case ProceduralCueId.StadiumGoalHorn:
                    key = "stadium_goal_horn";
                    isLoop = false;
                    buf = GenStadiumGoalHorn();
                    break;
                case ProceduralCueId.FireworkMortarThump:
                    key = "firework_mortar";
                    isLoop = false;
                    buf = GenFireworkMortarThump();
                    break;
                case ProceduralCueId.FireworkBurstBoom:
                    key = "firework_boom";
                    isLoop = false;
                    buf = GenFireworkBurstBoom();
                    break;
                case ProceduralCueId.FireworkCrackleBurst:
                    key = "firework_crackle";
                    isLoop = false;
                    buf = GenFireworkCrackleBurst();
                    break;
                case ProceduralCueId.FireworkAscentWhistle:
                    key = "firework_whistle";
                    isLoop = false;
                    buf = GenFireworkAscentWhistle();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(cue), cue, null);
            }
        }

        private static float[] GenComponentDestroyed()
        {
            const float durSec = 0.46f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0xC047D357u;
            float lp = 0f;
            float hpPrev = 0f;
            float hpOut = 0f;
            float shearPhase = 0f;
            float servoPhase = 0f;
            float subPhase = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)n;

                // Sharp metallic shear/crunch transient over first ~120ms
                float crunchEnv = MathF.Min(1f, t / 0.002f) * MathF.Exp(-t * 16.5f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.62f + white * 0.38f;
                hpOut = 0.88f * (hpOut + lp - hpPrev);
                hpPrev = lp;

                float shearFreq = 860f - 480f * MathF.Min(1f, t / 0.14f);
                shearPhase += MathF.Tau * shearFreq / SampleRate;
                float shearMetal = (MathF.Sin(shearPhase) + 0.5f * MathF.Sin(shearPhase * 2.41f)) * crunchEnv * 0.46f;

                float subFreq = 140f * MathF.Exp(-t * 8f) + 42f;
                subPhase += MathF.Tau * subFreq / SampleRate;
                float thud = MathF.Sin(subPhase) * MathF.Exp(-t * 13f) * 0.42f;

                // Descending capacitor/servo power-down sweep across the full 0.46s
                float powerDownEnv = MathF.Min(1f, t / 0.015f) * MathF.Exp(-t * 4.4f);
                float servoFreq = 540f * MathF.Pow(0.18f, u);
                servoPhase += MathF.Tau * servoFreq / SampleRate;
                float powerDown = (MathF.Sin(servoPhase) * 0.65f + MathF.Sin(servoPhase * 2.0f) * 0.25f) * powerDownEnv * 0.48f;

                float fadeOut = u > 0.88f ? (1f - (u - 0.88f) / 0.12f) : 1f;
                s[i] = (hpOut * crunchEnv * 0.72f + shearMetal + thud + powerDown) * fadeOut;
            }

            NormalizePeak(s, 0.86f);
            return s;
        }

        private static float[] GenWaterSplash()
        {
            const float durSec = 0.34f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0x57A7E5u;
            float lp = 0f;
            float hpPrev = 0f;
            float hpOut = 0f;
            float bubblePhase = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)n;
                float env = MathF.Min(1f, t / 0.012f) * MathF.Exp(-t * 7.5f);
                float white = NextSignedNoise(ref rng);

                // Band-shaped spray hiss: sweep cutoff downward as droplets settle
                float lpAlpha = 0.38f - 0.24f * u;
                lp = lp * (1f - lpAlpha) + white * lpAlpha;
                hpOut = 0.92f * (hpOut + lp - hpPrev);
                hpPrev = lp;

                float bubbleFreq = 320f + 220f * MathF.Sin(t * 42f);
                bubblePhase += MathF.Tau * bubbleFreq / SampleRate;
                float bubble = MathF.Sin(bubblePhase) * MathF.Exp(-t * 14f) * 0.28f;

                float fadeOut = u > 0.85f ? (1f - (u - 0.85f) / 0.15f) : 1f;
                s[i] = (hpOut * 0.88f + bubble) * env * fadeOut;
            }
            NormalizePeak(s, 0.78f);
            return s;
        }

        private static float[] GenFootstep(
            float durSec,
            float fStart,
            float fEnd,
            float clackFreq,
            float clackMix,
            float gravelMix,
            uint seed)
        {
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = seed;
            float phase = 0f;
            float lp = 0f;
            float hpPrev = 0f;
            float hpOut = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float envAttack = MathF.Min(1f, t / 0.004f);
                float subEnv = envAttack * MathF.Exp(-t * (10.5f / durSec * 0.38f));
                float freq = fEnd + (fStart - fEnd) * MathF.Exp(-t * 28f);
                phase += MathF.Tau * freq / SampleRate;
                float sub = MathF.Sin(phase) * subEnv;

                float clackEnv = envAttack * MathF.Exp(-t * 48f);
                float clack = (MathF.Sin(MathF.Tau * clackFreq * t) + 0.5f * MathF.Sin(MathF.Tau * clackFreq * 1.47f * t)) * clackEnv;

                float white = NextSignedNoise(ref rng);
                lp = lp * 0.84f + white * 0.16f;
                hpOut = 0.90f * (hpOut + lp - hpPrev);
                hpPrev = lp;
                float gravelEnv = envAttack * MathF.Exp(-t * 16f);
                float damperHiss = white * 0.12f * MathF.Exp(-t * 11f);

                float fadeOut = u > 0.85f ? (1f - (u - 0.85f) / 0.15f) : 1f;
                s[i] = (sub * 0.82f + clack * clackMix + hpOut * gravelMix + damperHiss) * fadeOut;
            }
            NormalizePeak(s, 0.86f);
            return s;
        }

        private static float[] GenLoopWheeled()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] noise = GeneratePeriodicFilteredNoise(n, 0x201u, lpAlpha: 0.06f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                // Integer harmonic cosines -> exact 1.000s periodicity with zero-slope wrap
                float baseOsc =
                    MathF.Cos(MathF.Tau * 42f * t) * 0.48f +
                    MathF.Cos(MathF.Tau * 84f * t) * 0.30f +
                    MathF.Cos(MathF.Tau * 126f * t) * 0.18f +
                    MathF.Cos(MathF.Tau * 168f * t) * 0.10f;
                float lfo = 0.82f + 0.18f * MathF.Cos(MathF.Tau * 14f * t);
                s[i] = baseOsc * lfo + noise[i] * 0.22f;
            }
            NormalizePeak(s, 0.78f);
            return s;
        }

        private static float[] GenLoopTracked()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] noise = GeneratePeriodicFilteredNoise(n, 0x202u, lpAlpha: 0.10f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float diesel =
                    MathF.Cos(MathF.Tau * 32f * t) * 0.52f +
                    MathF.Cos(MathF.Tau * 64f * t) * 0.34f +
                    MathF.Cos(MathF.Tau * 96f * t) * 0.20f +
                    MathF.Cos(MathF.Tau * 160f * t) * 0.10f;
                float treadMod = 0.5f + 0.5f * MathF.Cos(MathF.Tau * 18f * t);
                float treadClick = MathF.Pow(treadMod, 4f) * MathF.Cos(MathF.Tau * 240f * t) * 0.22f;
                s[i] = diesel * (0.85f + 0.15f * treadMod) + treadClick + noise[i] * 0.25f;
            }
            NormalizePeak(s, 0.80f);
            return s;
        }

        private static float[] GenLoopHover()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] noise = GeneratePeriodicFilteredNoise(n, 0x203u, lpAlpha: 0.20f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float turbine =
                    MathF.Cos(MathF.Tau * 55f * t) * 0.36f +
                    MathF.Cos(MathF.Tau * 110f * t) * 0.26f +
                    MathF.Cos(MathF.Tau * 220f * t) * 0.14f;
                s[i] = turbine + noise[i] * 0.28f;
            }
            NormalizePeak(s, 0.72f);
            return s;
        }

        private static float[] GenLoopVtol()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] noise = GeneratePeriodicFilteredNoise(n, 0x204u, lpAlpha: 0.15f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float chop = 0.55f + 0.45f * MathF.Cos(MathF.Tau * 16f * t);
                float thump = MathF.Cos(MathF.Tau * 32f * t) * 0.40f + MathF.Cos(MathF.Tau * 64f * t) * 0.24f;
                float whine = MathF.Cos(MathF.Tau * 210f * t) * 0.24f + MathF.Cos(MathF.Tau * 420f * t) * 0.10f;
                s[i] = (thump + noise[i] * 0.42f) * chop + whine;
            }
            NormalizePeak(s, 0.80f);
            return s;
        }

        private static float[] GenLoopServo()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] noise = GeneratePeriodicFilteredNoise(n, 0x205u, lpAlpha: 0.28f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float hum =
                    MathF.Cos(MathF.Tau * 140f * t) * 0.34f +
                    MathF.Cos(MathF.Tau * 280f * t) * 0.26f +
                    MathF.Cos(MathF.Tau * 420f * t) * 0.10f;
                float pulse = 0.88f + 0.12f * MathF.Cos(MathF.Tau * 6f * t);
                s[i] = hum * pulse + noise[i] * 0.24f;
            }
            NormalizePeak(s, 0.74f);
            return s;
        }

        private static float[] GenLoopWeatherWind()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] lowBed = GeneratePeriodicFilteredNoise(n, 0x901u, lpAlpha: 0.022f);
            float[] midAir = GeneratePeriodicFilteredNoise(n, 0x902u, lpAlpha: 0.068f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float gust = 0.68f + 0.32f * MathF.Cos(MathF.Tau * 1f * t);
                float eddy = 0.72f + 0.28f * MathF.Cos(MathF.Tau * 3f * t + 0.7f);
                float whistle = MathF.Cos(MathF.Tau * 145f * t) * 0.018f * (0.5f + 0.5f * MathF.Cos(MathF.Tau * 2f * t));
                s[i] = lowBed[i] * 0.78f * gust + midAir[i] * 0.48f * eddy + whistle;
            }
            NormalizePeak(s, 0.76f);
            return s;
        }

        private static float[] GenLoopWeatherRain()
        {
            int n = SampleRate;
            var s = new float[n];
            float[] sheetBed = GeneratePeriodicFilteredNoise(n, 0x903u, lpAlpha: 0.042f);
            float[] brightSpray = GeneratePeriodicFilteredNoise(n, 0x904u, lpAlpha: 0.12f);
            float[] lowSub = GeneratePeriodicFilteredNoise(n, 0x905u, lpAlpha: 0.020f);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)n;
                float patterMod = 0.85f + 0.15f * MathF.Cos(MathF.Tau * 4f * t);
                float hiss = brightSpray[i] - lowSub[i] * 0.65f;
                s[i] = (sheetBed[i] * 0.55f + hiss * 0.95f) * patterMod;
            }
            NormalizePeak(s, 0.78f);
            return s;
        }

        private static float[] GenRicochet()
        {
            int n = (int)(0.22f * SampleRate);
            var s = new float[n];
            float p1 = 0f;
            float p2 = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.002f);
                float env = attack * MathF.Exp(-t * 18f);
                float f1 = 1650f + 420f * MathF.Exp(-t * 32f);
                float f2 = 2480f + 580f * MathF.Exp(-t * 28f);
                float fm = MathF.Sin(MathF.Tau * 410f * t) * 0.35f * MathF.Exp(-t * 20f);
                p1 += MathF.Tau * f1 / SampleRate;
                p2 += MathF.Tau * f2 / SampleRate;
                float fadeOut = u > 0.82f ? (1f - (u - 0.82f) / 0.18f) : 1f;
                s[i] = (MathF.Sin(p1 + fm) * 0.58f + MathF.Sin(p2) * 0.42f) * env * fadeOut;
            }
            NormalizePeak(s, 0.82f);
            return s;
        }

        private static float[] GenArmorCrunch()
        {
            int n = (int)(0.30f * SampleRate);
            var s = new float[n];
            uint rng = 0x302u;
            float phase = 0f;
            float lp = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.003f);
                float freq = 52f + 88f * MathF.Exp(-t * 30f);
                phase += MathF.Tau * freq / SampleRate;
                float body = MathF.Sin(phase) * MathF.Exp(-t * 14f);
                float clang = (MathF.Sin(MathF.Tau * 610f * t) + 0.6f * MathF.Sin(MathF.Tau * 945f * t)) * MathF.Exp(-t * 26f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.78f + white * 0.22f;
                float crunch = lp * MathF.Exp(-t * 17f);
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = attack * (body * 0.68f + clang * 0.28f + crunch * 0.55f) * fadeOut;
            }
            NormalizePeak(s, 0.86f);
            return s;
        }

        private static float[] GenCoreImpact()
        {
            int n = (int)(0.34f * SampleRate);
            var s = new float[n];
            uint rng = 0x303u;
            float phase = 0f;
            float lp = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.0025f);
                float freq = 38f + 72f * MathF.Exp(-t * 24f);
                phase += MathF.Tau * freq / SampleRate;
                float punch = MathF.Sin(phase) * MathF.Exp(-t * 11f);
                float snap = MathF.Sin(MathF.Tau * 1180f * t) * MathF.Exp(-t * 34f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.82f + white * 0.18f;
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = attack * (punch * 0.76f + snap * 0.34f + lp * 0.45f * MathF.Exp(-t * 14f)) * fadeOut;
            }
            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenExplosion()
        {
            int n = (int)(1.15f * SampleRate);
            var s = new float[n];
            uint rng = 0x304u;
            float phase = 0f;
            float lp = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.006f);
                float freq = 22f + 43f * MathF.Exp(-t * 9f);
                phase += MathF.Tau * freq / SampleRate;
                float sub = MathF.Sin(phase) * MathF.Exp(-t * 3.8f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.88f + white * 0.12f;
                float roar = lp * MathF.Exp(-t * 3.1f);
                float crackle = white * 0.25f * MathF.Exp(-t * 9.5f);
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = attack * (sub * 0.70f + roar * 0.78f + crackle) * fadeOut;
            }
            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenUiHitArmor()
        {
            int n = (int)(0.07f * SampleRate);
            var s = new float[n];
            uint rng = 0x401u;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float env = MathF.Min(1f, t / 0.0015f) * MathF.Exp(-t * 58f);
                float tone = MathF.Sin(MathF.Tau * 1380f * t) * 0.65f + MathF.Sin(MathF.Tau * 2240f * t) * 0.35f;
                float tick = NextSignedNoise(ref rng) * 0.30f * MathF.Exp(-t * 90f);
                float fadeOut = u > 0.78f ? (1f - (u - 0.78f) / 0.22f) : 1f;
                s[i] = (tone * env + tick) * fadeOut;
            }
            NormalizePeak(s, 0.80f);
            return s;
        }

        private static float[] GenUiHitCore()
        {
            int n = (int)(0.11f * SampleRate);
            var s = new float[n];
            uint rng = 0x402u;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float env = MathF.Min(1f, t / 0.0015f) * MathF.Exp(-t * 36f);
                float tone =
                    MathF.Sin(MathF.Tau * 420f * t) * 0.50f +
                    MathF.Sin(MathF.Tau * 1080f * t) * 0.45f +
                    MathF.Sin(MathF.Tau * 1760f * t) * 0.25f;
                float crunch = NextSignedNoise(ref rng) * 0.25f * MathF.Exp(-t * 60f);
                float fadeOut = u > 0.80f ? (1f - (u - 0.80f) / 0.20f) : 1f;
                s[i] = (tone * env + crunch) * fadeOut;
            }
            NormalizePeak(s, 0.84f);
            return s;
        }

        private static float[] GenUiHitKill()
        {
            int n = (int)(0.22f * SampleRate);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float g1 = MathF.Min(1f, t / 0.002f) * MathF.Exp(-t * 24f);
                float t2 = t - 0.075f;
                float g2 = t2 >= 0f ? MathF.Min(1f, t2 / 0.002f) * MathF.Exp(-t2 * 18f) : 0f;
                float tone1 = MathF.Sin(MathF.Tau * 740f * t) + 0.35f * MathF.Sin(MathF.Tau * 1480f * t);
                float tone2 = t2 >= 0f ? (MathF.Sin(MathF.Tau * 1110f * t2) + 0.35f * MathF.Sin(MathF.Tau * 2220f * t2)) : 0f;
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = (tone1 * g1 * 0.55f + tone2 * g2 * 0.65f) * fadeOut;
            }
            NormalizePeak(s, 0.85f);
            return s;
        }

        private static float[] GenUiOverheatAlarm()
        {
            int n = (int)(0.42f * SampleRate);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                // Dual-pulse cockpit buzzer
                float pulseA = (t < 0.16f) ? MathF.Sin(MathF.PI * (t / 0.16f)) : 0f;
                float tB = t - 0.21f;
                float pulseB = (tB >= 0f && tB < 0.17f) ? MathF.Sin(MathF.PI * (tB / 0.17f)) : 0f;
                float env = pulseA + pulseB;
                float wave =
                    MathF.Sin(MathF.Tau * 880f * t) * 0.55f +
                    MathF.Sin(MathF.Tau * 1175f * t) * 0.45f;
                float fadeOut = u > 0.90f ? (1f - (u - 0.90f) / 0.10f) : 1f;
                s[i] = wave * env * fadeOut;
            }
            NormalizePeak(s, 0.78f);
            return s;
        }

        private static float[] GenUiPickupModule()
        {
            int n = (int)(0.18f * SampleRate);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float clunk = MathF.Sin(MathF.Tau * 240f * t) * MathF.Min(1f, t / 0.002f) * MathF.Exp(-t * 32f);
                float t2 = t - 0.055f;
                float latch = t2 >= 0f
                    ? (MathF.Sin(MathF.Tau * 580f * t2) + 0.4f * MathF.Sin(MathF.Tau * 870f * t2)) * MathF.Min(1f, t2 / 0.002f) * MathF.Exp(-t2 * 26f)
                    : 0f;
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = (clunk * 0.65f + latch * 0.55f) * fadeOut;
            }
            NormalizePeak(s, 0.82f);
            return s;
        }

        private static float[] GenUiPickupImperial()
        {
            int n = (int)(0.28f * SampleRate);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float e1 = MathF.Min(1f, t / 0.003f) * MathF.Exp(-t * 13f);
                float t2 = t - 0.055f;
                float e2 = t2 >= 0f ? MathF.Min(1f, t2 / 0.003f) * MathF.Exp(-t2 * 12f) : 0f;
                float c1 = MathF.Sin(MathF.Tau * 880f * t) + 0.3f * MathF.Sin(MathF.Tau * 1760f * t);
                float c2 = t2 >= 0f ? (MathF.Sin(MathF.Tau * 1320f * t2) + 0.35f * MathF.Sin(MathF.Tau * 2640f * t2)) : 0f;
                float fadeOut = u > 0.86f ? (1f - (u - 0.86f) / 0.14f) : 1f;
                s[i] = (c1 * e1 * 0.48f + c2 * e2 * 0.56f) * fadeOut;
            }
            NormalizePeak(s, 0.82f);
            return s;
        }

        private static float[] GenUiPickupRepairHot()
        {
            int n = (int)(0.34f * SampleRate);
            var s = new float[n];
            uint rng = 0x51A7F321u;
            float lp = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                // Warm rising pneumatic seal hiss + gentle ascending synth chime
                float white = NextSignedNoise(ref rng);
                lp += 0.16f * (white - lp);
                float hiss = (white - lp) * MathF.Sin(MathF.PI * Math.Clamp(t / 0.24f, 0f, 1f)) * 0.32f;
                float freq1 = 440f + 160f * u;
                float chime1 = MathF.Sin(MathF.Tau * freq1 * t) * MathF.Min(1f, t / 0.012f) * MathF.Exp(-t * 8.5f);
                float t2 = t - 0.10f;
                float chime2 = t2 >= 0f
                    ? (MathF.Sin(MathF.Tau * 660f * t2) + 0.35f * MathF.Sin(MathF.Tau * 990f * t2)) * MathF.Min(1f, t2 / 0.008f) * MathF.Exp(-t2 * 10f)
                    : 0f;
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = (hiss + chime1 * 0.48f + chime2 * 0.56f) * fadeOut;
            }
            NormalizePeak(s, 0.80f);
            return s;
        }

        private static float[] GenUiPickupRepairInstant()
        {
            int n = (int)(0.38f * SampleRate);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                // Crisp metallic seal + bright ascending nanokit chord surge
                float seal = MathF.Sin(MathF.Tau * 320f * t) * MathF.Min(1f, t / 0.002f) * MathF.Exp(-t * 36f);
                float t2 = t - 0.045f;
                float surge = 0f;
                if (t2 >= 0f)
                {
                    float env = MathF.Min(1f, t2 / 0.006f) * MathF.Exp(-t2 * 7.5f);
                    surge = (MathF.Sin(MathF.Tau * 523.25f * t2) * 0.45f +
                             MathF.Sin(MathF.Tau * 659.25f * t2) * 0.35f +
                             MathF.Sin(MathF.Tau * 1046.5f * t2) * 0.30f) * env;
                }
                float fadeOut = u > 0.86f ? (1f - (u - 0.86f) / 0.14f) : 1f;
                s[i] = (seal * 0.65f + surge * 0.72f) * fadeOut;
            }
            NormalizePeak(s, 0.84f);
            return s;
        }

        private static float[] GenPodRetroBurnLoop()
        {
            int n = SampleRate;
            float[] rumbleNoise = GeneratePeriodicFilteredNoise(n, 0xA17C9311u, lpAlpha: 0.08f);
            float[] jetRoar = GeneratePeriodicFilteredNoise(n, 0x55E2B409u, lpAlpha: 0.12f);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float pulse = 1f + 0.14f * MathF.Sin(MathF.Tau * 19f * t);
                float sub = 0.34f * MathF.Sin(MathF.Tau * 46f * t) + 0.22f * MathF.Sin(MathF.Tau * 73f * t);
                float turbine = 0.10f * MathF.Sin(MathF.Tau * 184f * t);
                s[i] = (sub + turbine + rumbleNoise[i] * 1.85f + jetRoar[i] * 1.35f) * pulse;
            }
            NormalizePeak(s, 0.84f);
            return s;
        }

        private static float[] GenPodSlamImpact()
        {
            int n = (int)(0.62f * SampleRate);
            var s = new float[n];
            uint rng = 0x3D18A275u;
            float lp = 0f;
            float phase = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float freq = 26f + 98f * MathF.Exp(-t * 28f);
                phase += MathF.Tau * freq / SampleRate;
                float sub = MathF.Sin(phase) * MathF.Exp(-t * 6.8f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.84f + white * 0.16f;
                float crunch = (white * 0.25f + lp * 1.4f) * MathF.Exp(-t * 9.5f);
                float bell = (MathF.Sin(MathF.Tau * 210f * t) + 0.45f * MathF.Sin(MathF.Tau * 335f * t)) * MathF.Exp(-t * 14f);
                float attack = MathF.Min(1f, t / 0.002f);
                float fadeOut = u > 0.84f ? (1f - (u - 0.84f) / 0.16f) : 1f;
                s[i] = (sub * 0.85f + crunch * 0.55f + bell * 0.26f) * attack * fadeOut;
            }
            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenPodPetalBlow()
        {
            int n = (int)(0.42f * SampleRate);
            var s = new float[n];
            uint rng = 0x71B4C20Eu;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float boltSnap = MathF.Sin(MathF.Tau * (940f - 520f * MathF.Min(1f, t * 14f)) * t) * MathF.Exp(-t * 36f);
                float clang = (MathF.Sin(MathF.Tau * 412f * t) + 0.6f * MathF.Sin(MathF.Tau * 685f * t)) * MathF.Exp(-t * 16f);
                float hiss = NextSignedNoise(ref rng) * MathF.Exp(-t * 12f);
                float attack = MathF.Min(1f, t / 0.0015f);
                float fadeOut = u > 0.82f ? (1f - (u - 0.82f) / 0.18f) : 1f;
                s[i] = (boltSnap * 0.55f + clang * 0.45f + hiss * 0.48f) * attack * fadeOut;
            }
            NormalizePeak(s, 0.84f);
            return s;
        }

        private static float[] GenUiDropWaveKlaxon()
        {
            int n = (int)(0.54f * SampleRate);
            var s = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float e1 = MathF.Min(1f, t / 0.006f) * MathF.Exp(-t * 8.5f);
                float t2 = t - 0.18f;
                float e2 = t2 >= 0f ? MathF.Min(1f, t2 / 0.006f) * MathF.Exp(-t2 * 7.5f) : 0f;
                float horn1 = MathF.Sin(MathF.Tau * 392f * t) + 0.42f * MathF.Sin(MathF.Tau * 588f * t);
                float horn2 = t2 >= 0f ? (MathF.Sin(MathF.Tau * 523.25f * t2) + 0.42f * MathF.Sin(MathF.Tau * 784.88f * t2)) : 0f;
                float fadeOut = u > 0.86f ? (1f - (u - 0.86f) / 0.14f) : 1f;
                s[i] = (horn1 * e1 * 0.48f + horn2 * e2 * 0.54f) * fadeOut;
            }
            NormalizePeak(s, 0.82f);
            return s;
        }

        private static float[] GenPropMetalCrunch()
        {
            int n = (int)(0.36f * SampleRate);
            var s = new float[n];
            uint rng = 0x64B1A301u;
            float phase = 0f;
            float lp = 0f;
            float hpPrev = 0f;
            float hpOut = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.002f);
                float freq = 64f + 115f * MathF.Exp(-t * 28f);
                phase += MathF.Tau * freq / SampleRate;
                float thump = MathF.Sin(phase) * MathF.Exp(-t * 15f);
                float clang = (MathF.Sin(MathF.Tau * 430f * t) * 0.55f +
                               MathF.Sin(MathF.Tau * 795f * t) * 0.35f +
                               MathF.Sin(MathF.Tau * 1360f * t) * 0.25f) * MathF.Exp(-t * 22f);
                float tinkle = (MathF.Sin(MathF.Tau * 2920f * t) + 0.65f * MathF.Sin(MathF.Tau * 4180f * t)) *
                               MathF.Exp(-MathF.Max(0f, t - 0.012f) * 34f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.74f + white * 0.26f;
                hpOut = 0.82f * (hpOut + white - hpPrev);
                hpPrev = white;
                float crunch = lp * MathF.Exp(-t * 14f) + hpOut * 0.38f * MathF.Exp(-t * 24f);
                float fadeOut = u > 0.76f ? (1f - (u - 0.76f) / 0.24f) : 1f;
                s[i] = attack * (thump * 0.58f + clang * 0.34f + tinkle * 0.16f + crunch * 0.52f) * fadeOut;
            }
            NormalizePeak(s, 0.86f);
            return s;
        }

        private static float[] GenPropWoodSplinter()
        {
            int n = (int)(0.32f * SampleRate);
            var s = new float[n];
            uint rng = 0x64B2F902u;
            float lp = 0f;
            float hpPrev = 0f;
            float hpOut = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.68f + white * 0.32f;
                hpOut = 0.78f * (hpOut + white - hpPrev);
                hpPrev = white;

                float snap0 = MathF.Sin(MathF.Tau * 245f * t) * MathF.Exp(-t * 36f) + hpOut * MathF.Exp(-t * 42f);
                float t1 = t - 0.022f;
                float snap1 = t1 >= 0f ? (MathF.Sin(MathF.Tau * 515f * t1) * 0.5f + hpOut) * MathF.Exp(-t1 * 48f) : 0f;
                float t2 = t - 0.056f;
                float snap2 = t2 >= 0f ? (MathF.Sin(MathF.Tau * 390f * t2) * 0.45f + hpOut) * MathF.Exp(-t2 * 40f) : 0f;
                float woodyBody = (MathF.Sin(MathF.Tau * 165f * t) * 0.55f + lp * 0.75f) * MathF.Exp(-t * 18f);
                float attack = MathF.Min(1f, t / 0.0015f);
                float fadeOut = u > 0.75f ? (1f - (u - 0.75f) / 0.25f) : 1f;
                s[i] = attack * (snap0 * 0.55f + snap1 * 0.42f + snap2 * 0.30f + woodyBody * 0.48f) * fadeOut;
            }
            NormalizePeak(s, 0.85f);
            return s;
        }

        private static float[] GenPropStoneShatter()
        {
            int n = (int)(0.42f * SampleRate);
            var s = new float[n];
            uint rng = 0x64B3C703u;
            float phase = 0f;
            float lp = 0f;
            float lp2 = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.003f);
                float freq = 36f + 62f * MathF.Exp(-t * 22f);
                phase += MathF.Tau * freq / SampleRate;
                float sub = MathF.Sin(phase) * MathF.Exp(-t * 11f);
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.82f + white * 0.18f;
                lp2 = lp2 * 0.58f + white * 0.42f;
                float crumble = lp * MathF.Exp(-t * 10.5f) + lp2 * 0.42f * MathF.Exp(-t * 20f);
                float tRubble = t - 0.048f;
                float rubble2 = tRubble >= 0f ? lp2 * 0.48f * MathF.Exp(-tRubble * 16f) : 0f;
                float fadeOut = u > 0.76f ? (1f - (u - 0.76f) / 0.24f) : 1f;
                s[i] = attack * (sub * 0.68f + crumble * 0.58f + rubble2 * 0.36f) * fadeOut;
            }
            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenBuildingCollapseGroan()
        {
            int n = (int)(0.92f * SampleRate);
            var s = new float[n];
            uint rng = 0x68C0A101u;
            float phase = 0f;
            float lpLow = 0f;
            float lpMid = 0f;
            float hpPrev = 0f;
            float hpOut = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.018f);

                // Low concrete shear groan (52 Hz -> 36 Hz with slow stress modulation)
                float shearFreq = 36f + 16f * MathF.Exp(-t * 1.8f) + 3.5f * MathF.Sin(MathF.Tau * 7.5f * t);
                phase += MathF.Tau * shearFreq / SampleRate;
                float groanEnv = (0.55f + 0.45f * MathF.Sin(MathF.Tau * 3.2f * t)) * MathF.Exp(-t * 1.35f);
                float groanSub = (MathF.Sin(phase) + 0.42f * MathF.Sin(phase * 1.5f)) * groanEnv;

                float white = NextSignedNoise(ref rng);
                lpLow = lpLow * 0.94f + white * 0.06f;
                lpMid = lpMid * 0.76f + white * 0.24f;
                hpOut = 0.84f * (hpOut + white - hpPrev);
                hpPrev = white;

                float grind = (lpLow * 1.85f + lpMid * 0.45f) * (0.45f + 0.55f * MathF.Exp(-t * 2.1f));

                // Metallic rebar snaps at 0.14s, 0.39s, and 0.66s
                float t1 = t - 0.14f;
                float snap1 = t1 >= 0f
                    ? (MathF.Sin(MathF.Tau * 680f * t1) * 0.45f + MathF.Sin(MathF.Tau * 1240f * t1) * 0.30f + hpOut * 0.55f) * MathF.Exp(-t1 * 34f)
                    : 0f;
                float t2 = t - 0.39f;
                float snap2 = t2 >= 0f
                    ? (MathF.Sin(MathF.Tau * 540f * t2) * 0.48f + MathF.Sin(MathF.Tau * 1020f * t2) * 0.28f + hpOut * 0.48f) * MathF.Exp(-t2 * 29f)
                    : 0f;
                float t3 = t - 0.66f;
                float snap3 = t3 >= 0f
                    ? (MathF.Sin(MathF.Tau * 760f * t3) * 0.42f + hpOut * 0.42f) * MathF.Exp(-t3 * 26f)
                    : 0f;

                float fadeOut = u > 0.84f ? (1f - 0.82f * ((u - 0.84f) / 0.16f)) : 1f;
                s[i] = attack * (groanSub * 0.58f + grind * 0.56f + snap1 * 0.36f + snap2 * 0.38f + snap3 * 0.30f) * fadeOut;
            }

            NormalizePeak(s, 0.86f);
            return s;
        }

        private static float[] GenBuildingCollapseImpact()
        {
            int n = (int)(1.62f * SampleRate);
            var s = new float[n];
            uint rng = 0x68C0B202u;
            float phaseSub = 0f;
            float phaseBody = 0f;
            float lpDeep = 0f;
            float lpRumble = 0f;
            float lpMasonry = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.004f);

                // Heavy 28-65 Hz ground slam pitch drop + sustained earth shudder
                float subFreq = 28f + 37f * MathF.Exp(-t * 8.5f);
                phaseSub += MathF.Tau * subFreq / SampleRate;
                float subHit = MathF.Sin(phaseSub) * MathF.Exp(-t * 3.1f);

                float bodyFreq = 46f + 42f * MathF.Exp(-t * 11f);
                phaseBody += MathF.Tau * bodyFreq / SampleRate;
                float bodyThump = MathF.Sin(phaseBody) * MathF.Exp(-t * 4.4f);

                float white = NextSignedNoise(ref rng);
                lpDeep = lpDeep * 0.965f + white * 0.035f;
                lpRumble = lpRumble * 0.88f + white * 0.12f;
                lpMasonry = lpMasonry * 0.68f + white * 0.32f;

                // Cascading masonry roar: main slam + rolling rubble surges
                float cascadeEnv = 0.68f * MathF.Exp(-t * 1.45f) + 0.32f * MathF.Exp(-t * 0.72f);
                float tS1 = t - 0.14f;
                float surge1 = tS1 >= 0f ? MathF.Exp(-tS1 * 4.2f) * (0.65f * lpRumble + 0.45f * lpMasonry) : 0f;
                float tS2 = t - 0.38f;
                float surge2 = tS2 >= 0f ? MathF.Exp(-tS2 * 3.1f) * (0.55f * lpRumble + 0.40f * lpMasonry) : 0f;
                float tS3 = t - 0.74f;
                float surge3 = tS3 >= 0f ? MathF.Exp(-tS3 * 2.2f) * (0.48f * lpRumble + 0.32f * lpMasonry) : 0f;

                float roar = (lpDeep * 2.2f + lpRumble * 1.15f + lpMasonry * 0.42f) * cascadeEnv;
                float fadeOut = u > 0.86f ? (1f - 0.85f * ((u - 0.86f) / 0.14f)) : 1f;
                s[i] = attack * (subHit * 0.78f + bodyThump * 0.46f + roar * 0.62f + surge1 * 0.42f + surge2 * 0.36f + surge3 * 0.28f) * fadeOut;
            }

            NormalizePeak(s, 0.90f);
            return s;
        }

        private static float[] GeneratePeriodicFilteredNoise(int n, uint seed, float lpAlpha)
        {
            int fade = Math.Min(2048, n / 4);
            var raw = new float[n + fade];
            uint rng = seed;
            float lp = 0f;
            float lp2 = 0f;
            float smooth = Math.Clamp(lpAlpha, 0.02f, 0.12f);
            for (int i = 0; i < raw.Length; i++)
            {
                float white = NextSignedNoise(ref rng);
                lp = lp * (1f - smooth) + white * smooth;
                lp2 = lp2 * 0.90f + lp * 0.10f;
                raw[i] = lp2;
            }
            var result = new float[n];
            Array.Copy(raw, result, n);
            for (int i = 0; i < fade; i++)
            {
                float w = i / (float)fade;
                result[i] = raw[i] * w + raw[n + i] * (1f - w);
            }
            return result;
        }

        private static float[] GenVuvuzelaBlast()
        {
            // Sustained Bb3 (~233.08 Hz) plastic-brass horn note scaled dynamically by ArenaAudioSystem
            // through the Swiss Psalm (Cantique suisse) melody while firing continuously.
            const float durSec = 0.62f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0xB0B02330u;
            float p0 = 0f, p1 = 0f, p2 = 0f, p3 = 0f, pGrit = 0f;
            float lp = 0f;
            float hpPrev = 0f, hpOut = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float attack = MathF.Min(1f, t / 0.014f);
                float release = u > 0.72f ? MathF.Cos(((u - 0.72f) / 0.28f) * (MathF.PI * 0.5f)) : 1f;
                float env = attack * release;

                // Subtle lip-scoop attack + expressive Swiss horn vibrato + plastic flutter
                float scoop = 1f - 0.032f * MathF.Exp(-t * 58f);
                float vibrato = 1f + 0.008f * MathF.Sin(MathF.Tau * 5.8f * t) + 0.004f * MathF.Sin(MathF.Tau * 24f * t);
                float f0 = 233.08f * scoop * vibrato;
                p0 = (p0 + f0 / SampleRate) % 1f;
                p1 = (p1 + (f0 * 2.0f) / SampleRate) % 1f;       // brass octave harmonic
                p2 = (p2 + (f0 * 3.01f) / SampleRate) % 1f;      // nasal plastic bell formant
                p3 = (p3 + (f0 * 4.02f) / SampleRate) % 1f;      // bright horn edge
                pGrit = (pGrit + (f0 * 1.498f * 1.015f) / SampleRate) % 1f; // slight stadium overtone discord

                float saw0 = 2f * p0 - 1f;
                float saw1 = 2f * p1 - 1f;
                float bell2 = MathF.Sin(MathF.Tau * p2);
                float edge3 = 2f * p3 - 1f;
                float grit = MathF.Sin(MathF.Tau * pGrit);
                float reed = MathF.Tanh((saw0 * 0.90f + saw1 * 0.48f + bell2 * 0.36f + edge3 * 0.22f + grit * 0.14f) * 1.75f);

                float breath = NextSignedNoise(ref rng);
                lp = lp * 0.74f + breath * 0.26f;
                hpOut = 0.85f * (hpOut + lp - hpPrev);
                hpPrev = lp;

                s[i] = (reed * 0.85f + hpOut * 0.18f) * env;
            }

            NormalizePeak(s, 0.86f);
            return s;
        }

        private static float[] GenStadiumGoalHorn()
        {
            const float durSec = 1.45f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0x90A12026u;
            float pBass = 0f, pRoot = 0f, pThird = 0f, pFifth = 0f, pHigh = 0f;
            float crowdLp1 = 0f, crowdLp2 = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);

                // Dual-pulse celebratory Valais / FC Sion Bb-major alphorn-stadium fanfare
                float pulse1 = MathF.Min(1f, t / 0.025f) * (t < 0.38f ? 1f : MathF.Exp(-(t - 0.38f) * 18f));
                float pulse2 = t >= 0.42f
                    ? MathF.Min(1f, (t - 0.42f) / 0.03f) * (t < 1.10f ? 1f : MathF.Exp(-(t - 1.10f) * 7.5f))
                    : 0f;
                float hornEnv = MathF.Max(pulse1 * 0.92f, pulse2);

                float wobble = 1f + 0.004f * MathF.Sin(MathF.Tau * 6.2f * t);
                pBass = (pBass + (116.54f * wobble) / SampleRate) % 1f;  // Bb2
                pRoot = (pRoot + (233.08f * wobble) / SampleRate) % 1f;  // Bb3
                pThird = (pThird + (293.66f * wobble) / SampleRate) % 1f; // D4
                pFifth = (pFifth + (349.23f * wobble) / SampleRate) % 1f; // F4
                pHigh = (pHigh + (466.16f * wobble) / SampleRate) % 1f;  // Bb4

                float hornRaw =
                    (2f * pBass - 1f) * 0.34f +
                    (2f * pRoot - 1f) * 0.44f +
                    (2f * pThird - 1f) * 0.35f +
                    (2f * pFifth - 1f) * 0.38f +
                    (2f * pHigh - 1f) * 0.24f;
                float horn = MathF.Tanh(hornRaw * 1.45f) * hornEnv;

                // Surging crowd cheer roar underneath
                float crowdEnv = MathF.Min(1f, t / 0.14f) * (u > 0.72f ? (1f - (u - 0.72f) / 0.28f) : 1f);
                float white = NextSignedNoise(ref rng);
                crowdLp1 = crowdLp1 * 0.88f + white * 0.12f;
                crowdLp2 = crowdLp2 * 0.96f + crowdLp1 * 0.04f;
                float crowdBand = (crowdLp1 - crowdLp2) * 2.4f * crowdEnv;

                float tailFade = u > 0.90f ? (1f - (u - 0.90f) / 0.10f) : 1f;
                s[i] = (horn * 0.78f + crowdBand * 0.56f) * tailFade;
            }

            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenFireworkMortarThump()
        {
            const float durSec = 0.34f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0xF1AE0001u;
            float phase = 0f;
            float tubePhase = 0f;
            float lp = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);

                // Hollow mortar tube resonance sweeping 98 Hz -> 38 Hz
                float freq = 38f + 60f * MathF.Exp(-t * 17f);
                phase += MathF.Tau * freq / SampleRate;
                float bodyEnv = MathF.Min(1f, t / 0.005f) * MathF.Exp(-t * 13.5f);
                float body = MathF.Sin(phase) * bodyEnv;

                // Steel/cardboard launch tube overtone
                float tubeFreq = 188f + 42f * MathF.Exp(-t * 24f);
                tubePhase += MathF.Tau * tubeFreq / SampleRate;
                float tube = MathF.Sin(tubePhase) * MathF.Exp(-t * 26f) * 0.24f;

                // Pressurized lift-charge pop
                float white = NextSignedNoise(ref rng);
                lp = lp * 0.72f + white * 0.28f;
                float pop = lp * MathF.Exp(-t * 36f) * 0.65f;

                float tailFade = u > 0.78f ? (1f - (u - 0.78f) / 0.22f) : 1f;
                s[i] = MathF.Tanh((body * 0.95f + tube + pop) * 1.25f) * tailFade;
            }

            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenFireworkBurstBoom()
        {
            const float durSec = 0.92f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0xF1AE0002u;
            float subPhase = 0f;
            float lp1 = 0f;
            float lp2 = 0f;
            float hpPrev = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);

                // Sharp initial shell break crack (first ~25 ms)
                float white = NextSignedNoise(ref rng);
                float hp = white - hpPrev;
                hpPrev = white;
                float crack = (white * 0.70f + hp * 0.30f) * MathF.Exp(-t * 58f) * 1.15f;

                // Punchy concussive chest-thump sweeping 115 Hz -> 32 Hz
                float subFreq = 32f + 83f * MathF.Exp(-t * 15f);
                subPhase += MathF.Tau * subFreq / SampleRate;
                float sub = MathF.Sin(subPhase) * MathF.Min(1f, t / 0.004f) * MathF.Exp(-t * 6.8f) * 0.92f;

                // Low-passed rolling alpine canyon rumble
                lp1 = lp1 * 0.91f + white * 0.09f;
                lp2 = lp2 * 0.965f + lp1 * 0.035f;
                float rumbleEnv = MathF.Min(1f, t / 0.025f) * MathF.Exp(-t * 4.2f);
                float rumble = (lp1 * 0.55f + lp2 * 1.35f) * rumbleEnv * 1.10f;

                float tailFade = u > 0.76f ? (1f - (u - 0.76f) / 0.24f) : 1f;
                s[i] = MathF.Tanh((crack + sub + rumble) * 1.18f) * tailFade;
            }

            NormalizePeak(s, 0.90f);
            return s;
        }

        private static float[] GenFireworkCrackleBurst()
        {
            const float durSec = 0.78f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0xF1AE0003u;

            // 46 dense staggered titanium dragon-egg micro-snaps concentrated in [0.02, 0.62] s
            const int popCount = 46;
            for (int p = 0; p < popCount; p++)
            {
                float rTime = NextSignedNoise(ref rng) * 0.5f + 0.5f;
                float startSec = 0.015f + MathF.Pow(rTime, 0.85f) * 0.58f;
                int startIdx = Math.Clamp((int)(startSec * SampleRate), 0, n - 1);
                int popLen = Math.Min((int)(0.022f * SampleRate), n - startIdx);

                float amp = 0.45f + 0.55f * (NextSignedNoise(ref rng) * 0.5f + 0.5f);
                float pingFreq = 1100f + 1800f * (NextSignedNoise(ref rng) * 0.5f + 0.5f);
                float prev = 0f;

                for (int k = 0; k < popLen; k++)
                {
                    float lt = k / (float)SampleRate;
                    float env = MathF.Exp(-lt * 230f);
                    float w = NextSignedNoise(ref rng);
                    float crisp = w - 0.55f * prev;
                    prev = w;
                    float ping = MathF.Sin(MathF.Tau * pingFreq * lt) * MathF.Exp(-lt * 320f) * 0.35f;
                    s[startIdx + k] += (crisp * 0.85f + ping) * amp * env;
                }
            }

            // Soft air-sizzle bed underneath the pops
            float prevBed = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);
                float w = NextSignedNoise(ref rng);
                float hp = w - 0.7f * prevBed;
                prevBed = w;
                float bedEnv = MathF.Min(1f, t / 0.02f) * MathF.Exp(-t * 6.5f);
                float tailFade = u > 0.80f ? (1f - (u - 0.80f) / 0.20f) : 1f;
                s[i] = MathF.Tanh((s[i] + hp * 0.12f * bedEnv) * 1.15f) * tailFade;
            }

            NormalizePeak(s, 0.88f);
            return s;
        }

        private static float[] GenFireworkAscentWhistle()
        {
            const float durSec = 0.62f;
            int n = (int)(durSec * SampleRate);
            var s = new float[n];
            uint rng = 0xF1AE0004u;
            float phase = 0f;
            float lp = 0f;

            for (int i = 0; i < n; i++)
            {
                float t = i / (float)SampleRate;
                float u = i / (float)(n - 1);

                // Rising screaming pyrotechnic whistle 1120 Hz -> 2680 Hz with mild flutter
                float flutter = 1f + 0.018f * MathF.Sin(MathF.Tau * 29f * t);
                float freq = (1120f + 1560f * MathF.Pow(u, 0.88f)) * flutter;
                phase += MathF.Tau * freq / SampleRate;

                float attack = MathF.Min(1f, t / 0.035f);
                float decay = u > 0.70f ? MathF.Max(0f, 1f - (u - 0.70f) / 0.30f) : 1f;
                float env = attack * decay;

                float tone = MathF.Sin(phase) * 0.72f
                           + MathF.Sin(phase * 2f) * 0.22f
                           + MathF.Sin(phase * 3f) * 0.08f;

                float white = NextSignedNoise(ref rng);
                lp = lp * 0.65f + white * 0.35f;
                float hiss = (white - lp) * 0.24f;

                s[i] = MathF.Tanh((tone + hiss) * 1.05f) * env;
            }

            NormalizePeak(s, 0.84f);
            return s;
        }

        private static float NextSignedNoise(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return ((state & 0xFFFFu) / 32767.5f) - 1f;
        }

        private static void NormalizePeak(float[] samples, float targetPeak)
        {
            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak > 1e-6f)
            {
                float scale = targetPeak / peak;
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] *= scale;
                }
            }
        }

        private static void ClampNormalizePeak(float[] samples, float maxPeak)
        {
            float peak = 0f;
            for (int i = 0; i < samples.Length; i++)
            {
                float a = MathF.Abs(samples[i]);
                if (a > peak) peak = a;
            }
            if (peak > maxPeak && peak > 1e-6f)
            {
                float scale = maxPeak / peak;
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] *= scale;
                }
            }
        }

        private static byte[] FloatToPcm16(ReadOnlySpan<float> samples)
        {
            var bytes = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                float clamped = Math.Clamp(samples[i], -1f, 1f);
                short val = (short)MathF.Round(clamped * 32767f);
                bytes[i * 2] = (byte)(val & 0xFF);
                bytes[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
            }
            return bytes;
        }
    }
}
