using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    /// <summary>
    /// The big lake an inflowing river ends in. The valley below a point E on the river is flooded to the river's
    /// water there and held by a low ridge further down (a moraine), so the lake is a closed basin at the river's
    /// level and the river stops at its shore. The valley beyond the ridge stays dry.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// The terminal lake (TryTerminalLake) on a kTlCell grid from (m_TlX0, m_TlZ0), m_TlW x m_TlH: soft lake mask
        /// (m_TlMask), depth field (m_TlDeep), soft ridge mask (m_TlDam), water level above sea, ridge crest and bed
        /// deepening. Null mask: none.
        /// </summary>
        private float[] m_TlMask, m_TlDeep, m_TlDam;
        private int m_TlW, m_TlH;
        private float m_TlX0, m_TlZ0, m_TlLevel, m_TlCrest, m_TlBed, m_TlContour;
        private const float kTlCell = 40f;
        /// <summary>The river ends in the terminal lake.</summary>
        private bool m_RvIntoLake;
        /// <summary>Debug tally of refused tries: no ridge place, grid edge, map edge, too big, too small, ridge too tall/long.</summary>
        private readonly int[] m_TlWhy = new int[6];
        /// <summary>
        /// The ridge stands this far over the lake, so it can rise before spilling (the game's lakes only lose water by
        /// evaporation).
        /// </summary>
        private const float kTlFreeboard = 2.5f;
        /// <summary>Smallest lake a try may make: 1 km2, or 0.35 km2 on the second pass (narrow mountain valleys).</summary>
        private float m_TlMinArea = 1e6f;
        private float m_TlMaxSmall;

        /// <summary>
        /// Finds a place where the inflowing river can end in a lake: E between 40 % and 75 % of its stretch on the
        /// map, with 3 km of river above and a ridge 1.5-2.5 km further down. On one 40 m grid of the land (full
        /// detail, with the valley), each try floods from E downstream only, over land up to 5, 7 or 9 m over the water
        /// at E, with the ridge band (200 m across) as a wall. A try is refused if it leaks (grid or map edge, 300 m),
        /// is under 1 or over 8 km2, or needs a ridge over 25 m high or 2.5 km long. The biggest lake under 5 km2 wins
        /// (or the smallest over). The river line is then cut three vertices past E (TruncateRiver). False if nothing fits; the river flows
        /// on.
        /// </summary>
        private bool TryTerminalLake()
        {
            int first = 0;
            while (first < m_RvCount && !InMap(m_RvX[first], m_RvZ[first], 0f))
            {
                first++;
            }
            int last = first;
            while (last + 1 < m_RvCount && InMap(m_RvX[last + 1], m_RvZ[last + 1], 0f))
            {
                last++;
            }
            if (last - first < 80)
            {
                Log($"river: no lake to end in: only {(last - first) * 50} m of river on the map");
                return false;
            }
            float len = m_RvS[last] - m_RvS[first];
            List<(int at, float dam, float contour)> MakeTries(float f0, float f1, float above, float margin, float[] dams, float[] contours)
            {
                var list = new List<(int at, float dam, float contour)>();
                for (int i = first; i <= last; i += 8)
                {
                    float f = (m_RvS[i] - m_RvS[first]) / len;
                    if (f < f0 || f > f1 || m_RvS[i] - m_RvS[first] < above || !InMap(m_RvX[i], m_RvZ[i], margin) || m_RvSurf[i] <= 0.5f)
                    {
                        continue;
                    }
                    foreach (float dam in dams)
                    {
                        foreach (float contour in contours)
                        {
                            list.Add((i, dam, contour));
                        }
                    }
                }
                return list;
            }
            var tries = MakeTries(0.4f, 0.75f, 3000f, 2500f, new[] { 2500f, 2000f, 1500f }, new[] { 5f, 7f, 9f });
            // Second pass when nothing fits: a narrow mountain valley floods only a strip, so deeper water, a ridge
            // further down, more of the river, and a smaller, long lake (an alpine lake) count.
            var second = MakeTries(0.25f, 0.85f, 2000f, 1200f, new[] { 3500f, 2500f, 1500f }, new[] { 12f, 16f });
            if (tries.Count == 0 && second.Count == 0)
            {
                int inner = 0;
                for (int i = first; i <= last; i++)
                {
                    float f = (m_RvS[i] - m_RvS[first]) / len;
                    if (f >= 0.4f && f <= 0.75f && InMap(m_RvX[i], m_RvZ[i], 2500f))
                    {
                        inner++;
                    }
                }
                Log($"river: no lake to end in: {len / 1000f:F1} km on the map, {inner} points of its middle stretch 2.5 km inside the map");
                return false;
            }
            // One grid for all tries: the river from the first E to the last ridge, plus 2.5 km round it, inside the
            // map.
            float minX = 0f, minZ = 0f;
            int gw = 0, gh = 0;
            float[] land = null;
            int[] nearRiver = null;
            void BuildGrid(IEnumerable<(int at, float dam, float contour)> all)
            {
                minX = float.MaxValue;
                minZ = float.MaxValue;
                float maxX = float.MinValue, maxZ = float.MinValue;
                int gFrom = int.MaxValue, gTo = 0;
                foreach (var t in all)
                {
                    gFrom = Math.Min(gFrom, t.at);
                    gTo = Math.Max(gTo, t.at);
                }
                for (int i = gFrom; i <= Math.Min(last, gTo + 80); i++)
                {
                    minX = Math.Min(minX, m_RvX[i]);
                    maxX = Math.Max(maxX, m_RvX[i]);
                    minZ = Math.Min(minZ, m_RvZ[i]);
                    maxZ = Math.Max(maxZ, m_RvZ[i]);
                }
                minX = Math.Max(-kHalf, minX - 2500f);
                minZ = Math.Max(-kHalf, minZ - 2500f);
                maxX = Math.Min(kHalf, maxX + 2500f);
                maxZ = Math.Min(kHalf, maxZ + 2500f);
                gw = (int)((maxX - minX) / kTlCell) + 1;
                gh = (int)((maxZ - minZ) / kTlCell) + 1;
                var l = new float[gw * gh];
                int w = gw;
                float x0 = minX, z0 = minZ;
                Parallel.For(0, gh, zi =>
                {
                    for (int xi = 0; xi < w; xi++)
                    {
                        l[zi * w + xi] = Shape(x0 + xi * kTlCell, z0 + zi * kTlCell, lod: false);
                    }
                });
                land = l;

                // Per cell, the first river vertex whose bank is within 150 m: the lake may not come up beside the river
                // above its mouth, or its shore lowers the bank and the river spills in early.
                var near = new int[gw * gh];
                Array.Fill(near, int.MaxValue);
                for (int i = 0; i < m_RvCount; i++)
                {
                    float rr = m_RvW[i] + 150f;
                    int cx0 = Math.Max(0, (int)((m_RvX[i] - rr - minX) / kTlCell)), cx1 = Math.Min(gw - 1, (int)((m_RvX[i] + rr - minX) / kTlCell) + 1);
                    int cz0 = Math.Max(0, (int)((m_RvZ[i] - rr - minZ) / kTlCell)), cz1 = Math.Min(gh - 1, (int)((m_RvZ[i] + rr - minZ) / kTlCell) + 1);
                    for (int cz = cz0; cz <= cz1; cz++)
                    {
                        for (int cx = cx0; cx <= cx1; cx++)
                        {
                            float ddx = minX + cx * kTlCell - m_RvX[i], ddz = minZ + cz * kTlCell - m_RvZ[i];
                            if (ddx * ddx + ddz * ddz <= rr * rr && i < near[cz * gw + cx])
                            {
                                near[cz * gw + cx] = i;
                            }
                        }
                    }
                }
                nearRiver = near;
            }
            Array.Clear(m_TlWhy, 0, m_TlWhy.Length);
            m_TlMaxSmall = 0f;
            BuildGrid(tries.Concat(second));
            int bestAt = -1;
            float bestDam = 0f, bestContour = 0f, bestArea = 0f;
            int totalTries = 0;
            m_TlMinArea = 1e6f;
            for (int pass = 0; pass < 2 && bestAt < 0; pass++)
            {
                if (pass == 1)
                {
                    m_TlMinArea = 0.35e6f;
                }
                var passTries = pass == 0 ? tries : second;
                totalTries += passTries.Count;
                foreach (var (at, dam, contour) in passTries)
                {
                    if (!TerminalFlood(at, dam, contour, land, nearRiver, gw, gh, minX, minZ, false, out float area))
                    {
                        continue;
                    }
                    bool better = bestAt < 0
                        || (area <= 5e6f && (bestArea > 5e6f || area > bestArea))
                        || (area > 5e6f && bestArea > 5e6f && area < bestArea);
                    if (better)
                    {
                        bestAt = at;
                        bestDam = dam;
                        bestContour = contour;
                        bestArea = area;
                    }
                }
            }
            if (DebugRiver)
            {
                Log($"river: terminal lake tries {totalTries}, refused: no ridge place {m_TlWhy[0]}, grid edge {m_TlWhy[1]}, map edge {m_TlWhy[2]}, " +
                    $"over 8 km2 {m_TlWhy[3]}, under 1 km2 {m_TlWhy[4]} (biggest {m_TlMaxSmall / 1e6f:F2} km2), ridge too tall or long {m_TlWhy[5]}");
            }
            if (bestAt < 0)
            {
                Log("river: no place along it holds a lake for it to end in; it flows on");
                return false;
            }
            TerminalFlood(bestAt, bestDam, bestContour, land, nearRiver, gw, gh, minX, minZ, true, out _);
            TruncateRiver(Math.Min(m_RvCount, bestAt + 3));
            return true;
        }

        /// <summary>
        /// One try (see TryTerminalLake): the lake below line vertex at, held by a ridge dam metres further down.
        /// commit: keep it (masks, level, ridge) and log it.
        /// </summary>
        private bool TerminalFlood(int at, float dam, float contour, float[] land, int[] nearRiver, int gw, int gh, float x0, float z0, bool commit, out float area)
        {
            area = 0f;
            float ex = m_RvX[at], ez = m_RvZ[at], level = m_RvSurf[at];
            // Downstream at E, and the ridge: across the course where it has run dam metres on.
            int dn = Math.Min(m_RvCount - 1, at + 2), up = Math.Max(0, at - 2);
            float ux = m_RvX[dn] - m_RvX[up], uz = m_RvZ[dn] - m_RvZ[up];
            float ul = Math.Max(1e-3f, (float)Math.Sqrt(ux * ux + uz * uz));
            ux /= ul;
            uz /= ul;
            int j = at;
            while (j + 1 < m_RvCount && m_RvS[j] - m_RvS[at] < dam)
            {
                j++;
            }
            if (m_RvS[j] - m_RvS[at] < dam - 100f || j + 1 >= m_RvCount)
            {
                m_TlWhy[0]++;
                return false;
            }
            float dx = m_RvX[j], dz = m_RvZ[j];
            float tx = m_RvX[j + 1] - m_RvX[j - 1], tz = m_RvZ[j + 1] - m_RvZ[j - 1];
            float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
            tx /= tl;
            tz /= tl;
            bool InBand(float px, float pz)
            {
                float along = (px - dx) * tx + (pz - dz) * tz, across = -(px - dx) * tz + (pz - dz) * tx;
                return Math.Abs(along) <= 100f && Math.Abs(across) <= 2500f;
            }
            int sx = (int)Math.Round((ex - x0) / kTlCell), sz = (int)Math.Round((ez - z0) / kTlCell);
            if (sx < 1 || sz < 1 || sx >= gw - 1 || sz >= gh - 1)
            {
                return false;
            }
            var lake = new bool[gw * gh];
            var wall = new bool[gw * gh];
            var queue = new Queue<int>();
            int start = sz * gw + sx;
            lake[start] = true;
            queue.Enqueue(start);
            int count = 0;
            // The river runs ~4 m under its valley floor, so the lake takes land up to the contour over its water (5-9
            // m) and lowers it (TerminalLake).
            float floodTo = level + contour;
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                count++;
                int cx = c % gw, cz = c / gw;
                for (int k = 0; k < 4; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    if (nx < 0 || nz < 0 || nx >= gw || nz >= gh)
                    {
                        m_TlWhy[1]++;
                        return false;
                    }
                    int nb = nz * gw + nx;
                    if (lake[nb] || land[nb] >= floodTo)
                    {
                        continue;
                    }
                    float px = x0 + nx * kTlCell, pz = z0 + nz * kTlCell;
                    if (!InMap(px, pz, 300f))
                    {
                        // Water at the map edge drains off it.
                        m_TlWhy[2]++;
                        return false;
                    }
                    // (The last 400 m above the mouth may have the lake beside it, or the flood cannot leave its
                    // start.)
                    if ((px - ex) * ux + (pz - ez) * uz < -40f || nearRiver[nb] < at - 8)
                    {
                        // Not up the river: it ends here.
                        continue;
                    }
                    if (InBand(px, pz))
                    {
                        wall[nb] = true;
                        continue;
                    }
                    lake[nb] = true;
                    queue.Enqueue(nb);
                    if (count > 8e6f / (kTlCell * kTlCell))
                    {
                        m_TlWhy[3]++;
                        return false;
                    }
                }
            }
            area = count * kTlCell * kTlCell;
            if (area < m_TlMinArea)
            {
                m_TlMaxSmall = Math.Max(m_TlMaxSmall, area);
                m_TlWhy[4]++;
                return false;
            }
            // The ridge: the wall cells and the band's cells next to them, raised to the crest where lower.
            float crest = level + kTlFreeboard;
            var ridge = new bool[gw * gh];
            int ridgeCells = 0;
            float tallest = 0f;
            for (int c = 0; c < wall.Length; c++)
            {
                if (!wall[c])
                {
                    continue;
                }
                int cx = c % gw, cz = c / gw;
                for (int oz = -3; oz <= 3; oz++)
                {
                    for (int ox = -3; ox <= 3; ox++)
                    {
                        int nx = cx + ox, nz = cz + oz;
                        if (nx < 0 || nz < 0 || nx >= gw || nz >= gh)
                        {
                            continue;
                        }
                        int nb = nz * gw + nx;
                        if (!ridge[nb] && land[nb] < crest && InBand(x0 + nx * kTlCell, z0 + nz * kTlCell))
                        {
                            ridge[nb] = true;
                            ridgeCells++;
                            tallest = Math.Max(tallest, crest - land[nb]);
                        }
                    }
                }
            }
            // About the ridge cells' area over its 200 m depth.
            float ridgeLen = ridgeCells * kTlCell * kTlCell / 200f;
            if (tallest > 25f || ridgeLen > 2500f)
            {
                m_TlWhy[5]++;
                return false;
            }
            if (!commit)
            {
                return true;
            }
            var mask = new float[gw * gh];
            var dam2 = new float[gw * gh];
            for (int c = 0; c < mask.Length; c++)
            {
                mask[c] = lake[c] ? 1f : 0f;
                dam2[c] = ridge[c] ? 1f : 0f;
            }
            var deep = (float[])mask.Clone();
            var tmp = new float[gw * gh];
            BlurRect(mask, tmp, gw, gh, 1);
            BlurRect(deep, tmp, gw, gh, 6);
            BlurRect(dam2, tmp, gw, gh, 2);
            // The ridge's blurred edge may not reach into the lake.
            for (int c = 0; c < dam2.Length; c++)
            {
                if (lake[c])
                {
                    dam2[c] = 0f;
                }
            }
            var rng = new Rng(m_Req.m_Seed ^ 0x3D7A11);
            m_TlMask = mask;
            m_TlDeep = deep;
            m_TlDam = dam2;
            m_TlW = gw;
            m_TlH = gh;
            m_TlX0 = x0;
            m_TlZ0 = z0;
            m_TlLevel = level;
            m_TlCrest = crest;
            m_TlBed = rng.Range(4f, 10f);
            m_TlContour = contour;
            float cxs = 0f, czs = 0f;
            for (int c = 0; c < lake.Length; c++)
            {
                if (lake[c])
                {
                    cxs += x0 + (c % gw) * kTlCell;
                    czs += z0 + (c / gw) * kTlCell;
                }
            }
            m_Out.m_RiverLakeCheck = DeepestPoint(lake, deep, gw, x0, z0, kTlCell, level);
            Log($"river: ends in a lake of {area / 1e6f:F1} km^2 at ({ex:F0},{ez:F0}), round ({cxs / count:F0},{czs / count:F0}), water {level:F1} m above sea, " +
                $"held by a ridge {dam:F0} m down the valley, up to {tallest:F0} m high and about {ridgeLen:F0} m long at ({dx:F0},{dz:F0})");
            return true;
        }

        /// <summary>The cell of a lake mask furthest in (its depth field highest), as (x, z, level) for the self-test.</summary>
        private static float[] DeepestPoint(bool[] lake, float[] deep, int w, float x0, float z0, float cell, float level)
        {
            int best = -1;
            for (int c = 0; c < lake.Length; c++)
            {
                if (lake[c] && (best < 0 || deep[c] > deep[best]))
                {
                    best = c;
                }
            }
            return best < 0 ? null : new[] { x0 + (best % w) * cell, z0 + (best / w) * cell, level };
        }

        /// <summary>Box blur of radius r over a w x h grid, rows then columns, in place (tmp: scratch).</summary>
        private static void BlurRect(float[] f, float[] tmp, int w, int h, int r)
        {
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int k = Math.Max(0, x - r); k <= Math.Min(w - 1, x + r); k++)
                    {
                        sum += f[z * w + k];
                        cnt++;
                    }
                    tmp[z * w + x] = sum / cnt;
                }
            }
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int k = Math.Max(0, z - r); k <= Math.Min(h - 1, z + r); k++)
                    {
                        sum += tmp[k * w + x];
                        cnt++;
                    }
                    f[z * w + x] = sum / cnt;
                }
            }
        }

        /// <summary>The terminal lake's grid field f at (x, z), 0 off the grid.</summary>
        private float TerminalField(float[] f, float x, float z)
        {
            float fx = (x - m_TlX0) / kTlCell, fz = (z - m_TlZ0) / kTlCell;
            if (fx < 0f || fz < 0f || fx > m_TlW - 1 || fz > m_TlH - 1)
            {
                return 0f;
            }
            int x0 = (int)fx, z0 = (int)fz;
            int x1 = Math.Min(m_TlW - 1, x0 + 1), z1 = Math.Min(m_TlH - 1, z0 + 1);
            float tx = fx - x0, tz = fz - z0;
            float a = f[z0 * m_TlW + x0] + (f[z0 * m_TlW + x1] - f[z0 * m_TlW + x0]) * tx;
            float b = f[z1 * m_TlW + x0] + (f[z1 * m_TlW + x1] - f[z1 * m_TlW + x0]) * tx;
            return a + (b - a) * tz;
        }

        /// <summary>
        /// Land h (above sea) at (x, z) with the terminal lake: the bed goes to 1 m under the water at the shore and 1
        /// + m_TlBed m further in (land up to the contour fully, up to 6 m more less and less); the ridge is raised to
        /// its crest with a little noise.
        /// </summary>
        private float ApplyTerminalLake(float x, float z, float h)
        {
            float m = TerminalField(m_TlMask, x, z);
            if (m > 1e-3f)
            {
                float target = m_TlLevel - 1f - m_TlBed * TerminalField(m_TlDeep, x, z);
                if (h > target)
                {
                    h -= (h - target) * m * (1f - SmoothStep(m_TlLevel + m_TlContour, m_TlLevel + m_TlContour + 6f, h));
                }
            }
            float d = TerminalField(m_TlDam, x, z);
            if (d > 1e-3f)
            {
                float crest = m_TlCrest + 1.5f * m_NMicro.Fbm(x / 300f + 4.4f, z / 300f - 9.1f, 2);
                if (h < crest)
                {
                    h += (crest - h) * Math.Min(1f, 1.5f * d);
                }
            }
            return h;
        }

        /// <summary>
        /// Whether (x, z) with land h is in the terminal lake (for start tiles and routes, before the hydrology).
        /// </summary>
        internal bool InTerminalLake(float x, float z, float h) => m_TlMask != null && h < m_TlLevel && TerminalField(m_TlMask, x, z) > 0.5f;

        /// <summary>Cuts the river line after its first count vertices (it ends in the terminal lake).</summary>
        private void TruncateRiver(int count)
        {
            if (count >= m_RvCount || count < 2)
            {
                return;
            }
            ResizeRiverArrays(count);
            if (m_Out.m_RiverLineLand != null && m_Out.m_RiverLineLand.Length > count)
            {
                float[] l = m_Out.m_RiverLineLand;
                Array.Resize(ref l, count);
                m_Out.m_RiverLineLand = l;
            }
            m_RvCount = count;
            m_RvHasGorge = false;
            for (int i = 0; i < count; i++)
            {
                m_RvHasGorge |= m_RvGorge[i] > 0.01f;
            }
        }
    }
}
