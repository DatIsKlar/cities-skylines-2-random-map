using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using RandomMap.Generation;

/// <summary>
/// Phase 4a realism yardstick metrics computed on a uniform ~30 m grid (512 x 512 at 28.0 m for generated maps).
/// Metric-only columns appended to .maps.tsv; never produces sweep findings.
/// </summary>
internal static class RealismMetrics
{
    public const int kGrid = 512;
    public const float kHalf = GenRequest.kPlayableHalf;
    public const float kCell = 2f * kHalf / kGrid;
    // Slope cutoffs (rise/run) of rm_flat2 / rm_steep15. tools/realism_eval.py repeats both and the 28 m cell (= kCell): change them together.
    private const float kFlatSlope = 0.02f;
    private const float kSteepSlope = 0.15f;
    // rm_spec_beta (radial power-spectrum slope): needs a power-of-two FFT window of at least kSpecMinWindow cells, fits wave numbers
    // kSpecMinKr..kSpecMaxKr (cycles per window) and wants at least kSpecMinBins usable bins.
    private const int kSpecMinWindow = 128;
    private const int kSpecMinKr = 4;
    private const int kSpecMaxKr = 96;
    private const int kSpecMinBins = 20;

    public static readonly string[] Columns =
    {
        "rm_relief", "rm_hi", "rm_slope_p50", "rm_flat2", "rm_steep15",
        "rm_hollow", "rm_stream_km", "rm_vfloor_kv", "rm_spec_beta", "rm_grain",
    };

    private static readonly int[] kDx = { -1, 1, 0, 0, -1, 1, -1, 1 };
    private static readonly int[] kDz = { 0, 0, -1, 1, -1, -1, 1, 1 };

    /// <summary>
    /// 8-neighbour Priority-Flood from the sea and the grid edge: the level each cell fills to before it can drain. Neighbours are
    /// visited in the order of (<paramref name="nbDx"/>, <paramref name="nbDz"/>), which fixes the heap push order (both callers'
    /// metrics depend on it staying as it was).
    /// </summary>
    internal static float[] PriorityFlood(float[] h, bool[] isSea, float seaLevel, int g, int[] nbDx, int[] nbDz)
    {
        int cells = g * g;
        var filled = new float[cells];
        var done = new bool[cells];
        var heap = new MinHeap(cells);
        for (int z = 0; z < g; z++)
        {
            for (int x = 0; x < g; x++)
            {
                int i = z * g + x;
                if (x == 0 || z == 0 || x == g - 1 || z == g - 1 || isSea[i])
                {
                    done[i] = true;
                    filled[i] = isSea[i] ? seaLevel : h[i];
                    heap.Push(filled[i], i);
                }
            }
        }
        while (heap.Count > 0)
        {
            heap.Pop(out float lvl, out int u);
            int ux = u % g, uz = u / g;
            for (int k = 0; k < 8; k++)
            {
                int vx = ux + nbDx[k], vz = uz + nbDz[k];
                if ((uint)vx >= (uint)g || (uint)vz >= (uint)g)
                {
                    continue;
                }
                int v = vz * g + vx;
                if (done[v])
                {
                    continue;
                }
                done[v] = true;
                float fv = Math.Max(lvl, h[v]);
                filled[v] = fv;
                heap.Push(fv, v);
            }
        }
        return filled;
    }

    public static void Add(GenRequest req, GenResult res, Dictionary<string, double> metrics)
    {
        if (metrics == null || res?.m_Heights == null || res.m_Resolution <= 0)
        {
            return;
        }
        int r = res.m_Resolution;
        int f = r / kGrid;
        var h30 = new float[kGrid * kGrid];
        if (f >= 1 && r == kGrid * f)
        {
            float inv = 1f / (f * f);
            for (int gz = 0; gz < kGrid; gz++)
            {
                for (int gx = 0; gx < kGrid; gx++)
                {
                    float sum = 0f;
                    int z0 = gz * f, x0 = gx * f;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int row = (z0 + dz) * r + x0;
                        for (int dx = 0; dx < f; dx++)
                        {
                            sum += res.m_Heights[row + dx];
                        }
                    }
                    h30[gz * kGrid + gx] = sum * inv;
                }
            }
        }
        else
        {
            for (int gz = 0; gz < kGrid; gz++)
            {
                float z = -kHalf + (gz + 0.5f) * kCell;
                for (int gx = 0; gx < kGrid; gx++)
                {
                    float x = -kHalf + (gx + 0.5f) * kCell;
                    h30[gz * kGrid + gx] = Program.SamplePublic(res, x, z);
                }
            }
        }

