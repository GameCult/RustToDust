using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace RustToDust.Client;

/// <summary>
/// Native Godot 4.9 audio file loader &amp; PCM decoder supporting <c>.wav</c>, <c>.ogg</c>,
/// and <c>.mp3</c> via <c>LoadFromBuffer</c> + <see cref="AudioStreamPlayback.MixAudio"/>
/// with zero external NuGet dependencies and zero ffmpeg processes.
/// </summary>
public static class GodotAudioPcmLoader
{
    public const int MixChunkFrames = 4096;
    public const float MaxDecodeDurationSec = 15f * 60f; // 15-minute safety cap

    public readonly record struct DecodedAudioTrack(
        AudioStream Stream,
        float[] Left,
        float[] Right,
        int SampleRate,
        float DurationSec,
        string DisplayName);

    /// <summary>
    /// Loads a <c>.wav</c>, <c>.ogg</c>, or <c>.mp3</c> file from an OS path or Godot
    /// <c>res://</c>/<c>user://</c> path and decodes stereo float PCM at <see cref="AudioServer.GetMixRate"/>.
    /// Safe to call from a background worker thread once bytes are read.
    /// </summary>
    public static DecodedAudioTrack LoadAndDecode(string rawPath, int? sampleRateOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Audio file path cannot be empty.", nameof(rawPath));
        }

        string path = rawPath.Trim().Trim('"');
        byte[] bytes = ReadFileBytes(path);
        if (bytes.Length == 0)
        {
            throw new InvalidDataException($"Audio file '{path}' is empty.");
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        AudioStream stream = BuildAudioStreamFromBytes(bytes, ext, path);

        int sampleRate = sampleRateOverride is > 0
            ? sampleRateOverride.Value
            : ResolveMixRate();

        (float[] left, float[] right) = DecodeStreamToStereoFloat(stream, sampleRate);
        if (left.Length == 0)
        {
            throw new InvalidDataException($"Godot decoded 0 PCM frames from '{path}'.");
        }

        float durationSec = (float)left.Length / sampleRate;
        string displayName = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = path;
        }

