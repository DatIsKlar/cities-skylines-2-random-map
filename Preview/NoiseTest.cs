using System;
using System.Diagnostics;
using RandomMap.Generation;

/// `Preview noisetest`: bit-exactness of the offline vector FbmSum (Generation/NoiseSimd.cs) against the scalar loop.
/// Compares BitConverter.SingleToInt32Bits of the results: random points at every magnitude the map uses (negative and
/// huge coordinates too), lattice-boundary values (simplex cell edges, the x0 == y0 tie, the t == 0 circle, one ulp
/// either side), every (o0, o1, lacunarity, gain) the callers use plus all other counts 1..8, and the raw 8-lane Sample.
/// Exit 0 = identical. A mismatch fails (the sweeps refuse to run); the vector path is never silently dropped.
/// RANDOMMAP_NOSIMD=1 = vector path switched off on purpose: reported and skipped (exit 0).
internal static class NoiseTest
{
    // (o0, o1) that the callers use (grep FbmSum/Fbm in Generation/): Fbm(n) = (0, n) for n 2..6, plus the layer-cache splits.
    private static readonly (int, int)[] kUsed =
    {
        (0, 2), (0, 3), (0, 4), (0, 5), (0, 6),
        (3, 6), (3, 4), (2, 4), (2, 3), (4, 4), (0, 1),
    };
    private static readonly (float, float)[] kLacGain = { (2.03f, 0.5f), (2.1f, 0.5f), (2f, 0.5f), (2.03f, 0.45f), (1.9f, 0.6f) };

