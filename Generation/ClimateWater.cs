using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>
    /// Phase 9 (Climate drives water): region-driven tributary stream density (<see cref="Flags.NoClimateStreams"/>),
    /// arid dry washes / arroyos and flat salt-pan playas (<see cref="Flags.NoClimateDesert"/>), ice-fed parabolic
    /// U-shaped glacial valley troughs and cirques from above the snow line (<see cref="Flags.NoClimateGlacial"/>), and
    /// width-scaled Kinoshita meandering restricted to Phase 6b low-gradient alluvial floodplains
    /// (<see cref="Flags.NoFloodplainMeanders"/>). All four default ON since 2026-12-15.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// Phase 9a (climate-streams): multiplier on tributary stream density by region (1.0 when flag off or BaseMap).
        /// Humid climates grow dense branching creek networks; arid climates stay sparse.
        /// </summary>
        private float ClimateStreamScale()
        {
            if (m_Req.Flag(Flags.NoClimateStreams))
            {
                return 1f;
            }
            switch (m_Out.m_Region)
            {
                case RegionChoice.Tropical:      return 1.50f;
                case RegionChoice.Fjords:        return 1.40f;
                case RegionChoice.Highlands:     return 1.40f;
                case RegionChoice.Subtropical:   return 1.35f;
                case RegionChoice.Boreal:        return 1.20f;
                case RegionChoice.Subarctic:     return 1.20f;
                case RegionChoice.Alpine:        return 1.05f;
                case RegionChoice.Continental:   return 1.05f;
                case RegionChoice.Prairie:       return 0.85f;
                case RegionChoice.Mediterranean: return 0.70f;
                case RegionChoice.Australian:    return 0.60f;
                case RegionChoice.DryHills:      return 0.55f;
                case RegionChoice.Desert:        return 0.30f;
                default:                         return 1.00f;
            }
        }

        private float DesertClimateStrength()
        {
            switch (m_Out.m_Region)
            {
                case RegionChoice.Desert:     return 1.00f;
                case RegionChoice.DryHills:   return 0.55f;
                case RegionChoice.Australian: return 0.45f;
                default:                      return 0f;
            }
        }

        private float GlacialSnowLine()
        {
            switch (m_Out.m_Region)
            {
                case RegionChoice.Subarctic: return 150f;
                case RegionChoice.Fjords:    return 180f;
                case RegionChoice.Highlands: return 220f;
                case RegionChoice.Boreal:    return 320f;
                case RegionChoice.Alpine:    return 380f;
                case RegionChoice.BaseMap:
                case RegionChoice.Continental:
                    return m_P.m_MtnAmp >= 320f ? 520f : float.MaxValue;
                default:
                    return float.MaxValue;
            }
        }

        /// <summary>Topological order (high/upstream to low/downstream) of the control drainage tree.</summary>
        private static int BuildDrainOrder(int[] parent, out int[] ord)
        {
            int total = parent.Length;
            ord = new int[total];
            var indeg = new int[total];
            for (int i = 0; i < total; i++)
            {
                int p = parent[i];
                if (p >= 0) indeg[p]++;
            }
            int qh = 0, qt = 0;
            for (int i = 0; i < total; i++)
            {
                if (indeg[i] == 0) ord[qt++] = i;
            }
            while (qh < qt)
            {
                int u = ord[qh++];
                int p = parent[u];
                if (p >= 0 && --indeg[p] == 0) ord[qt++] = p;
            }
            return qt;
        }

        /// <summary>
        /// Phase 9b (climate-desert): aggrades low arid interior basins into flat dry salt flats / playas and
        /// coalescing bajada floors, then carves crisp, flat-bottomed, monotonically draining dry washes / arroyos
        /// across piedmont aprons and soft desert foothills.
        /// </summary>
        private int ApplyDesertWashesAndPlayas(float[] h, float[] hardGrid, float[] keep, int[] parent, int[] acc, int n)
        {
            float strength = DesertClimateStrength();
            if (strength <= 0.01f)
            {
                return 0;
            }
            int total = n * n;
            int touched = 0;

            // 1. Flat dry salt-pan / playa floors in closed arid basins + broad low-gradient desert valley bottoms.
            int m = n / 2;
            int mTotal = m * m;
            var hm = new float[mTotal];
            var km = new float[mTotal];
            Parallel.For(0, m, z =>
            {
                int z0 = z * 2;
                int r0 = z0 * n, r1 = (z0 + 1) * n, mr = z * m;
                for (int x = 0; x < m; x++)
                {
                    int x0 = x * 2;
                    hm[mr + x] = 0.25f * (h[r0 + x0] + h[r0 + x0 + 1] + h[r1 + x0] + h[r1 + x0 + 1]);
                    km[mr + x] = Math.Min(Math.Min(keep[r0 + x0], keep[r0 + x0 + 1]),
                                          Math.Min(keep[r1 + x0], keep[r1 + x0 + 1]));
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
                    if (x == 0 || z == 0 || x == m - 1 || z == m - 1 || hm[i] <= 1.5f)
                    {
                        done[i] = true;
                        filled[i] = hm[i];
                    }
                }
            }
            FillFlood(hm, filled, done, m, m);

            // Broad desert basin-floor smoothing (aggrading low-slope valley bottoms into flat alkali/bajada flats).
            var localMean = BoxBlur(hm, m, 8);
            var playaAdd = new float[mTotal];
            float maxPlayaFill = strength >= 0.9f ? 16f : 8f;
            float mCell = 2f * kCtrlCell;
            for (int z = 1; z < m - 1; z++)
            {
                int row = z * m;
                for (int x = 1; x < m - 1; x++)
                {
                    int i = row + x;
                    if (km[i] <= 0.15f || hm[i] <= 1.5f)
                    {
                        continue;
                    }
                    // Closed basin salt pan fill.
                    float d = filled[i] - hm[i];
                    float panFill = d > 0.05f ? Math.Min(maxPlayaFill, d * strength + (strength >= 0.9f ? 0.08f : 0f)) : 0f;

                    // Open desert valley floor flattening (bajada/playa aggradation where valley floor is already gentle).
                    float gx = (hm[i + 1] - hm[i - 1]) / (2f * mCell);
                    float gz = (hm[i + m] - hm[i - m]) / (2f * mCell);
                    float slope = MathF.Sqrt(gx * gx + gz * gz);
                    float lowFloor = 1f - SmoothStep(0.025f, 0.085f, slope);
                    float inBasin = SmoothStep(1.5f, 16f, localMean[i] - hm[i]);
                    float bajadaFill = strength >= 0.8f
                        ? Math.Min(10f, Math.Max(0f, (localMean[i] - hm[i]) * 0.42f * lowFloor * inBasin * strength))
                        : 0f;

                    playaAdd[i] = Math.Max(panFill, bajadaFill) * km[i];
                }
            }
            playaAdd = BoxBlur(playaAdd, m, 2);

            var playaHi = new float[total];
            UpsampleBilinear(playaAdd, m, playaHi, n, multiply: false);
            for (int i = 0; i < total; i++)
            {
                if (playaHi[i] > 0.02f && keep[i] > 0.10f)
                {
                    h[i] += playaHi[i] * keep[i];
                    touched++;
                }
            }

            // 2. Incised flat-bottomed dry washes / arroyos across arid piedmonts and bajadas.
            int minAcc = strength >= 0.9f ? 14 : 22;
            var rawWash = new float[total];
            Parallel.For(1, n - 1, z =>
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    if (acc[i] < minAcc || keep[i] <= 0.15f || h[i] <= 2.5f)
                    {
                        continue;
                    }
                    int p = parent[i];
                    if (p < 0)
                    {
                        continue;
                    }
                    float step = (p % n == x || p / n == z) ? kCtrlCell : kCtrlCell * kDiag;
                    float slope = Math.Max(0f, h[i] - h[p]) / step;
                    // Piedmont & bajada gradient window: flat salt pans stay level, steep cliffs stay untouched.
                    float sEnv = SmoothStep(0.004f, 0.025f, slope) * (1f - SmoothStep(0.16f, 0.30f, slope));
                    if (sEnv <= 0.01f)
                    {
                        continue;
                    }
                    float soft = 1f - 0.60f * hardGrid[i];
                    float cut = strength * soft * 0.78f * MathF.Sqrt(acc[i]) * sEnv;
                    rawWash[i] = Clamp(cut, 0f, 11.5f) * keep[i];
                }
            });

            // Flat-bottomed arroyo bed (1-cell flat floor, crisp banks).
            var wash = new float[total];
            Parallel.For(1, n - 1, z =>
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    float c = rawWash[i];
                    float nb4 = Math.Max(Math.Max(rawWash[i - 1], rawWash[i + 1]),
                                         Math.Max(rawWash[i - n], rawWash[i + n]));
                    float nb8 = Math.Max(Math.Max(rawWash[i - n - 1], rawWash[i - n + 1]),
                                         Math.Max(rawWash[i + n - 1], rawWash[i + n + 1]));
                    wash[i] = Math.Max(c, Math.Max(0.80f * nb4, 0.45f * nb8)) * keep[i];
                }
            });

            // Monotonic downslope clearance along parent so washes never dig closed pits behind a sill.
            int qt = BuildDrainOrder(parent, out int[] ord);
            for (int k = qt - 1; k >= 0; k--)
            {
                int u = ord[k];
                if (wash[u] <= 0.02f)
                {
                    continue;
                }
                int p = parent[u];
                float floor = p >= 0 ? Math.Max(1.0f, h[p] - wash[p]) : 1.0f;
                float target = Math.Max(floor, h[u] - wash[u]);
                float actualCut = Math.Max(0f, h[u] - target);
                wash[u] = actualCut;
                if (actualCut > 0.05f)
                {
                    h[u] = target;
                    touched++;
                }
            }
            return touched;
        }

        /// <summary>
        /// Phase 9c (climate-glacial): accumulates ice flux downhill from snowfields above the climate snow line
        /// and reshapes ice-fed fluvial V-valleys into wider (~220-320 m) parabolic U-shaped glacial troughs plus
        /// upper-elevation headwall cirque scoops, staying strictly monotonic along valley axes (zero closed hollows).
        /// </summary>
        private int ApplyGlacialValleys(float[] h, float[] hardGrid, float[] keep, int[] parent, int[] acc, int n)
        {
            float snowLine = GlacialSnowLine();
            if (snowLine > 1e5f)
            {
                return 0;
            }
            int total = n * n;

            // 1. Accumulate glacial ice flux downstream along the drainage tree from snowfields above snowLine.
            var iceAcc = new float[total];
            bool anySnow = false;
            for (int i = 0; i < total; i++)
            {
                float s = SmoothStep(snowLine - 60f, snowLine + 120f, h[i]);
                if (s > 0.01f)
                {
                    iceAcc[i] = s;
                    anySnow = true;
                }
            }
            if (!anySnow)
            {
                return 0;
            }
            int qt = BuildDrainOrder(parent, out int[] ord);
            for (int k = 0; k < qt; k++)
            {
                int u = ord[k];
                float ice = iceAcc[u];
                if (ice <= 0f)
                {
                    continue;
                }
                int p = parent[u];
                if (p >= 0)
                {
                    // Mild ablation below snowLine so glaciers extend realistically down alpine/fjord troughs before tapering off.
                    float ablate = h[p] < snowLine - 180f ? 0.985f : 1.0f;
                    iceAcc[p] += ice * ablate;
                }
            }

            // 2. Seed glaciated U-trough axes (valleys fed by snowfield ice flux) and propagate laterally.
            const float kMaxR = 11f; // ~154 m half-width (~308 m full parabolic glacial trough width).
            var dist = new float[total];
            var axisH = new float[total];
            var axisW = new float[total];
            bool anyAxis = false;

            for (int i = 0; i < total; i++)
            {
                if (iceAcc[i] >= 18f && acc[i] >= 22 && keep[i] > 0.18f && h[i] > 3f)
                {
                    dist[i] = 0f;
                    axisH[i] = h[i];
                    axisW[i] = SmoothStep(15f, 180f, iceAcc[i]);
                    anyAxis = true;
                }
                else
                {
                    dist[i] = kMaxR + 2f;
                }
            }
            if (!anyAxis)
            {
                return 0;
            }

            // Fast O(N) two-pass chamfer propagation of distance + trough-floor elevation.
            const float aStep = 1f, bStep = 1.4142f;
            for (int z = 0; z < n; z++)
            {
                int row = z * n;
                for (int x = 0; x < n; x++)
                {
                    int i = row + x;
                    float bd = dist[i];
                    int src = -1;
                    if (x > 0 && dist[i - 1] + aStep < bd) { bd = dist[i - 1] + aStep; src = i - 1; }
                    if (z > 0)
                    {
                        if (dist[i - n] + aStep < bd) { bd = dist[i - n] + aStep; src = i - n; }
                        if (x > 0 && dist[i - n - 1] + bStep < bd) { bd = dist[i - n - 1] + bStep; src = i - n - 1; }
                        if (x < n - 1 && dist[i - n + 1] + bStep < bd) { bd = dist[i - n + 1] + bStep; src = i - n + 1; }
                    }
                    if (src >= 0 && bd <= kMaxR)
                    {
                        dist[i] = bd;
                        axisH[i] = axisH[src];
                        axisW[i] = axisW[src];
                    }
                }
            }
            for (int z = n - 1; z >= 0; z--)
            {
                int row = z * n;
                for (int x = n - 1; x >= 0; x--)
                {
                    int i = row + x;
                    float bd = dist[i];
                    int src = -1;
                    if (x < n - 1 && dist[i + 1] + aStep < bd) { bd = dist[i + 1] + aStep; src = i + 1; }
                    if (z < n - 1)
                    {
                        if (dist[i + n] + aStep < bd) { bd = dist[i + n] + aStep; src = i + n; }
                        if (x < n - 1 && dist[i + n + 1] + bStep < bd) { bd = dist[i + n + 1] + bStep; src = i + n + 1; }
                        if (x > 0 && dist[i + n - 1] + bStep < bd) { bd = dist[i + n - 1] + bStep; src = i + n - 1; }
                    }
                    if (src >= 0 && bd <= kMaxR)
                    {
                        dist[i] = bd;
                        axisH[i] = axisH[src];
                        axisW[i] = axisW[src];
                    }
                }
            }

            // 3. Parabolic U-trough widening + high-elevation headwall cirque scoops.
            var gCut = new float[total];
            Parallel.For(1, n - 1, z =>
            {
                int row = z * n;
                for (int x = 1; x < n - 1; x++)
                {
                    int i = row + x;
                    if (keep[i] <= 0.10f)
                    {
                        continue;
                    }
                    float cut = 0f;
                    float d = dist[i];
                    if (d > 0.01f && d < kMaxR && axisW[i] > 0.04f)
                    {
                        float r = 5.5f + 5.5f * axisW[i];
                        if (d < r)
                        {
                            float f = d / r;
                            // Parabolic U-valley cross-section: flat wide floor near d=0 curving steeply up to trough shoulders,
                            // smoothly feathered to 0 at d=r so upper trough shoulders never form a hard cliff lip.
                            float wallH = 38f + 32f * hardGrid[i];
                            float uTarget = axisH[i] + wallH * f * f;
                            if (uTarget < h[i])
                            {
                                float edgeFade = 1f - SmoothStep(0.50f, 1.0f, f);
                                float rockEase = 1f - 0.25f * hardGrid[i];
                                cut = Clamp((h[i] - uTarget) * (0.55f + 0.30f * axisW[i]) * rockEase, 0f, 22f) * edgeFade;
                            }
                        }
                    }

                    // Headwall cirque bowls above snowLine (open downslope, zero closed hollows).
                    if (h[i] > snowLine + 20f && acc[i] >= 6 && acc[i] <= 55 && keep[i] > 0.20f)
                    {
                        int p = parent[i];
                        if (p >= 0 && h[i] > h[p] + 1.5f)
                        {
                            float step = (p % n == x || p / n == z) ? kCtrlCell : kCtrlCell * kDiag;
                            float slope = (h[i] - h[p]) / step;
                            float cirqueEnv = SmoothStep(0.12f, 0.28f, slope) * (1f - SmoothStep(0.48f, 0.75f, slope));
                            float altW = SmoothStep(snowLine, snowLine + 160f, h[i]);
                            float cirque = Math.Min(h[i] - h[p] - 0.3f, 9.5f * cirqueEnv * altW * (1f - 0.30f * hardGrid[i]));
                            if (cirque > cut)
                            {
                                cut = cirque;
                            }
                        }
                    }
                    gCut[i] = cut * keep[i];
                }
            });

            // Smooth 3x3 box blur keeps glacial trough walls silky and spike-free on the 4096 heightmap.
            gCut = BoxBlur(gCut, n, 2);
            int touched = 0;
            for (int i = 0; i < total; i++)
            {
                float c = gCut[i] * keep[i];
                if (c > 0.05f && h[i] - c > 1.0f)
                {
                    h[i] -= c;
                    touched++;
                }
            }
            return touched;
        }

        /// <summary>
        /// Phase 9d (floodplain-meanders): width-scaled Kinoshita alluvial meanders gated strictly to wide,
        /// low-gradient soft-rock floodplains (Phase 6b). Uses Leopold-Wolman wavelength (~10.5 W) and bounded
        /// amplitude (&lt;= 1.55 W) with self-intersection and valley-wall elevation guards.
        /// </summary>
        private void FloodplainMeander(List<float> xs, List<float> zs, float[] h, List<int> path, int[] acc, bool[] isSea)
        {
            int m = xs.Count;
            if (m < 14)
            {
                return;
            }
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            float cellKm2 = kTraceCell * kTraceCell / 1e6f;
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }

            // Full river width W estimated from catchment (same formula as RiverWidths, smoothed over 2 km).
            var wid = new float[m];
            float style = m_P.m_RiverHalfWidth;
            {
                int k = 0;
                for (int i = 0; i < m; i++)
                {
                    float best = float.MaxValue;
                    for (int j = k; j < Math.Min(path.Count, k + 40); j++)
                    {
                        float px = -half + (path[j] % n + 0.5f) * kTraceCell - xs[i];
                        float pz = -half + (path[j] / n + 0.5f) * kTraceCell - zs[i];
                        float d2 = px * px + pz * pz;
                        if (d2 < best)
                        {
                            best = d2;
                            k = j;
                        }
                    }
                    wid[i] = 2f * Clamp(W1() * (float)Math.Pow(Math.Max(0.5f, acc[path[k]] * cellKm2), 0.4f), kMinHalfWidth, 1.25f * style);
                }
                var tmp = new float[m];
                for (int i = 0; i < m; i++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int j = Math.Max(0, i - 20); j <= Math.Min(m - 1, i + 20); j++)
                    {
                        sum += wid[j];
                        cnt++;
                    }
                    tmp[i] = sum / cnt;
                }
                wid = tmp;
            }

            int sea = -1;
            for (int i = 0; i < m && sea < 0; i++)
            {
                int sx = Clamp((int)((xs[i] + half) / kTraceCell), 0, n - 1);
                int sz = Clamp((int)((zs[i] + half) / kTraceCell), 0, n - 1);
                if (isSea[sz * n + sx])
                {
                    sea = i;
                }
            }

            float total = along[m - 1];
            var nx = new float[m];
            var nz = new float[m];
            var gate = new float[m];
            bool anyOpen = false;

            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                float tl = Math.Max(1e-3f, MathF.Sqrt(tx * tx + tz * tz));
                nx[i] = -tz / tl;
                nz[i] = tx / tl;

                float w = wid[i];
                int a5 = Math.Max(0, i - 5), b5 = Math.Min(m - 1, i + 5);
                float h0 = TraceHeight(h, xs[i], zs[i]);
                float slope = Math.Abs(TraceHeight(h, xs[b5], zs[b5]) - TraceHeight(h, xs[a5], zs[a5]))
                            / Math.Max(1f, along[b5] - along[a5]);

                // 1. Low-gradient alluvial plain gate (< 1.5% slope, smoothly peaking below 0.5%, above tidal sea).
                float g = (1f - SmoothStep(0.005f, 0.015f, slope)) * SmoothStep(0.5f, 2.2f, h0);

                // 2. Floodplain width check across Phase 6b valley floor (max(220 m, 2.5 W) either side).
                float reach = Math.Max(220f, 2.5f * w);
                float rel = 0f, minSide = h0;
                for (int q = 1; q <= 3; q++)
                {
                    float o = reach * q / 3f;
                    float hL = TraceHeight(h, xs[i] + nx[i] * o, zs[i] + nz[i] * o);
                    float hR = TraceHeight(h, xs[i] - nx[i] * o, zs[i] - nz[i] * o);
                    rel = Math.Max(rel, Math.Max(Math.Abs(hL - h0), Math.Abs(hR - h0)));
                    minSide = Math.Min(minSide, Math.Min(hL, hR));
                }
                g *= (1f - SmoothStep(4.5f, 13.0f, rel)) * SmoothStep(0.4f, 1.5f, minSide);

                // 3. Soft alluvial rock preference (straightens when crossing resistant bedrock bands).
                float rock = HardnessAt(xs[i], zs[i]);
                g *= 0.35f + 0.65f * (1f - SmoothStep(0.45f, 0.72f, rock));

                // 4. Safe margins: river ends, sea mouth, map edge.
                float ramp = Math.Max(600f, 4.5f * w);
                g *= SmoothStep(0f, ramp, along[i]) * SmoothStep(0f, ramp, total - along[i]);
                if (sea >= 0)
                {
                    g *= SmoothStep(0f, ramp, along[sea] - along[i]);
                }
                g *= SmoothStep(0f, 700f, kHalf - Math.Max(Math.Abs(xs[i]), Math.Abs(zs[i])));

                gate[i] = g;
                if (g > 0.05f)
                {
                    anyOpen = true;
                }
            }
            if (!anyOpen)
            {
                return;
            }

            // Smooth gate along the river so meander entry/exit transitions never kink.
            {
                var smG = new float[m];
                for (int i = 0; i < m; i++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int j = Math.Max(0, i - 6); j <= Math.Min(m - 1, i + 6); j++)
                    {
                        sum += gate[j];
                        cnt++;
                    }
                    smG[i] = sum / cnt;
                }
                gate = smG;
            }

            // Kinoshita skewed-meander wave (wavelength ~10.5 W +- 20%, slight downstream asymmetry).
            var wave = new float[m];
            float phase = 6.2832f * m_NRiver.Sample(1.43f, 2.89f);
            for (int i = 0; i < m; i++)
            {
                if (i > 0)
                {
                    float ds = along[i] - along[i - 1];
                    float lam = wid[i] * 10.5f * (1f + 0.20f * Clamp(2f * m_NRiver.Fbm(xs[i] / 2800f + 3.1f, zs[i] / 2800f - 1.9f, 2), -1f, 1f));
                    phase += 6.2832f * ds / Math.Max(420f, lam);
                }
                float env = 0.75f + 0.25f * Clamp(2f * m_NRiver.Fbm(xs[i] / 4500f - 2.3f, zs[i] / 4500f + 5.7f, 2), -1f, 1f);
                // Kinoshita profile: primary bend + subtle 3rd-harmonic downstream skew (normalized to ~[-1, 1]).
                float k = ((float)Math.Sin(phase) + 0.18f * (float)Math.Sin(3f * phase - 0.6f)) / 1.12f;
                wave[i] = k * env * Math.Min(1.55f * wid[i], 220f) * gate[i];
            }

            var ox = xs.ToArray();
            var oz = zs.ToArray();
            var oh = new float[m];
            for (int i = 0; i < m; i++)
            {
                oh[i] = TraceHeight(h, ox[i], oz[i]);
            }

            float[] cx = new float[m], cz = new float[m];
            float usedAmp = 0f, maxOff = 0f;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                float amp = attempt == 0 ? 1f : (attempt == 1 ? 0.65f : (attempt == 2 ? 0.35f : 0f));
                maxOff = 0f;
                for (int i = 0; i < m; i++)
                {
                    float off = amp * wave[i];
                    cx[i] = ox[i] + nx[i] * off;
                    cz[i] = oz[i] + nz[i] * off;
                    if (Math.Abs(off) > maxOff) maxOff = Math.Abs(off);
                }

                bool ok = amp <= 0f || MeanderFits(cx, cz, ox, oz, wid, gate);
                if (ok && amp > 0f)
                {
                    // Valley-wall elevation guard: bends stay on the alluvial floodplain and never climb hill walls or dip into sea.
                    for (int i = 0; i < m; i++)
                    {
                        if (gate[i] <= 0.05f)
                        {
                            continue;
                        }
                        float nh = TraceHeight(h, cx[i], cz[i]);
                        if (nh <= 0.5f || Math.Abs(nh - oh[i]) > 6.5f)
                        {
                            ok = false;
                            break;
                        }
                    }
                }
                if (ok)
                {
                    usedAmp = amp;
                    break;
                }
            }

            int active = 0;
            for (int i = 0; i < m; i++)
            {
                xs[i] = cx[i];
                zs[i] = cz[i];
                if (gate[i] > 0.1f) active++;
            }
            if (active > 0)
            {
                Log($"meander: floodplain {active}/{m} verts, amp {usedAmp:F2}, maxoff {maxOff:F0} m");
            }
        }
    }
}
