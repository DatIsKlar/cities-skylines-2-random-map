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
                    float centerG = Shape(xs[i], zs[i], lod: false);
                    float low = float.MaxValue, high = float.MinValue, at = 0f;
                    for (int k = -8; k <= 8; k++)
                    {
                        float o = 15f * k;
                        float px = xs[i] + nx * o, pz = zs[i] + nz * o;
                        float gRaw = Shape(px, pz, lod: false);
                        high = Math.Max(high, gRaw);
                        if (centerG >= 0.5f && gRaw < 0.5f)
                        {
                            continue;
                        }
                        float g = gRaw + 0.002f * Math.Abs(o);
                        if (g < low)
                        {
                            low = g;
                            at = o;
                        }
                    }
                    if (low == float.MaxValue)
                    {
                        low = centerG;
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

        /// <summary>What FloodplainMeander needs of the line: length along it, full width, first sea vertex, total length, normals.</summary>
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
                int lim = Math.Min(path.Count, k + 40);
                for (int j = k; j < lim; j++)
                {
                    float px = -half + (path[j] % n + 0.5f) * kTraceCell - xs[i], pz = -half + (path[j] / n + 0.5f) * kTraceCell - zs[i];
                    float d2 = px * px + pz * pz;
                    if (d2 < best)
                    {
                        best = d2;
                        k = j;
                    }
                }
                if (best > (4f * kTraceCell) * (4f * kTraceCell))
                {
                    for (int j = lim; j < path.Count; j++)
                    {
                        float px = -half + (path[j] % n + 0.5f) * kTraceCell - xs[i], pz = -half + (path[j] / n + 0.5f) * kTraceCell - zs[i];
                        float d2 = px * px + pz * pz;
                        if (d2 < best)
                        {
                            best = d2;
                            k = j;
                        }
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
            if (cuts > 0)
            {
                CutPolylineLoops(xs, zs);
                if (spacing > 0f && xs.Count >= 3)
                {
                    Resample(xs, zs, spacing);
                }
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
            float cell = 300f;
            for (int i = 0; i < m; i++)
            {
                float limI = 1.2f * wid[i];
                if (limI > cell) cell = limI;
            }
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
    }
}
