#if RANDOMMAP_SIMD
// OFFLINE ONLY (Preview build, compile symbol RANDOMMAP_SIMD from Preview.csproj; the mod never sees this file's code).
// A vector evaluation of FbmSum: the octaves' simplex samples run in the lanes of one AVX2 vector, the sum is then
// taken scalar in the original octave order. Every lane reproduces the scalar Sample's float operations one for one:
// same operation order, no fused multiply-add, same floor (truncate, subtract one when the value is below the
// truncated int), same corner comparisons through masks. `Preview noisetest` (Preview/NoiseTest.cs) proves the result
// bit-identical to the scalar FbmSumScalar. Switch off: RANDOMMAP_NOSIMD=1 in the environment, or remove the define.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RandomMap.Generation
{
    public sealed unsafe partial class Noise
    {
        /// <summary>True when FbmSum may take the vector path (AVX2 present and RANDOMMAP_NOSIMD not 1).</summary>
        public static readonly bool SimdEnabled =
            Avx2.IsSupported && Environment.GetEnvironmentVariable("RANDOMMAP_NOSIMD") != "1";

        /// <summary>Fewest octaves for which the vector path is used (below, the scalar loop is faster).</summary>
        public static readonly int SimdMinOctaves = int.TryParse(Environment.GetEnvironmentVariable("RANDOMMAP_SIMDMIN"), out int v) ? v : 3;

        private const int kSimdLanes = 8;

        // Pinned copies of the hash tables for the gathers (pinned: the pointers stay valid for the life of the object).
        private int[] m_PermI, m_Mod12I;
        private int* m_PermP, m_Mod12P;
        // The 12 gradient components as two 8-lane registers (entries 0-7, 8-11), derived from Noise.kGradX/kGradY:
        // a lookup is two PermuteVar8x32 and a blend.
        private static readonly float[] kGxLo = SliceGrad(kGradX, 0), kGxHi = SliceGrad(kGradX, 8);
        private static readonly float[] kGyLo = SliceGrad(kGradY, 0), kGyHi = SliceGrad(kGradY, 8);

        private static float[] SliceGrad(float[] src, int offset)
        {
            var dst = new float[kSimdLanes];
            int count = Math.Min(kSimdLanes, src.Length - offset);
            Array.Copy(src, offset, dst, 0, count);
            return dst;
        }

        private void InitSimd()
        {
            if (!Avx2.IsSupported)
            {
                return;
            }
            m_PermI = GC.AllocateArray<int>(512, pinned: true);
            m_Mod12I = GC.AllocateArray<int>(512, pinned: true);
            for (int i = 0; i < 512; i++)
            {
                m_PermI[i] = m_Perm[i];
                m_Mod12I[i] = m_Perm[i] % 12;
            }
            m_PermP = (int*)Unsafe.AsPointer(ref m_PermI[0]);
            m_Mod12P = (int*)Unsafe.AsPointer(ref m_Mod12I[0]);
        }

        /// <summary>The vector FbmSum (needs 1..8 octaves in o0..o1-1, o1 &lt;= 16, AVX2). Bit-identical to FbmSumScalar.</summary>
        public float FbmSumSimd(float x, float y, int o0, int o1, float lacunarity, float gain)
        {
            float* ax = stackalloc float[kSimdLanes];
            float* ay = stackalloc float[kSimdLanes];
            float* aw = stackalloc float[kSimdLanes];
            for (int k = 0; k < kSimdLanes; k++)
            {
                ax[k] = 0f; ay[k] = 0f; aw[k] = 0f;
            }
            float amp = 1f;
            int n = o1 - o0;
            for (int o = 0; o < o1; o++)
            {
                if (o >= o0)
                {
                    float ox = x + kOffX[o];
                    float oy = y - kOffY[o];
                    int k = o - o0;
                    ax[k] = ox * 0.8f - oy * 0.6f;
                    ay[k] = ox * 0.6f + oy * 0.8f;
                    aw[k] = amp;
                }
                amp *= gain;
                x *= lacunarity;
                y *= lacunarity;
            }
            Vector256<float> s = SampleV(Avx.LoadVector256(ax), Avx.LoadVector256(ay));
            s = Avx.Multiply(Avx.LoadVector256(aw), s);
            Avx.Store(ax, s);
            float sum = 0f;
            for (int k = 0; k < n; k++)
            {
                sum += ax[k];
            }
            return sum;
        }

        /// <summary>Test hook: eight Sample values at once through the vector code (a, b of length >= 8).</summary>
        public void SampleSimd8(float[] a, float[] b, float[] result)
        {
            Vector256<float> r = SampleV(Vector256.Create(a), Vector256.Create(b));
            r.CopyTo(result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<int> FloorV(Vector256<float> v)
        {
            Vector256<int> i = Avx.ConvertToVector256Int32WithTruncation(v);
            Vector256<float> f = Avx.ConvertToVector256Single(i);
            // v < i ? i - 1 : i  (the compare mask is -1 where true)
            return Avx2.Add(i, Avx.Compare(v, f, FloatComparisonMode.OrderedLessThanNonSignaling).AsInt32());
        }

        /// <summary>gradX * x + gradY * y for the gradient index lanes (the same two products and one add as the scalar).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static Vector256<float> Grad(Vector256<int> idx, Vector256<float> gxLo, Vector256<float> gxHi, Vector256<float> gyLo, Vector256<float> gyHi, Vector256<float> x, Vector256<float> y)
        {
            Vector256<float> hi = Avx2.CompareGreaterThan(idx, Vector256.Create(7)).AsSingle();
            Vector256<float> gx = Avx.BlendVariable(Avx2.PermuteVar8x32(gxLo, idx), Avx2.PermuteVar8x32(gxHi, idx), hi);
            Vector256<float> gy = Avx.BlendVariable(Avx2.PermuteVar8x32(gyLo, idx), Avx2.PermuteVar8x32(gyHi, idx), hi);
            return Avx.Add(Avx.Multiply(gx, x), Avx.Multiply(gy, y));
        }

        /// <summary>Eight Sample(x, y) at once; lane for lane the same float operations as the scalar Sample.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Vector256<float> SampleV(Vector256<float> x, Vector256<float> y)
        {
            Vector256<float> vF2 = Vector256.Create(kF2), vG2 = Vector256.Create(kG2);
            Vector256<float> one = Vector256.Create(1f), half = Vector256.Create(0.5f);
            Vector256<float> s = Avx.Multiply(Avx.Add(x, y), vF2);
            Vector256<int> i = FloorV(Avx.Add(x, s));
            Vector256<int> j = FloorV(Avx.Add(y, s));
            Vector256<float> fi = Avx.ConvertToVector256Single(i), fj = Avx.ConvertToVector256Single(j);
            Vector256<float> t = Avx.Multiply(Avx.ConvertToVector256Single(Avx2.Add(i, j)), vG2);
            Vector256<float> x0 = Avx.Subtract(x, Avx.Subtract(fi, t));
            Vector256<float> y0 = Avx.Subtract(y, Avx.Subtract(fj, t));

            Vector256<float> xgty = Avx.Compare(x0, y0, FloatComparisonMode.OrderedGreaterThanNonSignaling);
            Vector256<float> i1 = Avx.And(xgty, one);        // x0 > y0 ? 1 : 0
            Vector256<float> j1 = Avx.AndNot(xgty, one);     // otherwise 1

            Vector256<float> x1 = Avx.Add(Avx.Subtract(x0, i1), vG2);
            Vector256<float> y1 = Avx.Add(Avx.Subtract(y0, j1), vG2);
            Vector256<float> c2 = Vector256.Create(2f * kG2);
            Vector256<float> x2 = Avx.Add(Avx.Subtract(x0, one), c2);
            Vector256<float> y2 = Avx.Add(Avx.Subtract(y0, one), c2);

            Vector256<int> ii = Avx2.And(i, Vector256.Create(255));
            Vector256<int> jj = Avx2.And(j, Vector256.Create(255));
            Vector256<int> pj = Avx2.GatherVector256(m_PermP, jj, 4);                          // perm[jj]
            Vector256<int> pj1 = Avx2.GatherVector256(m_PermP, Avx2.Add(jj, Vector256.Create(1)), 4);   // perm[jj + 1]
            Vector256<int> g0 = Avx2.Add(ii, pj);
            // corner 1 uses perm[jj + j1]: perm[jj] when x0 > y0 (j1 = 0), perm[jj + 1] otherwise; ii + i1 likewise
            Vector256<int> xgtyI = xgty.AsInt32();
            Vector256<int> g1 = Avx2.Add(Avx2.Subtract(ii, xgtyI), Avx2.BlendVariable(pj1, pj, xgtyI));
            Vector256<int> g2 = Avx2.Add(Avx2.Add(ii, Vector256.Create(1)), pj1);

            int* m12 = m_Mod12P;
            Vector256<float> gxLo = Vector256.Create(kGxLo), gxHi = Vector256.Create(kGxHi);
            Vector256<float> gyLo = Vector256.Create(kGyLo), gyHi = Vector256.Create(kGyHi);
            Vector256<float> zero = Vector256<float>.Zero;
            Vector256<float> n = zero;

            Vector256<float> t0 = Avx.Subtract(Avx.Subtract(half, Avx.Multiply(x0, x0)), Avx.Multiply(y0, y0));
            Vector256<float> m0 = Avx.Compare(t0, zero, FloatComparisonMode.OrderedGreaterThanNonSignaling);
            t0 = Avx.Multiply(t0, t0);
            Vector256<float> d0 = Grad(Avx2.GatherVector256(m12, g0, 4), gxLo, gxHi, gyLo, gyHi, x0, y0);
            n = Avx.BlendVariable(n, Avx.Add(n, Avx.Multiply(Avx.Multiply(t0, t0), d0)), m0);

            Vector256<float> t1 = Avx.Subtract(Avx.Subtract(half, Avx.Multiply(x1, x1)), Avx.Multiply(y1, y1));
            Vector256<float> m1 = Avx.Compare(t1, zero, FloatComparisonMode.OrderedGreaterThanNonSignaling);
            t1 = Avx.Multiply(t1, t1);
            Vector256<float> d1 = Grad(Avx2.GatherVector256(m12, g1, 4), gxLo, gxHi, gyLo, gyHi, x1, y1);
            n = Avx.BlendVariable(n, Avx.Add(n, Avx.Multiply(Avx.Multiply(t1, t1), d1)), m1);

            Vector256<float> t2 = Avx.Subtract(Avx.Subtract(half, Avx.Multiply(x2, x2)), Avx.Multiply(y2, y2));
            Vector256<float> m2 = Avx.Compare(t2, zero, FloatComparisonMode.OrderedGreaterThanNonSignaling);
            t2 = Avx.Multiply(t2, t2);
            Vector256<float> d2 = Grad(Avx2.GatherVector256(m12, g2, 4), gxLo, gxHi, gyLo, gyHi, x2, y2);
            n = Avx.BlendVariable(n, Avx.Add(n, Avx.Multiply(Avx.Multiply(t2, t2), d2)), m2);
            GC.KeepAlive(this);

            return Avx.Multiply(Vector256.Create(70f), n);
        }
    }
}
#endif
