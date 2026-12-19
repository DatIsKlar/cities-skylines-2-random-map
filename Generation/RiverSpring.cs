using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Debug tally of why points were not springs: climbs, steep, no rise above, no high ground,
        /// notch.</summary>
        private readonly int[] m_SpringWhy = new int[5];

        /// <summary>Length (m) of one step between two neighbouring trace cells: kDiag3 cells on a diagonal, else 1.</summary>
        private static float PathStep(int a, int b)
        {
            int n = kTraceRes;
            return (a % n != b % n && a / n != b / n ? kDiag3 : 1f) * kTraceCell;
        }

        /// <summary>Distance (m) along the traced path to each of its cells, 0 at index `from` (and before it); `count` entries.</summary>
        private static float[] PathAlong(List<int> path, int count, int from = 0)
        {
            var along = new float[count];
            for (int i = from + 1; i < count; i++)
            {
                along[i] = along[i - 1] + PathStep(path[i - 1], path[i]);
            }
            return along;
        }

        private enum SpringSite { Ok, Outside, Climbs, TooSteep }

        /// <summary>
        /// The basic rules both spring choices share for path cell i: 1 km inside the map, not in a hollow (the ground
        /// within 400 m below may not rise over it), and a mountain stream may fall up to 9 % over its first 400 m (at 2 %
        /// springs ended up far out in the meadow). The kSpringRise test and the m_SpringWhy tally stay in ChooseSpring.
        /// </summary>
        private SpringSite CheckSpringSite(List<int> path, float[] h, float[] along, int i, out int c, out int cx, out int cz)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            c = path[i];
            cx = c % n;
            cz = c / n;
            if (!InMap(-half + (cx + 0.5f) * kTraceCell, -half + (cz + 0.5f) * kTraceCell, 1000f))
            {
                return SpringSite.Outside;
            }
            int j = i;
            bool climbs = false;
            while (j < m - 1 && along[j] - along[i] < 400f)
            {
                j++;
                climbs |= h[path[j]] > h[c] + 2f;
            }
            if (climbs)
            {
                return SpringSite.Climbs;
            }
            return (h[c] - h[path[j]]) / Math.Max(1f, along[j] - along[i]) > 0.9f * kRiverMaxGradeHead ? SpringSite.TooSteep : SpringSite.Ok;
        }

        /// <summary>Fills high[c] (the highest land within 1.5 km, NaN: unknown) on first use.</summary>
        private static void CacheHighGround(float[] high, float[] h, int c, int cx, int cz)
        {
            if (float.IsNaN(high[c]))
            {
                high[c] = LocalMaxHeight(h, kTraceRes, cx, cz, (int)(1500f / kTraceCell));
            }
        }

        /// <summary>
        /// Where a river rising on the map starts. Walking down its valley from the top of the traced stream: the first
        /// point 1 km inside the map, not in a hollow or notch (land over the next 400 m no higher, over 1.5 km at most
        /// 12 m higher), whose floor falls at most 0.9 kRiverMaxGradeHead over 400 m (steeper, the game's water runs off
        /// and shows as puddles), at the foot of the slope (course rises kSpringRise within 1 km above), under high ground
        /// (land within 1.5 km kSpringRelief above, course climbing a third of that or 100 m within 2.5 km), with 4 km of
        /// stream below it on the map. -1 if none. high caches the highest land within 1.5 km per cell (NaN: unknown).
        /// </summary>
        private int ChooseSpring(List<int> path, float[] h, int exitAt, float[] high, bool[] isSea)
        {
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            if (exitAt < 0)
            {
                exitAt = m - 1;
            }
            float[] along = PathAlong(path, m);
            for (int i = 0; i < exitAt; i++)
            {
                if (along[exitAt] - along[i] < 4000f)
                {
                    break;
                }
                SpringSite site = CheckSpringSite(path, h, along, i, out int c, out int cx, out int cz);
                if (site == SpringSite.Outside)
                {
                    continue;
                }
                if (site != SpringSite.Ok)
                {
                    m_SpringWhy[site == SpringSite.Climbs ? 0 : 1]++;
                    continue;
                }
                // Under the slope the stream comes down: its own course rises kSpringRise within 1 km above.
                // (Any high ground nearby passed springs on flat land with a lone hill in view.)
                float rise = 0f;
                for (int k = i - 1; k >= 0 && along[i] - along[k] <= 1000f; k--)
                {
                    rise = Math.Max(rise, h[path[k]] - h[c]);
                }
                if (rise < kSpringRise)
                {
                    m_SpringWhy[2]++;
                    continue;
                }
                CacheHighGround(high, h, c, cx, cz);
                // ...and the stream comes from that high ground: within 2.5 km its course climbs a third of the way up,
                // or 100 m.
                float relief = high[c] - h[c], climb = 0f;
                for (int k = i - 1; k >= 0 && along[i] - along[k] <= 2500f; k--)
                {
                    climb = Math.Max(climb, h[path[k]] - h[c]);
                }
                // Not in a notch: over its first 1.5 km the river lies at most 12 m under the land (Entrenchment).
                // Further down, the valley is widened where it cuts high ground (ValleyWidths).
                if (relief < kSpringRelief || climb < Math.Min(relief / 3f, 100f))
                {
                    m_SpringWhy[3]++;
                    continue;
                }
                if (Entrenchment(path, i, h, isSea, 1500f) <= 12f)
                {
                    if (DebugRiver)
                    {
                        float r3 = 0f, r6 = 0f;
                        for (int k = i - 1; k >= 0 && along[i] - along[k] <= 600f; k--)
                        {
                            r6 = Math.Max(r6, h[path[k]] - h[c]);
                            if (along[i] - along[k] <= 300f) r3 = Math.Max(r3, h[path[k]] - h[c]);
                        }
                        Log($"river: spring test passed at ({-half + (cx + 0.5f) * kTraceCell:F0},{-half + (cz + 0.5f) * kTraceCell:F0}): course rises {r3:F0} m in 300 m, {r6:F0} m in 600 m, {rise:F0} m in 1 km, {climb:F0} m in 2.5 km above; land within 1.5 km {relief:F0} m higher");
                    }
                    return i;
                }
                m_SpringWhy[4]++;
            }
            return -1;
        }

        /// <summary>
        /// spring-high-pick: when no point of the stream passes ChooseSpring, the point with the most high ground within
        /// 1.5 km above it among those that keep the basic rules (inside the map by 1 km, 4 km of stream below, no
        /// hollow, gentle first 400 m, not in a notch). -1 if the best has under kSpringPickRelief or none (no weaker spring: that grew rivers on riverless maps).
        /// </summary>
        private int ChooseSpringHigh(List<int> path, float[] h, int exitAt, float[] high, bool[] isSea)
        {
            int m = path.Count;
            if (exitAt < 0)
            {
                exitAt = m - 1;
            }
            float[] along = PathAlong(path, m);
            int best = -1;
            float bestRelief = kSpringPickRelief;
            for (int i = 0; i < exitAt; i++)
            {
                if (along[exitAt] - along[i] < 4000f)
                {
                    break;
                }
                if (CheckSpringSite(path, h, along, i, out int c, out int cx, out int cz) != SpringSite.Ok)
                {
                    continue;
                }
                CacheHighGround(high, h, c, cx, cz);
                float relief = high[c] - h[c];
                if (relief > bestRelief && Entrenchment(path, i, h, isSea, 1500f) <= 12f)
                {
                    bestRelief = relief;
                    best = i;
                }
            }
            if (DebugRiver)
            {
                Log($"river: spring-high-pick {(best >= 0 ? $"at path index {best}, land {bestRelief:F0} m higher within 1.5 km" : "found no point")}");
            }
            return best;
        }

        /// <summary>
        /// The river's water from from to to: never rising downstream, at most kRiverFillDepth over the target (deeper
        /// hollows become lakes on the river), as close to the target as that allows (higher rims are cut).
        /// Before from: the target.
        /// </summary>
        private static void FillLimitedSurface(float[] target, int from, int to, float[] surf)
        {
            var upper = new float[to + 1];
            float u = float.MaxValue;
            for (int i = 0; i <= to; i++)
            {
                if (i >= from)
                {
                    u = Math.Min(u, target[i] + kRiverFillDepth);
                }
                upper[i] = i < from ? target[i] : u;
            }
            surf[to] = Math.Min(upper[to], target[to]);
            for (int i = to - 1; i >= 0; i--)
            {
                surf[i] = i < from ? target[i] : Math.Min(upper[i], Math.Max(target[i], surf[i + 1]));
            }
        }

        /// <summary>
        /// Constrained breaching (Lindsay's hybrid): where the graded water lies more than the breach cap under the
        /// land further down, it is raised, so behind a rim it stands at most the cap below it. The cap is the smallest
        /// of 30-200 m that keeps the water within kAlluvialMax over the land behind. If none fits (deep mountain
        /// hollows), the river cuts through in a gorge (m_RvGorge).
        /// </summary>
        private void CapBreach(float[] target, float[] surf, int from, int to)
        {
            if (to - from < 2)
            {
                return;
            }
            var raised = new float[to + 1];
            foreach (float cap in new[] { kBreachCap, 40f, 55f, 75f, 100f, 140f, 200f })
            {
                float rim = float.MinValue, over = 0f;
                for (int i = to; i >= from; i--)
                {
                    rim = Math.Max(rim, target[i] - cap);
                    raised[i] = Math.Max(surf[i], rim);
                    over = Math.Max(over, raised[i] - target[i]);
                }
                if (over <= kAlluvialMax)
                {
                    for (int i = from; i <= to; i++)
                    {
                        surf[i] = raised[i];
                    }
                    return;
                }
            }
            Log($"river: CapBreach found no cap fitting kAlluvialMax over {to - from + 1} points (gorge)");
        }

        /// <summary>The width coefficient W1 (m at 1 km^2): 10 m, scaled by the square root of the region's water scale
        /// (width follows discharge^0.5, and a dry region sheds less water per km^2): Desert 7 m, wet regions 10-10.5 m.</summary>
        private float W1()
        {
            return 10f * (float)Math.Sqrt(m_Out.m_Biome?.m_WaterScale ?? 1f);
        }

        /// <summary>
        /// Half-width along the line from the catchment of the nearest traced cell (width grows as area^0.3-0.5 and
        /// steps up at tributaries). A river rising on the map is W1 * (A/km^2)^0.4 wide (W1 = 10 m: 10 m at 1 km^2, 63 m at
        /// 100), counted from its spring, capped at the style's width. One flowing in starts at the style's width and
        /// grows as (A / A at the edge)^0.4, at most +25 %. Steps ease in over about eight widths (the blend runs ds / 8w).
        /// </summary>
        private float[] RiverWidths(List<int> path, int[] acc, List<float> xs, List<float> zs, float[] along, int first, int entryAt, out float[] area)
        {
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = xs.Count;
            float cellKm2 = kTraceCell * kTraceCell / 1e6f;
            area = new float[m];
            int k = 0;
            for (int i = 0; i < m; i++)
            {
                // Walk down the path with the line, so a bend never matches a stretch further on.
                float Dist2At(int j)
                {
                    float px = -half + (path[j] % n + 0.5f) * kTraceCell - xs[i], pz = -half + (path[j] / n + 0.5f) * kTraceCell - zs[i];
                    return px * px + pz * pz;
                }
                float best = Dist2At(k);
                int lim = Math.Min(path.Count, k + 40);
                for (int j = k + 1; j < lim; j++)
                {
                    float d2 = Dist2At(j);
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
                        float d2 = Dist2At(j);
                        if (d2 < best)
                        {
                            best = d2;
                            k = j;
                        }
                    }
                }
                area[i] = acc[path[k]] * cellKm2;
            }
            float style = m_P.m_RiverHalfWidth;
            var target = new float[m];
            for (int i = 0; i < m; i++)
            {
                if (m_RvSpring)
                {
                    float a0 = area[first];
                    float a = Math.Max(0f, area[i] - a0) + Math.Min(a0, 1f);
                    target[i] = Clamp(W1() * (float)Math.Pow(a, 0.4), kMinHalfWidth, style);
                }
                else
                {
                    float a0 = Math.Max(cellKm2, area[Math.Min(entryAt, m - 1)]);
                    target[i] = Clamp(style * (float)Math.Pow(area[i] / a0, 0.4), kMinHalfWidth, 1.25f * style);
                }
            }
            var w = new float[m];
            int start = m_RvSpring ? first : 0;
            w[start] = target[start];
            for (int i = start + 1; i < m; i++)
            {
                float ds = along[i] - along[i - 1];
                w[i] = w[i - 1] + (target[i] - w[i - 1]) * Math.Min(1f, ds / (8f * w[i - 1]));
            }
            for (int i = 0; i < start; i++)
            {
                w[i] = w[start];
            }
            return w;
        }

        /// <summary>
        /// A graded river from index from to to: the highest concave profile under the water (its lower convex hull
        /// along the river), steep near the head and flattening downstream. Only cuts, never raises. Without grading
        /// the water lay flat for km and then dropped in rapids. end: the level at to (sea level at a mouth); NaN for a
        /// river leaving the map at its own level, which then falls at least kRiverMinGrade throughout, but never below
        /// sea level, nor more than maxDrop below its level at to (dropOnlyBelowSea: maxDrop counts only when the minimum
        /// grade asks for a level below sea level). Returns the exit level the minimum grade asked for before those
        /// limits (NaN when end was given).
        /// </summary>
        private static float GradeSurface(float[] along, float[] surf, int from, int to, float end, float maxDrop = float.PositiveInfinity,
            bool dropOnlyBelowSea = false)
        {
            float wanted = float.NaN;
            if (to - from < 2)
            {
                return wanted;
            }
            if (float.IsNaN(end))
            {
                // At least kRiverMinGrade below every point above it, so the convex profile falls at least that
                // everywhere.
                end = surf[to];
                for (int i = from; i < to; i++)
                {
                    end = Math.Min(end, surf[i] - kRiverMinGrade * (along[to] - along[i]));
                }
                wanted = end;
                float lowest = dropOnlyBelowSea && wanted >= 0f ? 0f : Math.Max(0f, surf[to] - maxDrop);
                end = Math.Max(lowest, end);
            }
            surf[to] = end;
            var hull = new List<int>();
            for (int i = from; i <= to; i++)
            {
                while (hull.Count >= 2)
                {
                    int a = hull[hull.Count - 2], b = hull[hull.Count - 1];
                    float cross = (along[b] - along[a]) * (surf[i] - surf[a]) - (surf[b] - surf[a]) * (along[i] - along[a]);
                    if (cross > 0f)
                    {
                        break;
                    }
                    hull.RemoveAt(hull.Count - 1);
                }
                hull.Add(i);
            }
            for (int k = 0; k + 1 < hull.Count; k++)
            {
                int a = hull[k], b = hull[k + 1];
                for (int i = a + 1; i < b; i++)
                {
                    surf[i] = surf[a] + (surf[b] - surf[a]) * (along[i] - along[a]) / Math.Max(1e-3f, along[b] - along[a]);
                }
            }
            return wanted;
        }

        /// <summary>
        /// How deep the river along the path from start to outlet would lie under the land (m). Its water is the land
        /// less kRiverIncision, never rising downstream, climbing from the outlet at most kRiverMaxGrade
        /// (kRiverMaxGradeHead near the start). Steep valleys or rims to cut through make a canyon. measureLen: only
        /// the first metres count.
        /// </summary>
        private static float Entrenchment(List<int> path, int start, float[] h, bool[] isSea, float measureLen = float.MaxValue) =>
            Entrenchment(path, start, h, isSea, measureLen, out _);

        /// <summary>excess: the cut beyond kBreachCap summed along the river (m^2): how much gorge it needs.</summary>
        private static float Entrenchment(List<int> path, int start, float[] h, bool[] isSea, float measureLen, out float excess)
        {
            excess = 0f;
            int n = kTraceRes;
            float half = GenRequest.kWorldHalf;
            int m = path.Count;
            // From where it is on the map (a river flowing in: from where it enters).
            while (start < m - 1 && !InMap(-half + (path[start] % n + 0.5f) * kTraceCell, -half + (path[start] / n + 0.5f) * kTraceCell, 0f))
            {
                start++;
            }
            int end = m - 1;
            for (int k = start; k < m; k++)
            {
                int c = path[k];
                if (isSea[c] || !InMap(-half + (c % n + 0.5f) * kTraceCell, -half + (c / n + 0.5f) * kTraceCell, 0f))
                {
                    end = k;
                    break;
                }
            }
            if (end <= start)
            {
                return 0f;
            }
            var target = new float[end + 1];
            for (int k = start; k <= end; k++)
            {
                target[k] = Math.Max(0f, h[path[k]]) - kRiverIncision;
            }
            var water = new float[end + 1];
            FillLimitedSurface(target, start, end, water);
            float outletLevel = isSea[path[end]] || h[path[end]] <= kHighExit ? 0f : water[end];
            float[] along = PathAlong(path, end + 1, start);
            float limit = outletLevel;
            float worst = 0f;
            for (int k = end; k >= start; k--)
            {
                if (k < end)
                {
                    // As in BuildRiverLine: steeper near the head, easing within 1.5 km.
                    float cap = kRiverMaxGradeHead + (kRiverMaxGrade - kRiverMaxGradeHead) * SmoothStep(0f, 1500f, along[k]);
                    limit += cap * (along[k + 1] - along[k]);
                }
                float w = Math.Min(water[k], limit);
                if (along[k] <= measureLen)
                {
                    float under = Math.Max(0f, h[path[k]]) - kRiverIncision - w;
                    worst = Math.Max(worst, under);
                    if (k < end)
                    {
                        excess += Math.Max(0f, under - kBreachCap) * (along[k + 1] - along[k]);
                    }
                }
            }
            return worst;
        }

        /// <summary>Natural land (trace grid, bilinear), metres above sea.</summary>
        private static float TraceHeight(float[] h, float x, float z)
        {
            int n = kTraceRes;
            float fx = Clamp((x + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, n - 1.001f);
            float fz = Clamp((z + GenRequest.kWorldHalf) / kTraceCell - 0.5f, 0f, n - 1.001f);
            int x0 = (int)fx, z0 = (int)fz;
            float tx = fx - x0, tz = fz - z0;
            float a = h[z0 * n + x0] + (h[z0 * n + x0 + 1] - h[z0 * n + x0]) * tx;
            float b = h[(z0 + 1) * n + x0] + (h[(z0 + 1) * n + x0 + 1] - h[(z0 + 1) * n + x0]) * tx;
            return a + (b - a) * tz;
        }

        private static bool InMap(float x, float z, float margin) => Math.Abs(x) < kHalf - margin && Math.Abs(z) < kHalf - margin;
    }
}
