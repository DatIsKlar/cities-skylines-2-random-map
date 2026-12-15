using System;
using System.Runtime.CompilerServices;

namespace RandomMap.Generation
{
    /// <summary>
    /// Seeded 2D simplex noise (Gustavson's formulation) plus the fractal sums the terrain uses.
    /// Pure C#, no Unity types, so the offline preview tool runs the exact same code as the game.
    /// Output of <see cref="Sample"/> is roughly [-1, 1].
    /// </summary>
    public sealed partial class Noise
    {
        private static readonly float[] kGradX = { 1, -1, 1, -1, 1, -1, 0, 0, 0.7071f, -0.7071f, 0.7071f, -0.7071f };
        private static readonly float[] kGradY = { 0, 0, 0, 0, 1, 1, -1, -1, 0.7071f, 0.7071f, -0.7071f, -0.7071f };

        private const float kF2 = 0.36602540378f; // (sqrt(3) - 1) / 2
        private const float kG2 = 0.21132486540f; // (3 - sqrt(3)) / 6

        private readonly byte[] m_Perm = new byte[512];
        // kGradX/Y[m_Perm[k] % 12] per hash index: one dependent load less per simplex corner.
        private readonly float[] m_GX = new float[512];
        private readonly float[] m_GY = new float[512];

        public Noise(int seed)
        {
            var p = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                p[i] = (byte)i;
            }
            var rng = new Rng(seed);
            for (int i = 255; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (p[i], p[j]) = (p[j], p[i]);
            }
            for (int i = 0; i < 512; i++)
            {
                m_Perm[i] = p[i & 255];
                int g = m_Perm[i] % 12;
                m_GX[i] = kGradX[g];
                m_GY[i] = kGradY[g];
            }
#if RANDOMMAP_SIMD
            InitSimd();
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Sample(float x, float y)
        {
            float s = (x + y) * kF2;
            int i = FastFloor(x + s);
            int j = FastFloor(y + s);
            float t = (i + j) * kG2;
            float x0 = x - (i - t);
            float y0 = y - (j - t);

            int i1, j1;
            if (x0 > y0)
            {
                i1 = 1; j1 = 0;
            }
            else
            {
                i1 = 0; j1 = 1;
            }

            float x1 = x0 - i1 + kG2;
            float y1 = y0 - j1 + kG2;
            float x2 = x0 - 1f + 2f * kG2;
            float y2 = y0 - 1f + 2f * kG2;

            int ii = i & 255;
            int jj = j & 255;
            byte[] perm = m_Perm;
            float[] gxs = m_GX, gys = m_GY;

            float n = 0f;
            float t0 = 0.5f - x0 * x0 - y0 * y0;
            if (t0 > 0f)
            {
                int g = ii + perm[jj];
                t0 *= t0;
                n += t0 * t0 * (gxs[g] * x0 + gys[g] * y0);
            }
            float t1 = 0.5f - x1 * x1 - y1 * y1;
            if (t1 > 0f)
            {
                int g = ii + i1 + perm[jj + j1];
                t1 *= t1;
                n += t1 * t1 * (gxs[g] * x1 + gys[g] * y1);
            }
            float t2 = 0.5f - x2 * x2 - y2 * y2;
            if (t2 > 0f)
            {
                int g = ii + 1 + perm[jj + 1];
                t2 *= t2;
                n += t2 * t2 * (gxs[g] * x2 + gys[g] * y2);
            }
            return 70f * n;
        }

        /// <summary>Fractal sum, normalised back to about [-1, 1].</summary>
        public float Fbm(float x, float y, int octaves, float lacunarity = 2.03f, float gain = 0.5f) =>
            FbmSum(x, y, 0, octaves, lacunarity, gain) / FbmNorm(octaves, gain);

        /// <summary>
        /// Octaves o0 .. o1 - 1 of Fbm, summed but not normalised, so coarse octaves can come from the layer cache:
        /// Fbm(n) = (FbmSum(0, k) + FbmSum(k, n)) / FbmNorm(n).
        /// Not bit-identical to Fbm in general: the split rounds differently from the one running sum
        /// (S3 + ((a3 + a4) + a5) vs ((S3 + a3) + a4) + a5); the two agree to float precision only.
        /// </summary>
        public float FbmSum(float x, float y, int o0, int o1, float lacunarity = 2.03f, float gain = 0.5f)
        {
#if RANDOMMAP_SIMD
            // Offline Preview build only (NoiseSimd.cs): the octaves' samples in vector lanes, bit-identical to the loop below.
            if (SimdEnabled && o1 - o0 >= SimdMinOctaves && o1 - o0 <= kSimdLanes && o1 <= kOffsets)
            {
                return FbmSumSimd(x, y, o0, o1, lacunarity, gain);
            }
#endif
            return FbmSumScalar(x, y, o0, o1, lacunarity, gain);
        }

