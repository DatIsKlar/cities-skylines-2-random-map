using System;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Metres cut by erosion on the control grid (0 where none), subtracted in FinalHeight.</summary>
        private float[] m_Erosion;
        /// <summary>Saddle-breach V-notch erosion under hardness-erosion, preserved beneath tributary corridors.</summary>
        private float[] m_ErosionBase;
        private bool m_FErosionSmooth; // Flags.NoErosionSmooth (inverted), read once in BuildErosion
        private float ErosionAt(float cx, float cz) => m_FErosionSmooth ? BSplineN(m_Erosion, kCtrlRes, cx, cz) : Bilinear(m_Erosion, cx, cz);

        /// <summary>
        /// After the tributaries: no erosion in a creek's channel band, fading in over 150 m, so a gully never cuts the
        /// ground a creek was fitted to into a second, parallel channel beside it. The creeks keep the beds they
        /// were fitted to on the eroded ground; the ground beside them is only raised back.
        /// </summary>
        private void ProtectCreekCorridors()
        {
            if (m_Erosion == null || m_Creeks == null || m_Creeks.Count == 0)
            {
                return;
            }
            int n = kCtrlRes;
            var keep = new float[n * n];
            for (int i = 0; i < keep.Length; i++)
            {
                keep[i] = 1f;
            }
            foreach (Creek ck in m_Creeks)
            {
                for (int k = 0; k + 1 < ck.N; k++)
                {
                    float w = Math.Max(ck.W[k], ck.W[k + 1]);
                    float reach = w + 60f + 150f;
                    float x0 = Math.Min(ck.X[k], ck.X[k + 1]) - reach, x1 = Math.Max(ck.X[k], ck.X[k + 1]) + reach;
                    float z0 = Math.Min(ck.Z[k], ck.Z[k + 1]) - reach, z1 = Math.Max(ck.Z[k], ck.Z[k + 1]) + reach;
                    int cx0 = Math.Max(0, (int)((x0 + kHalf) / kCtrlCell)), cx1 = Math.Min(n - 1, (int)((x1 + kHalf) / kCtrlCell));
                    int cz0 = Math.Max(0, (int)((z0 + kHalf) / kCtrlCell)), cz1 = Math.Min(n - 1, (int)((z1 + kHalf) / kCtrlCell));
                    for (int cz = cz0; cz <= cz1; cz++)
                    {
                        float wz = -kHalf + (cz + 0.5f) * kCtrlCell;
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            float wx = -kHalf + (cx + 0.5f) * kCtrlCell;
                            float d = SegDist(ck, k, wx, wz, out _);
                            float f = SmoothStep(w + 60f, reach, d);
                            if (f < keep[cz * n + cx])
                            {
                                keep[cz * n + cx] = f;
                            }
                        }
                    }
                }
            }
            if (m_ErosionBase != null)
            {
                for (int i = 0; i < keep.Length; i++)
                {
                    m_Erosion[i] = m_ErosionBase[i] + Math.Max(0f, m_Erosion[i] - m_ErosionBase[i]) * keep[i];
                }
            }
            else
            {
                for (int i = 0; i < keep.Length; i++)
                {
                    m_Erosion[i] *= keep[i];
                }
            }
        }

        /// <summary>
        /// Gullies on the hill and mountain sides: the finished ground (roads, river and valleys included) is drained on
        /// the control grid, and each cell is cut by stream power, k * sqrt(catchment) * slope, so water gathering on
        /// steep ground carves branching gullies while plains stay as they are. Two rounds, each drained again. Kept off
        /// roads, rail, tunnels, the starting area, the river, the shore and the map edge, which fade in over ~150 m.
        /// Runs before the tributaries, so they follow the eroded ground.
        /// </summary>
        private void BuildErosion()
        {
            m_Erosion = null;
            m_ErosionBase = null;
            ClearErosionWork();
            m_FErosionSmooth = !m_Req.Flag(Flags.NoErosionSmooth);
            float strength = Math.Max(0f, m_Req.m_Erosion) * (m_Out.m_Biome?.m_ErosionScale ?? 1f);
            if (strength <= 0f || (m_Req.Flag(Flags.HydroBase) && !m_Req.Flag(Flags.HydroKeepErosion)))
            {
                return; // hydrobase: the base terrain is already drained along its own valleys (HydroBase.cs)
            }
            bool hardEro = !m_Req.Flag(Flags.NoHardnessErosion);
            bool needSedWork = !m_Req.Flag(Flags.NoSlopeDiffusion) || !m_Req.Flag(Flags.NoAlluvialFans) || !m_Req.Flag(Flags.NoTalusScree)
                || !m_Req.Flag(Flags.NoClimateDesert) || !m_Req.Flag(Flags.NoClimateGlacial);
            int n = kCtrlRes;
            bool protectLakeRims = hardEro || needSedWork || m_Req.Flag(Flags.ErosionLakeKeep);
            BuildErosionBaseGrids(n, protectLakeRims, out float[] g, out float[] keep);

            var cut = new float[n * n];
            float cellArea = kCtrlCell * kCtrlCell;
            float[] workHard = null;
            int[] workParent = null, workAcc = null;
            if (hardEro)
            {
                bool useBucket = !m_Req.Flag(Flags.NoBucketFlood);
                float[] hardGrid = BuildHardnessCtrlGrid(n);
                workHard = hardGrid;
                ApplyBowlProtection(keep, n);

                // Drain 1: Narrow V-notch thalweg saddle-breaching on unintended closed hollows + Gully Round 0 on g.
                DrainGrid(g, n, useBucket, out int[] p0, out int[] acc0, out int[] ord0, out int cnt0);
                var targetH = (float[])g.Clone();
                for (int k = cnt0 - 1; k >= 0; k--)
                {
                    int u = ord0[k];
                    int p = p0[u];
                    if (p < 0 || acc0[u] < 4 || keep[p] <= 0.15f || targetH[u] <= 0.4f)
                    {
                        continue;
                    }
                    float step = (p % n == u % n || p / n == u / n) ? kCtrlCell : kCtrlCell * kDiag;
                    float wantP = targetH[u] - 0.0025f * step;
                    if (wantP < targetH[p])
                    {
                        float maxRimCut = (14f + 22f * (1f - hardGrid[p])) * strength * keep[p];
                        float newP = Math.Max(g[p] - maxRimCut, Math.Max(0.4f, wantP));
                        if (newP < targetH[p])
                        {
                            targetH[p] = newP;
                        }
                    }
                }
                var breach = new float[n * n];
                for (int i = 0; i < breach.Length; i++)
                {
                    breach[i] = Math.Max(0f, g[i] - targetH[i]);
                }
                FlareChamferVNotch(breach, n, 0.34f);
                for (int i = 0; i < breach.Length; i++)
                {
                    breach[i] = g[i] > 0.4f ? Math.Min(breach[i] * keep[i], g[i] - 0.4f) : 0f;
                }
                float[] breachSm = BoxBlur(breach, n, 1);
                for (int i = 0; i < cut.Length; i++)
                {
                    cut[i] = Math.Max(breachSm[i], 0.85f * breach[i]) * keep[i];
                }
                m_ErosionBase = (float[])cut.Clone();
                RunHardnessGullyRound(g, cut, hardGrid, keep, m_ErosionBase, p0, acc0, ord0, cnt0, n, strength, cellArea);

                // Drain 2: Second stream-power gully round on the notched + round-0 eroded surface.
                var h = new float[n * n];
                for (int i = 0; i < h.Length; i++)
                {
                    h[i] = g[i] - cut[i];
                }
                DrainGrid(h, n, useBucket, out int[] p1, out int[] acc1, out int[] ord1, out int cnt1);
                RunHardnessGullyRound(h, cut, hardGrid, keep, m_ErosionBase, p1, acc1, ord1, cnt1, n, strength, cellArea);
                workParent = p1;
                workAcc = acc1;
            }
            else
            {
                for (int round = 0; round < 2; round++)
                {
                    var h = new float[n * n];
                    for (int i = 0; i < h.Length; i++)
                    {
                        h[i] = g[i] - cut[i];
                    }
                    DrainGrid(h, n, !m_Req.Flag(Flags.NoBucketFlood), out int[] parent, out int[] acc);
                    workParent = parent;
                    workAcc = acc;
                    var e = new float[n * n];
                    Parallel.For(0, n, z =>
                    {
                        for (int x = 0; x < n; x++)
                        {
                            int i = z * n + x;
                            int p = parent[i];
                            if (p < 0 || keep[i] <= 0f)
                            {
                                continue;
                            }
                            float d = (p % n == x || p / n == z) ? kCtrlCell : kCtrlCell * kDiag;
                            float slope = Math.Max(0f, (h[i] - h[p]) / d);
                            // sqrt of the catchment in hectares: 1 on a bare slope, ~30 in a big gully.
                            float a = (float)Math.Sqrt(acc[i] * cellArea / 10000f);
                            e[i] = Math.Min(20f, 7f * strength * a * Math.Min(slope, 1.2f)) * keep[i];
                        }
                    });
                    // A gully a few cells wide with sloping sides, not a one-cell slot.
                    e = BoxBlur(e, n, 1);
                    for (int i = 0; i < cut.Length; i++)
                    {
                        cut[i] = Math.Min(cut[i] + e[i], 30f * strength);
                    }
                }
                if (needSedWork)
                {
                    ApplyBowlProtection(keep, n);
                }
            }
            if (needSedWork)
            {
                m_WorkG = g;
                m_WorkKeep = keep;
                m_WorkHard = workHard;
                m_WorkParent = workParent;
                m_WorkAcc = workAcc;
            }
            float sum = 0f, max = 0f;
            int cells = 0;
            for (int i = 0; i < cut.Length; i++)
            {
                if (cut[i] > 0.5f)
                {
                    cells++;
                    sum += cut[i];
                }
                max = Math.Max(max, cut[i]);
            }
            m_Erosion = cut;
            Log($"erosion: gullies cut on {cells / (float)(n * n):P0} of the map, {sum * cellArea / 1e6f:F1} million m3, deepest {max:F1} m (strength {strength:F2})");
        }

        private static float Mask(float[] f, int x, int z) => f == null ? 0f : f[z * kCtrlRes + x];

        /// <summary>Minimum over a (2r+1) square, separable.</summary>
        private static float[] MinFilter(float[] f, int n, int r)
        {
            var tmp = new float[f.Length];
            var outp = new float[f.Length];
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    float m = float.MaxValue;
                    for (int d = Math.Max(0, x - r); d <= Math.Min(n - 1, x + r); d++)
                    {
                        m = Math.Min(m, f[z * n + d]);
                    }
                    tmp[z * n + x] = m;
                }
            }
            for (int z = 0; z < n; z++)
            {
                for (int x = 0; x < n; x++)
                {
                    float m = float.MaxValue;
                    for (int d = Math.Max(0, z - r); d <= Math.Min(n - 1, z + r); d++)
                    {
                        m = Math.Min(m, tmp[d * n + x]);
                    }
                    outp[z * n + x] = m;
                }
            }
            return outp;
        }

        /// <summary>
        /// Drainage of a grid: priority flood from the edge and the sea (heights under 0), each cell draining to the
        /// cell it was reached from (hollows breached); acc = cells upstream including itself.
        /// </summary>
        private static void DrainGrid(float[] h, int n, bool bucket, out int[] parent, out int[] acc) =>
            DrainGrid(h, n, bucket, out parent, out acc, out _, out _);

        private static void DrainGrid(float[] h, int n, bool bucket, out int[] parent, out int[] acc, out int[] order, out int count)
        {
#if FLOOD_BENCH
            CaptureBreach("erosion", h, n, true);
#endif
            BreachFlood(h, n, true, bucket, out parent, out acc, out order, out count);
        }

        /// <summary>
        /// Flare narrow 1-cell thalweg breach cuts sideways into V-notches (zero flat bottom) via two-pass chamfer.
        /// </summary>
        private static void FlareChamferVNotch(float[] breach, int n, float sideSlope)
        {
            float sCard = sideSlope * kCtrlCell, sDiag = sideSlope * kCtrlCell * kDiag;
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float v = breach[i];
                    if (x > 0) v = Math.Max(v, breach[i - 1] - sCard);
                    if (z > 0)
                    {
                        v = Math.Max(v, breach[i - n] - sCard);
                        if (x > 0) v = Math.Max(v, breach[i - n - 1] - sDiag);
                        if (x + 1 < n) v = Math.Max(v, breach[i - n + 1] - sDiag);
                    }
                    breach[i] = v;
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float v = breach[i];
                    if (x + 1 < n) v = Math.Max(v, breach[i + 1] - sCard);
                    if (z + 1 < n)
                    {
                        v = Math.Max(v, breach[i + n] - sCard);
                        if (x + 1 < n) v = Math.Max(v, breach[i + n + 1] - sDiag);
                        if (x > 0) v = Math.Max(v, breach[i + n - 1] - sDiag);
                    }
                    breach[i] = v;
                }
            }
        }

        /// <summary>
        /// Flare narrow thalweg gully cuts sideways into rock-controlled V-valleys: hard rock holds steeper canyon
        /// walls (~25 deg), soft rock flares wider (~10 deg) into broader branching valleys.
        /// </summary>
        private static void FlareHardnessVNotch(float[] e, float[] hardGrid, int n)
        {
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float slope = 0.18f + 0.28f * hardGrid[i];
                    float sCard = slope * kCtrlCell, sDiag = sCard * kDiag;
                    float v = e[i];
                    if (x > 0) v = Math.Max(v, e[i - 1] - sCard);
                    if (z > 0)
                    {
                        v = Math.Max(v, e[i - n] - sCard);
                        if (x > 0) v = Math.Max(v, e[i - n - 1] - sDiag);
                        if (x + 1 < n) v = Math.Max(v, e[i - n + 1] - sDiag);
                    }
                    e[i] = v;
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float slope = 0.18f + 0.28f * hardGrid[i];
                    float sCard = slope * kCtrlCell, sDiag = sCard * kDiag;
                    float v = e[i];
                    if (x + 1 < n) v = Math.Max(v, e[i + 1] - sCard);
                    if (z + 1 < n)
                    {
                        v = Math.Max(v, e[i + n] - sCard);
                        if (x + 1 < n) v = Math.Max(v, e[i + n + 1] - sDiag);
                        if (x > 0) v = Math.Max(v, e[i + n - 1] - sDiag);
                    }
                    e[i] = v;
                }
            }
        }

        /// <summary>Compute one hardness-weighted stream-power V-gully round and clamp monotonically along the drainage tree.</summary>
        private static void RunHardnessGullyRound(float[] h, float[] cut, float[] hardGrid, float[] keep, float[] eroBase,
            int[] parent, int[] acc, int[] order, int count, int n, float strength, float cellArea)
        {
            var e = new float[n * n];
            Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    int p = parent[i];
                    if (p < 0 || keep[i] <= 0f || h[i] <= 0.4f)
                    {
                        continue;
                    }
                    float d = (p % n == x || p / n == z) ? kCtrlCell : kCtrlCell * kDiag;
                    float slope = Math.Max(0f, (h[i] - h[p]) / d);
                    if (slope <= 0.004f)
                    {
                        continue;
                    }
                    float a = (float)Math.Sqrt(acc[i] * cellArea / 10000f);
                    float soft = 1f - hardGrid[i];
                    // Sublinear slope power (S^0.75 via fast hardware sqrt) with gentle-plain taper so dendritic rills & valleys
                    // dissect rolling hills (4-12% slopes) into interlocking spurs while keeping flat plains/floodplains smooth.
                    float flatTaper = SmoothStep(0.012f, 0.045f, slope);
                    float sClamped = Math.Min(slope, 1.2f);
                    float sPow = MathF.Sqrt(sClamped * MathF.Sqrt(sClamped)) * flatTaper;
                    float erod = 0.28f + 1.65f * soft * (0.35f + 0.65f * soft);
                    e[i] = Math.Min(18f + 26f * soft, 6.8f * strength * erod * a * sPow) * keep[i];
                }
            });
            FlareHardnessVNotch(e, hardGrid, n);
            for (int i = 0; i < e.Length; i++)
            {
                e[i] = h[i] > 0.4f ? Math.Min(e[i] * keep[i], h[i] - 0.4f) : 0f;
            }
            float[] eSm = BoxBlur(e, n, 1);
            for (int i = 0; i < e.Length; i++)
            {
                float cap = Math.Max(eroBase[i], (24f + 40f * (1f - hardGrid[i])) * strength);
                float maxAdd = Math.Max(0f, cap - cut[i]);
                e[i] = Math.Min((0.55f * e[i] + 0.45f * eSm[i]) * keep[i], maxAdd);
            }
            ClampGullyMonotonic(h, parent, order, count, e);
            for (int i = 0; i < cut.Length; i++)
            {
                cut[i] += e[i];
            }
        }

        /// <summary>
        /// Bound gully increments by downstream tree height drop so flared dendritic gullies never dig closed pits.
        /// </summary>
        private static void ClampGullyMonotonic(float[] h, int[] parent, int[] order, int count, float[] e)
        {
            for (int k = 0; k < count; k++)
            {
                int u = order[k];
                int p = parent[u];
                if (p < 0 || h[u] <= h[p])
                {
                    e[u] = 0f;
                }
                else
                {
                    e[u] = Math.Min(e[u], e[p] + 0.94f * (h[u] - h[p]));
                }
            }
        }
    }
}