    public static int Run()
    {
#if RANDOMMAP_SIMD
        var sw = Stopwatch.StartNew();
        if (!Noise.SimdEnabled)
        {
            Console.WriteLine("noisetest: vector path off (no AVX2 or RANDOMMAP_NOSIMD=1), skipped");
            return 0;
        }
        long checkedN = 0, bad = 0;
        var rng = new Rng(20261208);
        float R(float mag) => (rng.NextFloat() * 2f - 1f) * mag;
        float[] mags = { 1f, 10f, 100f, 1000f, 1e4f, 3e4f, 1e5f };
        var noises = new[] { new Noise(1), new Noise(12345), new Noise(-7) };

        void Cmp(Noise nz, float x, float y, int o0, int o1, float lac, float gain, string what)
        {
            float a = nz.FbmSumScalar(x, y, o0, o1, lac, gain);
            float b = nz.FbmSumSimd(x, y, o0, o1, lac, gain);
            checkedN++;
            if (BitConverter.SingleToInt32Bits(a) != BitConverter.SingleToInt32Bits(b))
            {
                if (bad++ < 5)
                {
                    Console.WriteLine($"noisetest MISMATCH {what}: FbmSum({x:R}, {y:R}, {o0}, {o1}, {lac:R}, {gain:R}) scalar {a:R} (0x{BitConverter.SingleToInt32Bits(a):X8}) vector {b:R} (0x{BitConverter.SingleToInt32Bits(b):X8})");
                }
            }
        }

        // 1. The callers' (o0, o1, lacunarity, gain) at every magnitude, with and without the map's coordinate scalings.
        foreach (Noise nz in noises)
        {
            foreach (var (o0, o1) in kUsed)
            {
                foreach (var (lac, gain) in kLacGain)
                {
                    for (int n = 0; n < 4000; n++)
                    {
                        float mag = mags[n % mags.Length];
                        Cmp(nz, R(mag), R(mag), o0, o1, lac, gain, "used");
                    }
                }
            }
        }
        // 2. Every other count 1..8 (o1 <= 16), default lacunarity and gain.
        foreach (Noise nz in noises)
        {
            for (int o0 = 0; o0 <= 12; o0++)
            {
                for (int o1 = o0 + 1; o1 <= Math.Min(16, o0 + 8); o1++)
                {
                    for (int n = 0; n < 700; n++)
                    {
                        float mag = mags[n % mags.Length];
                        Cmp(nz, R(mag), R(mag), o0, o1, 2.03f, 0.5f, "counts");
                    }
                }
            }
        }
        // 3. Map-scale grids: the world ring (+-28 km in metres and the /300../6000 divisors and *0.55..*38 multipliers).
        foreach (Noise nz in noises)
        {
            for (int n = 0; n < 40000; n++)
            {
                float m = R(28000f);
                float q = R(28000f);
                float[] sc = { 1f / 300f, 1f / 6000f, 0.55f, 1.3f, 2.2f, 3.7f, 6f, 38f, 1f / 3584f * 2.2f };
                float f = sc[n % sc.Length];
                int oct = 2 + n % 5;
                Cmp(nz, m * f + 4.4f, q * f - 9.1f, 0, oct, 2.03f, 0.5f, "map");
            }
        }
        // 4. Lattice boundaries through FbmSum (single-octave-lane stress is in 5; here the rotation/offset path).
        foreach (Noise nz in noises)
        {
            for (int n = 0; n < 20000; n++)
            {
                float x = (float)Math.Round(R(500f) * 4f) / 4f;
                float y = (float)Math.Round(R(500f) * 4f) / 4f;
                for (int d = -1; d <= 1; d++)
                {
                    float xx = d < 0 ? MathF.BitDecrement(x) : d > 0 ? MathF.BitIncrement(x) : x;
                    Cmp(nz, xx, y, 0, 4 + n % 3, 2.03f, 0.5f, "grid");
                    Cmp(nz, y, xx, 0, 3, 2.03f, 0.5f, "grid");
                }
            }
        }
        // 5. The raw 8-lane Sample at simplex boundaries: cell edges, x0 == y0 ties, the t == 0 circle, +-1 ulp, all lanes.
        var xs = new float[8];
        var ys = new float[8];
        var ov = new float[8];
        const float F2 = 0.36602540378f, G2 = 0.21132486540f;
        foreach (Noise nz in noises)
        {
            for (int n = 0; n < 60000; n++)
            {
                for (int l = 0; l < 8; l++)
                {
                    int i = (int)R(2000f), j = (int)R(2000f);
                    float tt = (i + j) * G2;
                    float x0, y0;
                    switch (rng.Next(5))
                    {
                        case 0: x0 = y0 = rng.NextFloat() * 0.7f; break;                       // tie x0 == y0
                        case 1: { float r = MathF.Sqrt(0.5f); float a = rng.NextFloat() * 6.2831853f; x0 = r * MathF.Cos(a); y0 = r * MathF.Sin(a); break; }   // t0 == 0 circle
                        case 2: { float r = MathF.Sqrt(0.5f); float a = rng.NextFloat() * 6.2831853f; x0 = G2 + r * MathF.Cos(a); y0 = G2 + r * MathF.Sin(a); break; }  // t1 circle
                        case 3: { float r = MathF.Sqrt(0.5f); float a = rng.NextFloat() * 6.2831853f; x0 = 1f - 2f * G2 + r * MathF.Cos(a); y0 = 1f - 2f * G2 + r * MathF.Sin(a); break; } // t2 circle
                        default: x0 = rng.NextFloat(); y0 = rng.NextFloat(); break;
                    }
                    float x = x0 + (i - tt), y = y0 + (j - tt);
                    // cell edges: x + s an integer
                    if (rng.Next(4) == 0) { float u = (float)Math.Round(R(1000f)); x = u / (1f + F2) - (y * F2) / (1f + F2); }
                    int k = rng.Next(3);
                    xs[l] = k == 0 ? x : k == 1 ? MathF.BitIncrement(x) : MathF.BitDecrement(x);
                    ys[l] = rng.Next(3) == 0 ? MathF.BitIncrement(y) : y;
                }
                nz.SampleSimd8(xs, ys, ov);
                for (int l = 0; l < 8; l++)
                {
                    float a = nz.Sample(xs[l], ys[l]);
                    checkedN++;
                    if (BitConverter.SingleToInt32Bits(a) != BitConverter.SingleToInt32Bits(ov[l]))
                    {
                        if (bad++ < 5)
                        {
                            Console.WriteLine($"noisetest MISMATCH Sample({xs[l]:R}, {ys[l]:R}) scalar {a:R} vector {ov[l]:R}");
                        }
                    }
                }
            }
        }
        // 6. The public FbmSum (which dispatches) against the scalar for the whole used set.
        foreach (Noise nz in noises)
        {
            foreach (var (o0, o1) in kUsed)
            {
                for (int n = 0; n < 2000; n++)
                {
                    float x = R(28000f), y = R(28000f);
                    float a = nz.FbmSumScalar(x, y, o0, o1), b = nz.FbmSum(x, y, o0, o1);
                    checkedN++;
                    if (BitConverter.SingleToInt32Bits(a) != BitConverter.SingleToInt32Bits(b) && bad++ < 5)
                    {
                        Console.WriteLine($"noisetest MISMATCH dispatch FbmSum({x:R}, {y:R}, {o0}, {o1})");
                    }
                }
            }
        }
        Console.WriteLine($"noisetest {(bad == 0 ? "OK" : "FAILED")}: {checkedN} comparisons, {bad} mismatches, {sw.ElapsedMilliseconds} ms");
        return bad == 0 ? 0 : 1;
#else
        Console.WriteLine("noisetest: built without RANDOMMAP_SIMD, nothing to test");
        return 0;
#endif
    }

