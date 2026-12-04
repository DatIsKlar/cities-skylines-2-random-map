using System;

namespace RandomMap.Generation
{
    /// <summary>
    /// Seeded 2D simplex noise (Gustavson's formulation) plus the fractal sums the terrain uses.
    /// Pure C#, no Unity types, so the offline preview tool runs the exact same code as the game.
    /// Output of <see cref="Sample"/> is roughly [-1, 1].
    /// </summary>
    public sealed class Noise
    {
        private static readonly float[] kGradX = { 1, -1, 1, -1, 1, -1, 0, 0, 0.7071f, -0.7071f, 0.7071f, -0.7071f };
        private static readonly float[] kGradY = { 0, 0, 0, 0, 1, 1, -1, -1, 0.7071f, 0.7071f, -0.7071f, -0.7071f };

        private const float kF2 = 0.36602540378f; // (sqrt(3) - 1) / 2
        private const float kG2 = 0.21132486540f; // (3 - sqrt(3)) / 6

        private readonly byte[] m_Perm = new byte[512];
        private readonly byte[] m_PermMod12 = new byte[512];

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
                m_PermMod12[i] = (byte)(m_Perm[i] % 12);
            }
        }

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

            float n = 0f;
            float t0 = 0.5f - x0 * x0 - y0 * y0;
            if (t0 > 0f)
            {
                int g = m_PermMod12[ii + m_Perm[jj]];
                t0 *= t0;
                n += t0 * t0 * (kGradX[g] * x0 + kGradY[g] * y0);
            }
            float t1 = 0.5f - x1 * x1 - y1 * y1;
            if (t1 > 0f)
            {
                int g = m_PermMod12[ii + i1 + m_Perm[jj + j1]];
                t1 *= t1;
                n += t1 * t1 * (kGradX[g] * x1 + kGradY[g] * y1);
            }
            float t2 = 0.5f - x2 * x2 - y2 * y2;
            if (t2 > 0f)
            {
                int g = m_PermMod12[ii + 1 + m_Perm[jj + 1]];
                t2 *= t2;
                n += t2 * t2 * (kGradX[g] * x2 + kGradY[g] * y2);
            }
            return 70f * n;
        }

        /// <summary>Fractal sum, normalised back to about [-1, 1].</summary>
        public float Fbm(float x, float y, int octaves, float lacunarity = 2.03f, float gain = 0.5f) =>
            FbmSum(x, y, 0, octaves, lacunarity, gain) / FbmNorm(octaves, gain);

        /// <summary>
        /// Octaves o0 .. o1 - 1 of Fbm, summed but not normalised, so coarse octaves can come from the layer cache:
        /// Fbm(n) = (FbmSum(0, k) + FbmSum(k, n)) / FbmNorm(n). Same order of adds as Fbm, so bit-identical.
        /// </summary>
        public float FbmSum(float x, float y, int o0, int o1, float lacunarity = 2.03f, float gain = 0.5f)
        {
            float sum = 0f, amp = 1f;
            for (int o = 0; o < o1; o++)
            {
                if (o >= o0)
                {
                    // A fixed per-octave offset and rotation keeps octave lattices from lining up.
                    float ox = x + o * 19.19f;
                    float oy = y - o * 7.73f;
                    sum += amp * Sample(ox * 0.8f - oy * 0.6f, ox * 0.6f + oy * 0.8f);
                }
                amp *= gain;
                x *= lacunarity;
                y *= lacunarity;
            }
            return sum;
        }

        /// <summary>The sum of Fbm's octave amplitudes (what it divides by).</summary>
        public static float FbmNorm(int octaves, float gain = 0.5f)
        {
            float norm = 0f, amp = 1f;
            for (int o = 0; o < octaves; o++)
            {
                norm += amp;
                amp *= gain;
            }
            return norm;
        }

        /// <summary>
        /// Ridged multifractal (Musgrave): sharp crests, each octave weighted by the one above so
        /// detail gathers on the ridges. Output about [0, 1].
        /// </summary>
        public float Ridged(float x, float y, int octaves, float lacunarity = 2.1f, float gain = 0.5f) =>
            RidgedFrom(x, y, octaves, lacunarity, gain, 0, 0f, 0f);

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
            float ox = x + o * 31.7f;
            float oy = y + o * 11.3f;
            return Sample(ox * 0.8f + oy * 0.6f, -ox * 0.6f + oy * 0.8f);
        }

        /// <summary>Ridged with the raw values of its first `given` octaves (0-2) passed in (RidgedRaw), the rest sampled.</summary>
        public float RidgedFrom(float x, float y, int octaves, float lacunarity, float gain, int given, float raw0, float raw1)
        {
            float sum = 0f, amp = 0.5f, weight = 1f, norm = 0f;
            for (int o = 0; o < octaves; o++)
            {
                float ox = x + o * 31.7f;
                float oy = y + o * 11.3f;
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
