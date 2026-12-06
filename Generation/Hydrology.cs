using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        private const float kSourceSpacing = 700f;
        private const float kMinSourceDepth = 1.5f;
        private const int kMaxSourcesPerLake = 3;

        private float[] m_Hydro;
        private float[] m_Surface;

        /// <summary>
        /// Works out where water sits. Sea = below sea level and connected to the edge. Closed basins come from a
        /// priority flood: big deep ones become lakes, small ones are filled. A lake never rises above a road.
        /// </summary>
        private void RunHydrology(float[] heights, int res)
        {
            int n = kCtrlRes;
            int f = res / n;
            float sea = m_Req.m_SeaLevel;
            var hy = new float[n * n];
            Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    float sum = 0f;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int row = (z * f + dz) * res + x * f;
                        for (int dx = 0; dx < f; dx++)
                        {
                            sum += heights[row + dx];
                        }
                    }
                    hy[z * n + x] = sum / (f * f);
                }
            });

            // Sea: below sea level and connected to the edge.
            var isSea = new bool[n * n];
            var queue = new Queue<int>();
            for (int i = 0; i < n; i++)
            {
                TrySeedSea(hy, isSea, queue, i, 0, n, sea);
                TrySeedSea(hy, isSea, queue, i, n - 1, n, sea);
                TrySeedSea(hy, isSea, queue, 0, i, n, sea);
                TrySeedSea(hy, isSea, queue, n - 1, i, n, sea);
            }
            // The river channel is water even where a road at grade cuts it off from the edge, or the cut-off stretch
            // is filled as a basin. riverLevel holds the flowing river's own level for its channel cells.
            var riverLevel = new float[n * n];
            for (int i = 0; i < riverLevel.Length; i++)
            {
                riverLevel[i] = float.MinValue;
            }
            // Cells straddling a bank count as river too. Filled as basins they made a row of steps along both banks.
            m_RiverBand = new bool[n * n];
            if (m_P.m_River)
            {
                for (int i = 0; i < n * n; i++)
                {
                    float x = -kHalf + (i % n + 0.5f) * kCtrlCell;
                    float z = -kHalf + (i / n + 0.5f) * kCtrlCell;
                    m_RiverBand[i] = !float.IsNaN(RiverSurfaceAt(x, z, 40f));
                    float rs = m_RiverBand[i] ? RiverSurfaceAt(x, z, kCtrlCell) : float.NaN;
                    if (float.IsNaN(rs) && m_Creeks != null)
                    {
                        // A tributary's channel is water like the river's.
                        m_RiverBand[i] |= !float.IsNaN(CreekSurfaceAt(x, z, 20f));
                        rs = CreekSurfaceAt(x, z, 0.5f * kCtrlCell);
                    }
                    if (float.IsNaN(rs))
                    {
                        continue;
                    }
                    if (rs <= 0.3f)
                    {
                        TrySeedSea(hy, isSea, queue, i % n, i / n, n, sea);
                    }
                    else if (hy[i] < rs + sea)
                    {
                        riverLevel[i] = rs + sea;
                    }
                }
            }
            // The sea floods everything below sea level connected to it, except the river channel (its bed can lie
            // below sea level while its water stands higher).
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                int cx = c % n, cz = c / n;
                if (cx > 0 && riverLevel[c - 1] <= sea + 0.3f) TrySeedSea(hy, isSea, queue, cx - 1, cz, n, sea);
                if (cx < n - 1 && riverLevel[c + 1] <= sea + 0.3f) TrySeedSea(hy, isSea, queue, cx + 1, cz, n, sea);
                if (cz > 0 && riverLevel[c - n] <= sea + 0.3f) TrySeedSea(hy, isSea, queue, cx, cz - 1, n, sea);
                if (cz < n - 1 && riverLevel[c + n] <= sea + 0.3f) TrySeedSea(hy, isSea, queue, cx, cz + 1, n, sea);
            }

            // Priority flood from the edge and the sea.
            var filled = new float[n * n];
            var done = new bool[n * n];
            var heap = new MinHeap(n * 8);
            for (int i = 0; i < n * n; i++)
            {
                int x = i % n, z = i / n;
                if (isSea[i])
                {
                    filled[i] = sea;
                    done[i] = true;
                    heap.Push(sea, i);
                }
                else if (riverLevel[i] > float.MinValue)
                {
                    // The river drains the land around it like the sea does.
                    filled[i] = riverLevel[i];
                    done[i] = true;
                    heap.Push(riverLevel[i], i);
                }
                else if (x == 0 || z == 0 || x == n - 1 || z == n - 1)
                {
                    filled[i] = hy[i];
                    done[i] = true;
                    heap.Push(hy[i], i);
                }
            }
            while (heap.Count > 0)
            {
                heap.Pop(out float level, out int c);
                int cx = c % n, cz = c / n;
                for (int k = 0; k < 8; k++)
                {
                    int nx = cx + kDx[k], nz = cz + kDz[k];
                    if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                    {
                        continue;
                    }
                    int nb = nz * n + nx;
                    if (done[nb])
                    {
                        continue;
                    }
                    done[nb] = true;
                    float l = Math.Max(hy[nb], level);
                    filled[nb] = l;
                    heap.Push(l, nb);
                }
            }

            var surface = new float[n * n];
            for (int i = 0; i < surface.Length; i++)
            {
                surface[i] = isSea[i] ? sea : riverLevel[i];
            }

            // Depression components. Roads and the starting area act as a floor: a basin's water
            // never rises over them, so neither ends up flooded.
            var comp = new bool[n * n];
            var basins = new List<Basin>();
            float cellArea = kCtrlCell * kCtrlCell;
            for (int start = 0; start < n * n; start++)
            {
                if (comp[start] || isSea[start] || riverLevel[start] > float.MinValue || filled[start] <= hy[start] + 0.3f)
                {
                    continue;
                }
                var basin = new Basin { m_Level = float.MinValue, m_MinH = float.MaxValue, m_Floor = float.MaxValue };
                comp[start] = true;
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int c = queue.Dequeue();
                    basin.m_Cells.Add(c);
                    basin.m_Level = Math.Max(basin.m_Level, filled[c]);
                    basin.m_MinH = Math.Min(basin.m_MinH, hy[c]);
                    float f0 = basin.m_Floor;
                    if (m_RoadMask[c] > 0.5f)
                    {
                        basin.m_Floor = Math.Min(basin.m_Floor, hy[c]);
                    }
                    else if (m_StartMask[c] > 0.5f)
                    {
                        // The town's soft edge running down into a lake bowl below the sea held the lake down to its own
                        // depth, leaving the bowl's sides dry under sea level. Such a cell holds it only to the sea.
                        basin.m_Floor = Math.Min(basin.m_Floor, Math.Max(hy[c], sea + 0.5f));
                    }
                    else if (m_GroundW[c] > 0.6f)
                    {
                        // Beside a road or railway, on its embankment slope: keep the water below the track, not the
                        // ground.
                        basin.m_Floor = Math.Min(basin.m_Floor, Math.Max(hy[c], m_GroundT[c] + sea));
                    }
                    if (m_CutFloor[c] < float.MaxValue)
                    {
                        // A railway or road in a cutting: the water must stay below the track, not the ground beside it.
                        basin.m_Floor = Math.Min(basin.m_Floor, m_CutFloor[c] + sea);
                    }
                    // Under a bridge nothing may fill or flood above 5 m below the deck. Filling the clearance cut
                    // buried viaducts.
                    if (m_ElevW[c] > 0.5f)
                    {
                        basin.m_Floor = Math.Min(basin.m_Floor, m_ElevCap[c] + 3f + sea);
                    }
                    if (basin.m_Floor < f0)
                    {
                        basin.m_FloorCell = c;
                    }
                    int cx = c % n, cz = c / n;
                    // The river's head lake is the river's own water: a lake whatever the lake setting ("no lakes" set
                    // the limit to 0 and left it a dry pit).
                    if (m_HlMask != null && !basin.m_RiverFed
                        && HeadLakeField(m_HlMask, -kHalf + (cx + 0.5f) * kCtrlCell, -kHalf + (cz + 0.5f) * kCtrlCell) > 0.5f)
                    {
                        basin.m_RiverFed = true;
                        basin.m_HeadLakeOnly = true;
                    }
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                        {
                            continue;
                        }
                        int nb = nz * n + nx;
                        if (riverLevel[nb] > float.MinValue)
                        {
                            basin.m_RiverFed = true;
                            basin.m_HeadLakeOnly = false;
                        }
                        if (!comp[nb] && !isSea[nb] && riverLevel[nb] == float.MinValue && filled[nb] > hy[nb] + 0.3f)
                        {
                            comp[nb] = true;
                            queue.Enqueue(nb);
                        }
                    }
                }

                basin.m_LakeLevel = basin.m_Level - 0.3f;
                if (basin.m_Floor < float.MaxValue)
                {
                    basin.m_LakeLevel = Math.Min(basin.m_LakeLevel, basin.m_Floor - 0.8f);
                }
                basins.Add(basin);
            }

            // A basin held below its spill level splits into separate pools, each its own lake candidate.
            // Counted together, small pools passed as part of a big lake and became ponds.
            var pools = new List<Pool>();
            var inPool = new bool[n * n];
            foreach (Basin basin in basins)
            {
                foreach (int c0 in basin.m_Cells)
                {
                    if (inPool[c0] || hy[c0] >= basin.m_LakeLevel)
                    {
                        continue;
                    }
                    var pool = new Pool { m_Basin = basin, m_MinH = float.MaxValue };
                    inPool[c0] = true;
                    queue.Enqueue(c0);
                    while (queue.Count > 0)
                    {
                        int c = queue.Dequeue();
                        pool.m_Cells.Add(c);
                        pool.m_MinH = Math.Min(pool.m_MinH, hy[c]);
                        int cx = c % n, cz = c / n;
                        for (int k = 0; k < 8; k++)
                        {
                            int nx = cx + kDx[k], nz = cz + kDz[k];
                            if (nx < 0 || nz < 0 || nx >= n || nz >= n)
                            {
                                continue;
                            }
                            int nb = nz * n + nx;
                            if (!inPool[nb] && comp[nb] && hy[nb] < basin.m_LakeLevel)
                            {
                                inPool[nb] = true;
                                queue.Enqueue(nb);
                            }
                        }
                    }
                    pools.Add(pool);
                }
            }

            // The biggest pools become lakes, up to the style's limit. A bowl the river runs through is always a lake
            // at the river's level, whatever its size: filled, the unfilled strip beside the channel stays deep.
            pools.Sort((a, b) => b.m_Cells.Count.CompareTo(a.m_Cells.Count));
            var lakePools = new List<Pool>();
            int ownLakes = 0;
            foreach (Pool pool in pools)
            {
                // River-fed lakes from 2 m deep.
                if ((ownLakes < m_P.m_MaxLakes || pool.m_Basin.m_RiverFed)
                    && (pool.m_Cells.Count * cellArea >= m_P.m_MinLakeArea || pool.m_Basin.m_RiverFed)
                    && !(pool.m_Basin.m_HeadLakeOnly && pool.m_Cells.Count * cellArea < 30000f)
                    && pool.m_Basin.m_LakeLevel - pool.m_MinH >= (pool.m_Basin.m_RiverFed ? Math.Min(2f, m_P.m_MinLakeDepth) : m_P.m_MinLakeDepth))
                {
                    pool.m_IsLake = true;
                    pool.m_Basin.m_HasLake = true;
                    lakePools.Add(pool);
                    if (!pool.m_Basin.m_RiverFed)
                    {
                        ownLakes++;
                    }
                }
            }

            // Diagnostics (Preview: DEBUG_RIVER=1 DBG_PT="x z"): the basin, pools and cell at a point.
            if (DebugRiver && System.Environment.GetEnvironmentVariable("DBG_PT") is string dp)
            {
                string[] xy = dp.Split(' ');
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                int dbg = (int)((float.Parse(xy[1], ci) + kHalf) / kCtrlCell) * n + (int)((float.Parse(xy[0], ci) + kHalf) / kCtrlCell);
                foreach (Basin b in basins)
                {
                    if (!b.m_Cells.Contains(dbg))
                    {
                        continue;
                    }
                    Log($"DBG basin: {b.m_Cells.Count} cells, level {b.m_Level - sea:F1}, lake level {b.m_LakeLevel - sea:F1}, floor {(b.m_Floor < float.MaxValue ? b.m_Floor - sea : float.NaN):F1}, lowest {b.m_MinH - sea:F1}, river-fed {b.m_RiverFed}");
                    if (b.m_FloorCell >= 0)
                    {
                        int fc = b.m_FloorCell;
                        Log($"DBG   floor set at ({-kHalf + (fc % n + 0.5f) * kCtrlCell:F0},{-kHalf + (fc / n + 0.5f) * kCtrlCell:F0}): ground {hy[fc] - sea:F1}, road {m_RoadMask[fc]:F2}, start {m_StartMask[fc]:F2}, beside net {m_GroundW[fc]:F2} (track {m_GroundT[fc]:F1}), cut {(m_CutFloor[fc] < float.MaxValue ? m_CutFloor[fc] : float.NaN):F1}, bridge {m_ElevW[fc]:F2}");
                    }
                    foreach (Pool pl in pools)
                    {
                        if (pl.m_Basin == b)
                        {
                            Log($"DBG   pool {pl.m_Cells.Count} cells, lowest {pl.m_MinH - sea:F1}, lake {pl.m_IsLake}");
                        }
                    }
                }
                Log($"DBG cell: ground {hy[dbg] - sea:F1}, filled {filled[dbg] - sea:F1}, river {(riverLevel[dbg] > float.MinValue ? riverLevel[dbg] - sea : float.NaN):F1}, road {m_RoadMask[dbg]:F2}, fit {m_GroundW[dbg]:F2} to {m_GroundT[dbg]:F1}, start {m_StartMask[dbg]:F2}");
            }

            // Fill the rest: lake-less basins to just under their spill level (or road), leftover pools to the lake
            // level.
            var pitFill = new float[n * n];
            for (int i = 0; i < pitFill.Length; i++)
            {
                pitFill[i] = float.MinValue;
            }
            int pits = 0;
            foreach (Basin basin in basins)
            {
                if (basin.m_HasLake)
                {
                    continue;
                }
                pits++;
                float fillTo = basin.m_Level - 0.05f;
                if (basin.m_Floor < float.MaxValue)
                {
                    fillTo = Math.Min(fillTo, basin.m_Floor - 0.3f);
                }
                FillCells(basin.m_Cells, fillTo, hy, pitFill);
                // A low road or the town's edge in the hollow held the fill under the sea: a dry pit the sea may flood.
                // The ground round them is raised to just over the sea (the roads keep their height).
                float aboveSea = Math.Min(basin.m_Level - 0.05f, sea + 0.5f);
                if (fillTo < sea && aboveSea > fillTo)
                {
                    var open = new List<int>();
                    foreach (int c in basin.m_Cells)
                    {
                        // The starting area's own cells too: its level is 6 m or more over the sea, so a cell under the sea is
                        // its soft edge down into a hollow, and raising that to just over the sea only dries it.
                        if (m_RoadMask[c] <= 0.5f && m_GroundW[c] <= 0.6f && m_CutFloor[c] == float.MaxValue)
                        {
                            open.Add(c);
                        }
                    }
                    FillCells(open, aboveSea, hy, pitFill);
                }
            }
            foreach (Pool pool in pools)
            {
                if (!pool.m_IsLake && pool.m_Basin.m_HasLake)
                {
                    pits++;
                    FillCells(pool.m_Cells, pool.m_Basin.m_LakeLevel, hy, pitFill);
                }
            }

            // Lakes last, so a source's safe radius sees the filled ground.
            int lakes = 0;
            foreach (Pool pool in lakePools)
            {
                float level = pool.m_Basin.m_LakeLevel;
                foreach (int c in pool.m_Cells)
                {
                    surface[c] = level;
                }
                if (PlaceLakeSources(pool.m_Cells, level, hy, surface) > 0 || pool.m_Basin.m_RiverFed)
                {
                    lakes++;
                    continue;
                }
                // No safe spot for a source: the lake would drain, so fill it instead.
                foreach (int c in pool.m_Cells)
                {
                    surface[c] = float.MinValue;
                }
                pits++;
                FillCells(pool.m_Cells, level, hy, pitFill);
            }

            // Push the filled pits into the full-res heights, blended between cell centres (cell by cell made 14 m
            // steps). Not in the strip beside the river.
            Parallel.For(0, res, z =>
            {
                float fz = (z + 0.5f) / f - 0.5f;
                int z0 = Math.Max(0, Math.Min(n - 2, (int)Math.Floor(fz)));
                float tz = Math.Max(0f, Math.Min(1f, fz - z0));
                for (int x = 0; x < res; x++)
                {
                    if (m_RiverBand[z / f * n + x / f])
                    {
                        continue;
                    }
                    float fx = (x + 0.5f) / f - 0.5f;
                    int x0 = Math.Max(0, Math.Min(n - 2, (int)Math.Floor(fx)));
                    float tx = Math.Max(0f, Math.Min(1f, fx - x0));
                    float wSum = 0f, fSum = 0f;
                    for (int k = 0; k < 4; k++)
                    {
                        int cx = x0 + (k & 1), cz = z0 + (k >> 1);
                        float fill = pitFill[cz * n + cx];
                        if (fill > float.MinValue)
                        {
                            float w = ((k & 1) == 1 ? tx : 1f - tx) * ((k >> 1) == 1 ? tz : 1f - tz);
                            wSum += w;
                            fSum += w * fill;
                        }
                    }
                    if (wSum > 1e-4f)
                    {
                        int i = z * res + x;
                        float level = fSum / wSum;
                        if (heights[i] < level)
                        {
                            heights[i] += (level - heights[i]) * wSum;
                        }
                    }
                }
            });

            if (m_P.m_River)
            {
                PlaceRiverSources(hy, surface);
                PlaceCreekSources(hy, surface);
            }

            int dry = 0, startCells = 0, startDry = 0;
            for (int i = 0; i < n * n; i++)
            {
                bool isDry = surface[i] <= hy[i];
                if (isDry)
                {
                    dry++;
                }
                if (m_StartMask[i] > 0.99f)
                {
                    startCells++;
                    if (isDry)
                    {
                        startDry++;
                    }
                }
            }
            m_Out.m_LandFraction = dry / (float)(n * n);
            m_Out.m_StartAreaLandFraction = startCells > 0 ? startDry / (float)startCells : 1f;
            Log($"hydrology: {lakes} lakes, {pits} pits filled, land {m_Out.m_LandFraction:P0}, start area dry {m_Out.m_StartAreaLandFraction:P0}");

            m_Hydro = hy;
            m_Surface = surface;
            m_Out.m_HydroResolution = n;
            m_Out.m_WaterSurface = surface;
        }

        /// <summary>Control cells within 40 m of the river channel.</summary>
        private bool[] m_RiverBand;

        private void FillCells(List<int> cells, float fillTo, float[] hy, float[] pitFill)
        {
            foreach (int c in cells)
            {
                if (hy[c] < fillTo && m_RoadMask[c] < 0.5f && !m_RiverBand[c])
                {
                    pitFill[c] = Math.Max(pitFill[c], fillTo);
                    hy[c] = fillTo;
                }
            }
        }

        /// <summary>One connected stretch of a basin's cells below its lake level.</summary>
        private sealed class Pool
        {
            public readonly List<int> m_Cells = new List<int>();
            public Basin m_Basin;
            public float m_MinH;
            public bool m_IsLake;
        }

        private sealed class Basin
        {
            public readonly List<int> m_Cells = new List<int>();
            /// <summary>Spill height (the priority-flood level).</summary>
            public float m_Level;
            public float m_MinH;
            /// <summary>Lowest road or starting-area cell inside, the water must stay under it.</summary>
            public float m_Floor;
            public float m_LakeLevel;
            public bool m_HasLake;
            /// <summary>Its spill is the river: a hollow the river runs through (a lake bowl), kept full by the river.</summary>
            public bool m_RiverFed;
            /// <summary>River-fed only by lying in the river's head lake (not beside its channel): small pockets of it stay dry.</summary>
            public bool m_HeadLakeOnly;
            /// <summary>The cell that set m_Floor (diagnostics).</summary>
            public int m_FloorCell = -1;
        }

        private static readonly int[] kDx = { 1, -1, 0, 0, 1, 1, -1, -1 };
        private static readonly int[] kDz = { 0, 0, 1, -1, 1, -1, 1, -1 };

        private static void TrySeedSea(float[] hy, bool[] isSea, Queue<int> queue, int x, int z, int n, float sea)
        {
            int i = z * n + x;
            if (!isSea[i] && hy[i] < sea)
            {
                isSea[i] = true;
                queue.Enqueue(i);
            }
        }

        /// <summary>
        /// Spreads constant-level sources over a lake. A source writes its level into every cell
        /// below it within its radius, so the radius must stop short of any lower ground outside the
        /// lake, or it would pour water into the next valley.
        /// </summary>
        private int PlaceLakeSources(List<int> wetCells, float level, float[] hy, float[] surface)
        {
            int n = kCtrlRes;
            int placed = 0;
            var nearest = new float[wetCells.Count];
            for (int i = 0; i < nearest.Length; i++)
            {
                nearest[i] = float.MaxValue;
            }

            // First source: the deepest cell.
            int pick = 0;
            for (int i = 1; i < wetCells.Count; i++)
            {
                if (hy[wetCells[i]] < hy[wetCells[pick]])
                {
                    pick = i;
                }
            }

            for (int s = 0; s < kMaxSourcesPerLake; s++)
            {
                int c = wetCells[pick];
                int cx = c % n, cz = c / n;
                float safe = SafeRadius(cx, cz, level, hy, surface);
                if (safe >= 40f)
                {
                    m_Out.m_Lakes.Add(new LakeSource
                    {
                        m_X = -kHalf + (cx + 0.5f) * kCtrlCell,
                        m_Z = -kHalf + (cz + 0.5f) * kCtrlCell,
                        m_Level = level,
                        m_Radius = Math.Min(500f, safe - 20f),
                    });
                    placed++;
                }

                // More sources only where the lake is deep enough. The game keeps a source's water at least 1 m above
                // its ground, so one on a shallow edge would overfill the lake.
                float far = 0f;
                int farIdx = -1;
                for (int i = 0; i < wetCells.Count; i++)
                {
                    int w = wetCells[i];
                    float dx = (w % n - cx) * kCtrlCell;
                    float dz = (w / n - cz) * kCtrlCell;
                    float d = (float)Math.Sqrt(dx * dx + dz * dz);
                    if (d < nearest[i])
                    {
                        nearest[i] = d;
                    }
                    if (nearest[i] > far && level - hy[w] >= kMinSourceDepth)
                    {
                        far = nearest[i];
                        farIdx = i;
                    }
                }
                if (far < kSourceSpacing || farIdx < 0)
                {
                    break;
                }
                pick = farIdx;
            }
            return placed;
        }

        /// <summary>Distance (up to reach) to the closest cell with no planned water whose ground lies below level.</summary>
        private float DryBelowRadius(int cx, int cz, float level, float reach, float[] hy, float[] planned)
        {
            int n = kCtrlRes;
            int r = (int)(reach / kCtrlCell) + 1;
            float best = reach + 10f;
            for (int dz = -r; dz <= r; dz++)
            {
                int z = cz + dz;
                if (z < 0 || z >= n)
                {
                    continue;
                }
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= n)
                    {
                        continue;
                    }
                    int i = z * n + x;
                    if (hy[i] < level && planned[i] <= hy[i])
                    {
                        float d = (float)Math.Sqrt(dx * dx + dz * dz) * kCtrlCell;
                        if (d < best)
                        {
                            best = d;
                        }
                    }
                }
            }
            return best;
        }

        /// <summary>Distance to the closest cell outside this water body that lies below its level.</summary>
        private float SafeRadius(int cx, int cz, float level, float[] hy, float[] surface)
        {
            int n = kCtrlRes;
            int r = (int)(560f / kCtrlCell);
            float best = 560f;
            for (int dz = -r; dz <= r; dz++)
            {
                int z = cz + dz;
                if (z < 0 || z >= n)
                {
                    continue;
                }
                for (int dx = -r; dx <= r; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= n)
                    {
                        continue;
                    }
                    int i = z * n + x;
                    if (hy[i] < level && Math.Abs(surface[i] - level) > 0.01f)
                    {
                        float d = (float)Math.Sqrt(dx * dx + dz * dz) * kCtrlCell;
                        if (d < best)
                        {
                            best = d;
                        }
                    }
                }
            }
            return best;
        }

        /// <summary>
        /// The river's water: one inflow at the upstream end (spring or map entry) that feeds the whole river, like the
        /// game's own rivers, plus sea-level sources below the mouth. No level sources along the flowing stretch: they
        /// also hold the water down, so a dam's lake could not rise. The spacing still places the self-test probes.
        /// </summary>
        private void PlaceRiverSources(float[] hy, float[] planned)
        {
            int n = kCtrlRes;
            float sea = m_Req.m_SeaLevel;
            if (m_RvCount < 2)
            {
                return;
            }
            float spacing = 320f;
            float run = 1e9f;
            int sources = 0, first = -1;
            bool probePending = false;
            for (int i = 0; i < m_RvCount; i++)
            {
                if (i > 0)
                {
                    run += m_RvS[i] - m_RvS[i - 1];
                }
                float x = m_RvX[i], z = m_RvZ[i];
                if (!InMap(x, z, 150f))
                {
                    continue;
                }
                if (first < 0)
                {
                    first = i;
                }
                // Self-test probes: on the line half way to the next source, and 150 m out from both banks.
                if (probePending && run >= 0.5f * spacing)
                {
                    probePending = false;
                    if (InMap(x, z, 200f))
                    {
                        int a = Math.Max(0, i - 1), b = Math.Min(m_RvCount - 1, i + 1);
                        float tx = m_RvX[b] - m_RvX[a], tz = m_RvZ[b] - m_RvZ[a];
                        float tl = Math.Max(1e-3f, (float)Math.Sqrt(tx * tx + tz * tz));
                        float off = m_RvW[i] + 150f;
                        m_Out.m_RiverProbes.Add(new[] { x, z, m_RvSurf[i] });
                        // Not where a bend of the river comes back within reach: that bank is its channel.
                        foreach (float side in new[] { -1f, 1f })
                        {
                            float bx = x - tz / tl * off * side, bz = z + tx / tl * off * side;
                            RiverSample near = SampleRiver(bx, bz);
                            // Nor where the plan puts the sea or a lake (a river running beside a sea inlet).
                            int pc = Clamp((int)((bz + kHalf) / kCtrlCell), 0, n - 1) * n + Clamp((int)((bx + kHalf) / kCtrlCell), 0, n - 1);
                            bool wet = planned[pc] > hy[pc] + 0.2f;
                            if (!(near.m_Has && near.m_D < near.m_W + 100f) && !wet)
                            {
                                m_Out.m_BankProbes.Add(new[] { bx, bz });
                            }
                        }
                    }
                }
                if (run < spacing)
                {
                    continue;
                }
                int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, n - 1);
                int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, n - 1);
                float surface = m_RvSurf[i];
                if (hy[cz * n + cx] >= sea + surface - 1f)
                {
                    // Bed filled here (road at grade): the neighbours cover both sides.
                    continue;
                }
                if (surface <= 0f && Shape(x, z, lod: true, river: false) < -1f)
                {
                    // Past the coast: open sea, which the sea itself keeps full.
                    continue;
                }
                int up = Math.Max(0, i - 3), down = Math.Min(m_RvCount - 1, i + 3);
                float slope = (m_RvSurf[up] - m_RvSurf[down]) / Math.Max(1f, m_RvS[down] - m_RvS[up]);
                float radius = Clamp(0.6f / Math.Max(slope, 1e-4f), 20f, 210f);
                // Not over dry ground below the river's level (a lower lake hollow beside it), or it tops that lake up.
                radius = Math.Max(15f, Math.Min(radius, DryBelowRadius(cx, cz, sea + surface - 0.3f, radius, hy, planned) - 10f));
                run = 0f;
                spacing = Math.Min(320f, 1.5f * radius);
                probePending = sources++ % 2 == 0;
                if (surface > 0f)
                {
                    // The flowing stretch: fed by the inflow alone.
                    continue;
                }
                m_Out.m_Lakes.Add(new LakeSource
                {
                    m_X = x,
                    m_Z = z,
                    m_Level = sea + surface,
                    m_Radius = radius,
                });
            }
            if (first >= 0 && m_RvSurf[first] > 0.3f)
            {
                // Inflow a little above the planned level, to make the current. From or into a lake only 0.3 m: the
                // lake feeds the river, or keeps all it brings.
                float surface = m_RvSurf[first];
                m_Out.m_Lakes.Add(new LakeSource
                {
                    m_X = m_RvX[first],
                    m_Z = m_RvZ[first],
                    m_Level = sea + surface + (m_RvLakeHead || m_RvIntoLake ? 0.3f : 0.8f),
                    m_Radius = Math.Max(m_RvW[first], 40f),
                });
                m_Out.m_RiverInflow = new[] { m_RvX[first], m_RvZ[first] };
                Log($"river: flows from {surface:F1} m above sea at ({m_RvX[first]:F0},{m_RvZ[first]:F0}) down to its mouth" +
                    (m_RvSpring && first == 0 ? " (its spring)" : ""));
            }
        }

        /// <summary>Binary min-heap of (key, value) for the priority flood.</summary>
        private sealed class MinHeap
        {
            private float[] m_Keys;
            private int[] m_Values;
            public int Count { get; private set; }

            public MinHeap(int capacity)
            {
                m_Keys = new float[capacity];
                m_Values = new int[capacity];
            }

            public void Push(float key, int value)
            {
                if (Count == m_Keys.Length)
                {
                    Array.Resize(ref m_Keys, Count * 2);
                    Array.Resize(ref m_Values, Count * 2);
                }
                int i = Count++;
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (m_Keys[parent] <= key)
                    {
                        break;
                    }
                    m_Keys[i] = m_Keys[parent];
                    m_Values[i] = m_Values[parent];
                    i = parent;
                }
                m_Keys[i] = key;
                m_Values[i] = value;
            }

            public void Pop(out float key, out int value)
            {
                key = m_Keys[0];
                value = m_Values[0];
                int last = --Count;
                if (last == 0)
                {
                    return;
                }
                float k = m_Keys[last];
                int v = m_Values[last];
                int i = 0;
                while (true)
                {
                    int child = 2 * i + 1;
                    if (child >= last)
                    {
                        break;
                    }
                    if (child + 1 < last && m_Keys[child + 1] < m_Keys[child])
                    {
                        child++;
                    }
                    if (m_Keys[child] >= k)
                    {
                        break;
                    }
                    m_Keys[i] = m_Keys[child];
                    m_Values[i] = m_Values[child];
                    i = child;
                }
                m_Keys[i] = k;
                m_Values[i] = v;
            }
        }
    }
}