        return new DecodedAudioTrack(stream, left, right, sampleRate, durationSec, displayName);
    }

    /// <summary>
    /// Wraps stereo float PCM (<c>[-1, +1]</c>) into a non-looping 16-bit stereo <see cref="AudioStreamWav"/>
    /// suitable for synchronized <see cref="AudioStreamPlayer"/> playback.
    /// </summary>
    public static AudioStreamWav BuildAudioStreamFromStereoFloat(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        int sampleRate)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        }

        int frames = Math.Min(left.Length, right.Length);
        var pcm16 = new byte[frames * 4]; // 2 channels * 2 bytes/sample
        for (int i = 0; i < frames; i++)
        {
            float l = float.IsFinite(left[i]) ? Math.Clamp(left[i], -1f, 1f) : 0f;
            float r = float.IsFinite(right[i]) ? Math.Clamp(right[i], -1f, 1f) : 0f;
            short sL = (short)MathF.Round(l * 32767f);
            short sR = (short)MathF.Round(r * 32767f);

            int o = i * 4;
            pcm16[o] = (byte)(sL & 0xFF);
            pcm16[o + 1] = (byte)((sL >> 8) & 0xFF);
            pcm16[o + 2] = (byte)(sR & 0xFF);
            pcm16[o + 3] = (byte)((sR >> 8) & 0xFF);
        }

        return new AudioStreamWav
        {
            Format = AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = sampleRate,
            Stereo = true,
            LoopMode = AudioStreamWav.LoopModeEnum.Disabled,
            Data = pcm16
        };
    }

    private static byte[] ReadFileBytes(string path)
    {
        if (path.StartsWith("res://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("user://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Godot.FileAccess.FileExists(path))
            {
                throw new FileNotFoundException($"Godot resource audio file not found: '{path}'.", path);
            }
            byte[] data = Godot.FileAccess.GetFileAsBytes(path);
            if (data.Length == 0)
            {
                throw new IOException($"Failed reading Godot resource audio file '{path}' (err={Godot.FileAccess.GetOpenError()}).");
            }
            return data;
        }

        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Audio file not found: '{fullPath}'.", fullPath);
        }
        return File.ReadAllBytes(fullPath);
    }

    private static AudioStream BuildAudioStreamFromBytes(byte[] bytes, string ext, string sourcePath)
    {
        string format = ResolveFormat(bytes, ext);
        switch (format)
        {
            case ".wav":
            {
                AudioStreamWav? wav = AudioStreamWav.LoadFromBuffer(bytes);
                if (wav is null)
                {
                    throw new InvalidDataException($"AudioStreamWav.LoadFromBuffer failed for '{sourcePath}'.");
                }
                wav.LoopMode = AudioStreamWav.LoopModeEnum.Disabled;
                return wav;
            }
            case ".ogg":
            {
                AudioStreamOggVorbis? ogg = AudioStreamOggVorbis.LoadFromBuffer(bytes);
                if (ogg is null)
                {
                    throw new InvalidDataException($"AudioStreamOggVorbis.LoadFromBuffer failed for '{sourcePath}'.");
                }
                ogg.Loop = false;
                return ogg;
            }
            case ".mp3":
            {
                AudioStreamMP3? mp3 = AudioStreamMP3.LoadFromBuffer(bytes);
                if (mp3 is null)
                {
                    throw new InvalidDataException($"AudioStreamMP3.LoadFromBuffer failed for '{sourcePath}'.");
                }
                mp3.Loop = false;
                return mp3;
            }
            default:
                throw new NotSupportedException(
                    $"Unsupported audio format '{ext}' for '{sourcePath}'. Supported formats: .wav, .ogg, .mp3.");
        }
    }

    private static string ResolveFormat(byte[] bytes, string ext)
    {
        if (ext is ".wav" or ".ogg" or ".mp3")
        {
            return ext;
        }

        if (bytes.Length >= 4)
        {
            if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F')
            {
                return ".wav";
            }
            if (bytes[0] == (byte)'O' && bytes[1] == (byte)'g' && bytes[2] == (byte)'g' && bytes[3] == (byte)'S')
            {
                return ".ogg";
            }
            if ((bytes[0] == (byte)'I' && bytes[1] == (byte)'D' && bytes[2] == (byte)'3') ||
                (bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0))
            {
                return ".mp3";
            }
        }

        return ext;
    }

    private static int ResolveMixRate()
    {
        float rate = AudioServer.GetMixRate();
        if (!float.IsFinite(rate) || rate < 8000f || rate > 192000f)
        {
            return 44100;
        }
        return (int)MathF.Round(rate);
    }

    private static (float[] Left, float[] Right) DecodeStreamToStereoFloat(AudioStream stream, int sampleRate)
    {
        AudioStreamPlayback? playback = stream.InstantiatePlayback();
        if (playback is null)
        {
            throw new InvalidOperationException("AudioStream.InstantiatePlayback returned null.");
        }

        int hardMaxFrames = (int)(MaxDecodeDurationSec * sampleRate);
        double streamLengthSec = stream.GetLength();
        int expectedFrames = streamLengthSec > 0.01 && double.IsFinite(streamLengthSec)
            ? (int)Math.Min((double)hardMaxFrames, Math.Ceiling(streamLengthSec * sampleRate))
            : hardMaxFrames;
        int frameCap = streamLengthSec > 0.01 && double.IsFinite(streamLengthSec)
            ? Math.Min(hardMaxFrames, expectedFrames + sampleRate / 2)
            : hardMaxFrames;

        var chunks = new List<Vector2[]>(Math.Max(16, expectedFrames / MixChunkFrames + 1));
        int totalFrames = 0;
        int consecutiveZeroChunks = 0;

        playback.Start(0.0);
        try
        {
            while (totalFrames < frameCap)
            {
                int remaining = frameCap - totalFrames;
                int reqFrames = Math.Min(MixChunkFrames, remaining);
                Vector2[] mixed = playback.MixAudio(1.0f, reqFrames);
                if (mixed is null || mixed.Length == 0)
                {
                    break;
                }

                // Detect trailing silence padding once past known stream length
                if (totalFrames >= expectedFrames && IsChunkSilent(mixed))
                {
                    consecutiveZeroChunks++;
                    if (consecutiveZeroChunks >= 2)
                    {
                        break;
                    }
                }
                else
                {
                    consecutiveZeroChunks = 0;
                }

                chunks.Add(mixed);
                totalFrames += mixed.Length;

                if (mixed.Length < reqFrames || playback.GetLoopCount() > 0 || !playback.IsPlaying())
                {
                    break;
                }
            }
        }
        finally
        {
            playback.Stop();
        }

        // Trim to expectedFrames if known and stream padded trailing zero samples
        int finalFrames = streamLengthSec > 0.01 && totalFrames > expectedFrames
            ? expectedFrames
            : totalFrames;

        var left = new float[finalFrames];
        var right = new float[finalFrames];
        int cursor = 0;
        for (int c = 0; c < chunks.Count && cursor < finalFrames; c++)
        {
            Vector2[] chunk = chunks[c];
            int copyCount = Math.Min(chunk.Length, finalFrames - cursor);
            for (int i = 0; i < copyCount; i++)
            {
                Vector2 sample = chunk[i];
                left[cursor + i] = float.IsFinite(sample.X) ? sample.X : 0f;
                right[cursor + i] = float.IsFinite(sample.Y) ? sample.Y : 0f;
            }
            cursor += copyCount;
        }

        return (left, right);
    }

    private static bool IsChunkSilent(Vector2[] chunk)
    {
        for (int i = 0; i < chunk.Length; i++)
        {
            if (MathF.Abs(chunk[i].X) > 1e-6f || MathF.Abs(chunk[i].Y) > 1e-6f)
            {
                return false;
            }
        }
        return true;
    }
}