    /// `Preview noisebench`: scalar vs vector FbmSum time per call for 1..6 octaves (informational).
    public static int Bench()
    {
#if RANDOMMAP_SIMD
        var nz = new Noise(1);
        var rng = new Rng(5);
        const int N = 1 << 14;
        var px = new float[N]; var py = new float[N];
        bool coherent = Environment.GetEnvironmentVariable("BENCH_COHERENT") == "1";
        for (int i = 0; i < N; i++)
        {
            if (coherent) { px[i] = 3.1f + i * 0.0137f; py[i] = -2.7f + i * 0.0071f; }   // like the Calibrate loop: neighbouring pixels, predictable branches
            else { px[i] = (rng.NextFloat() - .5f) * 20f; py[i] = (rng.NextFloat() - .5f) * 20f; }
        }
        int threads = int.TryParse(Environment.GetEnvironmentVariable("BENCH_THREADS"), out int bt) ? Math.Max(1, bt) : 1;
        for (int rep = 0; rep < 2; rep++)
        {
            foreach (int oct in new[] { 1, 2, 3, 4, 5, 6 })
            {
                var sinks = new float[threads];
                var sw = Stopwatch.StartNew();
                System.Threading.Tasks.Parallel.For(0, threads, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
                {
                    float sk = 0;
                    for (int r = 0; r < 64; r++) for (int i = 0; i < N; i++) sk += nz.FbmSumScalar(px[i], py[i], 0, oct);
                    sinks[t] = sk;
                });
                double ts = sw.Elapsed.TotalMilliseconds * 1e6 / (64.0 * N);
                sw.Restart();
                System.Threading.Tasks.Parallel.For(0, threads, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
                {
                    float sk = 0;
                    for (int r = 0; r < 64; r++) for (int i = 0; i < N; i++) sk += nz.FbmSumSimd(px[i], py[i], 0, oct, 2.03f, 0.5f);
                    sinks[t] += sk;
                });
                double tv = sw.Elapsed.TotalMilliseconds * 1e6 / (64.0 * N);
                float sink = 0f;
                for (int t = 0; t < threads; t++) sink += sinks[t];
                Console.WriteLine($"octaves {oct}: scalar {ts:F1} ns, vector {tv:F1} ns  ({sink:F0})");
            }
        }
#endif
        return 0;
    }
}
