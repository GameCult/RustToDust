using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace RustToDust.Core.Fireworks
{
    public readonly record struct HpssResult(
        float[] HarmonicMag,
        float[] PercussiveMag,
        int NumFrames,
        int NumBins);

    /// <summary>
    /// Zero-dependency pure-C# DSP primitives: radix-2 Cooley-Tukey FFT, Hann window,
    /// 40-band Mel filterbank + 13 DCT-II MFCCs, 12-bin Pitch-Class Chroma projection,
    /// and Fitzgerald (2010) 1D median-filter HPSS with soft Wiener masks.
    /// </summary>
    public static class FftDsp
    {
        public const int DefaultFftSize = 2048;
        public const int DefaultHopSize = 512;
        public const int DefaultMelBands = 40;
        public const int DefaultMfccCount = 13;
        public const int ChromaBins = 12;

        private static readonly int[] BitRev2048 = BuildBitReversal(DefaultFftSize);
        private static readonly float[] TwiddleCos2048 = BuildTwiddleCos(DefaultFftSize);
        private static readonly float[] TwiddleSin2048 = BuildTwiddleSin(DefaultFftSize);

        private static int[] BuildBitReversal(int n)
        {
            int bits = 0;
            for (int t = n; t > 1; t >>= 1)
            {
                bits++;
            }

            var table = new int[n];
            for (int i = 0; i < n; i++)
            {
                int x = i;
                int r = 0;
                for (int b = 0; b < bits; b++)
                {
                    r = (r << 1) | (x & 1);
                    x >>= 1;
                }
                table[i] = r;
            }
            return table;
        }

        private static float[] BuildTwiddleCos(int n)
        {
            int half = n >> 1;
            var table = new float[half];
            double scale = -2.0 * Math.PI / n;
            for (int k = 0; k < half; k++)
            {
                table[k] = (float)Math.Cos(scale * k);
            }
            return table;
        }

        private static float[] BuildTwiddleSin(int n)
        {
            int half = n >> 1;
            var table = new float[half];
            double scale = -2.0 * Math.PI / n;
            for (int k = 0; k < half; k++)
            {
                table[k] = (float)Math.Sin(scale * k);
            }
            return table;
        }

        public static float[] CreateHannWindow(int size)
        {
            if (size <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(size));
            }
            var w = new float[size];
            if (size == 1)
            {
                w[0] = 1f;
                return w;
            }
            double denom = size - 1;
            for (int i = 0; i < size; i++)
            {
                w[i] = (float)(0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / denom)));
            }
            return w;
        }

        /// <summary>
        /// In-place radix-2 Cooley-Tukey forward FFT. Length must be a power of two.
        /// </summary>
        public static void FftInPlace(Span<float> real, Span<float> imag)
        {
            int n = real.Length;
            if (n != imag.Length || n <= 0 || (n & (n - 1)) != 0)
            {
                throw new ArgumentException("FFT length must be a positive power of two and real/imag lengths must match.");
            }
            if (n == 1)
            {
                return;
            }

            if (n == DefaultFftSize)
            {
                FftInPlace2048(real, imag);
                return;
            }

            // General power-of-2 bit-reversal permutation
            int j = 0;
            for (int i = 1; i < n; i++)
            {
                int bit = n >> 1;
                while ((j & bit) != 0)
                {
                    j ^= bit;
                    bit >>= 1;
                }
                j ^= bit;
                if (i < j)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                int halfLen = len >> 1;
                double ang = -2.0 * Math.PI / len;
                float wStepR = (float)Math.Cos(ang);
                float wStepI = (float)Math.Sin(ang);

                for (int i = 0; i < n; i += len)
                {
                    float wR = 1f;
                    float wI = 0f;
                    for (int k = 0; k < halfLen; k++)
                    {
                        int uIdx = i + k;
                        int vIdx = uIdx + halfLen;
                        float uR = real[uIdx];
                        float uI = imag[uIdx];
                        float vR = real[vIdx] * wR - imag[vIdx] * wI;
                        float vI = real[vIdx] * wI + imag[vIdx] * wR;

                        real[uIdx] = uR + vR;
                        imag[uIdx] = uI + vI;
                        real[vIdx] = uR - vR;
                        imag[vIdx] = uI - vI;

                        float nextWR = wR * wStepR - wI * wStepI;
                        wI = wR * wStepI + wI * wStepR;
                        wR = nextWR;
                    }
                }
            }
        }

        private static void FftInPlace2048(Span<float> real, Span<float> imag)
        {
            const int n = DefaultFftSize;
            int[] bitRev = BitRev2048;
            float[] twCos = TwiddleCos2048;
            float[] twSin = TwiddleSin2048;

            for (int i = 0; i < n; i++)
            {
                int j = bitRev[i];
                if (i < j)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            for (int len = 2; len <= n; len <<= 1)
            {
                int halfLen = len >> 1;
                int twStride = n / len;
                for (int i = 0; i < n; i += len)
                {
                    int twIdx = 0;
                    for (int k = 0; k < halfLen; k++)
                    {
                        float wR = twCos[twIdx];
                        float wI = twSin[twIdx];
                        twIdx += twStride;

                        int uIdx = i + k;
                        int vIdx = uIdx + halfLen;
                        float uR = real[uIdx];
                        float uI = imag[uIdx];
                        float vr = real[vIdx];
                        float vi = imag[vIdx];
                        float tR = vr * wR - vi * wI;
                        float tI = vr * wI + vi * wR;

                        real[uIdx] = uR + tR;
                        imag[uIdx] = uI + tI;
                        real[vIdx] = uR - tR;
                        imag[vIdx] = uI - tI;
                    }
                }
            }
        }

        public static void ComputeMagnitudeSpectrum(
            ReadOnlySpan<float> real,
            ReadOnlySpan<float> imag,
            Span<float> magnitudes)
        {
            int count = magnitudes.Length;
            for (int i = 0; i < count; i++)
            {
                float r = real[i];
                float im = imag[i];
                magnitudes[i] = MathF.Sqrt(r * r + im * im);
            }
        }

        /// <summary>
        /// Fitzgerald (2010) 1D median-filter Harmonic/Percussive Source Separation
        /// with soft Wiener masks. Input is row-major [frame * numBins + bin].
        /// 100% deterministic.
        /// </summary>
        public static HpssResult ComputeHpss(
            ReadOnlySpan<float> magnitudeSpectrogram,
            int numFrames,
            int numBins,
            int harmonicKernel = 17,
            int percussiveKernel = 17,
            float wienerPower = 2f)
        {
            if (numFrames <= 0 || numBins <= 0)
            {
                return new HpssResult(Array.Empty<float>(), Array.Empty<float>(), 0, 0);
            }

            int total = numFrames * numBins;
            if (magnitudeSpectrogram.Length < total)
            {
                throw new ArgumentException("Spectrogram buffer smaller than numFrames * numBins.");
            }

            int lh = Math.Max(1, harmonicKernel | 1);
            int lp = Math.Max(1, percussiveKernel | 1);
            int halfH = lh >> 1;
            int halfP = lp >> 1;

            float[] input = magnitudeSpectrogram.Slice(0, total).ToArray();
            return ComputeHpssCore(input, numFrames, numBins, lh, lp, wienerPower);
        }

        internal static HpssResult ComputeHpssFromArray(
            float[] input,
            int numFrames,
            int numBins,
            int harmonicKernel = 17,
            int percussiveKernel = 17,
            float wienerPower = 2f)
        {
            if (numFrames <= 0 || numBins <= 0)
            {
                return new HpssResult(Array.Empty<float>(), Array.Empty<float>(), 0, 0);
            }
            int lh = Math.Max(1, harmonicKernel | 1);
            int lp = Math.Max(1, percussiveKernel | 1);
            return ComputeHpssCore(input, numFrames, numBins, lh, lp, wienerPower);
        }

        private static HpssResult ComputeHpssCore(
            float[] input,
            int numFrames,
            int numBins,
            int lh,
            int lp,
            float wienerPower)
        {
            int total = numFrames * numBins;
            var harmonicMag = new float[total];
            var percussiveMag = new float[total];
            var hMedianT = new float[total]; // transposed [bin * numFrames + frame]
            var inputT = new float[total];   // transposed [bin * numFrames + frame]

            // Transpose input [numFrames x numBins] -> inputT [numBins x numFrames] in 32x32 cache-friendly tiles
            const int tile = 32;
            int tTiles = (numFrames + tile - 1) / tile;
            Action<int> transposeTile = tt =>
            {
                int t0 = tt * tile;
                int t1 = Math.Min(numFrames, t0 + tile);
                for (int f0 = 0; f0 < numBins; f0 += tile)
                {
                    int f1 = Math.Min(numBins, f0 + tile);
                    for (int t = t0; t < t1; t++)
                    {
                        int srcRow = t * numBins;
                        for (int f = f0; f < f1; f++)
                        {
                            inputT[f * numFrames + t] = input[srcRow + f];
                        }
                    }
                }
            };

            if (numFrames >= 256)
            {
                Parallel.For(0, tTiles, transposeTile);
            }
            else
            {
                for (int tt = 0; tt < tTiles; tt++) transposeTile(tt);
            }

            // Pass 1: Temporal sliding-window median along contiguous rows of inputT [bin, t]
            Action<int> harmonicPass = f =>
            {
                int rowOff = f * numFrames;
                SlidingMedian1D(
                    inputT.AsSpan(rowOff, numFrames),
                    hMedianT.AsSpan(rowOff, numFrames),
                    lh);
            };

            if (numFrames >= 256)
            {
                Parallel.For(0, numBins, harmonicPass);
            }
            else
            {
                for (int f = 0; f < numBins; f++) harmonicPass(f);
            }

            // Pass 2: Frequency sliding-window median along contiguous rows of input [t, bin] + Wiener soft masks
            bool isPowerTwo = MathF.Abs(wienerPower - 2f) < 1e-5f;
            Action<int> percussivePass = t =>
            {
                int rowOff = t * numBins;
                Span<float> pMedRow = numBins <= 1025 ? stackalloc float[numBins] : new float[numBins];
                SlidingMedian1D(input.AsSpan(rowOff, numBins), pMedRow, lp);

                for (int f = 0; f < numBins; f++)
                {
                    float hMed = hMedianT[f * numFrames + t];
                    float pMed = pMedRow[f];
                    float hp = isPowerTwo ? hMed * hMed : MathF.Pow(hMed, wienerPower);
                    float pp = isPowerTwo ? pMed * pMed : MathF.Pow(pMed, wienerPower);
                    float denom = hp + pp + 1e-12f;
                    float s = input[rowOff + f];

                    harmonicMag[rowOff + f] = s * (hp / denom);
                    percussiveMag[rowOff + f] = s * (pp / denom);
                }
            };

            if (numFrames >= 256)
            {
                Parallel.For(0, numFrames, percussivePass);
            }
            else
            {
                for (int t = 0; t < numFrames; t++) percussivePass(t);
            }

            return new HpssResult(harmonicMag, percussiveMag, numFrames, numBins);
        }

        /// <summary>
        /// Exact 1D sliding-window median filter using an incrementally maintained sorted window
        /// (O(N * L) worst-case, ~O(N) on smooth/silent regions, zero heap allocation).
        /// </summary>
        private static void SlidingMedian1D(ReadOnlySpan<float> src, Span<float> dst, int kernelSize)
        {
            int n = src.Length;
            if (n == 0) return;
            int k = Math.Max(1, kernelSize | 1);
            if (k == 1)
            {
                src.CopyTo(dst);
                return;
            }

            int half = k >> 1;
            Span<float> sorted = k <= 65 ? stackalloc float[k] : new float[k];

            // Build initial sorted window for index 0
            for (int j = 0; j < k; j++)
            {
                int idx = j - half;
                if (idx < 0) idx = 0;
                else if (idx >= n) idx = n - 1;
                float v = src[idx];
                int pos = j;
                while (pos > 0 && sorted[pos - 1] > v)
                {
                    sorted[pos] = sorted[pos - 1];
                    pos--;
                }
                sorted[pos] = v;
            }
            dst[0] = sorted[half];

            for (int i = 1; i < n; i++)
            {
                int outIdx = i - 1 - half;
                if (outIdx < 0) outIdx = 0;
                int inIdx = i + half;
                if (inIdx >= n) inIdx = n - 1;

                float outVal = src[outIdx];
                float inVal = src[inIdx];

                if (outVal != inVal)
                {
                    // Binary search for outVal in sorted[0..k-1]
                    int lo = 0;
                    int hi = k - 1;
                    int r = 0;
                    while (lo <= hi)
                    {
                        int mid = (lo + hi) >> 1;
                        float mv = sorted[mid];
                        if (mv < outVal) lo = mid + 1;
                        else if (mv > outVal) hi = mid - 1;
                        else { r = mid; break; }
                    }

                    if (inVal > outVal)
                    {
                        while (r < k - 1 && sorted[r + 1] < inVal)
                        {
                            sorted[r] = sorted[r + 1];
                            r++;
                        }
                        sorted[r] = inVal;
                    }
                    else
                    {
                        while (r > 0 && sorted[r - 1] > inVal)
                        {
                            sorted[r] = sorted[r - 1];
                            r--;
                        }
                        sorted[r] = inVal;
                    }
                }

                dst[i] = sorted[half];
            }
        }

        /// <summary>
        /// Zero-allocation QuickSelect median on a small span (mutates <paramref name="buf"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float FastMedian(Span<float> buf)
        {
            int n = buf.Length;
            int target = n >> 1;
            int left = 0;
            int right = n - 1;

            while (left < right)
            {
                int mid = (left + right) >> 1;
                // Median-of-three pivot
                if (buf[mid] < buf[left]) (buf[left], buf[mid]) = (buf[mid], buf[left]);
                if (buf[right] < buf[left]) (buf[left], buf[right]) = (buf[right], buf[left]);
                if (buf[right] < buf[mid]) (buf[mid], buf[right]) = (buf[right], buf[mid]);

                float pivot = buf[mid];
                int i = left;
                int j = right;
                while (i <= j)
                {
                    while (buf[i] < pivot) i++;
                    while (buf[j] > pivot) j--;
                    if (i <= j)
                    {
                        (buf[i], buf[j]) = (buf[j], buf[i]);
                        i++;
                        j--;
                    }
                }

                if (j < target) left = i;
                if (target < i) right = j;
            }

            return buf[target];
        }

        public sealed class MelFilterbank
        {
            private readonly int _melBands;
            private readonly int _mfccCount;
            private readonly int[] _binStart;
            private readonly int[] _binEnd;
            private readonly float[][] _weights;
            private readonly float[] _dctMatrix; // [mfccCount * melBands]

            public int MelBands => _melBands;
            public int MfccCount => _mfccCount;

            public MelFilterbank(
                int sampleRate,
                int fftSize = DefaultFftSize,
                int maxBins = DefaultFftSize / 2 + 1,
                int melBands = DefaultMelBands,
                int mfccCount = DefaultMfccCount,
                float minFreqHz = 20f,
                float maxFreqHz = 12000f)
            {
                _melBands = melBands;
                _mfccCount = mfccCount;
                _binStart = new int[melBands];
                _binEnd = new int[melBands];
                _weights = new float[melBands][];

                float nyquist = sampleRate * 0.5f;
                float fMax = MathF.Min(maxFreqHz, nyquist);
                float melMin = HzToMel(minFreqHz);
                float melMax = HzToMel(fMax);

                var binPoints = new float[melBands + 2];
                for (int m = 0; m < melBands + 2; m++)
                {
                    float mel = melMin + (melMax - melMin) * m / (melBands + 1);
                    float hz = MelToHz(mel);
                    binPoints[m] = hz * fftSize / sampleRate;
                }

                for (int m = 0; m < melBands; m++)
                {
                    float left = binPoints[m];
                    float center = binPoints[m + 1];
                    float right = binPoints[m + 2];

                    int start = Math.Clamp((int)MathF.Floor(left), 0, maxBins - 1);
                    int end = Math.Clamp((int)MathF.Ceiling(right), start, maxBins - 1);
                    _binStart[m] = start;
                    _binEnd[m] = end;

                    int len = end - start + 1;
                    var w = new float[len];
                    float upDenom = MathF.Max(1e-5f, center - left);
                    float downDenom = MathF.Max(1e-5f, right - center);
                    for (int i = 0; i < len; i++)
                    {
                        float bin = start + i;
                        if (bin >= left && bin <= center)
                        {
                            w[i] = (bin - left) / upDenom;
                        }
                        else if (bin > center && bin <= right)
                        {
                            w[i] = (right - bin) / downDenom;
                        }
                    }
                    _weights[m] = w;
                }

                _dctMatrix = new float[mfccCount * melBands];
                float norm = MathF.Sqrt(2f / melBands);
                for (int c = 0; c < mfccCount; c++)
                {
                    for (int m = 0; m < melBands; m++)
                    {
                        _dctMatrix[c * melBands + m] = norm * MathF.Cos(MathF.PI * c * (m + 0.5f) / melBands);
                    }
                }
            }

            public void ComputeMfcc(
                ReadOnlySpan<float> magnitudes,
                Span<float> logMelScratch,
                Span<float> mfccOut)
            {
                int availBins = magnitudes.Length;
                for (int m = 0; m < _melBands; m++)
                {
                    int start = _binStart[m];
                    int end = Math.Min(_binEnd[m], availBins - 1);
                    float[] w = _weights[m];
                    float sum = 0f;
                    for (int b = start; b <= end; b++)
                    {
                        float mag = magnitudes[b];
                        sum += mag * mag * w[b - start];
                    }
                    logMelScratch[m] = MathF.Log(sum + 1e-10f);
                }

                for (int c = 0; c < _mfccCount; c++)
                {
                    int row = c * _melBands;
                    float acc = 0f;
                    for (int m = 0; m < _melBands; m++)
                    {
                        acc += _dctMatrix[row + m] * logMelScratch[m];
                    }
                    mfccOut[c] = acc;
                }
            }

            private static float HzToMel(float hz) => 2595f * MathF.Log10(1f + hz / 700f);
            private static float MelToHz(float mel) => 700f * (MathF.Pow(10f, mel / 2595f) - 1f);
        }

        public sealed class ChromaProjector
        {
            private readonly int _minBin;
            private readonly int _maxBin;
            private readonly int[] _binPitchClass;
            private readonly float[] _binWeight;

            public ChromaProjector(
                int sampleRate,
                int fftSize = DefaultFftSize,
                int maxBins = DefaultFftSize / 2 + 1,
                float minFreqHz = 65.41f,
                float maxFreqHz = 4186.01f)
            {
                float binHz = (float)sampleRate / fftSize;
                _minBin = Math.Clamp((int)MathF.Ceiling(minFreqHz / binHz), 1, maxBins - 1);
                _maxBin = Math.Clamp((int)MathF.Floor(maxFreqHz / binHz), _minBin, maxBins - 1);

                int count = _maxBin - _minBin + 1;
                _binPitchClass = new int[count];
                _binWeight = new float[count];

                for (int i = 0; i < count; i++)
                {
                    int bin = _minBin + i;
                    float freq = bin * binHz;
                    float midi = 69f + 12f * MathF.Log2(freq / 440f);
                    int nearestMidi = (int)MathF.Round(midi);
                    float dist = MathF.Abs(midi - nearestMidi);
                    int pc = ((nearestMidi % 12) + 12) % 12;
                    _binPitchClass[i] = pc;
                    _binWeight[i] = MathF.Exp(-2.0f * dist * dist);
                }
            }

            public void ComputeChroma(ReadOnlySpan<float> magnitudes, Span<float> chromaOut)
            {
                chromaOut.Clear();
                int end = Math.Min(_maxBin, magnitudes.Length - 1);
                for (int bin = _minBin; bin <= end; bin++)
                {
                    int idx = bin - _minBin;
                    float mag = magnitudes[bin];
                    chromaOut[_binPitchClass[idx]] += mag * mag * _binWeight[idx];
                }

                float normSq = 0f;
                for (int p = 0; p < ChromaBins; p++)
                {
                    normSq += chromaOut[p] * chromaOut[p];
                }
                if (normSq > 1e-12f)
                {
                    float invNorm = 1f / MathF.Sqrt(normSq);
                    for (int p = 0; p < ChromaBins; p++)
                    {
                        chromaOut[p] *= invNorm;
                    }
                }
            }
        }
    }
}
