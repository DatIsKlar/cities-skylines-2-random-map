using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // Parked stream-power base prototype (reports/closed/A1 prototype 2026-12-09.md), flag "hydrobase". NOT part of the default pipeline.
        //
        // The base terrain as a steady state of stream-power incision. The noise land (ShapeWith, lod, no lake bowls) is only the
        // UPLIFT map: u ~ the height it would have. The height of every cell is then built up the flow tree from its base level
        // (the sea at 0, or the world edge's own level):
        //     z_i = z_receiver(i) + S_i * dist,   S_i = kappa * u_i / sqrt(A_i + A0)     (slope = (U/K) A^-m, m = 0.5, n = 1)
        // with A the catchment area (trace cells x 56 m x 56 m). Because z strictly rises up every flow path, the result has no
        // pits and the river that TraceRiver drains from it follows the valleys the terrain is made of. The flow tree itself comes
        // from the same priority flood TraceRiver uses; it is re-derived from the new heights kHbIter times (the tree adapts to the
        // relief it made). kappa is re-fitted each round so the 95th percentile of the land equals the noise land's.
        //
        // The result enters ShapeWith as a delta on the trace grid (m_HydroBase = z - noise land, cubic B-spline, faded at the
        // shore like m_LandShape), so the fine octaves of the noise (everything above the 56 m grid) stay on top, and the lake
        // bowls are subtracted from it afterwards.
        private float[] m_HydroBase;

        private const int kHbIter = 4;
        /// <summary>Least grade (m/m) of any cell towards its receiver: a flat plain still drains.</summary>
        private const float kHbMinGrade = 0.0004f;
        /// <summary>Hillslope area (trace cells) added to the catchment: the ridge cells do not get an infinite slope.</summary>
        private const float kHbHillCells = 8f;
        private const float kHbTalus = 0.6f;
        /// <summary>A cell whose bowl is deeper than this (m) is part of a lake node under hb-lakes.</summary>
        private const float kHbLakeDepth = 0.5f;

        private void BuildHydroBase()
        {
            m_HydroBase = null;
            if (!m_Req.Flag(Flags.HydroBase))
            {
                return;
            }
            var sw = Stopwatch.StartNew();
            int n = kTraceRes;
            int cells = n * n;
            float cell = kTraceCell;
            float half = GenRequest.kWorldHalf;

            // The uplift: the natural land of the trace grid without the lake bowls (they are subtracted afterwards).
            var hn = new float[cells];
            Parallel.For(0, n, r =>
            {
                float z = -half + (r + 0.5f) * cell;
                for (int c = 0; c < n; c++)
                {
                    hn[r * n + c] = ShapeWith(-half + (c + 0.5f) * cell, z, true, false);
                }
            });
            // A1b step 2: the lake bowls (what ShapeWith subtracts later) are flat nodes of the tree. bw = bowl depth; lake = deeper than 0.5 m.
            bool fLakes = m_Req.Flag(Flags.HbLakes);
            float[] bw = null;
            bool[] lake = null;
            if (fLakes)
            {
                bw = new float[cells];
                lake = new bool[cells];
                Parallel.For(0, n, r =>
                {
                    float z = -half + (r + 0.5f) * cell;
                    for (int c = 0; c < n; c++)
                    {
                        float d = hn[r * n + c] - ShapeWith(-half + (c + 0.5f) * cell, z, true, true);
                        bw[r * n + c] = d > 0f ? d : 0f;
                        lake[r * n + c] = d > kHbLakeDepth;
                    }
                });
            }
            long tNoise = sw.ElapsedMilliseconds;

            var sea = new bool[cells];
            int landCells = 0;
            for (int i = 0; i < cells; i++)
            {
                sea[i] = hn[i] < 0f;
                if (!sea[i])
                {
                    landCells++;
                }
            }
            if (landCells < 1000)
            {
                return;
            }
            float target = LandPercentile(hn, sea, 0.95f);
            float targetSlope = PlayableMeanSlope(hn, sea, n, cell, half);
            // Uplift rate: the land smoothed over +-2 cells (224 m) plus a floor so a flat plain still has relief.
            var land0 = new float[cells];
            for (int i = 0; i < cells; i++)
            {
                land0[i] = sea[i] ? 0f : hn[i];
            }
            float[] us = BoxBlurHb(land0, n, 2);
            float floorU = 0.1f * target + 1f;
            for (int i = 0; i < cells; i++)
            {
                us[i] += floorU;
            }

            // Base level of the world edge: its own noise height, smoothed along the rim (a ragged rim would tilt whole basins).
            var edgeBase = new float[cells];
            {
                int per = 4 * (n - 1);
                var ring = new int[per];
                int k = 0;
                for (int i = 0; i < n - 1; i++) ring[k++] = i;
                for (int i = 0; i < n - 1; i++) ring[k++] = i * n + n - 1;
                for (int i = n - 1; i > 0; i--) ring[k++] = (n - 1) * n + i;
                for (int i = n - 1; i > 0; i--) ring[k++] = i * n;
                const int rad = 12;
                for (int q = 0; q < per; q++)
                {
                    float s = 0f;
                    for (int d = -rad; d <= rad; d++)
                    {
                        s += land0[ring[((q + d) % per + per) % per]];
                    }
                    edgeBase[ring[q]] = s / (2 * rad + 1);
                }
            }

            var z0 = (float[])hn.Clone();   // the heights the next flood is run on (the sea stays negative: it seeds the flood)
            var zn = new float[cells];
            var fh = fLakes ? new float[cells] : null;   // flood heights: the land with its lake bowls
            var invS = new float[cells];
            var indeg = new int[cells];
            var order = new int[cells];
            float cellArea = cell * cell;
            bool fShore = m_Req.Flag(Flags.HbShore);
            float kappa = 0.05f;
            long tFlood = 0, tInt = 0;
            for (int it = 0; it < kHbIter; it++)
            {
                long t0 = Stopwatch.GetTimestamp();
                if (fLakes)
                {
                    for (int i = 0; i < cells; i++)
                    {
                        fh[i] = sea[i] ? z0[i] : z0[i] - bw[i];
                    }
                }
                BreachFlood(fLakes ? fh : z0, n, true, !m_Req.Flag(Flags.NoBucketFlood), out int[] parent, out int[] acc);
                tFlood += (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
                t0 = Stopwatch.GetTimestamp();

                Array.Clear(indeg, 0, cells);
                for (int i = 0; i < cells; i++)
                {
                    if (parent[i] >= 0)
                    {
                        indeg[parent[i]]++;
                    }
                }
                int tail = 0;
                for (int i = 0; i < cells; i++)
                {
                    if (indeg[i] == 0)
                    {
                        order[tail++] = i;
                    }
                }
                for (int head = 0; head < tail; head++)
                {
                    int p = parent[order[head]];
                    if (p >= 0 && --indeg[p] == 0)
                    {
                        order[tail++] = p;
                    }
                }
                // order: leaves first; walked backwards, a receiver always comes before the cells that drain into it.
                Parallel.For(0, n, r =>
                {
                    for (int c = 0; c < n; c++)
                    {
                        int i = r * n + c;
                        invS[i] = us[i] / (float)Math.Sqrt((acc[i] + kHbHillCells) * cellArea);
                    }
                });

                for (int pass = 0; pass < 3; pass++)
                {
                    for (int q = tail - 1; q >= 0; q--)
                    {
                        int i = order[q];
                        int p = parent[i];
                        if (p < 0)
                        {
                            zn[i] = sea[i] ? 0f : edgeBase[i];
                            continue;
                        }
                        int dx = i % n - p % n, dz = i / n - p / n;
                        float dist = cell * ((dx == 0 || dz == 0) ? 1f : kDiag);
                        float s = kappa * invS[i];
                        s = s < kHbMinGrade ? kHbMinGrade : (s > kHbTalus ? kHbTalus : s);
                        zn[i] = fLakes && lake[i] ? zn[p] : zn[p] + s * dist;   // a lake is flat: its cells sit at the outlet's height
                        if (fShore && sea[p] && hn[i] > zn[i])
                        {
                            zn[i] = hn[i]; // shore root (A1b step 1): the coast keeps the noise land's cliff / 1.5 m rise
                        }
                    }
                    float got = LandPercentile(zn, sea, 0.95f);
                    float ratio = got > 1e-3f ? target / got : 1f;
                    if (s_HbCal != "h")
                    {
                        float ms = PlayableMeanSlope(zn, sea, n, cell, half);
                        float sr = ms > 1e-6f ? targetSlope / ms : 1f;
                        ratio = s_HbCal == "s" ? sr : (float)Math.Sqrt(ratio * sr);
                    }
                    if (pass == 2 || Math.Abs(ratio - 1f) < 0.01f)
                    {
                        break;
                    }
                    kappa *= Clamp(ratio, 0.05f, 20f);
                }
                // Heights for the next flood (and the result of the last round): the sea keeps its negative noise height.
                for (int i = 0; i < cells; i++)
                {
                    z0[i] = sea[i] ? hn[i] : zn[i];
                }
                tInt += (Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency;
            }

            // The delta onto the noise land; at the start area only partly (its fitting follows the base map's roads).
            var delta = new float[cells];
            double sum = 0, sumAbs = 0;
            float maxUp = 0f, maxDown = 0f;
            for (int i = 0; i < cells; i++)
            {
                if (sea[i])
                {
                    continue;
                }
                float d = z0[i] - hn[i];
                if (float.IsNaN(d) || float.IsInfinity(d))
                {
                    continue;
                }
                if (m_P.m_StartRadius > 0f)
                {
                    float px = (-half + (i % n + 0.5f) * cell) / kHalf;
                    float pz = (-half + (i / n + 0.5f) * cell) / kHalf;
                    float sdx = px - m_P.m_StartX, sdz = pz - m_P.m_StartZ;
                    float ds = (float)Math.Sqrt(sdx * sdx + sdz * sdz) - m_P.m_StartRadius;
                    d *= 0.35f + 0.65f * SmoothStep(m_P.m_StartClearIn, m_P.m_StartClearOut, ds);
                }
                delta[i] = d;
                sum += d;
                sumAbs += Math.Abs(d);
                maxUp = Math.Max(maxUp, d);
                maxDown = Math.Min(maxDown, d);
            }
            m_HydroBase = delta;

            // Diagnostics (Preview: DBG_HB="x z;x z"): noise land, base, delta and sea flag at the trace cell of each point.
            if (Environment.GetEnvironmentVariable("DBG_HB") is string hbd)
            {
                foreach (string pt in hbd.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] xy = pt.Trim().Split(' ');
                    if (xy.Length == 2 && float.TryParse(xy[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float px)
                        && float.TryParse(xy[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pz))
                    {
                        int cx = Clamp((int)((px + half) / cell), 0, n - 1), cz = Clamp((int)((pz + half) / cell), 0, n - 1);
                        for (int dz = -2; dz <= 2; dz++)
                        {
                            int rz = cz + dz;
                            if (rz < 0 || rz >= n) continue;
                            string row = "";
                            for (int dx = -2; dx <= 2; dx++)
                            {
                                int rx = cx + dx;
                                if (rx < 0 || rx >= n) continue;
                                int q = rz * n + rx;
                                row += $" {hn[q]:F1}/{z0[q]:F1}/{delta[q]:F1}{(sea[q] ? "s" : "")}{(lake != null && lake[q] ? "L" + bw[q].ToString("F1") : "")}";
                            }
                            Log($"HBDBG ({px:F0},{pz:F0}) row {dz}: hn/z/delta{row}");
                        }
                    }
                }
            }

            // Numbers for the report: hypsometric integral and slope histogram of the playable square, noise land against base.
            HbStats(hn, z0, sea, n, cell, half, out string stats);
            Log($"perf hydrobase: {sw.ElapsedMilliseconds} ms (noise {tNoise}, flood {tFlood}, tree heights {tInt}), kappa {kappa:G3}, land p95 {target:F0} m, " +
                $"mean delta {sum / landCells:F1} m, mean |delta| {sumAbs / landCells:F1} m, up {maxUp:F0} m, down {maxDown:F0} m");
            Log("hydrobase stats: " + stats);
        }

        private static readonly string s_HbCal = Environment.GetEnvironmentVariable("HB_CAL") ?? "m";

        private static float PlayableMeanSlope(float[] h, bool[] sea, int n, float cell, float half)
        {
            int c0 = (int)((-GenRequest.kPlayableHalf + half) / cell) + 1, c1 = (int)((GenRequest.kPlayableHalf + half) / cell) - 1;
            double sum = 0;
            int cnt = 0;
            for (int r = c0; r <= c1; r++)
            {
                for (int c = c0; c <= c1; c++)
                {
                    int i = r * n + c;
                    if (sea[i]) continue;
                    float gx = (h[i + 1] - h[i - 1]) / (2f * cell), gz = (h[i + n] - h[i - n]) / (2f * cell);
                    sum += Math.Sqrt(gx * gx + gz * gz);
                    cnt++;
                }
            }
            return cnt > 0 ? (float)(sum / cnt) : 0f;
        }

        /// <summary>Percentile of the land cells' values (not sea) by a 4096-bin histogram: O(cells).</summary>
        private static float LandPercentile(float[] v, bool[] sea, float q)
        {
            float max = 0f;
            int cnt = 0;
            for (int i = 0; i < v.Length; i++)
            {
                if (!sea[i])
                {
                    cnt++;
                    if (v[i] > max)
                    {
                        max = v[i];
                    }
                }
            }
            if (cnt == 0 || max <= 0f)
            {
                return 0f;
            }
            const int bins = 4096;
            var hist = new int[bins];
            float inv = (bins - 1) / max;
            for (int i = 0; i < v.Length; i++)
            {
                if (!sea[i])
                {
                    int b = Clamp((int)(Math.Max(0f, v[i]) * inv), 0, bins - 1);
                    hist[b]++;
                }
            }
            int want = (int)(cnt * q), acc = 0;
            for (int b = 0; b < bins; b++)
            {
                acc += hist[b];
                if (acc > want)
                {
                    return (b + 0.5f) / inv;
                }
            }
            return max;
        }

        /// <summary>Separable box blur, radius r cells, edges clamped.</summary>
        private static float[] BoxBlurHb(float[] src, int n, int r)
        {
            var tmp = new float[src.Length];
            var dst = new float[src.Length];
            float inv = 1f / (2 * r + 1);
            Parallel.For(0, n, row =>
            {
                for (int c = 0; c < n; c++)
                {
                    float s = 0f;
                    for (int d = -r; d <= r; d++)
                    {
                        s += src[row * n + Math.Min(n - 1, Math.Max(0, c + d))];
                    }
                    tmp[row * n + c] = s * inv;
                }
            });
            Parallel.For(0, n, row =>
            {
                for (int c = 0; c < n; c++)
                {
                    float s = 0f;
                    for (int d = -r; d <= r; d++)
                    {
                        s += tmp[Math.Min(n - 1, Math.Max(0, row + d)) * n + c];
                    }
                    dst[row * n + c] = s * inv;
                }
            });
            return dst;
        }

        /// <summary>Hypsometric integral (mean - min) / (max - min) and the share of slopes over 5 / 15 % on the playable square, for the noise land and the base.</summary>
        private static void HbStats(float[] hn, float[] zb, bool[] sea, int n, float cell, float half, out string text)
        {
            int c0 = (int)((-GenRequest.kPlayableHalf + half) / cell) + 1, c1 = (int)((GenRequest.kPlayableHalf + half) / cell) - 1;
            string One(float[] h)
            {
                double sum = 0;
                float mn = float.MaxValue, mx = float.MinValue;
                int cnt = 0, s5 = 0, s15 = 0;
                for (int r = c0; r <= c1; r++)
                {
                    for (int c = c0; c <= c1; c++)
                    {
                        int i = r * n + c;
                        if (sea[i])
                        {
                            continue;
                        }
                        float v = h[i];
                        sum += v;
                        mn = Math.Min(mn, v);
                        mx = Math.Max(mx, v);
                        cnt++;
                        float gx = (h[i + 1] - h[i - 1]) / (2f * cell), gz = (h[i + n] - h[i - n]) / (2f * cell);
                        float g = (float)Math.Sqrt(gx * gx + gz * gz);
                        if (g > 0.05f) s5++;
                        if (g > 0.15f) s15++;
                    }
                }
                if (cnt == 0 || mx <= mn)
                {
                    return "hi n/a slope5 n/a slope15 n/a";
                }
                return $"hi {(sum / cnt - mn) / (mx - mn):F3} slope5 {s5 / (float)cnt:F3} slope15 {s15 / (float)cnt:F3} max {mx:F0}";
            }
            text = "noise [" + One(hn) + "] base [" + One(zb) + "]";
        }
    }
}