        /// <summary>The scalar FbmSum loop (what the game runs; the reference for the offline vector path).</summary>
        public float FbmSumScalar(float x, float y, int o0, int o1, float lacunarity = 2.03f, float gain = 0.5f)
        {
            float sum = 0f, amp = 1f;
            for (int o = 0; o < o1; o++)
            {
                if (o >= o0)
                {
                    // A fixed per-octave offset and rotation keeps octave lattices from lining up.
                    float ox = o < kOffsets ? x + kOffX[o] : x + o * kFbmOffX;
                    float oy = o < kOffsets ? y - kOffY[o] : y - o * kFbmOffY;
                    sum += amp * Sample(ox * 0.8f - oy * 0.6f, ox * 0.6f + oy * 0.8f);
                }
                amp *= gain;
                x *= lacunarity;
                y *= lacunarity;
            }
            return sum;
        }

        private const int kOffsets = 16;
        private const float kFbmOffX = 19.19f, kFbmOffY = 7.73f;
        private const float kRidgedOffX = 31.7f, kRidgedOffY = 11.3f;
        private static readonly float[] kOffX = MakeOffsets(kFbmOffX), kOffY = MakeOffsets(kFbmOffY);
        private static readonly float[] kNormHalf = MakeNormHalf();

        private static float[] MakeOffsets(float k)
        {
            var t = new float[kOffsets];
            for (int o = 0; o < kOffsets; o++)
            {
                t[o] = o * k;
            }
            return t;
        }

        private static float[] MakeNormHalf()
        {
            var t = new float[kOffsets + 1];
            for (int n = 0; n <= kOffsets; n++)
            {
                float norm = 0f, amp = 1f;
                for (int o = 0; o < n; o++)
                {
                    norm += amp;
                    amp *= 0.5f;
                }
                t[n] = norm;
            }
            return t;
        }

        /// <summary>The sum of Fbm's octave amplitudes (what it divides by).</summary>
        public static float FbmNorm(int octaves, float gain = 0.5f)
        {
            if (gain == 0.5f && octaves >= 0 && octaves <= kOffsets)
            {
                return kNormHalf[octaves];
            }
            float norm = 0f, amp = 1f;
            for (int o = 0; o < octaves; o++)
            {
                norm += amp;
                amp *= gain;
            }
            return norm;
        }

        /// <summary>
        /// Raw simplex value of Ridged's octave o (before the abs): smooth, so it can be interpolated and fed to
        /// RidgedFrom.
        /// </summary>
        public float RidgedRaw(float x, float y, int o, float lacunarity)
        {
            for (int k = 0; k < o; k++)
            {
                x *= lacunarity;
                y *= lacunarity;
            }
            float ox = x + o * kRidgedOffX;
            float oy = y + o * kRidgedOffY;
            return Sample(ox * 0.8f + oy * 0.6f, -ox * 0.6f + oy * 0.8f);
        }

        /// <summary>Ridged with the raw values of its first `given` octaves (0-2) passed in (RidgedRaw), the rest sampled.</summary>
        public float RidgedFrom(float x, float y, int octaves, float lacunarity, float gain, int given, float raw0, float raw1)
        {
            float sum = 0f, amp = 0.5f, weight = 1f, norm = 0f;
            for (int o = 0; o < octaves; o++)
            {
                float ox = x + o * kRidgedOffX;
                float oy = y + o * kRidgedOffY;
                float raw = o < given ? (o == 0 ? raw0 : raw1) : Sample(ox * 0.8f + oy * 0.6f, -ox * 0.6f + oy * 0.8f);
                float n = 1f - Math.Abs(raw);
                n *= n;
                n *= weight;
                weight = Clamp01(n * 2f);
                sum += n * amp;
                norm += amp;
                amp *= gain;
                x *= lacunarity;
                y *= lacunarity;
            }
            return sum / norm;
        }

        private static int FastFloor(float v)
        {
            int i = (int)v;
            return v < i ? i - 1 : i;
        }

        internal static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);
    }

    /// <summary>Small deterministic RNG (xorshift*), so a seed gives the same map on every machine.</summary>
    public struct Rng
    {
        private ulong m_State;

        public Rng(int seed)
        {
            m_State = (ulong)(uint)seed * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL;
            if (m_State == 0)
            {
                m_State = 1;
            }
            NextULong();
        }

        public ulong NextULong()
        {
            m_State ^= m_State >> 12;
            m_State ^= m_State << 25;
            m_State ^= m_State >> 27;
            return m_State * 0x2545F4914F6CDD1DUL;
        }

        public int Next(int maxExclusive) => (int)(NextULong() % (ulong)maxExclusive);

        public float NextFloat() => (NextULong() >> 40) / (float)(1UL << 24);

        public float Range(float min, float max) => min + (max - min) * NextFloat();

        public int NextSeed() => (int)(NextULong() >> 33);
    }
}
