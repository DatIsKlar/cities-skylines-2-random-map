using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>
        /// The river comes out of a lake (a hollow on its course or one dug at its head): gentler inflow.
        /// </summary>
        private bool m_RvLakeHead;

        /// <summary>
        /// The river comes out of a hollow on its course (FindHollowAbove): its head stays at the outlet.
        /// </summary>
        private bool m_RvHollowHead;

        /// <summary>
        /// The head lake (TryHeadLake) on a 28 m grid from (m_HlX0, m_HlZ0), m_HlRes across: its soft mask (m_HlMask),
        /// a wider blur for depth (m_HlDeep), water level above sea, drowning contour and centre depth. Null mask:
        /// none.
        /// </summary>
        private float[] m_HlMask, m_HlDeep;
        private int m_HlRes;
        private float m_HlX0, m_HlZ0, m_HlL, m_HlC, m_HlD;
        private const float kHlCell = 28f;

        /// <summary>
        /// Where a river out of a lake starts (the lake's outlet). Walking down from the stream's top: the first point
        /// 1 km inside the map with 4 km of stream below it, not in a hollow or notch, on a valley floor falling at
        /// most 5 % over the next 400 m and rising at most 12 % over the 400 m above. No high ground needed. -1 if
        /// none.
        /// </summary>
        private int ChooseLakeHead(List<int> path, float[] h, int exitAt, bool[] isSea)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            if (exitAt < 0)
            {
                exitAt = m - 1;
            }
            var along = new float[m];
            for (int i = 1; i < m; i++)
            {
                int a = path[i - 1], b = path[i];
                along[i] = along[i - 1] + (a % n != b % n && a / n != b / n ? kDiag3 : 1f) * kTraceCell;
            }
            for (int i = 0; i < exitAt; i++)
            {
                if (along[exitAt] - along[i] < 4000f)
                {
                    break;
                }
                int c = path[i];
                if (!InMap(-half + (c % n + 0.5f) * kTraceCell, -half + (c / n + 0.5f) * kTraceCell, 1000f))
                {
                    continue;
                }
                int j = i;
                bool climbs = false;
                while (j < m - 1 && along[j] - along[i] < 400f)
                {
                    j++;
                    climbs |= h[path[j]] > h[c] + 2f;
                }
                if (climbs || (h[c] - h[path[j]]) / Math.Max(1f, along[j] - along[i]) > 0.05f)
                {
                    continue;
                }
                float rise = 0f;
                for (int k = i - 1; k >= 0 && along[i] - along[k] <= 400f; k--)
                {
                    rise = Math.Max(rise, h[path[k]] - h[c]);
                }
                if (rise > 0.12f * 400f)
                {
                    continue;
                }
                if (Entrenchment(path, i, h, isSea, 1500f) <= 12f)
                {
                    if (DebugRiver)
                    {
                        Log($"river: lake head test passed at ({-half + (c % n + 0.5f) * kTraceCell:F0},{-half + (c / n + 0.5f) * kTraceCell:F0}): rises {rise:F0} m in 400 m above");
                    }
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// A hollow on the stream's course within 2.5 km above its head (above: course from top down to the head), so
        /// the river can come out of it. Needs 2 m more than the lake minimum depth, 0.05 km2 (16 trace cells), the
        /// outlet 800 m inside the map, and the course falling at most 9 % over 400 m below the outlet (steeper, the
        /// game's water runs off). Returns the index in above of the outlet, or -1. TryHeadLake joins the two.
        /// </summary>
        private int FindHollowAbove(List<int> above, float[] h, out float area, out float depth)
        {
            area = 0f;
            depth = 0f;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = above.Count;
            if (m < 3)
            {
                return -1;
            }
            float Step(int a, int b) => (a % n != b % n && a / n != b / n ? kDiag3 : 1f) * kTraceCell;
            int top = m - 1;
            float up = 0f;
            while (top > 0)
            {
                up += Step(above[top - 1], above[top]);
                if (up > 2500f)
                {
                    break;
                }
                top--;
            }
            int x0 = int.MaxValue, x1 = int.MinValue, z0 = int.MaxValue, z1 = int.MinValue;
            for (int k = top; k < m; k++)
            {
                int c = above[k];
                x0 = Math.Min(x0, c % n);
                x1 = Math.Max(x1, c % n);
                z0 = Math.Min(z0, c / n);
                z1 = Math.Max(z1, c / n);
            }
            const int kMargin = 30;
            x0 = Math.Max(0, x0 - kMargin);
            z0 = Math.Max(0, z0 - kMargin);
            x1 = Math.Min(n - 1, x1 + kMargin);
            z1 = Math.Min(n - 1, z1 + kMargin);
            int ww = x1 - x0 + 1, wh = z1 - z0 + 1;
            int Local(int c) => (c / n - z0) * ww + (c % n - x0);
            int Global(int l) => (l / ww + z0) * n + (l % ww + x0);
            // Priority flood from the window's border: fill = the level each cell's water would stand at.
            var fill = new float[ww * wh];
            var done = new bool[ww * wh];
            var hl = new float[ww * wh];
            for (int l = 0; l < ww * wh; l++)
            {
                hl[l] = h[Global(l)];
                int lx = l % ww, lz = l / ww;
                if (lx == 0 || lz == 0 || lx == ww - 1 || lz == wh - 1)
                {
                    fill[l] = hl[l];
                    done[l] = true;
                }
            }
            FillFlood(hl, fill, done, ww, wh);
            var seen = new bool[ww * wh];
            var queue = new Queue<int>();
            for (int k = m - 2; k >= top; k--)
            {
                int l0 = Local(above[k]);
                if (seen[l0] || fill[l0] - h[above[k]] < 1f)
                {
                    continue;
                }
                // The hollow: cells under their rim connected to this one.
                int count = 0;
                float deepest = 0f;
                bool nearEdge = false;
                seen[l0] = true;
                queue.Enqueue(l0);
                while (queue.Count > 0)
                {
                    int l = queue.Dequeue();
                    count++;
                    deepest = Math.Max(deepest, fill[l] - h[Global(l)]);
                    int lx = l % ww, lz = l / ww;
                    for (int d = 0; d < 8; d++)
                    {
                        int nx = lx + kDx[d], nz = lz + kDz[d];
                        if (nx < 0 || nz < 0 || nx >= ww || nz >= wh)
                        {
                            continue;
                        }
                        int nb = nz * ww + nx;
                        if (!seen[nb] && fill[nb] - h[Global(nb)] > 0.3f)
                        {
                            seen[nb] = true;
                            queue.Enqueue(nb);
                            int g = Global(nb);
                            nearEdge |= !InMap(-half + (g % n + 0.5f) * kTraceCell, -half + (g / n + 0.5f) * kTraceCell, 300f);
                        }
                    }
                }
                // Deep enough to stay a lake once the outlet cuts its rim 1-2 m (shallower hollows are filled by the
                // hydrology), and not touching the map edge, where the game's water drains off.
                if (deepest < LakeRules.MinDepth(LakeKind.Head, m_P) || count < 16 || nearEdge)
                {
                    continue;
                }
                int j = k + 1;
                int oc = above[j];
                if (!InMap(-half + (oc % n + 0.5f) * kTraceCell, -half + (oc / n + 0.5f) * kTraceCell, 800f))
                {
                    return -1;
                }
                // The fall below the outlet, down to the head at most (the head passed the steepness test itself).
                float run = 0f, fall = 0f;
                for (int q = j; q + 1 < m && run < 400f; q++)
                {
                    run += Step(above[q], above[q + 1]);
                    fall = Math.Max(fall, h[oc] - h[above[q + 1]]);
                }
                if (fall / Math.Max(400f, run) > 0.9f * kRiverMaxGradeHead)
                {
                    if (DebugRiver)
                    {
                        Log($"river: hollow above the head left out: the course falls {fall:F0} m in {run:F0} m below its outlet");
                    }
                    return -1;
                }
                area = count * kTraceCell * kTraceCell;
                depth = deepest;
                return j;
            }
            return -1;
        }

        /// <summary>How far down the river (in 50 m vertices) a head lake is looked for (was 40 = 2 km).</summary>
        private const int kHeadSearchMax = 80;

        /// <summary>
        /// The lake a river comes out of: land upstream of its head (line vertex at) flooded up to a contour over the
        /// river's water; false if none fits. commit: keep it. The lake is every 28 m cell within 1.5 km reachable over
        /// land under the contour and at most 40 m downstream of the head, so it follows the valley. For a hollow the
        /// contour is 2.5 m, enough to drown the sill between river and hollow. Otherwise it rises from 2 m in 1 m
        /// steps until the lake covers 0.15-0.6 km2 (at most 10 m).
        /// </summary>
        private bool TryHeadLake(int at, bool hollow, bool commit) => TryHeadLake(at, hollow, commit, out _);

        private bool TryHeadLake(int at, bool hollow, bool commit, out float lakeArea)
        {
            lakeArea = 0f;
            float hx = m_RvX[at], hz = m_RvZ[at];
            int dn = Math.Min(m_RvCount - 1, at + 4);
            float ux = hx - m_RvX[dn], uz = hz - m_RvZ[dn];
            float ul = Math.Max(1e-3f, (float)Math.Sqrt(ux * ux + uz * uz));
            ux /= ul;
            uz /= ul;
            float level = m_RvSurf[at];
            int r = (int)(1500f / kHlCell);
            int res = 2 * r + 1;
            float x0 = hx - r * kHlCell, z0 = hz - r * kHlCell;
            var land = new float[res * res];
            Parallel.For(0, res, zi =>
            {
                for (int xi = 0; xi < res; xi++)
                {
                    // At full detail (the coarse layers stand metres higher round heads), without the river's valley
                    // (built later).
                    land[zi * res + xi] = Shape(x0 + xi * kHlCell, z0 + zi * kHlCell, lod: false);
                }
            });
            // lake-head-fix: where a later stretch of the river itself (over 300 m of river on, its water 2 m+ under the
            // lake's) comes back within reach of the lake, the river's carving breaches the rim and drains the lake.
            bool[] riverReach = null;
            if (!m_Req.Flag(Flags.NoLakeHeadFix))
            {
                riverReach = new bool[res * res];
                float along = 0f;
                for (int j = at + 1; j < m_RvCount; j++)
                {
                    along += Dist(m_RvX[j - 1], m_RvZ[j - 1], m_RvX[j], m_RvZ[j]);
                    if (along < 300f || m_RvSurf[j] > level - 2f)
                    {
                        continue;
                    }
                    float reach = m_RvW[j] + 100f;
                    int cr = (int)Math.Ceiling(reach / kHlCell);
                    int ci = (int)Math.Round((m_RvX[j] - x0) / kHlCell), cj = (int)Math.Round((m_RvZ[j] - z0) / kHlCell);
                    for (int oz = -cr; oz <= cr; oz++)
                    {
                        for (int ox = -cr; ox <= cr; ox++)
                        {
                            int qx = ci + ox, qz = cj + oz;
                            if (qx >= 0 && qz >= 0 && qx < res && qz < res && ox * ox + oz * oz <= cr * cr)
                            {
                                riverReach[qz * res + qx] = true;
                            }
                        }
                    }
                }
            }
            var rng = new Rng(m_Req.m_Seed ^ 0x7E4D1);
            float targetArea = hollow ? 0f : rng.Range(150000f, 600000f);
            float depth = hollow ? 3f : rng.Range(4f, 10f);
            var lake = new bool[res * res];
            var queue = new Queue<int>();
            // Flood at one contour: cells reached, and whether it leaks (land under the water +1 m it may not take:
            // beyond 2 km, within 300 m of the map edge, or over 100 m downstream of the head).
            int Flood(float contour, out bool leak)
            {
                leak = false;
                Array.Clear(lake, 0, lake.Length);
                int start = r * res + r;
                lake[start] = true;
                queue.Enqueue(start);
                int count = 0;
                while (queue.Count > 0)
                {
                    int c = queue.Dequeue();
                    count++;
                    int cx = c % res, cz = c / res;
                    for (int k = 0; k < 4; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= res || nz >= res)
                        {
                            leak = true;
                            continue;
                        }
                        int nb = nz * res + nx;
                        if (lake[nb] || land[nb] >= level + contour)
                        {
                            continue;
                        }
                        float dx = (nx - r) * kHlCell, dz = (nz - r) * kHlCell;
                        float down = -(dx * ux + dz * uz);
                        bool outward = dx * dx + dz * dz > 1500f * 1500f || !InMap(x0 + nx * kHlCell, z0 + nz * kHlCell, 300f);
                        if (outward || down > 40f)
                        {
                            // Left out, it is not lowered and holds the lake back, unless it lies under the water (+1 m
                            // for the soft edge).
                            leak |= land[nb] < level + 1f && (outward || dx * dx + dz * dz > 100f * 100f);
                            continue;
                        }
                        if (riverReach != null && riverReach[nb])
                        {
                            leak = true;
                        }
                        lake[nb] = true;
                        queue.Enqueue(nb);
                    }
                }
                return count;
            }
            // Hollow: the highest contour up to 2.5 m that joins it without a leak. Dug: rise from 2 m until the lake
            // is big enough, as long as it does not leak (at most 20 m).
            float contour = 0f, area = 0f;
            // (12-20 m: a steep mountain head, where only a strip lies within 10 m of the water: a tarn in a deep
            // hollow.)
            float[] tries = hollow ? new[] { 2.5f, 2f, 1.5f, 1f, 0.5f } : new[] { 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f, 10f, 12f, 14f, 17f, 20f };
            foreach (float tc in tries)
            {
                int count = Flood(tc, out bool leak);
                if (leak)
                {
                    if (hollow)
                    {
                        continue;
                    }
                    break;
                }
                contour = tc;
                area = count * kHlCell * kHlCell;
                if (hollow || area >= targetArea)
                {
                    break;
                }
            }
            lakeArea = area;
            // At least 0.05 km2: smaller ones never reach full depth under the soft edge.
            if (contour <= 0f || area < LakeRules.MinArea(LakeKind.Head, m_P))
            {
                return false;
            }
            if (!commit)
            {
                return true;
            }
            Flood(contour, out _);
            // Widen by two cells before the blur: a one-cell neck kept a fifth of its strength, so the far part stayed
            // a separate hollow and was filled. Land over the contour is not lowered anyway.
            var mask = new float[res * res];
            for (int zi = 0; zi < res; zi++)
            {
                for (int xi = 0; xi < res; xi++)
                {
                    float dx = (xi - r) * kHlCell, dz = (zi - r) * kHlCell;
                    if (-(dx * ux + dz * uz) > 40f || !InMap(x0 + xi * kHlCell, z0 + zi * kHlCell, 300f))
                    {
                        continue;
                    }
                    bool near = false;
                    for (int oz = -2; oz <= 2 && !near; oz++)
                    {
                        for (int ox = -2; ox <= 2; ox++)
                        {
                            int qx = xi + ox, qz = zi + oz;
                            if (qx >= 0 && qz >= 0 && qx < res && qz < res && lake[qz * res + qx])
                            {
                                near = true;
                                break;
                            }
                        }
                    }
                    mask[zi * res + xi] = near ? 1f : 0f;
                }
            }
            var deep = (float[])mask.Clone();
            var tmp = new float[res * res];
            BoxBlurGrid(mask, tmp, res, 2);
            BoxBlurGrid(deep, tmp, res, 5);
            m_HlMask = mask;
            m_HlDeep = deep;
            m_Out.m_RiverLakeCheck = DeepestPoint(lake, deep, res, x0, z0, kHlCell, level);
            m_HlRes = res;
            m_HlX0 = x0;
            m_HlZ0 = z0;
            m_HlL = level;
            m_HlC = contour;
            m_HlD = depth;
            float sx = 0f, sz = 0f;
            int sc = 0;
            for (int i = 0; i < lake.Length; i++)
            {
                if (lake[i])
                {
                    sx += x0 + (i % res) * kHlCell;
                    sz += z0 + (i / res) * kHlCell;
                    sc++;
                }
            }
            // Export for the sweep's detectors (no effect on generation): centre, water level above sea, planned area;
            // and the lake's 28 m cell centres as x, z pairs.
            m_Out.m_HeadLake = new[] { sx / sc, sz / sc, level, area };
            var headCells = new float[sc * 2];
            for (int i = 0, o = 0; i < lake.Length; i++)
            {
                if (lake[i])
                {
                    headCells[o++] = x0 + (i % res) * kHlCell;
                    headCells[o++] = z0 + (i / res) * kHlCell;
                }
            }
            m_Out.m_HeadLakeCells = headCells;
            Log((hollow
                ? $"river: hollow joined to the head, land up to {contour:F1} m over the river's water there drowned ({area / 1e6f:F2} km^2 reached)"
                : $"river: comes out of a lake at its head, {area / 1e6f:F2} km^2 up to {contour:F0} m over the river's water there, {depth:F0} m deep")
                + $", round ({sx / sc:F0},{sz / sc:F0}), water {level:F1} m above sea");
            return true;
        }

        /// <summary>Box blur of radius rad, rows then columns, in place (tmp: scratch).</summary>
        private static void BoxBlurGrid(float[] f, float[] tmp, int n, int rad)
        {
            BoxBlur(f, tmp, n, rad, true);
            BoxBlur(tmp, f, n, rad, false);
        }

        /// <summary>The head lake's mask (or depth field) at (x, z), 0 off its grid.</summary>
        private float HeadLakeField(float[] f, float x, float z)
        {
            float fx = (x - m_HlX0) / kHlCell, fz = (z - m_HlZ0) / kHlCell;
            if (fx < 0f || fz < 0f || fx > m_HlRes - 1 || fz > m_HlRes - 1)
            {
                return 0f;
            }
            return BilinearN(f, m_HlRes, fx, fz);
        }

        /// <summary>
        /// Land h (above sea) at (x, z) with the head lake: under the mask, land up to the contour goes to 1 m under
        /// the water at the shore and 1 + m_HlD m further in; land up to 6 m over the contour less and less. The soft
        /// mask edge makes the shore a slope. Never raises.
        /// </summary>
        private float HeadLake(float x, float z, float h)
        {
            float m = HeadLakeField(m_HlMask, x, z);
            if (m <= 1e-3f)
            {
                return h;
            }
            float target = m_HlL - 1f - m_HlD * HeadLakeField(m_HlDeep, x, z);
            if (h <= target)
            {
                return h;
            }
            float w = m * (1f - SmoothStep(m_HlL + m_HlC, m_HlL + m_HlC + 6f, h));
            return h - (h - target) * w;
        }

        /// <summary>
        /// Whether (x, z) with land h is in the head lake (for start tiles and routes, before the hydrology).
        /// </summary>
        internal bool InHeadLake(float x, float z, float h) => m_HlMask != null && h < m_HlL && HeadLakeField(m_HlMask, x, z) > 0.5f;
    }
}
