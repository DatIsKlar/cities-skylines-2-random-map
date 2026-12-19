using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        private const float kMaxSedimentDelta = 18f, kSedimentSeaFloor = 0.4f;
        // Larger sediment cap when desert washes or glacial valleys run (they move more material than fans and scree).
        private const float kMaxSedimentDeltaWide = 24f;
        private const int kSwaleMaxCrownDist = 8;
        private const float kSwaleMinGrade = 0.022f, kSwaleCrownMaxFrac = 0.35f;

        /// <summary>
        /// Signed height delta (metres, positive = deposition/fill, negative = creep/recession) on the 1024 control grid
        /// from hillslope diffusion, talus scree, and alluvial fans. Baked into m_Erosion before playable heights.
        /// </summary>
        private float[] m_Sediment;

        // Transient buffers passed from BuildErosion to BuildSlopesAndSediment to avoid recomputing FinalHeight / keep / DrainGrid.
        private float[] m_WorkG, m_WorkKeep, m_WorkHard;
        private int[] m_WorkParent, m_WorkAcc;

        private void ClearErosionWork()
        {
            m_WorkG = null;
            m_WorkKeep = null;
            m_WorkHard = null;
            m_WorkParent = null;
            m_WorkAcc = null;
        }

        private void BakeSedimentIntoErosion()
        {
            if (m_Sediment == null)
            {
                return;
            }
            if (m_Erosion == null)
            {
                m_Erosion = new float[m_Sediment.Length];
            }
            for (int i = 0; i < m_Erosion.Length; i++)
            {
                m_Erosion[i] -= m_Sediment[i];
            }
            m_Sediment = null;
        }

        /// <summary>
        /// Smooth hillslopes (nonlinear creep), angle-of-repose talus/scree under steep rock faces, and conical
        /// alluvial fans where steep upland streams leave high slopes onto gentler floors. Keyed on local slope,
        /// drainage, and rock hardness (never on the mountain mask). Runs before BuildTributaries so creeks fit onto the
        /// finished aprons.
        /// </summary>
        private void BuildSlopesAndSediment()
        {
            m_Sediment = null;
            bool doDiff = !m_Req.Flag(Flags.NoSlopeDiffusion);
            bool doFans = !m_Req.Flag(Flags.NoAlluvialFans);
            bool doScree = !m_Req.Flag(Flags.NoTalusScree);
            bool doDesert = !m_Req.Flag(Flags.NoClimateDesert);
            bool doGlacial = !m_Req.Flag(Flags.NoClimateGlacial);
            if (!SedimentWorkWanted)
            {
                ClearErosionWork();
                return;
            }

            int n = kEroRes;
            int total = n * n;
            float[] g = m_WorkG;
            float[] keep = m_WorkKeep;
            float[] hardGrid = m_WorkHard;
            int[] parent = m_WorkParent;
            int[] acc = m_WorkAcc;
            ClearErosionWork();

            if (g == null || keep == null)
            {
                BuildSlopeBaseGrids(n, out g, out keep);
            }

            var h = new float[total];
            if (m_Erosion != null)
            {
                for (int i = 0; i < total; i++)
                {
                    h[i] = g[i] - m_Erosion[i];
                }
            }
            else
            {
                Array.Copy(g, h, total);
            }
            var h0 = (float[])h.Clone();

            if (hardGrid == null)
            {
                hardGrid = BuildHardnessHaloGrid(n);
            }
            if (parent == null || acc == null)
            {
                DrainGrid(h, n, true, out parent, out acc);
            }

            if (doDiff)
            {
                ApplyHillslopeDiffusion(h, hardGrid, keep, acc, n);
            }
            if (doScree)
            {
                ApplyTalusScree(h, hardGrid, keep, acc, n);
            }
            int fanCount = 0;
            if (doFans)
            {
                fanCount = ApplyAlluvialFans(h, hardGrid, keep, parent, acc, n);
            }
            int desertCells = 0;
            if (doDesert)
            {
                desertCells = ApplyDesertWashesAndPlayas(h, hardGrid, keep, parent, acc, n);
            }
            int glacialCells = 0;
            if (doGlacial)
            {
                glacialCells = ApplyGlacialValleys(h, hardGrid, keep, parent, acc, n);
            }

            var sed = new float[total];
            float maxDelta = (doDesert || doGlacial) ? kMaxSedimentDeltaWide : kMaxSedimentDelta;
            float maxAdd = 0f, maxCut = 0f;
            int touched = 0;
            for (int i = 0; i < total; i++)
            {
                float d = Clamp((h[i] - h0[i]) * keep[i], -maxDelta, maxDelta);
                if (h0[i] > kSedimentSeaFloor && h0[i] + d < kSedimentSeaFloor)
                {
                    d = kSedimentSeaFloor - h0[i];
                }
                sed[i] = d;
                if (d > 0.1f || d < -0.1f)
                {
                    touched++;
                    if (d > maxAdd) maxAdd = d;
                    if (-d > maxCut) maxCut = -d;
                }
            }
            m_Sediment = sed;
            Log($"slopes/sediment: {(doDiff ? "diff " : "")}{(doScree ? "scree " : "")}{(doFans ? $"fans({fanCount}) " : "")}" +
                $"{(doDesert && desertCells > 0 ? $"desert({desertCells}) " : "")}{(doGlacial && glacialCells > 0 ? $"glacial({glacialCells}) " : "")}" +
                $"on {touched / (float)total:P0} of map, max +{maxAdd:F1}/-{maxCut:F1} m");
        }

        private static void UpsampleBilinear(float[] src, int srcN, float[] dst, int dstN, bool multiply)
        {
            float scale = srcN / (float)dstN;
            Parallel.For(0, dstN, z =>
            {
                float fz = Clamp((z + 0.5f) * scale - 0.5f, 0f, srcN - 1.001f);
                int row = z * dstN;
                for (int x = 0; x < dstN; x++)
                {
                    float fx = Clamp((x + 0.5f) * scale - 0.5f, 0f, srcN - 1.001f);
                    float v = BilinearN(src, srcN, fx, fz);
                    if (multiply) dst[row + x] *= v;
                    else dst[row + x] = v;
                }
            });
        }

        private float[] BuildHardnessCtrlGrid(int n)
        {
            float[] hard256 = BuildHardnessGrid256();
            var hardGrid = new float[n * n];
            UpsampleBilinear(hard256, GenResult.kCellResolution, hardGrid, n, multiply: false);
            return hardGrid;
        }

        private float[] BuildHardnessHaloGrid(int n)
        {
            int nc = n / 4;
            float cCell = 2f * kEroHalf / nc;
            var coarse = new float[nc * nc];
            Parallel.For(0, nc, cz =>
            {
                float wz = -kEroHalf + (cz + 0.5f) * cCell;
                for (int cx = 0; cx < nc; cx++)
                {
                    float wx = -kEroHalf + (cx + 0.5f) * cCell;
                    coarse[cz * nc + cx] = HardnessAt(wx, wz);
                }
            });
            var hardGrid = new float[n * n];
            UpsampleBilinear(coarse, nc, hardGrid, n, multiply: false);
            return hardGrid;
        }

        private void ApplyBowlProtection(float[] keep, int n)
        {
            if (!m_P.m_Bowls)
            {
                return;
            }
            int nc = n / 4;
            float cCell = 2f * kEroHalf / nc;
            var bk = new float[nc * nc];
            bool anyBowl = false;
            Parallel.For(0, nc, cz =>
            {
                float pz = (-kEroHalf + (cz + 0.5f) * cCell) / kHalf;
                for (int cx = 0; cx < nc; cx++)
                {
                    float px = (-kEroHalf + (cx + 0.5f) * cCell) / kHalf;
                    float qx = Layer(kLWarpX, px, pz, 0f, 0f, false);
                    float qz = Layer(kLWarpZ, px, pz, 0f, 0f, false);
                    bk[cz * nc + cx] = BowlNoise(qx, qz, false, null) > m_P.m_BowlThreshold + 0.01f ? 0f : 1f;
                }
            });
            for (int i = 0; i < bk.Length; i++)
            {
                if (bk[i] == 0f) { anyBowl = true; break; }
            }
            if (anyBowl)
            {
                bk = MinFilter(bk, nc, 2);
                bk = BoxBlur(bk, nc, 1);
                UpsampleBilinear(bk, nc, keep, n, multiply: true);
            }
        }

        /// <summary>
        /// Stage-A pure natural height and open-land keep mask on the 1080×1080 halo grid (±7560 m) for BuildErosion
        /// and BuildSlopesAndSediment. Contains ZERO road, rail, tunnel, bridge, or start-area masks.
        /// </summary>
        private void BuildErosionBaseGrids(int n, bool protectLakeRims, out float[] g, out float[] keep)
        {
            g = new float[n * n];
            var gLocal = g;
            Parallel.For(0, n, z =>
            {
                float wz = -kEroHalf + (z + 0.5f) * kCtrlCell;
                for (int x = 0; x < n; x++)
                {
                    float wx = -kEroHalf + (x + 0.5f) * kCtrlCell;
                    RiverSample rv = SampleRiver(wx, wz);
                    float gh = RavineCarve(wx, wz, RiverCarve(ShapeWith(wx, wz, false), rv));
                    if (m_CkGrid != null)
                    {
                        gh = CreekCarve(wx, wz, gh);
                    }
                    gLocal[z * n + x] = gh;
                }
            });
            // Where erosion/sediment may act: 1 across all open dry land (fading only near rivers, major branches, sea,
            // and the outer halo rim so playable ±7168 m borders stay 100% uninterrupted).
            keep = new float[n * n];
            var kLocal = keep;
            Parallel.For(0, n, z =>
            {
                float wz = -kEroHalf + (z + 0.5f) * kCtrlCell;
                for (int x = 0; x < n; x++)
                {
                    int i = z * n + x;
                    float wx = -kEroHalf + (x + 0.5f) * kCtrlCell;
                    float k = SmoothStep(4f, 15f, gLocal[i]);
                    RiverSample rv = SampleRiver(wx, wz);
                    if (rv.m_Has)
                    {
                        k *= SmoothStep(rv.m_W + kBankFade, rv.m_W + kBankReach, rv.m_D);
                    }
                    if (m_CkGrid != null && !float.IsNaN(CreekSurfaceAt(wx, wz, 140f)))
                    {
                        // Protect pre-erosion major branch riverbeds from gully erosion while letting dendritic gullies
                        // carve down the outer branch valley walls into the branch river.
                        k *= float.IsNaN(CreekSurfaceAt(wx, wz, 35f)) ? 0.45f : 0f;
                    }
                    float edge = kEroHalf - Math.Max(Math.Abs(wx), Math.Abs(wz));
                    k *= SmoothStep(28f, 168f, edge);
                    kLocal[i] = k;
                }
            });
            keep = MinFilter(keep, n, 4);
            keep = BoxBlur(keep, n, 5);
            if (protectLakeRims && (m_HlMask != null || m_TlMask != null))
            {
                // Keep the head and terminal lakes' rims uncut, spreading the zero ~300 m and fading like the rest.
                var lk = new float[n * n];
                bool any = false;
                Parallel.For(0, n, z =>
                {
                    float wz = -kEroHalf + (z + 0.5f) * kCtrlCell;
                    for (int x = 0; x < n; x++)
                    {
                        float wx = -kEroHalf + (x + 0.5f) * kCtrlCell;
                        float m = Math.Max(m_HlMask != null ? HeadLakeField(m_HlMask, wx, wz) : 0f,
                            m_TlMask != null ? TerminalField(m_TlMask, wx, wz) : 0f);
                        lk[z * n + x] = m > 0.02f ? 0f : 1f;
                    }
                });
                for (int i = 0; i < lk.Length; i++)
                {
                    if (lk[i] == 0f) { any = true; break; }
                }
                if (any)
                {
                    lk = MinFilter(lk, n, 21);
                    lk = BoxBlur(lk, n, 5);
                    for (int i = 0; i < keep.Length; i++)
                    {
                        keep[i] *= lk[i];
                    }
                }
            }
        }

        private void BuildSlopeBaseGrids(int n, out float[] g, out float[] keep)
        {
            BuildErosionBaseGrids(n, protectLakeRims: true, out g, out keep);
            ApplyBowlProtection(keep, n);
        }

        /// <summary>
        /// Colluvial hillslope smoothing. (1) Priority-floods open hillslope noise dimples on a 512 (28 m) grid
        /// (outside planned lakes, rivers, and built zones) into smoothly draining concave swales (>= 2.2% grade, zero
        /// step at the rim). (2) Runs 2 light slope-damped creep passes on low-catchment crests and footslopes so ridges
        /// round softly while steep rock faces and incised gullies remain crisp.
        /// </summary>
        private static void ApplyHillslopeDiffusion(float[] h, float[] hardGrid, float[] keep, int[] acc, int n)
        {
            int total = n * n;

            // 1. Colluvial infill of closed hillslope hollows on 512x512 (28 m cells: 4x faster and naturally smooth).
            int m = n / 2;
            int mTotal = m * m;
            float mCell = 2f * kCtrlCell;
            var hm = new float[mTotal];
            var km = new float[mTotal];
            Parallel.For(0, m, z =>
            {
                int z0 = z * 2;
                int row0 = z0 * n, row1 = (z0 + 1) * n;
                int mRow = z * m;
                for (int x = 0; x < m; x++)
                {
                    int x0 = x * 2;
                    hm[mRow + x] = 0.25f * (h[row0 + x0] + h[row0 + x0 + 1] + h[row1 + x0] + h[row1 + x0 + 1]);
                    km[mRow + x] = Math.Min(Math.Min(keep[row0 + x0], keep[row0 + x0 + 1]),
                                            Math.Min(keep[row1 + x0], keep[row1 + x0 + 1]));
                }
            });

            var filled = new float[mTotal];
            var done = new bool[mTotal];
            for (int z = 0; z < m; z++)
            {
                int row = z * m;
                for (int x = 0; x < m; x++)
                {
                    int i = row + x;
                    if (x == 0 || z == 0 || x == m - 1 || z == m - 1 || hm[i] <= 0.2f)
                    {
                        done[i] = true;
                        filled[i] = hm[i];
                    }
                }
            }
            FillFlood(hm, filled, done, m, m);

            var dep = new float[mTotal];
            var spillDist = new int[mTotal];
            var q = new int[mTotal];
            int qh = 0, qt = 0;
            for (int i = 0; i < mTotal; i++)
            {
                float d = filled[i] - hm[i];
                if (d > 0.05f && km[i] > 0.05f)
                {
                    dep[i] = d;
                    spillDist[i] = -1;
                }
            }
            for (int z = 1; z < m - 1; z++)
            {
                int row = z * m;
                for (int x = 1; x < m - 1; x++)
                {
                    int i = row + x;
                    if (dep[i] <= 0f) continue;
                    bool atRim = false;
                    for (int dir = 0; dir < 8; dir++)
                    {
                        int j = i + kDx[dir] + kDz[dir] * m;
                        if (dep[j] <= 0f && hm[j] <= filled[i] + 0.35f)
                        {
                            atRim = true;
                            break;
                        }
                    }
                    if (atRim)
                    {
                        spillDist[i] = 1;
                        q[qt++] = i;
                    }
                }
            }
            while (qh < qt)
            {
                int u = q[qh++];
                int du = spillDist[u];
                if (du >= kSwaleMaxCrownDist + 1) continue;
                int ux = u % m, uz = u / m;
                if (ux <= 0 || ux >= m - 1 || uz <= 0 || uz >= m - 1) continue;
                for (int dir = 0; dir < 8; dir++)
                {
                    int v = u + kDx[dir] + kDz[dir] * m;
                    if (spillDist[v] == -1)
                    {
                        spillDist[v] = du + 1;
                        q[qt++] = v;
                    }
                }
            }

            var fillM = new float[mTotal];
            for (int i = 0; i < mTotal; i++)
            {
                float d = dep[i];
                if (d <= 0f) continue;
                // Focus on shallow-to-moderate hillslope dimples (<= 6 m, fading 6..11 m) so deep basins stay natural.
                float depthKeep = 1f - SmoothStep(6f, 11f, d);
                float w = km[i] * depthKeep;
                if (w <= 0.01f) continue;
                // Smooth colluvial swale slope strictly zero at the rim (sd==0 or d->0) so filled swales have no contour crease.
                // Interior cells beyond the BFS cap keep full crown distance (kSwaleMaxCrownDist) rather than dropping to 0.
                int sd = spillDist[i] < 0 ? kSwaleMaxCrownDist : (spillDist[i] > 1 ? spillDist[i] - 1 : 0);
                float swaleCrown = Math.Min(kSwaleMinGrade * mCell * Math.Min(sd, kSwaleMaxCrownDist), kSwaleCrownMaxFrac * d) * SmoothStep(0.15f, 1.4f, d);
                fillM[i] = (d + swaleCrown) * w;
            }
            fillM = BoxBlur(fillM, m, 1);
            fillM = BoxBlur(fillM, m, 1);

            Parallel.For(0, n, z =>
            {
                float fz = Clamp((z + 0.5f) * 0.5f - 0.5f, 0f, m - 1.001f);
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    float fx = Clamp((x + 0.5f) * 0.5f - 0.5f, 0f, m - 1.001f);
                    float add = BilinearN(fillM, m, fx, fz);
                    if (add > 0.001f)
                    {
                        h[row + x] += add * keep[row + x];
                    }
                }
            });

            // 2. Light, slope-damped hillslope creep (2 passes) on low-catchment crests & footslopes.
            // Damped on steep rock faces (> 22%) and incised gullies so mountain ridges & rm_spec_beta stay crisp.
            var wMask = new float[total];
            Parallel.For(0, n, z =>
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float k = keep[i];
                    if (k <= 0.001f) continue;
                    float chan = 1f - SmoothStep(14f, 60f, acc[i]);
                    float soft = 0.45f + 0.85f * (1f - hardGrid[i]);
                    wMask[i] = k * chan * soft;
                }
            });

            var next = new float[total];
            const int kIters = 2;
            const float kBaseD = 0.045f;
            const float kInvCell = 1f / kCtrlCell;
            const float kInvDiag = 1f / (kCtrlCell * kDiag);

            for (int iter = 0; iter < kIters; iter++)
            {
                Array.Copy(h, next, total);
                Parallel.For(1, n - 1, z =>
                {
                    int row = z * n;
                    for (int x = 1; x < n - 1; x++)
                    {
                        int i = row + x;
                        float wi = wMask[i];
                        if (wi <= 0.001f) continue;
                        float hi = h[i];
                        float flux = 0f;
                        for (int dir = 0; dir < 8; dir++)
                        {
                            int j = i + kDx[dir] + kDz[dir] * n;
                            float wj = wMask[j];
                            if (wj <= 0.001f) continue;
                            float dh = h[j] - hi;
                            float invD = dir < 4 ? kInvCell : kInvDiag;
                            float absS = Math.Abs(dh) * invD;
                            float slopeDamp = 1f - 0.82f * SmoothStep(0.20f, 0.45f, absS);
                            float wt = (dir < 4 ? 1f : 0.5f) * Math.Min(wi, wj) * slopeDamp;
                            // No cap: wt <= 1.3 (keep and chan <= 1, soft <= 1.3), so kBaseD * wt <= 0.059 anyway.
                            float c = kBaseD * wt;
                            flux += c * dh;
                        }
                        next[i] = hi + flux;
                    }
                });
                Array.Copy(next, h, total);
            }
        }

        /// <summary>
        /// Phase 6d: Cliff-foot talus/scree aprons under steep rock faces. Keyed purely on local slope and rock hardness
        /// (never on the mountain mask): builds coalescing angle-of-repose debris cones in the concave toes below steep
        /// faces (>= 40-54% slope) while preserving crisp upper-cliff detail and lightly stabilizing > 68% overhangs.
        /// </summary>
        private void ApplyTalusScree(float[] h, float[] hardGrid, float[] keep, int[] acc, int n)
        {
            int total = n * n;
            var screeNoise = new Noise(m_Req.m_Seed ^ 0x5C8EE);
            int nc = n / 4;
            float cCell = 2f * kEroHalf / nc;
            var cone256 = new float[nc * nc];
            Parallel.For(0, nc, cz =>
            {
                float wz = -kEroHalf + (cz + 0.5f) * cCell;
                for (int cx = 0; cx < nc; cx++)
                {
                    float wx = -kEroHalf + (cx + 0.5f) * cCell;
                    cone256[cz * nc + cx] = screeNoise.Fbm(wx * 0.0045f + 3.1f, wz * 0.0045f - 6.7f, 2);
                }
            });

            var repose = new float[total];
            var tKeep = new float[total];
            var talusSurf = new float[total];
            const float kInv2Cell = 1f / (2f * kCtrlCell);

            Parallel.For(0, n, z =>
            {
                float fz = Clamp((z + 0.5f) * (nc / (float)n) - 0.5f, 0f, nc - 1.001f);
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    talusSurf[i] = float.NegativeInfinity;
                    float k = keep[i];
                    if (k <= 0.001f) continue;
                    // Keep scree out of active stream trunks so debris aprons never dam channels.
                    float tk = k * (1f - SmoothStep(45f, 160f, acc[i]));
                    tKeep[i] = tk;
                    float fx = Clamp((x + 0.5f) * (nc / (float)n) - 0.5f, 0f, nc - 1.001f);
                    float cn = BilinearN(cone256, nc, fx, fz);
                    float rock = hardGrid[i];
                    // Angle of repose: ~17 deg (0.30) in soft colluvium to ~24 deg (0.44) in blocky hard-rock scree.
                    repose[i] = (0.30f + 0.14f * rock) * (1f + 0.16f * cn);

                    if (x <= 1 || x >= n - 2 || z <= 1 || z >= n - 2 || tk < 0.15f) continue;
                    float gx = (h[i + 1] - h[i - 1]) * kInv2Cell;
                    float gz = (h[i + n] - h[i - n]) * kInv2Cell;
                    float slope = MathF.Sqrt(gx * gx + gz * gz);
                    float cliffThresh = 0.38f + 0.12f * rock;
                    if (slope > cliffThresh)
                    {
                        // Seed scree apron at the steep face itself; chamfer carries it downhill into the concave toe.
                        float excess = Math.Min(0.65f, slope - cliffThresh);
                        float coneMod = 0.72f + 0.28f * Clamp(0.5f + 0.85f * cn, 0f, 1f);
                        float lift = (2.8f + 13.5f * excess) * (0.65f + 0.55f * rock) * coneMod * tk;
                        talusSurf[i] = h[i] + Math.Min(11.5f, lift);
                    }
                }
            });

            // Two-pass 8-neighbor chamfer propagating talusSurf downhill at the local angle of repose.
            float dCard = kCtrlCell;
            float dDiag = kCtrlCell * kDiag;
            for (int z = 1; z < n - 1; z++)
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    if (tKeep[i] <= 0.01f) continue;
                    float rep = repose[i];
                    float sc = rep * dCard, sd = rep * dDiag;
                    float v = talusSurf[i];
                    v = Math.Max(v, talusSurf[i - 1] - sc);
                    v = Math.Max(v, talusSurf[i - n] - sc);
                    v = Math.Max(v, talusSurf[i - n - 1] - sd);
                    v = Math.Max(v, talusSurf[i - n + 1] - sd);
                    talusSurf[i] = v;
                }
            }
            for (int z = n - 2; z >= 1; z--)
            {
                int row = z * n;
                for (int x = n - 2; x >= 1; x--)
                {
                    int i = row + x;
                    if (tKeep[i] <= 0.01f) continue;
                    float rep = repose[i];
                    float sc = rep * dCard, sd = rep * dDiag;
                    float v = talusSurf[i];
                    v = Math.Max(v, talusSurf[i + 1] - sc);
                    v = Math.Max(v, talusSurf[i + n] - sc);
                    v = Math.Max(v, talusSurf[i + n + 1] - sd);
                    v = Math.Max(v, talusSurf[i + n - 1] - sd);
                    talusSurf[i] = v;
                }
            }

            // Deposit scree strictly where the talus apron sits above concave toes (never inflating sharp cliff crests).
            var apron = new float[total];
            Parallel.For(1, n - 1, z =>
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    float tk = tKeep[i];
                    if (tk <= 0.01f) continue;
                    float add = talusSurf[i] - h[i];
                    if (add <= 0.05f) continue;
                    float gx = (h[i + 1] - h[i - 1]) * kInv2Cell;
                    float gz = (h[i + n] - h[i - n]) * kInv2Cell;
                    float slope = MathF.Sqrt(gx * gx + gz * gz);
                    // Full deposition on concave toes/footslopes (slope < 30%), fading out on upper cliff faces (> 52%).
                    float toeWeight = 1f - SmoothStep(0.28f, 0.54f, slope);
                    apron[i] = Math.Min(12f, add) * toeWeight * tk;
                }
            });
            apron = BoxBlur(apron, n, 1);
            for (int i = 0; i < total; i++)
            {
                h[i] += apron[i] * tKeep[i];
            }

            // Light overhang stabilization (2 passes on extreme > 68% faces only) so cliff lips transition smoothly into scree.
            var delta = new float[total];
            const float kOverhang = 0.68f;
            for (int iter = 0; iter < 2; iter++)
            {
                Array.Clear(delta, 0, total);
                Parallel.For(1, n - 1, z =>
                {
                    int row = z * n;
                    for (int x = 1; x < n - 1; x++)
                    {
                        int i = row + x;
                        float ki = tKeep[i];
                        if (ki <= 0.05f) continue;
                        float hi = h[i];
                        float outMax = 0f;
                        for (int dir = 0; dir < 8; dir++)
                        {
                            int j = i + kDx[dir] + kDz[dir] * n;
                            if (tKeep[j] <= 0.05f) continue;
                            float d = dir < 4 ? dCard : dDiag;
                            float ex = (hi - h[j]) - kOverhang * d;
                            if (ex > outMax) outMax = ex;
                        }
                        if (outMax > 0f)
                        {
                            delta[i] = -0.22f * outMax * ki;
                        }
                    }
                });
                for (int i = 0; i < total; i++)
                {
                    h[i] += delta[i];
                }
            }
        }

        private struct FanApex
        {
            public int Cell;
            public float Score, DirX, DirZ, Radius, Height, DownSlope;
        }

        /// <summary>
        /// Phase 6c: Alluvial fans where steep upland streams/gullies hit gentler valley floors or footslopes. Keyed on
        /// drainage catchment, upstream/downstream slope break, and rock erodibility (no mountain mask). Strictly slopes
        /// downhill away from each apex and tapers off before larger trunk streams so no stream is dammed.
        /// </summary>
        private static int ApplyAlluvialFans(float[] h, float[] hardGrid, float[] keep, int[] parent, int[] acc, int n)
        {
            List<FanApex> candidates = ScanFanApexes(h, hardGrid, keep, parent, acc, n);
            if (candidates.Count == 0)
            {
                return 0;
            }
            List<FanApex> chosen = ChooseFans(candidates, n);
            DepositFans(h, keep, acc, n, chosen);
            return chosen.Count;
        }

        // Fan apex candidates: a channel cell with a modest catchment (acc cells), on kept ground above the shore, a steep
        // canyon upstream (slope sUp over >= kFanMinWalk metres) opening onto a much gentler floor downstream.
        private const int kFanMinAcc = 90, kFanMaxAcc = 45000;
        private const float kFanMinKeep = 0.40f, kFanMinHeight = 10f;
        private const float kFanMinWalk = 180f, kFanMinUpSlope = 0.125f;
        private const float kFanMinDownSlope = 0.002f, kFanMaxDownSlope = 0.070f, kFanDownVsUp = 0.48f;

        /// <summary>Scans every 2nd cell along upland channels for places a steep stream opens onto a gentle floor.</summary>
        private static List<FanApex> ScanFanApexes(float[] h, float[] hardGrid, float[] keep, int[] parent, int[] acc, int n)
        {
            int total = n * n;
            // Heaviest upstream neighbor per cell to measure upstream canyon slope and outflow direction.
            var up = new int[total];
            for (int i = 0; i < total; i++)
            {
                up[i] = -1;
            }
            for (int i = 0; i < total; i++)
            {
                int p = parent[i];
                if (p >= 0 && (up[p] < 0 || acc[i] > acc[up[p]]))
                {
                    up[p] = i;
                }
            }

            float cellHa = kCtrlCell * kCtrlCell / 10000f;
            var candidates = new List<FanApex>();

            // Scan every 2nd cell along active upland channels (14 m grid -> 28 m stride is plenty for 250-600 m fans).
            for (int z = 24; z < n - 24; z += 2)
            {
                int row = z * n;
                for (int x = 24; x < n - 24; x += 2)
                {
                    int u = row + x;
                    int a = acc[u];
                    if (a < kFanMinAcc || a > kFanMaxAcc || keep[u] < kFanMinKeep || h[u] < kFanMinHeight)
                    {
                        continue;
                    }
                    // Walk ~22 cells (~310 m) upstream along heaviest feeder.
                    int cur = u;
                    float upDist = 0f;
                    for (int s = 0; s < 22; s++)
                    {
                        int prev = up[cur];
                        if (prev < 0) break;
                        upDist += (prev % n == cur % n || prev / n == cur / n) ? kCtrlCell : kCtrlCell * kDiag;
                        cur = prev;
                    }
                    if (upDist < kFanMinWalk) continue;
                    int uUp = cur;
                    float sUp = (h[uUp] - h[u]) / upDist;
                    if (sUp < kFanMinUpSlope) continue;

                    // Walk ~22 cells (~310 m) downstream along parent[].
                    cur = u;
                    float dnDist = 0f;
                    for (int s = 0; s < 22; s++)
                    {
                        int nxt = parent[cur];
                        if (nxt < 0) break;
                        dnDist += (nxt % n == cur % n || nxt / n == cur / n) ? kCtrlCell : kCtrlCell * kDiag;
                        cur = nxt;
                    }
                    if (dnDist < kFanMinWalk) continue;
                    int uDn = cur;
                    float sDn = (h[u] - h[uDn]) / dnDist;
                    if (sDn < kFanMinDownSlope || sDn > kFanMaxDownSlope || sDn > kFanDownVsUp * sUp) continue;

                    // Outflow direction from upstream canyon mouth toward lower floor.
                    float vx = (uDn % n - uUp % n) * kCtrlCell;
                    float vz = (uDn / n - uUp / n) * kCtrlCell;
                    float vl = MathF.Sqrt(vx * vx + vz * vz);
                    if (vl < 120f) continue;

                    float areaHa = a * cellHa;
                    float soft = 1f - hardGrid[uUp];
                    float erodFactor = 0.75f + 0.55f * soft;
                    float drop = sUp - sDn;
                    float score = MathF.Sqrt(areaHa) * drop * erodFactor;
                    float radius = Clamp(220f + 22f * MathF.Sqrt(areaHa) * Math.Min(2.4f, sUp / 0.13f) * erodFactor, 260f, 720f);
                    float height = Clamp(3.2f + 3.6f * MathF.Sqrt(areaHa) * drop * erodFactor, 4.0f, 14.5f);

                    candidates.Add(new FanApex
                    {
                        Cell = u,
                        Score = score,
                        DirX = vx / vl,
                        DirZ = vz / vl,
                        Radius = radius,
                        Height = height,
                        DownSlope = sDn,
                    });
                }
            }

            return candidates;
        }

        /// <summary>Best-scoring fans first, at least 420 m apart, at most 32.</summary>
        private static List<FanApex> ChooseFans(List<FanApex> candidates, int n)
        {
            candidates.Sort((a, b) => b.Score.CompareTo(a.Score));

            var chosen = new List<FanApex>();
            const float kMinSpacing2 = 420f * 420f;
            const int kMaxFans = 32;
            foreach (FanApex cand in candidates)
            {
                if (chosen.Count >= kMaxFans) break;
                float cx = cand.Cell % n * kCtrlCell, cz = cand.Cell / n * kCtrlCell;
                bool ok = true;
                for (int k = 0; k < chosen.Count; k++)
                {
                    float ox = chosen[k].Cell % n * kCtrlCell - cx;
                    float oz = chosen[k].Cell / n * kCtrlCell - cz;
                    if (ox * ox + oz * oz < kMinSpacing2) { ok = false; break; }
                }
                if (ok) chosen.Add(cand);
            }
            return chosen;
        }

        /// <summary>Lays each chosen fan onto h: a downhill-sloping lobe away from its apex, blurred once.</summary>
        private static void DepositFans(float[] h, float[] keep, int[] acc, int n, List<FanApex> chosen)
        {
            int total = n * n;
            var deposit = new float[total];
            foreach (FanApex fan in chosen)
            {
                int ax = fan.Cell % n, az = fan.Cell / n;
                float hApex = h[fan.Cell];
                int aApex = acc[fan.Cell];
                int rCells = (int)Math.Ceiling(fan.Radius / kCtrlCell) + 1;
                int x0 = Math.Max(2, ax - rCells), x1 = Math.Min(n - 3, ax + rCells);
                int z0 = Math.Max(2, az - rCells), z1 = Math.Min(n - 3, az + rCells);
                float invR = 1f / fan.Radius;
                float minGrade = Math.Max(0.014f, 0.55f * fan.DownSlope);

                for (int z = z0; z <= z1; z++)
                {
                    float oz = (z - az) * kCtrlCell;
                    int row = z * n;
                    for (int x = x0; x <= x1; x++)
                    {
                        int i = row + x;
                        float ki = keep[i];
                        if (ki <= 0.01f) continue;
                        float ox = (x - ax) * kCtrlCell;
                        float r = MathF.Sqrt(ox * ox + oz * oz);
                        if (r >= fan.Radius) continue;

                        // Smooth angular lobe (~58 deg half-angle) with a short ~40 m blend right at the apex.
                        float angW;
                        if (r < 40f)
                        {
                            float cosA = r > 1f ? (ox * fan.DirX + oz * fan.DirZ) / r : 1f;
                            float lobe = SmoothStep(0.32f, 0.80f, cosA);
                            angW = lobe + (1f - lobe) * (1f - SmoothStep(0f, 40f, r));
                        }
                        else
                        {
                            float cosA = (ox * fan.DirX + oz * fan.DirZ) / r;
                            if (cosA <= 0.32f) continue;
                            angW = SmoothStep(0.32f, 0.80f, cosA);
                        }

                        // Taper off before any larger transverse stream so the fan never dams a main valley trunk.
                        float trunkKeep = 1f - SmoothStep(aApex * 1.5f, aApex * 3.5f, acc[i]);
                        if (trunkKeep <= 0.01f) continue;

                        float t = 1f - r * invR;
                        if (t <= 0f) continue;
                        float radW = t * MathF.Pow(t, 0.35f);
                        float add = fan.Height * radW * angW * ki * trunkKeep;
                        // Guarantee monotonic downhill surface away from apex (never raises above apex or creates a dam).
                        float maxH = hApex - minGrade * r;
                        float room = maxH - h[i];
                        if (room <= 0f) continue;
                        if (add > room) add = room;
                        if (add > deposit[i])
                        {
                            deposit[i] = add;
                        }
                    }
                }
            }

            deposit = BoxBlur(deposit, n, 1);
            for (int i = 0; i < total; i++)
            {
                h[i] += deposit[i] * keep[i];
            }
        }
    }
}
