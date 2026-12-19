using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// Back onto the valley floor: rounding the traced path cuts across spurs, and the water set under that line lies
        /// deep under the mountainside. Each point moves to the lowest ground within 120 m across the line where there is
        /// a valley (over 8 m relief across it; on flat land meanders stay), moves smoothed along the line; twice.
        /// </summary>
        private void SnapToValleyFloor(List<float> xs, List<float> zs)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                int m = xs.Count;
                if (m < 5)
                {
                    return;
                }
                var mx = new float[m];
                var mz = new float[m];
                Parallel.For(0, m, i =>
                {
                    int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                    float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                    float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                    float nx = -tz / tl, nz = tx / tl;
                    float low = float.MaxValue, high = float.MinValue, at = 0f;
                    for (int k = -8; k <= 8; k++)
                    {
                        float o = 15f * k;
                        float px = xs[i] + nx * o, pz = zs[i] + nz * o;
                        float g = Shape(px, pz, lod: false) + 0.002f * Math.Abs(o);
                        if (g < low)
                        {
                            low = g;
                            at = o;
                        }
                        high = Math.Max(high, g);
                    }
                    float valley = SmoothStep(4f, 12f, high - low);
                    mx[i] = nx * at * valley;
                    mz[i] = nz * at * valley;
                });
                // The spring does not independently snap, only blends gently with its immediate downstream neighbours
                // so it stays aligned with the valley axis instead of stranding up on a valley wall.
                mx[0] = mz[0] = 0f;
                for (int i = 0; i < m; i++)
                {
                    float sx = 0f, sz = 0f;
                    int c = 0;
                    for (int j = Math.Max(0, i - 2); j <= Math.Min(m - 1, i + 2); j++)
                    {
                        sx += mx[j];
                        sz += mz[j];
                        c++;
                    }
                    xs[i] += sx / c;
                    zs[i] += sz / c;
                }
                Resample(xs, zs, 50f);
            }
        }

        /// <summary>Tightest bend the river line may make (the bank cut folds along the inside of a sharper corner).</summary>
        private const float kMinBendRadius = 100f;

        /// <summary>
        /// Round the line's corners out to at least minRadius: a vertex turning more than spacing / minRadius is pulled
        /// halfway to its neighbours' midpoint, until none does. Ends stay. Sharp corners made the bank cut crease.
        /// </summary>
        private static void LimitBends(List<float> xs, List<float> zs, float minRadius)
        {
            for (int round = 0; round < 400; round++)
            {
                int m = xs.Count;
                bool moved = false;
                for (int i = 1; i < m - 1; i++)
                {
                    float ax = xs[i] - xs[i - 1], az = zs[i] - zs[i - 1], bx = xs[i + 1] - xs[i], bz = zs[i + 1] - zs[i];
                    float la = (float)Math.Sqrt(ax * ax + az * az), lb = (float)Math.Sqrt(bx * bx + bz * bz);
                    if (la < 1e-3f || lb < 1e-3f)
                    {
                        continue;
                    }
                    float turn = (float)Math.Acos(Clamp((ax * bx + az * bz) / (la * lb), -1f, 1f));
                    if (turn > 0.5f * (la + lb) / minRadius)
                    {
                        xs[i] += (0.5f * (xs[i - 1] + xs[i + 1]) - xs[i]) * 0.5f;
                        zs[i] += (0.5f * (zs[i - 1] + zs[i + 1]) - zs[i]) * 0.5f;
                        moved = true;
                    }
                }
                if (!moved)
                {
                    break;
                }
                // Pulling corners in shortens the segments round them, so even out the spacing now and then.
                if (round % 10 == 9)
                {
                    Resample(xs, zs, 50f);
                }
            }
            Resample(xs, zs, 50f);
        }

        // P3.1 A/B switch: the new curvature-migration Meander is OPT-IN (Flags.MeanderNew) until it has been swept and
        // looked at; without it the old behaviour (MeanderOld) runs.
        private static readonly bool s_MeanderLog = Environment.GetEnvironmentVariable("MEANDER_LOG") == "1";

        /// <summary>
        /// Meanders by curvature migration. Over a wide, flat valley floor (floor wider than 6 W, slope under 2 %) the
        /// line's curvature is driven toward its own plus a sine pattern: bend radius 1.5-3.5 W (slowly varying),
        /// wavelength 11 W +-25 % (the phase is the integral of 2 pi / wavelength along the line, the wavelength
        /// following a noise field in world space, so it is no single sine). Each vertex moves along its normal by
        /// c * (target - curvature) until the line settles. W is the full width (2 x the half-width the line will get,
        /// estimated from the catchment). The pattern fades to zero over max(500 m, 4 W) at both ends, before the sea,
        /// and within 600 m of the map edge; the move is capped; a result that comes within a bend of itself or leaves the
        /// map is retried at smaller amplitude (down to none).
        /// </summary>
        private void Meander(List<float> xs, List<float> zs, float[] h, List<int> path, int[] acc, bool[] isSea)
        {
            int m = xs.Count;
            if (m < 12)
            {
                return;
            }
            var f = BuildMeanderFrame(xs, zs, path, acc, isSea);
            float[] along = f.m_Along, wid = f.m_Wid, nx = f.m_Nx, nz = f.m_Nz;
            int sea = f.m_Sea;
            float total = f.m_Total;
            int dbgS = 0, dbgR = 0;
            var gate = new float[m];
            var pat = new float[m];
            for (int i = 0; i < m; i++)
            {
                float w = wid[i];
                int a5 = Math.Max(0, i - 5), b5 = Math.Min(m - 1, i + 5);
                float slope = Math.Abs(TraceHeight(h, xs[b5], zs[b5]) - TraceHeight(h, xs[a5], zs[a5])) / Math.Max(1f, along[b5] - along[a5]);
                float g = 1f - SmoothStep(0.012f, 0.02f, slope);
                if (s_MeanderLog)
                {
                    dbgS += g > 0.5f ? 1 : 0;
                }
                // Valley floor wider than 6 W (flat to 4 W, at least 250 m, either side, up or down). Relief 8 m from the line: none.
                float reach = Math.Max(250f, 4f * w);
                float rel = 0f;
                float h0 = TraceHeight(h, xs[i], zs[i]);
                for (int q = 1; q <= 3; q++)
                {
                    float o = reach * q / 3f;
                    rel = Math.Max(rel, Math.Abs(TraceHeight(h, xs[i] + nx[i] * o, zs[i] + nz[i] * o) - h0));
                    rel = Math.Max(rel, Math.Abs(TraceHeight(h, xs[i] - nx[i] * o, zs[i] - nz[i] * o) - h0));
                }
                g *= 1f - SmoothStep(3f, 8f, rel);
                if (s_MeanderLog)
                {
                    dbgR += rel < 5.5f ? 1 : 0;
                }
                float ramp = Math.Max(500f, 4f * w);
                g *= SmoothStep(0f, ramp, along[i]) * SmoothStep(0f, ramp, total - along[i]);
                if (sea >= 0)
                {
                    g *= SmoothStep(0f, ramp, along[sea] - along[i]);
                }
                g *= SmoothStep(0f, 600f, kHalf - Math.Max(Math.Abs(xs[i]), Math.Abs(zs[i])));
                gate[i] = g;
            }
            // Pattern: curvature (1 / m, positive = left turn) of the wanted bends.
            {
                float phase = 6.2832f * m_NRiver.Sample(0.31f, 0.77f);
                for (int i = 0; i < m; i++)
                {
                    if (i > 0)
                    {
                        float ds = along[i] - along[i - 1];
                        float lam = wid[i] * 11f * (1f + 0.25f * Clamp(2f * m_NRiver.Fbm(xs[i] / 2500f, zs[i] / 2500f + 0.37f, 2), -1f, 1f));
                        phase += 6.2832f * ds / Math.Max(300f, lam);
                    }
                    float r = wid[i] * (2.5f + 1f * Clamp(2f * m_NRiver.Fbm(xs[i] / 6000f + 5.1f, zs[i] / 6000f, 2), -1f, 1f));
                    r = Math.Max(r, 1.3f * kMinBendRadius);
                    pat[i] = (float)Math.Sin(phase) / r * gate[i];
                }
            }
            float ds0 = total / (m - 1);
            var ox = xs.ToArray();
            var oz = zs.ToArray();
            float[] k0 = null;
            if (s_MeanderLog)
            {
                k0 = new float[m];
                for (int i = 1; i < m - 1; i++)
                {
                    float ax = ox[i] - ox[i - 1], az = oz[i] - oz[i - 1], bx = ox[i + 1] - ox[i], bz = oz[i + 1] - oz[i];
                    float la = (float)Math.Sqrt(ax * ax + az * az), lb = (float)Math.Sqrt(bx * bx + bz * bz);
                    k0[i] = la < 1e-3f || lb < 1e-3f ? 0f : (float)Math.Atan2(ax * bz - az * bx, ax * bx + az * bz) / (0.5f * (la + lb));
                }
            }
            float[] cx = new float[m], cz = new float[m];
            for (int attempt = 0; attempt < 4; attempt++)
            {
                float amp = attempt == 0 ? 1f : (attempt == 1 ? 0.6f : (attempt == 2 ? 0.3f : 0f));
                Array.Copy(ox, cx, m);
                Array.Copy(oz, cz, m);
                if (amp > 0f)
                {
                    // Linear form of the migration: bends of curvature amp * pat added along the line's normals, d'' = amp * pat,
                    // d = 0 where the gate is shut (a tridiagonal solve per open stretch).
                    int i0 = 1;
                    while (i0 < m - 1)
                    {
                        if (gate[i0] <= 0f)
                        {
                            i0++;
                            continue;
                        }
                        int i1 = i0;
                        while (i1 + 1 < m - 1 && gate[i1 + 1] > 0f)
                        {
                            i1++;
                        }
                        int cnt = i1 - i0 + 1;
                        var cp = new float[cnt];
                        var dp = new float[cnt];
                        // -d[i-1] + 2 d[i] - d[i+1] = -ds^2 amp pat[i]
                        for (int q = 0; q < cnt; q++)
                        {
                            float rhs = -ds0 * ds0 * amp * pat[i0 + q];
                            float den = q == 0 ? 2f : 2f + cp[q - 1];
                            cp[q] = -1f / den;
                            dp[q] = (rhs + (q == 0 ? 0f : dp[q - 1])) / den;
                        }
                        float dnext = 0f;
                        for (int q = cnt - 1; q >= 0; q--)
                        {
                            float d = dp[q] - cp[q] * dnext;
                            dnext = d;
                            int i = i0 + q;
                            float cap = 3f * wid[i] * gate[i];
                            d = Clamp(d, -cap, cap);
                            cx[i] = ox[i] + nx[i] * d;
                            cz[i] = oz[i] + nz[i] * d;
                        }
                        i0 = i1 + 1;
                    }
                }
                bool fitsDbg = amp <= 0f || MeanderFits(cx, cz, ox, oz, wid, gate);
                if (s_MeanderLog)
                {
                    float mo = 0f;
                    int mi = 0;
                    for (int i = 0; i < m; i++)
                    {
                        if (Dist(cx[i], cz[i], ox[i], oz[i]) > mo)
                        {
                            mo = Dist(cx[i], cz[i], ox[i], oz[i]);
                            mi = i;
                        }
                    }
                    Console.Error.WriteLine($"meander attempt {attempt} amp {amp} fits {fitsDbg} maxoff {mo:0} at {mi} gate {gate[mi]:0.00} pat {pat[mi]:0.0000} k0 {k0[mi]:0.0000} cap {3f * wid[mi]:0} xz {ox[mi]:0},{oz[mi]:0}");
                }
                if (fitsDbg)
                {
                    break;
                }
            }
            if (s_MeanderLog)
            {
                int gc = 0, gt = 0;
                for (int i = 0; i < m; i++)
                {
                    gc += gate[i] > 0.3f ? 1 : 0;
                    gt += gate[i] > 0f ? 1 : 0;
                }
                Console.Error.WriteLine($"meander: {gc}/{gt}/{m} vertices gate>0.3/>0/total, slopeOK {dbgS} reliefOK {dbgR}, W {wid[m / 2]:0}");
            }
            for (int i = 0; i < m; i++)
            {
                xs[i] = cx[i];
                zs[i] = cz[i];
            }
        }

        /// <summary>What Meander and FloodplainMeander both need of the line: length along it, full width, first sea vertex, total length, normals.</summary>
        private sealed class MeanderFrame
        {
            public float[] m_Along, m_Wid, m_Nx, m_Nz;
            public int m_Sea;
            public float m_Total;
        }

        private MeanderFrame BuildMeanderFrame(List<float> xs, List<float> zs, List<int> path, int[] acc, bool[] isSea)
        {
            int m = xs.Count;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            var wid = EstimateFullWidths(xs, zs, path, acc);
            int sea = -1;
            for (int i = 0; i < m && sea < 0; i++)
            {
                if (isSea[Clamp((int)((zs[i] + half) / kTraceCell), 0, n - 1) * n + Clamp((int)((xs[i] + half) / kTraceCell), 0, n - 1)])
                {
                    sea = i;
                }
            }
            var nx = new float[m];
            var nz = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                nx[i] = -tz / tl;
                nz[i] = tx / tl;
            }
            return new MeanderFrame { m_Along = along, m_Wid = wid, m_Nx = nx, m_Nz = nz, m_Sea = sea, m_Total = along[m - 1] };
        }

        /// <summary>Full width W (2 x the half-width) per line vertex from the catchment of the nearest path cell (as RiverWidths, without its spring offset), smoothed over about 2 km so a tributary step does not jerk the pattern.</summary>
        private float[] EstimateFullWidths(List<float> xs, List<float> zs, List<int> path, int[] acc)
        {
            int m = xs.Count;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            float cellKm2 = kTraceCell * kTraceCell / 1e6f;
            var wid = new float[m];
            float style = m_P.m_RiverHalfWidth;
            int k = 0;
            for (int i = 0; i < m; i++)
            {
                float best = float.MaxValue;
                for (int j = k; j < Math.Min(path.Count, k + 40); j++)
                {
                    float px = -half + (path[j] % n + 0.5f) * kTraceCell - xs[i], pz = -half + (path[j] / n + 0.5f) * kTraceCell - zs[i];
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
            return tmp;
        }

        /// <summary>
        /// Fluvial neck cutoff: removes exact self-crossing loops (CutPolylineLoops) and pinched hairpin/oxbow folds where
        /// two points separated by >= minLoopArc along the channel pass closer than neckClearance with arc >= 2.25 * max(chord, 25 m)
        /// (where the two channel banks fuse together into a dead-end blind spur). Preserves both endpoints.
        /// </summary>
        private static int PruneChannelLoopsAndSpurs(List<float> xs, List<float> zs, float neckClearance, float minLoopArc, float spacing)
        {
            if (xs.Count < 5)
            {
                return 0;
            }
            int cuts = CutPolylineLoops(xs, zs);
            for (int iter = 0; iter < 32; iter++)
            {
                int m = xs.Count;
                if (m < 5)
                {
                    break;
                }
                var along = new float[m];
                for (int k = 1; k < m; k++)
                {
                    along[k] = along[k - 1] + Dist(xs[k - 1], zs[k - 1], xs[k], zs[k]);
                }
                bool cutOne = false;
                for (int i = 0; i < m - 3 && !cutOne; i++)
                {
                    for (int j = m - 1; j > i + 1; j--)
                    {
                        if (j - i >= m - 3)
                        {
                            continue;
                        }
                        float arc = along[j] - along[i];
                        if (arc < minLoopArc)
                        {
                            break;
                        }
                        float chord = Dist(xs[i], zs[i], xs[j], zs[j]);
                        if (chord < neckClearance && arc >= 2.25f * Math.Max(chord, 25f))
                        {
                            xs.RemoveRange(i + 1, j - i - 1);
                            zs.RemoveRange(i + 1, j - i - 1);
                            cuts++;
                            cutOne = true;
                            break;
                        }
                    }
                }
                if (!cutOne)
                {
                    break;
                }
            }
            if (cuts > 0 && spacing > 0f && xs.Count >= 3)
            {
                Resample(xs, zs, spacing);
            }
            return cuts;
        }

        /// <summary>True if the moved part of the line does not leave the map (20 m margin), does not cross itself, and no two reaches separated by >= 1.85 * lim along the channel come within 1.2 W (or 150 m).</summary>
        private static bool MeanderFits(float[] px, float[] pz, float[] ox, float[] oz, float[] wid, float[] gate)
        {
            int m = px.Length;
            var pAlong = new float[m];
            for (int i = 1; i < m; i++)
            {
                pAlong[i] = pAlong[i - 1] + Dist(px[i - 1], pz[i - 1], px[i], pz[i]);
            }
            var cells = new Dictionary<long, List<int>>();
            const float cell = 300f;
            for (int i = 0; i < m; i++)
            {
                if (gate[i] > 0f && !InMap(px[i], pz[i], 20f) && InMap(ox[i], oz[i], 20f))
                {
                    return false;
                }
                long key = ((long)Math.Floor(px[i] / cell) << 32) ^ (uint)(int)Math.Floor(pz[i] / cell);
                if (!cells.TryGetValue(key, out var l))
                {
                    cells[key] = l = new List<int>();
                }
                l.Add(i);
            }
            for (int i = 0; i < m; i++)
            {
                if (gate[i] <= 0f)
                {
                    continue;
                }
                float lim = Math.Max(150f, 1.2f * wid[i]);
                int cx = (int)Math.Floor(px[i] / cell), cz = (int)Math.Floor(pz[i] / cell);
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        if (!cells.TryGetValue(((long)(cx + dx) << 32) ^ (uint)(cz + dz), out var l))
                        {
                            continue;
                        }
                        foreach (int j in l)
                        {
                            if (Math.Abs(j - i) > 2 && i + 1 < m && j + 1 < m
                                && SegmentIntersection(px[i], pz[i], px[i + 1], pz[i + 1], px[j], pz[j], px[j + 1], pz[j + 1], out _, out _))
                            {
                                return false;
                            }
                            if (Math.Abs(j - i) > 3 && Math.Abs(pAlong[j] - pAlong[i]) >= 1.85f * lim)
                            {
                                float dNew = Dist(px[i], pz[i], px[j], pz[j]);
                                float dOld = Dist(ox[i], oz[i], ox[j], oz[j]);
                                if (dNew < lim && (dOld >= lim || dNew < 0.85f * dOld))
                                {
                                    return false;
                                }
                            }
                        }
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Gentle meanders where the river runs over flat land (a drained grid path is straight there):
        /// up to 120 m sideways, fading out where the land falls 4 % or more and within 500 m of the ends.
        /// </summary>
        private void MeanderOld(List<float> xs, List<float> zs, float[] h)
        {
            int m = xs.Count;
            if (m < 5)
            {
                return;
            }
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            var px = new float[m];
            var pz = new float[m];
            for (int i = 0; i < m; i++)
            {
                int a = Math.Max(0, i - 1), b = Math.Min(m - 1, i + 1);
                float tx = xs[b] - xs[a], tz = zs[b] - zs[a];
                float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                int a5 = Math.Max(0, i - 5), b5 = Math.Min(m - 1, i + 5);
                float slope = Math.Abs(TraceHeight(h, xs[b5], zs[b5]) - TraceHeight(h, xs[a5], zs[a5])) / Math.Max(1f, along[b5] - along[a5]);
                float flat = 1f - SmoothStep(0.01f, 0.04f, slope);
                // ...and flat across it: in a narrow valley a meander ran up the wall and the water sat in a deep
                // trench. Relief over 300 m across: none from 20 m.
                float lowA = float.MaxValue, highA = float.MinValue;
                for (int k = -2; k <= 2; k++)
                {
                    float g = TraceHeight(h, xs[i] - tz / tl * 150f * k, zs[i] + tx / tl * 150f * k);
                    lowA = Math.Min(lowA, g);
                    highA = Math.Max(highA, g);
                }
                flat *= 1f - SmoothStep(6f, 20f, highA - lowA);
                float ends = SmoothStep(0f, 500f, along[i]) * SmoothStep(0f, 500f, along[m - 1] - along[i]);
                float off = 240f * flat * ends * m_NRiver.Fbm(along[i] / 1800f, 0.37f, 3);
                px[i] = xs[i] - tz / tl * off;
                pz[i] = zs[i] + tx / tl * off;
            }
            for (int i = 0; i < m; i++)
            {
                xs[i] = px[i];
                zs[i] = pz[i];
            }
        }
    }
}
