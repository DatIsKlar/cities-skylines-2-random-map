using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    /// <summary>
    /// Opt-in flags route-lakes and route-filled (reports/closed/Rail routing item 5 + C1 2026-12-10.md):
    /// the route grid runs the hydrology's lake-or-fill decision (priority flood with the sea and the river's water
    /// surface as outlets, basins = cells under their spill level, pools = basin cells under the lake level,
    /// LakeRules.Admits) on the 56 m grid. A pool the hydrology keeps is a lake for the router (m_RouteLake/m_RouteWet,
    /// including river-fed bowls that bed-height flooding misses). With route-filled, ground the hydrology will fill is
    /// raised to its fill level (m_RouteH and the profile's planning ground), so a line across a filled hollow is at grade.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        /// <summary>Fill level of the route cells the hydrology will fill (float.MinValue: none); null unless route-filled.</summary>
        private float[] m_RouteFillLvl;
        /// <summary>Predicted water surface level of kept lake cells on the route grid (float.MinValue: none); null unless route-water-avoid.</summary>
        private float[] m_RouteLakeLvl;

        private sealed class RoutePool
        {
            public readonly List<int> m_Cells = new List<int>();
            public int m_Basin;
            public float m_MinH = float.MaxValue;
        }

        private sealed class RouteBasin
        {
            public readonly List<int> m_Cells = new List<int>();
            public float m_Level = float.MinValue, m_MinH = float.MaxValue, m_LakeLevel;
            public bool m_RiverFed, m_HasLake, m_FalseGorge;
        }

        /// <summary>Returns the route cells of the pools the hydrology keeps as lakes. With fill also sets m_RouteFillLvl and raises m_RouteH.</summary>
        private bool[] PredictRouteLakes(bool fill)
        {
            int n = kRouteRes;
            var riverLvl = new float[n * n];
            System.Threading.Tasks.Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    float wx = -kHalf + (x + 0.5f) * kRouteCell, wz = -kHalf + (z + 0.5f) * kRouteCell;
                    float rs = RiverSurfaceAt(wx, wz, 30f);
                    int i = z * n + x;
                    riverLvl[i] = !float.IsNaN(rs) && rs > 0.3f && m_RouteH[i] < rs ? rs : float.MinValue;
                }
            });

            var filled = new float[n * n];
            var done = new bool[n * n];
            var heap = new MinHeap(n * 8);
            for (int i = 0; i < n * n; i++)
            {
                int x = i % n, z = i / n;
                if (riverLvl[i] > float.MinValue)
                {
                    filled[i] = riverLvl[i];
                    done[i] = true;
                    heap.Push(filled[i], i);
                }
                else if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || m_RouteH[i] < 0f)
                {
                    filled[i] = m_RouteH[i];
                    done[i] = true;
                    heap.Push(filled[i], i);
                }
            }
            ExpandRouteFlood(heap, filled, done);

            // Basins: connected cells filled more than 0.3 m (not the sea, not river water).
            var comp = new bool[n * n];
            var basins = new List<RouteBasin>();
            var queue = new Queue<int>();
            for (int s = 0; s < n * n; s++)
            {
                if (comp[s] || riverLvl[s] > float.MinValue || m_RouteH[s] < 0f || filled[s] <= m_RouteH[s] + 0.3f)
                {
                    continue;
                }
                var basin = new RouteBasin();
                comp[s] = true;
                queue.Enqueue(s);
                while (queue.Count > 0)
                {
                    int c = queue.Dequeue();
                    basin.m_Cells.Add(c);
                    basin.m_Level = Math.Max(basin.m_Level, filled[c]);
                    basin.m_MinH = Math.Min(basin.m_MinH, m_RouteH[c]);
                    int cx = c % n, cz = c / n;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                        {
                            continue;
                        }
                        int nb = nz * n + nx;
                        if (riverLvl[nb] > float.MinValue)
                        {
                            basin.m_RiverFed = true;
                        }
                        if (!comp[nb] && riverLvl[nb] == float.MinValue && m_RouteH[nb] >= 0f && filled[nb] > m_RouteH[nb] + 0.3f)
                        {
                            comp[nb] = true;
                            queue.Enqueue(nb);
                        }
                    }
                }
                basin.m_LakeLevel = basin.m_Level - 0.3f;
                basins.Add(basin);
            }

            // Pools: the cells of a basin under its lake level, split by connectivity.
            var pools = new List<RoutePool>();
            var inPool = new bool[n * n];
            for (int bi = 0; bi < basins.Count; bi++)
            {
                RouteBasin basin = basins[bi];
                foreach (int c0 in basin.m_Cells)
                {
                    if (inPool[c0] || m_RouteH[c0] >= basin.m_LakeLevel)
                    {
                        continue;
                    }
                    var pool = new RoutePool { m_Basin = bi };
                    inPool[c0] = true;
                    queue.Enqueue(c0);
                    while (queue.Count > 0)
                    {
                        int c = queue.Dequeue();
                        pool.m_Cells.Add(c);
                        pool.m_MinH = Math.Min(pool.m_MinH, m_RouteH[c]);
                        int cx = c % n, cz = c / n;
                        for (int k = 0; k < 8; k++)
                        {
                            int nx = cx + kDx[k], nz = cz + kDz[k];
                            if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                            {
                                continue;
                            }
                            int nb = nz * n + nx;
                            if (!inPool[nb] && comp[nb] && m_RouteH[nb] < basin.m_LakeLevel)
                            {
                                inPool[nb] = true;
                                queue.Enqueue(nb);
                            }
                        }
                    }
                    pools.Add(pool);
                }
            }

            // The biggest pools become lakes up to the style's limit; a river-fed bowl is always a lake (LakeKind.RiverBowl).
            pools.Sort((a, b) => b.m_Cells.Count != a.m_Cells.Count ? b.m_Cells.Count.CompareTo(a.m_Cells.Count) : a.m_Cells[0].CompareTo(b.m_Cells[0]));
            float cellArea = kRouteCell * kRouteCell;
            var lake = new bool[n * n];
            float[] lakeLvl = m_FRouteWaterAvoid ? new float[n * n] : null;
            if (lakeLvl != null)
            {
                Array.Fill(lakeLvl, float.MinValue);
            }
            var keep = new bool[pools.Count];
            int ownLakes = 0;
            for (int pi = 0; pi < pools.Count; pi++)
            {
                RoutePool pool = pools[pi];
                RouteBasin basin = basins[pool.m_Basin];
                LakeKind kind = basin.m_RiverFed ? LakeKind.RiverBowl : LakeKind.Basin;
                float poolDepth = basin.m_LakeLevel - pool.m_MinH;
                // Coarse 56 m route cells can bridge across a narrow 20 m mountain gorge outlet and hallucinate a
                // 70-160 m deep "lake" over a dry valley; ignore non-river basins deeper than 35 m under route-water-avoid.
                bool falseGorgeDam = m_FRouteWaterAvoid && !basin.m_RiverFed && poolDepth > 35f;
                if (falseGorgeDam)
                {
                    basin.m_FalseGorge = true;
                }
                if (!falseGorgeDam && LakeRules.Admits(kind, m_P, pool.m_Cells.Count * cellArea, poolDepth, ownLakes))
                {
                    keep[pi] = true;
                    basin.m_HasLake = true;
                    if (!basin.m_RiverFed)
                    {
                        ownLakes++;
                    }
                    foreach (int c in pool.m_Cells)
                    {
                        lake[c] = true;
                        if (lakeLvl != null)
                        {
                            lakeLvl[c] = Math.Max(lakeLvl[c], basin.m_LakeLevel);
                        }
                    }
                }
            }

            // River cells inside a kept lake's water body (the channel the river keeps across its own bowl): the lake is water there
            // too. Not in the flood or the pools (they are the outlet), so mark every river cell touching a lake cell.
            var add = new List<int>();
            var addLvl = lakeLvl != null ? new List<float>() : null;
            for (int i = 0; i < n * n; i++)
            {
                if (riverLvl[i] == float.MinValue || lake[i])
                {
                    continue;
                }
                int cx = i % n, cz = i / n;
                float bestL = float.MinValue;
                bool touches = false;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    if (nx >= 0 && nz >= 0 && nx < n && nz < n && lake[nz * n + nx])
                    {
                        touches = true;
                        if (lakeLvl != null)
                        {
                            bestL = Math.Max(bestL, lakeLvl[nz * n + nx]);
                        }
                        else
                        {
                            break;
                        }
                    }
                }
                if (touches)
                {
                    add.Add(i);
                    addLvl?.Add(bestL);
                }
            }
            for (int idx = 0; idx < add.Count; idx++)
            {
                int i = add[idx];
                lake[i] = true;
                if (lakeLvl != null && addLvl[idx] > float.MinValue)
                {
                    lakeLvl[i] = Math.Max(lakeLvl[i], addLvl[idx]);
                }
            }
            if (lakeLvl != null)
            {
                m_RouteLakeLvl = lakeLvl;
            }

            if (fill)
            {
                // Only raise shallow local pits that hydrology will genuinely pit-fill flat (<= 8 m deep, <= 1.2 km^2).
                // Raising deep mountain valleys (falseGorgeDam, overflow basins, or hollows later breached by erosion
                // and glacial troughs) made PlanGround float 30-180 m above the real valley floor and caused roads and
                // railways to extrude giant earthen wedges across entire valleys.
                const float kMaxRoutePitDepth = 8f;
                const float kMaxRoutePitArea = 1200000f;
                var lvl = new float[n * n];
                for (int i = 0; i < lvl.Length; i++)
                {
                    lvl[i] = float.MinValue;
                }
                foreach (RouteBasin basin in basins)
                {
                    float depth = basin.m_Level - basin.m_MinH;
                    if (basin.m_HasLake || basin.m_FalseGorge || basin.m_Cells.Count * cellArea > kMaxRoutePitArea)
                    {
                        continue;
                    }
                    if (basin.m_RiverFed && depth <= kMaxRoutePitDepth)
                    {
                        RaiseRouteCells(basin.m_Cells, basin.m_Level - 0.05f, lvl);
                    }
                    else if (!basin.m_RiverFed && basin.m_MinH < 0.5f)
                    {
                        RaiseRouteCells(basin.m_Cells, Math.Min(basin.m_Level - 0.05f, 0.5f), lvl);
                    }
                }
                for (int pi = 0; pi < pools.Count; pi++)
                {
                    RouteBasin basin = basins[pools[pi].m_Basin];
                    float depth = basin.m_LakeLevel - pools[pi].m_MinH;
                    if (!keep[pi] && basin.m_HasLake && depth <= kMaxRoutePitDepth && pools[pi].m_Cells.Count * cellArea <= kMaxRoutePitArea)
                    {
                        RaiseRouteCells(pools[pi].m_Cells, basin.m_LakeLevel, lvl);
                    }
                }
                int raised = 0;
                for (int i = 0; i < lvl.Length; i++)
                {
                    if (lvl[i] > float.MinValue)
                    {
                        m_RouteH[i] = Math.Max(m_RouteH[i], lvl[i]);
                        raised++;
                    }
                }
                m_RouteFillLvl = lvl;
                Log($"route-filled: {raised} route cells raised to the predicted fill level");
            }
            int lakeCells = 0;
            foreach (bool b in lake)
            {
                if (b) lakeCells++;
            }
            Log($"route lakes: {basins.Count} basins, {pools.Count} pools, {lakeCells} lake cells");
            return lake;
        }

        private void RaiseRouteCells(List<int> cells, float fillTo, float[] lvl)
        {
            foreach (int c in cells)
            {
                // The starting tiles are never filled here (the hydrology holds a basin under the town's edge).
                if (m_RouteH[c] < fillTo && m_StartMask[CtrlIndexOfRouteCell(c)] <= 0.5f)
                {
                    lvl[c] = Math.Max(lvl[c], fillTo);
                }
            }
        }

        /// <summary>
        /// Ground the profile plans on: NaturalCtrlHeight, with route-filled raised to the predicted fill level (blended between route
        /// cell centres like the hydrology blends its pit fill into the full-res heights).
        /// </summary>
        private float PlanGround(float x, float z)
        {
            float h = NaturalCtrlHeight(x, z);
            if (m_RouteFillLvl == null)
            {
                return h;
            }
            int n = kRouteRes;
            float fx = Clamp((x + kHalf) / kRouteCell - 0.5f, 0f, n - 1.001f);
            float fz = Clamp((z + kHalf) / kRouteCell - 0.5f, 0f, n - 1.001f);
            int x0 = (int)fx, z0 = (int)fz;
            float tx = fx - x0, tz = fz - z0;
            return BlendFillLevel(m_RouteFillLvl, n, x0, z0, tx, tz, h);
        }
        /// <summary>
        /// Predicted lake surface height (above sea) at world point (x, z), or float.MinValue if dry.
        /// Checks only the exact route cell (never neighbours, which on mountains can hold a perched tarn
        /// 100+ m above an adjacent canyon floor) plus head/terminal lake masks.
        /// </summary>
        private float RouteLakeLevelAt(float x, float z)
        {
            float lvl = float.MinValue;
            if (m_RouteLakeLvl != null)
            {
                int n = kRouteRes;
                int cx = Clamp((int)((x + kHalf) / kRouteCell), 0, n - 1);
                int cz = Clamp((int)((z + kHalf) / kRouteCell), 0, n - 1);
                lvl = m_RouteLakeLvl[cz * n + cx];
            }
            if (m_HlMask != null && HeadLakeField(m_HlMask, x, z) > 0.5f)
            {
                lvl = Math.Max(lvl, m_HlL);
            }
            if (m_TlMask != null && TerminalField(m_TlMask, x, z) > 0.5f)
            {
                lvl = Math.Max(lvl, m_TlLevel);
            }
            return lvl;
        }
    }
}