        var surf30 = (float[])h30.Clone();
        if (res.m_WaterSurface != null && res.m_HydroResolution > 0)
        {
            int hn = res.m_HydroResolution;
            int hf = hn / kGrid;
            if (hf >= 1 && hn == kGrid * hf)
            {
                for (int gz = 0; gz < kGrid; gz++)
                {
                    for (int gx = 0; gx < kGrid; gx++)
                    {
                        int idx = gz * kGrid + gx;
                        float ground = h30[idx];
                        float wMax = float.MinValue;
                        int z0 = gz * hf, x0 = gx * hf;
                        for (int dz = 0; dz < hf; dz++)
                        {
                            int row = (z0 + dz) * hn + x0;
                            for (int dx = 0; dx < hf; dx++)
                            {
                                float ws = res.m_WaterSurface[row + dx];
                                if (ws > ground + 0.3f && ws > wMax)
                                {
                                    wMax = ws;
                                }
                            }
                        }
                        if (wMax > ground) // wMax is still float.MinValue unless a water cell above ground + 0.3 m was seen
                        {
                            surf30[idx] = wMax;
                        }
                    }
                }
            }
            else
            {
                for (int gz = 0; gz < kGrid; gz++)
                {
                    int hz = Math.Clamp((int)MathF.Floor((gz + 0.5f) / kGrid * hn), 0, hn - 1);
                    for (int gx = 0; gx < kGrid; gx++)
                    {
                        int hx = Math.Clamp((int)MathF.Floor((gx + 0.5f) / kGrid * hn), 0, hn - 1);
                        int idx = gz * kGrid + gx;
                        float ws = res.m_WaterSurface[hz * hn + hx];
                        if (ws > h30[idx] + 0.3f)
                        {
                            surf30[idx] = ws;
                        }
                    }
                }
            }
        }
        Compute(h30, surf30, kGrid, kCell, req.m_SeaLevel, metrics);
    }

    public static void Compute(float[] h30, float[] surf30, int g, float cellM, float seaLevel, Dictionary<string, double> metrics)
    {
        if (metrics == null || h30 == null || g < 16 || h30.Length != g * g)
        {
            return;
        }
        surf30 = surf30 ?? h30;
        int cells = g * g;

        // 1. Sea mask: 4-neighbor BFS from border cells at or below seaLevel + 0.05 m.
        var isSea = new bool[cells];
        var bfs = new Queue<int>();
        void TrySeedSea(int x, int z)
        {
            int idx = z * g + x;
            if (!isSea[idx] && h30[idx] <= seaLevel + 0.05f)
            {
                isSea[idx] = true;
                bfs.Enqueue(idx);
            }
        }
        for (int i = 0; i < g; i++)
        {
            TrySeedSea(i, 0);
            TrySeedSea(i, g - 1);
            TrySeedSea(0, i);
            TrySeedSea(g - 1, i);
        }
        while (bfs.Count > 0)
        {
            int u = bfs.Dequeue();
            int ux = u % g, uz = u / g;
            if (ux > 0) TrySeedSea(ux - 1, uz);
            if (ux < g - 1) TrySeedSea(ux + 1, uz);
            if (uz > 0) TrySeedSea(ux, uz - 1);
            if (uz < g - 1) TrySeedSea(ux, uz + 1);
        }

        int landCount = 0;
        for (int i = 0; i < cells; i++)
        {
            if (!isSea[i])
            {
                landCount++;
            }
        }
        if (landCount < 256)
        {
            return;
        }

        // 2. Relief & hypsometric integral.
        var landH = new float[landCount];
        double hSum = 0.0;
        int li = 0;
        for (int i = 0; i < cells; i++)
        {
            if (!isSea[i])
            {
                float v = h30[i];
                landH[li++] = v;
                hSum += v;
            }
        }
        Array.Sort(landH);
        double hMean = hSum / landCount;
        float hMin = landH[0], hMax = landH[landCount - 1];
        float p01 = landH[(int)(0.01 * (landCount - 1))];
        float p99 = landH[(int)(0.99 * (landCount - 1))];
        metrics["rm_relief"] = p99 - p01;
        if (hMax - hMin >= 1.0f)
        {
            metrics["rm_hi"] = (hMean - hMin) / (hMax - hMin);
        }

        // 3. Slope distribution on surf30.
        var slopes = new List<float>(landCount);
        int flat2 = 0, steep15 = 0;
        float inv2Cell = 1f / (2f * cellM);
        for (int z = 1; z < g - 1; z++)
        {
            int row = z * g;
            for (int x = 1; x < g - 1; x++)
            {
                int i = row + x;
                if (isSea[i])
                {
                    continue;
                }
                float gx = (surf30[i + 1] - surf30[i - 1]) * inv2Cell;
                float gz = (surf30[i + g] - surf30[i - g]) * inv2Cell;
                float s = MathF.Sqrt(gx * gx + gz * gz);
                slopes.Add(s);
                if (s < kFlatSlope) flat2++;
                if (s > kSteepSlope) steep15++;
            }
        }
        if (slopes.Count > 0)
        {
            slopes.Sort();
            metrics["rm_slope_p50"] = 100.0 * slopes[slopes.Count / 2];
            metrics["rm_flat2"] = flat2 / (double)slopes.Count;
            metrics["rm_steep15"] = steep15 / (double)slopes.Count;
        }

        // 4. Closed hollows (> 0.5 m deep) via 8-neighbor Priority-Flood on h30.
        float[] filled = PriorityFlood(h30, isSea, seaLevel, g, kDx, kDz);
        int hollows = 0;
        for (int i = 0; i < cells; i++)
        {
            if (!isSea[i] && filled[i] - h30[i] > 0.5f)
            {
                hollows++;
            }
        }
        metrics["rm_hollow"] = hollows / (double)landCount;

        // 5. D8 drainage tree (Breach-Flood on surf30 with shortest-path tie-breaking), stream density & valley floor width.
        var parent = new int[cells];
        var popped = new bool[cells];
        var order = new int[cells];
        var bestKey = new (float elev, double negSlope, double dist)[cells];
        var drainPq = new PriorityQueue<int, (float elev, double negSlope, double dist)>(cells);
        for (int i = 0; i < cells; i++)
        {
            parent[i] = -1;
            bestKey[i] = (float.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        }
        for (int z = 0; z < g; z++)
        {
            for (int x = 0; x < g; x++)
            {
                int i = z * g + x;
                if (x == 0 || z == 0 || x == g - 1 || z == g - 1 || isSea[i])
                {
                    bestKey[i] = (surf30[i], 0.0, 0.0);
                    drainPq.Enqueue(i, bestKey[i]);
                }
            }
        }
        int ordCount = 0;
        while (drainPq.TryDequeue(out int u, out var key))
        {
            if (popped[u])
            {
                continue;
            }
            popped[u] = true;
            order[ordCount++] = u;
            int ux = u % g, uz = u / g;
            float zu = surf30[u];
            for (int k = 0; k < 8; k++)
            {
                int vx = ux + kDx[k], vz = uz + kDz[k];
                if ((uint)vx >= (uint)g || (uint)vz >= (uint)g)
                {
                    continue;
                }
                int v = vz * g + vx;
                if (popped[v])
                {
                    continue;
                }
                double step = k < 4 ? 1.0 : 1.41421356;
                float zv = surf30[v];
                double negSlope = -(zv - zu) / step;
                var nk = (zv, negSlope, key.dist + step);
                var bk = bestKey[v];
                if (nk.zv < bk.elev || (nk.zv == bk.elev && (nk.negSlope < bk.negSlope || (nk.negSlope == bk.negSlope && nk.Item3 < bk.dist))))
                {
                    bestKey[v] = nk;
                    parent[v] = u;
                    drainPq.Enqueue(v, nk);
                }
            }
        }
        var acc = new int[cells];
        for (int i = 0; i < cells; i++)
        {
            acc[i] = isSea[i] ? 0 : 1;
        }
        for (int k = ordCount - 1; k >= 0; k--)
        {
            int u = order[k];
            int p = parent[u];
            if (p >= 0 && !isSea[u] && !isSea[p])
            {
                acc[p] += acc[u];
            }
        }

        double cellAreaKm2 = (double)cellM * cellM * 1e-6;
        double landAreaKm2 = landCount * cellAreaKm2;
        double cardKm = cellM * 1e-3;
        double diagKm = 1.41421356 * cellM * 1e-3;
        double streamLenKm = 0.0;
        for (int i = 0; i < cells; i++)
        {
            int p = parent[i];
            if (isSea[i] || p < 0 || acc[i] * cellAreaKm2 < 1.0)
            {
                continue;
            }
            int dx = (i % g) - (p % g), dz = (i / g) - (p / g);
            streamLenKm += (dx == 0 || dz == 0) ? cardKm : diagKm;
        }
        metrics["rm_stream_km"] = streamLenKm / landAreaKm2;

        var kvs = new List<double>();
        for (int z = 8; z < g - 8; z++)
        {
            for (int x = 8; x < g - 8; x++)
            {
                int i = z * g + x;
                if (isSea[i])
                {
                    continue;
                }
                double aKm2 = acc[i] * cellAreaKm2;
                if (aKm2 < 2.0)
                {
                    continue;
                }
                int d = i, steps = 0;
                while (steps < 5 && parent[d] >= 0 && !isSea[parent[d]])
                {
                    d = parent[d];
                    steps++;
                }
                if (d == i)
                {
                    continue;
                }
                float vx = (d % g) - x, vz = (d / g) - z;
                float vlen = MathF.Sqrt(vx * vx + vz * vz);
                if (vlen < 1e-4f)
                {
                    continue;
                }
                float tx = vx / vlen, tz = vz / vlen;
                float nx = -tz, nz = tx;
                float z0 = surf30[i];

                int WalkSide(float sign)
                {
                    float zPrev = z0;
                    int lastOk = 0;
                    for (int step = 1; step <= 50; step++)
                    {
                        int sx = (int)MathF.Round(x + sign * nx * step);
                        int sz = (int)MathF.Round(z + sign * nz * step);
                        if ((uint)sx >= (uint)g || (uint)sz >= (uint)g)
                        {
                            break;
                        }
                        float zHere = surf30[sz * g + sx];
                        if (zHere - z0 > 6.0f || (zHere - z0 > 0.5f && (zHere - zPrev) / cellM > 0.10f))
                        {
                            break;
                        }
                        lastOk = step;
                        zPrev = zHere;
                    }
                    return lastOk;
                }

                int plus = WalkSide(1f), minus = WalkSide(-1f);
                float widthM = ((plus + 0.5f) + (minus + 0.5f)) * cellM;
                kvs.Add(widthM / Math.Pow(aKm2, 0.35));
            }
        }
        if (kvs.Count >= 10)
        {
            kvs.Sort();
            metrics["rm_vfloor_kv"] = kvs[kvs.Count / 2];
        }

        // 6. 2D radial power spectrum slope (rm_spec_beta).
        int m = 1;
        while (m * 2 <= g)
        {
            m *= 2;
        }
        if (m >= kSpecMinWindow)
        {
            int off = (g - m) / 2;
            var hann = new double[m];
            for (int k = 0; k < m; k++)
            {
                hann[k] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * k / (m - 1)));
            }
            var re = new double[m * m];
            var im = new double[m * m];
            for (int z = 0; z < m; z++)
            {
                double hz = hann[z];
                int sRow = (off + z) * g + off;
                int dRow = z * m;
                for (int x = 0; x < m; x++)
                {
                    int src = sRow + x;
                    re[dRow + x] = isSea[src] ? 0.0 : (h30[src] - hMean) * hann[x] * hz;
                }
            }
            Fft2D(re, im, m, inverse: false);
            var binSum = new double[kSpecMaxKr + 1];
            var binCnt = new int[kSpecMaxKr + 1];
            int halfM = m / 2;
            for (int v = 0; v < m; v++)
            {
                int fz = v <= halfM ? v : v - m;
                int row = v * m;
                for (int u = 0; u < m; u++)
                {
                    int fx = u <= halfM ? u : u - m;
                    int kr = (int)Math.Round(Math.Sqrt(fx * fx + fz * fz));
                    if (kr >= kSpecMinKr && kr <= kSpecMaxKr)
                    {
                        int idx = row + u;
                        binSum[kr] += re[idx] * re[idx] + im[idx] * im[idx];
                        binCnt[kr]++;
                    }
                }
            }
            var xs = new List<double>();
            var ys = new List<double>();
            for (int kr = kSpecMinKr; kr <= kSpecMaxKr; kr++)
            {
                if (binCnt[kr] > 0 && binSum[kr] > 1e-9)
                {
                    xs.Add(Math.Log(kr));
                    ys.Add(Math.Log(binSum[kr] / binCnt[kr]));
                }
            }
            if (xs.Count >= kSpecMinBins)
            {
                double mx = 0.0, my = 0.0;
                for (int i = 0; i < xs.Count; i++) { mx += xs[i]; my += ys[i]; }
                mx /= xs.Count;
                my /= xs.Count;
                double varX = 0.0, covXY = 0.0;
                for (int i = 0; i < xs.Count; i++)
                {
                    double dx = xs[i] - mx;
                    varX += dx * dx;
                    covXY += dx * (ys[i] - my);
                }
                if (varX > 1e-9)
                {
                    metrics["rm_spec_beta"] = -covXY / varX;
                }
            }
        }

        // 7. Ridge directional coherence (rm_grain) on ~200 m smoothed surf30.
        float[] sm = BoxBlurClamped(surf30, g, 3);
        double sumC = 0.0, sumS = 0.0, sumW = 0.0;
        for (int z = 2; z < g - 2; z++)
        {
            int row = z * g;
            for (int x = 2; x < g - 2; x++)
            {
                int i = row + x;
                if (isSea[i])
                {
                    continue;
                }
                double gx = (sm[i + 1] - sm[i - 1]) * inv2Cell;
                double gz = (sm[i + g] - sm[i - g]) * inv2Cell;
                double s = Math.Sqrt(gx * gx + gz * gz);
                if (s > 0.01)
                {
                    sumC += (gx * gx - gz * gz) / s;
                    sumS += (2.0 * gx * gz) / s;
                    sumW += s;
                }
            }
        }
        metrics["rm_grain"] = sumW > 1e-6 ? Math.Sqrt(sumC * sumC + sumS * sumS) / sumW : 0.0;
    }

    private static float[] BoxBlurClamped(float[] src, int n, int r)
    {
        var tmp = new float[src.Length];
        var dst = new float[src.Length];
        float inv = 1f / (2 * r + 1);
        for (int z = 0; z < n; z++)
        {
            int row = z * n;
            for (int x = 0; x < n; x++)
            {
                float s = 0f;
                for (int d = -r; d <= r; d++)
                {
                    s += src[row + Math.Clamp(x + d, 0, n - 1)];
                }
                tmp[row + x] = s * inv;
            }
        }
        for (int z = 0; z < n; z++)
        {
            for (int x = 0; x < n; x++)
            {
                float s = 0f;
                for (int d = -r; d <= r; d++)
                {
                    s += tmp[Math.Clamp(z + d, 0, n - 1) * n + x];
                }
                dst[z * n + x] = s * inv;
            }
        }
        return dst;
    }

    private static void Fft1D(double[] re, double[] im, int offset, int stride, int n, bool inverse)
    {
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
                int ia = offset + i * stride, ib = offset + j * stride;
                (re[ia], re[ib]) = (re[ib], re[ia]);
                (im[ia], im[ib]) = (im[ib], im[ia]);
            }
        }
        double sign = inverse ? 1.0 : -1.0;
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = sign * (2.0 * Math.PI / len);
            double wlenR = Math.Cos(ang), wlenI = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double wR = 1.0, wI = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int iu = offset + (i + k) * stride;
                    int iv = offset + (i + k + half) * stride;
                    double vr = re[iv] * wR - im[iv] * wI;
                    double vi = re[iv] * wI + im[iv] * wR;
                    re[iv] = re[iu] - vr;
                    im[iv] = im[iu] - vi;
                    re[iu] += vr;
                    im[iu] += vi;
                    double nextR = wR * wlenR - wI * wlenI;
                    wI = wR * wlenI + wI * wlenR;
                    wR = nextR;
                }
            }
        }
        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                int idx = offset + i * stride;
                re[idx] *= invN;
                im[idx] *= invN;
            }
        }
    }

    private static void Fft2D(double[] re, double[] im, int n, bool inverse)
    {
        for (int z = 0; z < n; z++)
        {
            Fft1D(re, im, z * n, 1, n, inverse);
        }
        for (int x = 0; x < n; x++)
        {
            Fft1D(re, im, x, n, n, inverse);
        }
    }

    public static int SelfTest()
    {
        int failures = 0;
        int g = kGrid;
        float cell = kCell;

        Dictionary<string, double> Measure(Func<float, float, float> fn)
        {
            var h = new float[g * g];
            for (int z = 0; z < g; z++)
            {
                float zm = (z - g / 2) * cell;
                for (int x = 0; x < g; x++)
                {
                    h[z * g + x] = fn(x * cell, zm);
                }
            }
            var m = new Dictionary<string, double>();
            Compute(h, h, g, cell, 0f, m);
            return m;
        }

        void AssertRange(string name, Dictionary<string, double> m, string col, double lo, double hi)
        {
            if (!m.TryGetValue(col, out double v) || double.IsNaN(v) || v < lo || v > hi)
            {
                Console.WriteLine($"  FAIL realism selftest {name}: {col} = {(m.ContainsKey(col) ? v.ToString("G4", CultureInfo.InvariantCulture) : "missing")}, expected [{lo}, {hi}]");
                failures++;
            }
        }

        // Case 1: Uniform 10% ramp.
        var m1 = Measure((xm, zm) => 10f + 0.10f * xm);
        AssertRange("ramp", m1, "rm_hi", 0.48, 0.52);
        AssertRange("ramp", m1, "rm_slope_p50", 9.8, 10.2);
        AssertRange("ramp", m1, "rm_flat2", 0.0, 0.0);
        AssertRange("ramp", m1, "rm_steep15", 0.0, 0.0);
        AssertRange("ramp", m1, "rm_hollow", 0.0, 0.0);
        AssertRange("ramp", m1, "rm_stream_km", 0.0, 0.0);
        AssertRange("ramp", m1, "rm_grain", 0.98, 1.01);

        // Case 2: Narrow peak vs plateau with central depression.
        float cx = (g / 2) * cell;
        var m2Peak = Measure((xm, zm) =>
        {
            float dx = xm - cx;
            return 10f + 200f * MathF.Exp(-(dx * dx + zm * zm) / (1200f * 1200f));
        });
        AssertRange("hypso-peak", m2Peak, "rm_hi", 0.0, 0.15);
        var m2Plat = Measure((xm, zm) =>
        {
            float dx = xm - cx;
            return 210f - 200f * MathF.Exp(-(dx * dx + zm * zm) / (1200f * 1200f));
        });
        AssertRange("hypso-plateau", m2Plat, "rm_hi", 0.85, 1.0);

        // Case 3: Closed hollow on gentle ramp.
        var m3 = Measure((xm, zm) =>
        {
            float dx = xm - cx;
            float r2 = (dx * dx + zm * zm) / (2000f * 2000f);
            return 20f + 0.005f * xm - 25f * MathF.Max(0f, 1f - r2);
        });
        AssertRange("hollow", m3, "rm_hollow", 0.03, 0.08);

        // Case 4: V-valley, flat-floored valley, corrugated 6-valley.
        var m4V = Measure((xm, zm) => 10f + 0.005f * xm + 0.20f * MathF.Abs(zm));
        AssertRange("v-valley", m4V, "rm_stream_km", 0.05, 0.10);
        AssertRange("v-valley", m4V, "rm_vfloor_kv", 0.0, 15.0);

        var m4Flat = Measure((xm, zm) => 10f + 0.005f * xm + 0.005f * MathF.Abs(zm) + 0.20f * MathF.Max(0f, MathF.Abs(zm) - 280f));
        AssertRange("flat-valley", m4Flat, "rm_vfloor_kv", 70.0, 500.0);

        var m4Corr = Measure((xm, zm) => 10f + 0.005f * xm + 40f * (1f - MathF.Cos(2f * MathF.PI * zm / 2400f)));
        AssertRange("corrugated", m4Corr, "rm_stream_km", 0.30, 5.0);

        // Case 5: Ridge directional grain (37 deg parallel vs isotropic crossed).
        float c37 = MathF.Cos(37f * MathF.PI / 180f), s37 = MathF.Sin(37f * MathF.PI / 180f);
        var m5Par = Measure((xm, zm) =>
        {
            float u = xm * c37 + zm * s37;
            return 50f + 30f * MathF.Cos(2f * MathF.PI * u / 1600f);
        });
        AssertRange("grain-parallel", m5Par, "rm_grain", 0.95, 1.01);

        var m5Iso = Measure((xm, zm) => 50f + 30f * MathF.Cos(2f * MathF.PI * xm / 1600f) + 30f * MathF.Cos(2f * MathF.PI * zm / 1600f));
        AssertRange("grain-crossed", m5Iso, "rm_grain", 0.0, 0.05);

        // Case 6: 2D power-law spectrum slope via conjugate-symmetric inverse FFT.
        Dictionary<string, double> MeasureSpectrum(double alpha, int seed)
        {
            var re = new double[g * g];
            var im = new double[g * g];
            var rng = new Rng(seed);
            int half = g / 2;
            double scale = g * g * 4.0;
            for (int v = 0; v < g; v++)
            {
                int fz = v <= half ? v : v - g;
                for (int u = 0; u < g; u++)
                {
                    int fx = u <= half ? u : u - g;
                    if (!(fz > 0 || (fz == 0 && fx > 0)))
                    {
                        continue;
                    }
                    double kr = Math.Sqrt(fx * fx + fz * fz);
                    if (kr < 3.0 || kr > 120.0)
                    {
                        continue;
                    }
                    double amp = scale * Math.Pow(kr, -alpha);
                    double phi = rng.Range(0f, 2f * MathF.PI);
                    double cr = amp * Math.Cos(phi), ci = amp * Math.Sin(phi);
                    re[v * g + u] = cr;
                    im[v * g + u] = ci;
                    int cu = (g - u) % g, cv = (g - v) % g;
                    re[cv * g + cu] = cr;
                    im[cv * g + cu] = -ci;
                }
            }
            Fft2D(re, im, g, inverse: true);
            var h = new float[g * g];
            for (int i = 0; i < h.Length; i++)
            {
                h[i] = (float)(re[i] + 500.0);
            }
            var m = new Dictionary<string, double>();
            Compute(h, h, g, cell, 0f, m);
            return m;
        }

        AssertRange("spec-1.5", MeasureSpectrum(0.75, 101), "rm_spec_beta", 1.30, 1.70);
        AssertRange("spec-3.5", MeasureSpectrum(1.75, 202), "rm_spec_beta", 3.30, 3.70);

        if (failures == 0)
        {
            Console.WriteLine("realism metrics selftest: 6/6 synthetic families ok");
        }
        return failures;
    }

    public static int RunCli(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: Preview yardstick <file.f32>...   (env CELL_M=28 SEA_LEVEL=0)");
            return 2;
        }
        var ci = CultureInfo.InvariantCulture;
        float cellM = float.TryParse(Environment.GetEnvironmentVariable("CELL_M"), NumberStyles.Float, ci, out float cm) ? cm : kCell;
        if (!(cellM > 0f))
        {
            Console.Error.WriteLine($"error: invalid CELL_M ({cellM})");
            return 2;
        }
        float seaLevel = float.TryParse(Environment.GetEnvironmentVariable("SEA_LEVEL"), NumberStyles.Float, ci, out float sl) ? sl : 0f;
        Console.WriteLine("file\tg\tcell_m\t" + string.Join("\t", Columns));
        foreach (string path in args)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 || bytes.Length % 4 != 0)
            {
                Console.Error.WriteLine($"error: {path} is not a non-empty float32 grid");
                return 2;
            }
            int count = bytes.Length / 4;
            int g = (int)Math.Round(Math.Sqrt(count));
            if (g * g != count || g < 16)
            {
                Console.Error.WriteLine($"error: {path} has {count} floats (expected square grid >= 16x16)");
                return 2;
            }
            var grid = new float[count];
            Buffer.BlockCopy(bytes, 0, grid, 0, bytes.Length);
            var m = new Dictionary<string, double>();
            Compute(grid, grid, g, cellM, seaLevel, m);
            Console.WriteLine($"{path}\t{g}\t{cellM.ToString("G4", ci)}\t" +
                string.Join("\t", Columns.Select(c => m.TryGetValue(c, out double v) ? v.ToString("0.###", ci) : "")));
        }
        return 0;
    }
}
