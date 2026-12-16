using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// Land shaping (P4): metres added to the noise land by ShapeWith, on the trace grid (56 m, world coordinates, same
        /// layout as m_ValleyF). Null = off (GenRequest.m_LandShape 0), and then nothing in the generator changes.
        /// </summary>
        private float[] m_LandShape;
        private const int kLsBowlGrow = 2; // P4.2b: 6 tried, mixed (see NOTES), reverted

        // Solver constants (BuildLandShape). Steps and the depression pass interval from the plan.
        private const int kLsSteps = 60;
        private const int kLsFloodEvery = 10;
        /// <summary>Per step, how far the ground relaxes back towards the noise height (uplift stand-in): time constant ~10 steps.</summary>
        private const float kLsRelax = 0.1f;
        /// <summary>The slope the valley depth is calibrated at, along a 100 km2 trunk.</summary>
        private const float kLsTrunkSlope = 0.02f;
        private const float kLsFloodEps = 0.002f;
        /// <summary>Light diffusion of the carved depth (every third step): the share of the gap to the 8-neighbour mean closed each time.</summary>
        private const float kLsDiffuse = 0.12f;
        /// <summary>The talus angle (degrees) the solver holds the carved slopes to.</summary>
        private const double kLsTalusDeg = 35.0;

        /// <summary>
        /// Uniform cubic B-spline sample of the delta grid (C2, so no kinks at the 56 m nodes where bilinear showed up as a
        /// grid-crease); fx/fz in cell units like BilinearN. Smooths slightly; fixed cells hold 0 so the fade to them is soft.
        /// </summary>
        private static float BSplineN(float[] g, int n, float fx, float fz)
        {
            int x0 = (int)fx, z0 = (int)fz;
            float tx = fx - x0, tz = fz - z0;
            Span<float> wx = stackalloc float[4];
            Span<float> wz = stackalloc float[4];
            BSplineW(tx, wx);
            BSplineW(tz, wz);
            float s = 0f;
            for (int j = 0; j < 4; j++)
            {
                int zz = Math.Min(Math.Max(z0 + j - 1, 0), n - 1);
                float row = 0f;
                for (int i = 0; i < 4; i++)
                {
                    int xx = Math.Min(Math.Max(x0 + i - 1, 0), n - 1);
                    row += wx[i] * g[zz * n + xx];
                }
                s += wz[j] * row;
            }
            return s;
        }

        private static void BSplineW(float t, Span<float> w)
        {
            float t2 = t * t, t3 = t2 * t;
            w[0] = (1f - t) * (1f - t) * (1f - t) / 6f;
            w[1] = (3f * t3 - 6f * t2 + 4f) / 6f;
            w[2] = (-3f * t3 + 3f * t2 + 3f * t + 1f) / 6f;
            w[3] = t3 / 6f;
        }

        /// <summary>
        /// Implicit stream-power erosion (Braun and Willett 2013, as in Cordonnier 2016) of the natural land before the river
        /// is traced, so the land drains along valleys instead of the river breaching ridges afterwards. The ground is
        /// relaxed towards the noise height (the "uplift") while each cell is cut towards its steepest-descent receiver:
        ///   h_i = (h_i + r (hn_i - h_i) + K h_j) / (1 + K),  K = c sqrt(A_i) / dist  (m = 0.5, n = 1, A in m2),
        /// 60 steps; receivers on the surface plus the depth the last priority flood filled (so pits drain), accumulated in
        /// topological order; floods every 10 steps; a talus cap (35 degrees, never steeper than the noise already was) and a
        /// light diffusion of the carved depth. The result is only ever a cut: delta = h - hn, in [-depth, 0].
        /// Fixed (never changed): the sea (base level 0), the world edge, planned lake bowls (+2 cells), and the start area
        /// is faded to 35 %. c is set so a 100 km2 catchment is cut about d100 deep: 0.12 x the land's 95th-percentile height
        /// (20..130 m: hills ~25-50 m, mountains ~100-130 m); no cell is cut deeper than 1.6 x d100 + 10 m.
        /// </summary>
        private void BuildLandShape()
        {
            m_LandShape = null;
            float strength = m_Req.m_LandShape;
            if (strength <= 0f)
            {
                return;
            }
            var sw = Stopwatch.StartNew();
            int n = kTraceRes;
            int cells = n * n;
            float cell = kTraceCell;

            // The natural height (hn, no shaping yet) with and without the lake bowls.
            var hn = new float[cells];
            var bowlDepth = new float[cells];
            ParallelRows("landshape noise", n, r =>
            {
                float z = -GenRequest.kWorldHalf + (r + 0.5f) * cell;
                for (int c = 0; c < n; c++)
                {
                    float x = -GenRequest.kWorldHalf + (c + 0.5f) * cell;
                    float a = ShapeWith(x, z, true, true);
                    hn[r * n + c] = a;
                    if (m_P.m_Bowls)
                    {
                        bowlDepth[r * n + c] = ShapeWith(x, z, true, false) - a;
                    }
                }
            });

            // Fixed cells: sea (base level 0), the world edge, bowls grown by two cells.
            var fixedCell = new bool[cells];
            var he = new float[cells];   // hn with the sea at 0
            var land = new float[cells];
            int landCells = 0;
            for (int i = 0; i < cells; i++)
            {
                int x = i % n, z = i / n;
                bool bowl = bowlDepth[i] > 0.3f;
                bool sea = hn[i] <= 0f && !bowl;
                he[i] = sea ? 0f : hn[i];
                fixedCell[i] = sea || bowl || x == 0 || z == 0 || x == n - 1 || z == n - 1;
                if (!sea && !bowl)
                {
                    land[landCells++] = hn[i];
                }
            }
            if (landCells == 0)
            {
                return;
            }
            // Grow the bowls by kLsBowlGrow cells (fixed, so a rim is never cut down towards the bowl).
            var bw = new bool[cells];
            for (int i = 0; i < cells; i++)
            {
                bw[i] = bowlDepth[i] > 0.3f;
            }
            for (int pass = 0; pass < kLsBowlGrow; pass++)
            {
                var grow = (bool[])bw.Clone();
                for (int i = 0; i < cells; i++)
                {
                    int cx = i % n, cz = i / n;
                    if (!bw[i] || cx == 0 || cz == 0 || cx == n - 1 || cz == n - 1)
                    {
                        continue;
                    }
                    for (int k = 0; k < 8; k++)
                    {
                        grow[(cz + kDz[k]) * n + cx + kDx[k]] = true;
                    }
                }
                bw = grow;
            }
            for (int i = 0; i < cells; i++)
            {
                if (bw[i])
                {
                    fixedCell[i] = true;
                }
            }

            Array.Sort(land, 0, landCells);
            float p95 = land[(int)(landCells * 0.95f)];
            float d100 = Clamp(0.12f * p95, 20f, 130f);
            // No cell is cut deeper than this (a trunk would otherwise be dug down to the sea: the noise has no continuous fall).
            float maxCut = 1.6f * d100 + 10f;
            // Valley depth d = c sqrt(A) S / r at equilibrium  ->  c for d100 at A = 100 km2 (1e8 m2), S = kLsTrunkSlope.
            float c0 = d100 * kLsRelax / (kLsTrunkSlope * 1e4f);
            float talus = (float)Math.Tan(kLsTalusDeg * Math.PI / 180.0);

            var h = (float[])he.Clone();
            var fillDepth = new float[cells];
            var rec = new int[cells];
            var acc = new int[cells];
            var indeg = new int[cells];
            var order = new int[cells];
            var zf = new float[cells];
            float cellArea = cell * cell;
            long floodMs = 0, routeMs = 0, stepMs = 0;
            var heap = new MinHeap(cells);
            var done = new bool[cells];
            var d2 = new float[cells];

            for (int step = 0; step < kLsSteps; step++)
            {
                long t0 = Stopwatch.GetTimestamp();
                if (step % kLsFloodEvery == 0)
                {
                    // Priority flood with epsilon from the fixed cells: zf is h filled in the pits, strictly downhill to an outlet.
                    Array.Clear(done, 0, cells);
                    for (int i = 0; i < cells; i++)
                    {
                        if (fixedCell[i])
                        {
                            done[i] = true;
                            zf[i] = h[i];
                            heap.Push(h[i], i);
                        }
                    }
                    while (heap.Count > 0)
                    {
                        heap.Pop(out float zc, out int c);
                        int cx = c % n, cz = c / n;
                        for (int k = 0; k < 8; k++)
                        {
                            int nx = cx + kDx[k], nz = cz + kDz[k];
                            if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                            {
                                continue;
                            }
                            int nb = nz * n + nx;
                            if (done[nb])
                            {
                                continue;
                            }
                            done[nb] = true;
                            float z2 = h[nb] > zc + kLsFloodEps ? h[nb] : zc + kLsFloodEps;
                            zf[nb] = z2;
                            heap.Push(z2, nb);
                        }
                    }
                    for (int i = 0; i < cells; i++)
                    {
                        fillDepth[i] = zf[i] - h[i];
                    }
                    floodMs += (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
                    t0 = Stopwatch.GetTimestamp();
                }

                // Receivers: steepest descent on s = h + fill depth (strictly lower neighbours only; none = a sink, held fixed).
                Parallel.For(0, n, r =>
                {
                    for (int c = 0; c < n; c++)
                    {
                        int i = r * n + c;
                        rec[i] = -1;
                        if (fixedCell[i])
                        {
                            continue;
                        }
                        float si = h[i] + fillDepth[i];
                        float best = 0f;
                        int bj = -1;
                        for (int k = 0; k < 8; k++)
                        {
                            int nx = c + kDx[k], nz = r + kDz[k];
                            if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                            {
                                continue;
                            }
                            int j = nz * n + nx;
                            float dd = (si - (h[j] + fillDepth[j])) / (k < 4 ? 1f : kDiag);
                            if (dd > best)
                            {
                                best = dd;
                                bj = j;
                            }
                        }
                        rec[i] = bj;
                    }
                });
                // Accumulation in topological order (leaves first): Kahn.
                Array.Clear(indeg, 0, cells);
                for (int i = 0; i < cells; i++)
                {
                    acc[i] = 1;
                    if (rec[i] >= 0)
                    {
                        indeg[rec[i]]++;
                    }
                }
                int head = 0, tail = 0;
                for (int i = 0; i < cells; i++)
                {
                    if (indeg[i] == 0)
                    {
                        order[tail++] = i;
                    }
                }
                while (head < tail)
                {
                    int i = order[head++];
                    int j = rec[i];
                    if (j >= 0)
                    {
                        acc[j] += acc[i];
                        if (--indeg[j] == 0)
                        {
                            order[tail++] = j;
                        }
                    }
                }
                routeMs += (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
                t0 = Stopwatch.GetTimestamp();

                // Implicit step, downstream first (reverse of the accumulation order).
                for (int q = tail - 1; q >= 0; q--)
                {
                    int i = order[q];
                    int j = rec[i];
                    if (j < 0 || fixedCell[i])
                    {
                        continue;
                    }
                    int dx = i % n - j % n, dz = i / n - j / n;
                    float dist = cell * ((dx == 0 || dz == 0) ? 1f : kDiag);
                    float kk = c0 * (float)Math.Sqrt(acc[i] * cellArea) / dist;
                    float nh = (h[i] + kLsRelax * (he[i] - h[i]) + kk * h[j]) / (1f + kk);
                    if (nh > he[i])
                    {
                        nh = he[i];
                    }
                    float lo = Math.Min(he[i], Math.Max(0.5f, he[i] - maxCut));
                    if (nh < lo)
                    {
                        nh = lo;
                    }
                    // Talus: no steeper above the receiver than 35 degrees, or than the noise land already was.
                    float lim = Math.Max(talus * dist, he[i] - he[j]);
                    if (nh - h[j] > lim)
                    {
                        nh = Math.Max(h[j] + lim, lo);
                    }
                    h[i] = nh;
                }
                // Light diffusion of the carved depth, every third step.
                if (step % 3 == 2)
                {
                    Array.Clear(d2, 0, cells);
                    Parallel.For(1, n - 1, r =>
                    {
                        for (int c = 1; c < n - 1; c++)
                        {
                            int i = r * n + c;
                            if (fixedCell[i])
                            {
                                continue;
                            }
                            float d = h[i] - he[i], sum = 0f;
                            for (int k = 0; k < 8; k++)
                            {
                                int j = (r + kDz[k]) * n + c + kDx[k];
                                sum += h[j] - he[j];
                            }
                            d2[i] = kLsDiffuse * (sum * 0.125f - d);
                        }
                    });
                    for (int i = 0; i < cells; i++)
                    {
                        if (d2[i] != 0f)
                        {
                            float nh = h[i] + d2[i];
                            float lo = Math.Min(he[i], Math.Max(0.5f, he[i] - maxCut));
                            h[i] = nh > he[i] ? he[i] : nh < lo ? lo : nh;
                        }
                    }
                }
                stepMs += (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
            }

            // The delta, faded at the start area, scaled by the strength; sea and fixed cells stay 0.
            var delta = new float[cells];
            float sumD = 0f, minD = 0f;
            int cut = 0, bad = 0;
            for (int i = 0; i < cells; i++)
            {
                if (fixedCell[i])
                {
                    continue;
                }
                float d = h[i] - he[i];
                if (float.IsNaN(d) || float.IsInfinity(d))
                {
                    bad++;
                    continue;
                }
                if (d > 0f)
                {
                    d = 0f;
                }
                if (m_P.m_StartRadius > 0f)
                {
                    float px = (-GenRequest.kWorldHalf + (i % n + 0.5f) * cell) / kHalf;
                    float pz = (-GenRequest.kWorldHalf + (i / n + 0.5f) * cell) / kHalf;
                    float sdx = px - m_P.m_StartX, sdz = pz - m_P.m_StartZ;
                    float ds = (float)Math.Sqrt(sdx * sdx + sdz * sdz) - m_P.m_StartRadius;
                    d *= 0.35f + 0.65f * SmoothStep(m_P.m_StartClearIn, m_P.m_StartClearOut, ds);
                }
                d *= strength;
                delta[i] = d;
                sumD += d;
                minD = Math.Min(minD, d);
                if (d < -0.5f)
                {
                    cut++;
                }
            }
            m_LandShape = delta;
            Log($"perf landshape: {sw.ElapsedMilliseconds} ms (flood {floodMs}, routing {routeMs}, steps {stepMs}); land p95 {p95:F0} m, d100 {d100:F0} m, " +
                $"cut >0.5 m on {cut / (float)landCells:P0} of the land, mean {sumD / landCells:F2} m, deepest {minD:F1} m, nan {bad}");
        }
    }
}
