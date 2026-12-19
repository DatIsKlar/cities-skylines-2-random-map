using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// Halo around the playable ±7168 m square (28 cells × 14 m = 392 m per side -> ±7560 m, 1080×1080 grid) so
        /// playable erosion and sediment run uninterrupted right across the ±7168 m border with zero border fade.
        /// </summary>
        private const int kEroPad = 28;
        private const int kEroRes = kCtrlRes + 2 * kEroPad; // 1080 (exact 14 m cells, divisible by 8)
        private const float kEroHalf = kHalf + kEroPad * kCtrlCell; // 7560 m

        /// <summary>Metres cut by erosion on the 1080 halo grid (0 where none), subtracted in NaturalCarvedHeight.</summary>
        private float[] m_Erosion;
        /// <summary>Saddle-breach V-notch erosion under hardness-erosion, preserved beneath tributary corridors.</summary>
        private float[] m_ErosionBase;
        /// <summary>Un-eroded 1080 halo base terrain kept until GradeShorelineGulliesToLakes and FindPreliminaryLakes finish.</summary>
        private float[] m_EroBaseG;
        private bool m_ShoreGulliesGraded;

        private float ErosionAtWorld(float x, float z) =>
            BSplineN(m_Erosion, kEroRes, (x + kEroHalf) / kCtrlCell - 0.5f, (z + kEroHalf) / kCtrlCell - 0.5f);

        private float SedimentAtWorld(float x, float z) =>
            BSplineN(m_Sediment, kEroRes, (x + kEroHalf) / kCtrlCell - 0.5f, (z + kEroHalf) / kCtrlCell - 0.5f);

        /// <summary>
        /// After the tributaries: no erosion in a creek's channel band, fading in over 150 m, so a gully never cuts the
        /// ground a creek was fitted to into a second, parallel channel beside it. The creeks keep the beds they
        /// were fitted to on the eroded ground; the ground beside them is only raised back.
        /// </summary>
        private void ProtectCreekCorridors(bool[] lakeMask14 = null)
        {
            if (m_Erosion == null || m_Creeks == null || m_Creeks.Count == 0)
            {
                return;
            }
            int n = kEroRes;
            var keep = new float[n * n];
            var baseKeep = m_ErosionBase != null ? new float[n * n] : null;
            Array.Fill(keep, 1f);
            if (baseKeep != null)
            {
                Array.Fill(baseKeep, 1f);
            }
            foreach (Creek ck in m_Creeks)
            {
                var s = new float[ck.N];
                for (int k = 1; k < ck.N; k++)
                {
                    s[k] = s[k - 1] + Dist(ck.X[k - 1], ck.Z[k - 1], ck.X[k], ck.Z[k]);
                }
                float totalLen = s[ck.N - 1];
                for (int k = 0; k + 1 < ck.N; k++)
                {
                    float w = Math.Max(ck.W[k], ck.W[k + 1]);
                    float segMid = 0.5f * (s[k] + s[k + 1]);
                    // Near lake/sea/river mouths and lake outlets, widen corridor suppression and also clear saddle-breach
                    // V-notches (m_ErosionBase) so an un-adopted erosion gully never floods beside a mouth as a second stream.
                    float mouthZone = 1f - SmoothStep(260f, 560f, totalLen - segMid);
                    float outletZone = ck.FromLake ? (1f - SmoothStep(220f, 460f, segMid)) : 0f;
                    float endZone = Math.Max(mouthZone, outletZone);

                    float inner = w + 60f + 130f * endZone;
                    float reach = inner + 150f + 30f * endZone;
                    float x0 = Math.Min(ck.X[k], ck.X[k + 1]) - reach, x1 = Math.Max(ck.X[k], ck.X[k + 1]) + reach;
                    float z0 = Math.Min(ck.Z[k], ck.Z[k + 1]) - reach, z1 = Math.Max(ck.Z[k], ck.Z[k + 1]) + reach;
                    if (x1 < -kEroHalf || x0 > kEroHalf || z1 < -kEroHalf || z0 > kEroHalf)
                    {
                        continue;
                    }
                    int cx0 = Math.Max(0, (int)((x0 + kEroHalf) / kCtrlCell)), cx1 = Math.Min(n - 1, (int)((x1 + kEroHalf) / kCtrlCell));
                    int cz0 = Math.Max(0, (int)((z0 + kEroHalf) / kCtrlCell)), cz1 = Math.Min(n - 1, (int)((z1 + kEroHalf) / kCtrlCell));
                    for (int cz = cz0; cz <= cz1; cz++)
                    {
                        float wz = -kEroHalf + (cz + 0.5f) * kCtrlCell;
                        int row = cz * n;
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            float wx = -kEroHalf + (cx + 0.5f) * kCtrlCell;
                            float d = SegDist(ck, k, wx, wz, out _);
                            float f = SmoothStep(inner, reach, d);
                            if (f < keep[row + cx])
                            {
                                keep[row + cx] = f;
                            }
                            if (baseKeep != null && endZone > 0.01f)
                            {
                                float bf = 1f - endZone * (1f - f);
                                if (bf < baseKeep[row + cx])
                                {
                                    baseKeep[row + cx] = bf;
                                }
                            }
                        }
                    }
                }
            }
            // Never erase erosion inside a discovered preliminary lake basin (or its 1-cell B-spline shoreline collar):
            // lifting submerged lake-bay erosion raises a dry earthen plug across lake outflows/inflows and splits lakes.
            // Un-adopted narrow (< 68 m) shoreline gully slots are handled right afterward by GradeShorelineGulliesToLakes.
            if (lakeMask14 != null)
            {
                int pN = kCtrlRes;
                for (int ez = 0; ez < n; ez++)
                {
                    int erow = ez * n;
                    int pz0 = ez - kEroPad;
                    if (pz0 < -3 || pz0 >= pN + 3) continue;
                    for (int ex = 0; ex < n; ex++)
                    {
                        int ei = erow + ex;
                        if (keep[ei] >= 0.999f && (baseKeep == null || baseKeep[ei] >= 0.999f)) continue;
                        int px0 = ex - kEroPad;
                        if (px0 < -3 || px0 >= pN + 3) continue;
                        int minD2 = int.MaxValue;
                        int zLo = Math.Max(0, pz0 - 3), zHi = Math.Min(pN - 1, pz0 + 3);
                        int xLo = Math.Max(0, px0 - 3), xHi = Math.Min(pN - 1, px0 + 3);
                        for (int pz = zLo; pz <= zHi; pz++)
                        {
                            int dz = pz - pz0;
                            int dz2 = dz * dz;
                            int prow = pz * pN;
                            for (int px = xLo; px <= xHi; px++)
                            {
                                if (!lakeMask14[prow + px]) continue;
                                int dx = px - px0;
                                int d2 = dx * dx + dz2;
                                if (d2 < minD2) minD2 = d2;
                            }
                        }
                        if (minD2 <= 12)
                        {
                            float imm = 1f - SmoothStep(1.2f, 3.5f, MathF.Sqrt(minD2));
                            keep[ei] += (1f - keep[ei]) * imm;
                            if (baseKeep != null)
                            {
                                baseKeep[ei] += (1f - baseKeep[ei]) * imm;
                            }
                        }
                    }
                }
            }
            if (m_ErosionBase != null)
            {
                for (int i = 0; i < keep.Length; i++)
                {
                    m_Erosion[i] = m_ErosionBase[i] * baseKeep[i] + Math.Max(0f, m_Erosion[i] - m_ErosionBase[i]) * keep[i];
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

        /// <summary>True when any of the slope / sediment passes (diffusion, fans, scree, desert, glacial) is on.</summary>
        private bool SedimentWorkWanted =>
            !m_Req.Flag(Flags.NoSlopeDiffusion) || !m_Req.Flag(Flags.NoAlluvialFans) || !m_Req.Flag(Flags.NoTalusScree)
            || !m_Req.Flag(Flags.NoClimateDesert) || !m_Req.Flag(Flags.NoClimateGlacial);

        /// <summary>
        /// Stage-A gullies on hill and mountain sides across the 1080×1080 halo grid (±7560 m): pure natural terrain
        /// (zero road/rail/start coupling) is drained and cut by rock-hardness-weighted stream power. Runs before
        /// tributaries and Stage-B civil engineering.
        /// </summary>
        private void BuildErosion()
        {
            m_Erosion = null;
            m_ErosionBase = null;
            m_EroBaseG = null;
            m_ShoreGulliesGraded = false;
            ClearErosionWork();
            float strength = Math.Max(0f, m_Req.m_Erosion) * (m_Out.m_Biome?.m_ErosionScale ?? 1f);
            if (strength <= 0f)
            {
                return;
            }
            bool hardEro = !m_Req.Flag(Flags.NoHardnessErosion);
            bool needSedWork = SedimentWorkWanted;
            int n = kEroRes;
            bool protectLakeRims = hardEro || needSedWork;
            BuildErosionBaseGrids(n, protectLakeRims, out float[] g, out float[] keep);
            m_EroBaseG = g;

            float[] hardGrid = hardEro ? BuildHardnessHaloGrid(n) : null;
            if (hardEro)
            {
                ApplyBowlProtection(keep, n);
            }

            RunErosionCore(g, hardGrid, keep, n, kCtrlCell, strength, hardEro, rounds: 2, minBreachAcc: 4,
                out float[] cut, out float[] eroBase, out int[] workParent, out int[] workAcc);
            m_ErosionBase = eroBase;

            if (!hardEro && needSedWork)
            {
                ApplyBowlProtection(keep, n);
            }
            if (needSedWork)
            {
                m_WorkG = g;
                m_WorkKeep = keep;
                m_WorkHard = hardGrid;
                m_WorkParent = workParent;
                m_WorkAcc = workAcc;
            }
            float cellArea = kCtrlCell * kCtrlCell;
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
            Log($"erosion: gullies cut on {cells / (float)(n * n):P0} of the map (halo {n}x{n}), {sum * cellArea / 1e6f:F1} million m3, deepest {max:F1} m (strength {strength:F2})");
        }

        /// <summary>
        /// Shared Stage-A Nature erosion solver (saddle-breach V-notches + multi-round hardness-controlled stream-power
        /// gullies), used by both playable halo erosion (14 m) and WorldBackdrop inner/outer grids (28 m / 112 m).
        /// </summary>
        private static void RunErosionCore(float[] g, float[] hardGrid, float[] keep, int n, float cell, float strength,
            bool hardEro, int rounds, int minBreachAcc, out float[] cut, out float[] eroBase, out int[] lastParent, out int[] lastAcc)
        {
            int total = n * n;
            float cellArea = cell * cell;
            cut = new float[total];
            eroBase = null;
            lastParent = null;
            lastAcc = null;

            if (hardEro)
            {
                DrainGrid(g, n, true, out int[] p0, out int[] acc0, out int[] ord0, out int cnt0);
                var targetH = (float[])g.Clone();
                for (int k = cnt0 - 1; k >= 0; k--)
                {
                    int u = ord0[k];
                    int p = p0[u];
                    if (p < 0 || acc0[u] < minBreachAcc || keep[p] <= 0.15f || targetH[u] <= 0.4f)
                    {
                        continue;
                    }
                    float step = (p % n == u % n || p / n == u / n) ? cell : cell * kDiag;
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
                var breach = new float[total];
                for (int i = 0; i < total; i++)
                {
                    breach[i] = Math.Max(0f, g[i] - targetH[i]);
                }
                FlareVNotchScaled(breach, n, cell, _ => 0.34f);
                for (int i = 0; i < total; i++)
                {
                    breach[i] = g[i] > 0.4f ? Math.Min(breach[i] * keep[i], g[i] - 0.4f) : 0f;
                }
                float[] breachSm = BoxBlur(breach, n, 1);
                eroBase = new float[total];
                for (int i = 0; i < total; i++)
                {
                    float c = Math.Max(breachSm[i], 0.85f * breach[i]) * keep[i];
                    if (g[i] <= 0.4f) c = 0f;
                    else if (c > g[i] - 0.4f) c = g[i] - 0.4f;
                    cut[i] = c;
                    eroBase[i] = c;
                }
                RunHardnessGullyRoundScaled(g, cut, hardGrid, keep, eroBase, p0, acc0, ord0, cnt0, n, strength, cell, cellArea);
                lastParent = p0;
                lastAcc = acc0;

                for (int r = 1; r < rounds; r++)
                {
                    var h = new float[total];
                    for (int i = 0; i < total; i++)
                    {
                        h[i] = g[i] - cut[i];
                    }
                    DrainGrid(h, n, true, out int[] p1, out int[] acc1, out int[] ord1, out int cnt1);
                    RunHardnessGullyRoundScaled(h, cut, hardGrid, keep, eroBase, p1, acc1, ord1, cnt1, n, strength, cell, cellArea);
                    lastParent = p1;
                    lastAcc = acc1;
                }
            }
            else
            {
                for (int r = 0; r < rounds; r++)
                {
                    var h = new float[total];
                    for (int i = 0; i < total; i++)
                    {
                        h[i] = g[i] - cut[i];
                    }
                    DrainGrid(h, n, true, out int[] parent, out int[] acc);
                    lastParent = parent;
                    lastAcc = acc;
                    var e = new float[total];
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
                            float d = (p % n == x || p / n == z) ? cell : cell * kDiag;
                            float slope = Math.Max(0f, (h[i] - h[p]) / d);
                            float a = (float)Math.Sqrt(acc[i] * cellArea / 10000f);
                            e[i] = Math.Min(20f, 7f * strength * a * Math.Min(slope, 1.2f)) * keep[i];
                        }
                    });
                    e = BoxBlur(e, n, 1);
                    for (int i = 0; i < total; i++)
                    {
                        cut[i] = Math.Min(cut[i] + e[i], 30f * strength);
                    }
                }
            }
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

        /// <summary>Two-pass max-flare: each cell rises to its neighbours' value minus slopeAt(cell) * cell (x 1.414 on diagonals).</summary>
        private static void FlareVNotchScaled(float[] v0, int n, float cell, Func<int, float> slopeAt)
        {
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float sCard = slopeAt(i) * cell, sDiag = sCard * kDiag;
                    float v = v0[i];
                    if (x > 0) v = Math.Max(v, v0[i - 1] - sCard);
                    if (z > 0)
                    {
                        v = Math.Max(v, v0[i - n] - sCard);
                        if (x > 0) v = Math.Max(v, v0[i - n - 1] - sDiag);
                        if (x + 1 < n) v = Math.Max(v, v0[i - n + 1] - sDiag);
                    }
                    v0[i] = v;
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float sCard = slopeAt(i) * cell, sDiag = sCard * kDiag;
                    float v = v0[i];
                    if (x + 1 < n) v = Math.Max(v, v0[i + 1] - sCard);
                    if (z + 1 < n)
                    {
                        v = Math.Max(v, v0[i + n] - sCard);
                        if (x + 1 < n) v = Math.Max(v, v0[i + n + 1] - sDiag);
                        if (x > 0) v = Math.Max(v, v0[i + n - 1] - sDiag);
                    }
                    v0[i] = v;
                }
            }
        }

        /// <summary>Compute one hardness-weighted stream-power V-gully round and clamp monotonically along the drainage tree.</summary>
        private static void RunHardnessGullyRoundScaled(float[] h, float[] cut, float[] hardGrid, float[] keep, float[] eroBase,
            int[] parent, int[] acc, int[] order, int count, int n, float strength, float cell, float cellArea)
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
                    float d = (p % n == x || p / n == z) ? cell : cell * kDiag;
                    float slope = Math.Max(0f, (h[i] - h[p]) / d);
                    if (slope <= 0.004f)
                    {
                        continue;
                    }
                    float a = (float)Math.Sqrt(acc[i] * cellArea / 10000f);
                    float soft = 1f - hardGrid[i];
                    float flatTaper = SmoothStep(0.012f, 0.045f, slope);
                    float sClamped = Math.Min(slope, 1.2f);
                    float sPow = MathF.Sqrt(sClamped * MathF.Sqrt(sClamped)) * flatTaper;
                    float erod = 0.28f + 1.65f * soft * (0.35f + 0.65f * soft);
                    e[i] = Math.Min(18f + 26f * soft, 6.8f * strength * erod * a * sPow) * keep[i];
                }
            });
            FlareVNotchScaled(e, n, cell, i => 0.18f + 0.28f * hardGrid[i]);
            for (int i = 0; i < e.Length; i++)
            {
                e[i] = h[i] > 0.4f ? Math.Min(e[i] * keep[i], h[i] - 0.4f) : 0f;
            }
            float[] eSm = BoxBlur(e, n, 1);
            for (int i = 0; i < e.Length; i++)
            {
                float room = h[i] > 0.4f ? h[i] - 0.4f : 0f;
                float cap = Math.Max(eroBase[i], (24f + 40f * (1f - hardGrid[i])) * strength);
                float maxAdd = Math.Min(room, Math.Max(0f, cap - cut[i]));
                e[i] = Math.Min((0.55f * e[i] + 0.45f * eSm[i]) * keep[i], maxAdd);
            }
            ClampGullyMonotonic(h, parent, order, count, e);
            for (int i = 0; i < cut.Length; i++)
            {
                cut[i] += e[i];
            }
        }

        /// <summary>
        /// Runs a 1024×1024 (14 m) priority flood on post-erosion playable terrain to find closed lake basins and
        /// grades narrow (&lt; 68 m wide) un-adopted shoreline erosion gully slots cleanly up to dry alluvial shore
        /// above lakeLevel (spill - kWaterEps), while leaving 100% of open lake bodies, wide bays, adopted creek
        /// corridors, and hillside gullies above lake level untouched. Called before FindPreliminaryLakes() so lake
        /// outflows/inflows see the exact final clean shorelines (never connecting across a doomed gully slot), and
        /// as a fallback in TerrainGenerator.Run() when BuildWaterNetwork() skips preliminary lakes.
        /// </summary>
        private void GradeShorelineGulliesToLakes()
        {
            if (m_ShoreGulliesGraded)
            {
                return;
            }
            m_ShoreGulliesGraded = true;
            float[] baseG = m_EroBaseG;
            if (m_Erosion == null || baseG == null || m_P.m_MaxLakes <= 0)
            {
                return;
            }
            int eN = kEroRes;
            int n = kCtrlRes;
            var hy = new float[n * n];
            var gPlay = new float[n * n];
            Parallel.For(0, n, cz =>
            {
                int erow = (cz + kEroPad) * eN + kEroPad;
                int prow = cz * n;
                for (int cx = 0; cx < n; cx++)
                {
                    int ei = erow + cx;
                    float gs = baseG[ei] + (m_Sediment != null ? m_Sediment[ei] : 0f);
                    gPlay[prow + cx] = gs;
                    hy[prow + cx] = gs - m_Erosion[ei];
                }
            });

            var filled = new float[n * n];
            var done = new bool[n * n];
            var isSea = new bool[n * n];
            var q = new Queue<int>();
            void TrySea14(int x, int z)
            {
                int idx = z * n + x;
                if (!isSea[idx] && hy[idx] < 0f)
                {
                    isSea[idx] = true;
                    q.Enqueue(idx);
                }
            }
            for (int i = 0; i < n; i++)
            {
                TrySea14(i, 0); TrySea14(i, n - 1); TrySea14(0, i); TrySea14(n - 1, i);
            }
            while (q.Count > 0)
            {
                int c = q.Dequeue();
                int cx = c % n, cz = c / n;
                if (cx > 0) TrySea14(cx - 1, cz);
                if (cx < n - 1) TrySea14(cx + 1, cz);
                if (cz > 0) TrySea14(cx, cz - 1);
                if (cz < n - 1) TrySea14(cx, cz + 1);
            }
            for (int i = 0; i < n * n; i++)
            {
                int cx = i % n, cz = i / n;
                if (isSea[i])
                {
                    filled[i] = 0f;
                    done[i] = true;
                }
                else if (cx == 0 || cz == 0 || cx == n - 1 || cz == n - 1)
                {
                    filled[i] = hy[i];
                    done[i] = true;
                }
            }
            FillFlood(hy, filled, done, n, n);

            float cellArea = kCtrlCell * kCtrlCell;
            float minLakeArea = Math.Max(40_000f, 0.75f * LakeRules.MinArea(LakeKind.Basin, m_P));
            float minLakeDepth = Math.Max(2.0f, m_P.m_MinLakeDepth - 0.5f);
            var seen = new bool[n * n];
            var comp = new List<int>(1024);
            var compMark = new int[n * n];
            var coreMark = new int[n * n];
            var bodyMark = new int[n * n];
            int basinId = 0;

            var erodeOff = new List<(int dx, int dz)>(25);
            var dilateOff = new List<(int dx, int dz)>(29);
            for (int dz = -3; dz <= 3; dz++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    int d2 = dx * dx + dz * dz;
                    if (d2 <= 6) erodeOff.Add((dx, dz));
                    if (d2 <= 8) dilateOff.Add((dx, dz));
                }
            }

            var floorPlay = new float[n * n];
            var weightPlay = new float[n * n];
            Array.Fill(floorPlay, float.MinValue);
            bool anySlot = false;

            for (int start = 0; start < n * n; start++)
            {
                if (seen[start] || isSea[start] || filled[start] <= hy[start] + kWaterEps) continue;
                comp.Clear();
                float spill = float.MinValue, minH = float.MaxValue;
                bool touchesRiver = false;
                seen[start] = true;
                q.Enqueue(start);
                while (q.Count > 0)
                {
                    int c = q.Dequeue();
                    comp.Add(c);
                    if (filled[c] > spill) spill = filled[c];
                    if (hy[c] < minH) minH = hy[c];
                    int cx = c % n, cz = c / n;
                    if (m_P.m_River && !touchesRiver)
                    {
                        float wx = -kHalf + (cx + 0.5f) * kCtrlCell, wz = -kHalf + (cz + 0.5f) * kCtrlCell;
                        RiverSample rv = SampleRiver(wx, wz);
                        if (rv.m_Has && rv.m_D < rv.m_W + 45f) touchesRiver = true;
                    }
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= n || nz >= n) continue;
                        int nb = nz * n + nx;
                        if (!seen[nb] && !isSea[nb] && filled[nb] > hy[nb] + kWaterEps)
                        {
                            seen[nb] = true;
                            q.Enqueue(nb);
                        }
                    }
                }
                if (touchesRiver || spill < 1.5f || (spill - kWaterEps) - minH < minLakeDepth || comp.Count * cellArea < minLakeArea)
                {
                    continue;
                }

                // Morphological opening on the 14 m lake mask (erode by R = sqrt(6) cells ~= 34 m, dilate by R = sqrt(8)
                // ~= 40 m): isolates narrow (< 68 m wide) protruding shoreline gully fingers while leaving 100% of open
                // lake bodies and wide bays untouched — even when a real lake basin was deepened by erosion.
                basinId++;
                foreach (int c in comp)
                {
                    compMark[c] = basinId;
                }
                int coreCount = 0;
                foreach (int c in comp)
                {
                    int cx = c % n, cz = c / n;
                    bool allIn = true;
                    for (int oi = 0; oi < erodeOff.Count; oi++)
                    {
                        int nx = cx + erodeOff[oi].dx, nz = cz + erodeOff[oi].dz;
                        if (nx < 0 || nz < 0 || nx >= n || nz >= n || compMark[nz * n + nx] != basinId)
                        {
                            allIn = false;
                            break;
                        }
                    }
                    if (allIn)
                    {
                        coreMark[c] = basinId;
                        coreCount++;
                    }
                }
                if (coreCount < 16)
                {
                    continue;
                }
                foreach (int c in comp)
                {
                    if (coreMark[c] != basinId) continue;
                    int cx = c % n, cz = c / n;
                    for (int oi = 0; oi < dilateOff.Count; oi++)
                    {
                        int nx = cx + dilateOff[oi].dx, nz = cz + dilateOff[oi].dz;
                        if (nx >= 0 && nz >= 0 && nx < n && nz < n)
                        {
                            bodyMark[nz * n + nx] = basinId;
                        }
                    }
                }

                // Any narrow protruding finger cell (!bodyMark) whose pre-erosion ground gPlay was dry land above
                // lakeLevel + 0.05 m is an un-adopted m_Erosion-cut shoreline razor slot. Dilate a constant floor
                // (spill + 0.28 m) across a 5×5 (r=2) tap collar so BSplineN(m_Erosion) reaches >= spill + 0.28 m.
                float lakeLevel = spill - kWaterEps;
                float lakeFloor = spill + 0.28f;
                foreach (int c in comp)
                {
                    if (bodyMark[c] == basinId) continue;
                    if (gPlay[c] <= lakeLevel + 0.05f) continue;
                    int cx = c % n, cz = c / n;
                    int ei = (cz + kEroPad) * eN + (cx + kEroPad);
                    if (m_Erosion[ei] <= 0.05f) continue;
                    if (m_CkGrid != null)
                    {
                        float wx = -kHalf + (cx + 0.5f) * kCtrlCell, wz = -kHalf + (cz + 0.5f) * kCtrlCell;
                        if (!float.IsNaN(CreekSurfaceAt(wx, wz, 12f))) continue;
                    }
                    anySlot = true;
                    for (int dz = -6; dz <= 6; dz++)
                    {
                        int nz = cz + dz;
                        if (nz < 0 || nz >= n) continue;
                        for (int dx = -6; dx <= 6; dx++)
                        {
                            int nx = cx + dx;
                            if (nx < 0 || nx >= n) continue;
                            float r = MathF.Sqrt(dx * dx + dz * dz);
                            if (r >= 6.0f) continue;
                            float w = 1f - SmoothStep(2.0f, 6.0f, r);
                            int ni = nz * n + nx;
                            if (lakeFloor > floorPlay[ni])
                            {
                                floorPlay[ni] = lakeFloor;
                            }
                            if (w > weightPlay[ni])
                            {
                                weightPlay[ni] = w;
                            }
                        }
                    }
                }
            }

            if (!anySlot)
            {
                return;
            }
            for (int cz = 0; cz < n; cz++)
            {
                int erow = (cz + kEroPad) * eN + kEroPad;
                int prow = cz * n;
                for (int cx = 0; cx < n; cx++)
                {
                    int pi = prow + cx;
                    float f = floorPlay[pi];
                    float w = weightPlay[pi];
                    if (f > float.MinValue && w > 0f)
                    {
                        float approxLakeLevel = f - 0.28f - kWaterEps;
                        float fade = w * SmoothStep(approxLakeLevel - 0.35f, approxLakeLevel + 0.05f, gPlay[pi]);
                        if (fade > 0f)
                        {
                            int ei = erow + cx;
                            float maxCut = Math.Max(0f, gPlay[pi] - f);
                            if (m_Erosion[ei] > maxCut)
                            {
                                m_Erosion[ei] += (maxCut - m_Erosion[ei]) * fade;
                            }
                        }
                    }
                }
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
