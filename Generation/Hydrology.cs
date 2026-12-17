using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        private const float kSourceSpacing = 700f;
        /// <summary>The most (m) between a river's water sources: PlaceRiverSources' first gap, and the cap on every later one.</summary>
        private const float kRiverSourceSpacing = 320f;
        /// <summary>Water may rise this far back above m_ElevCap (deck - TerrainFitting.kElevClearance) under a bridge: the pair leaves 5 m below the deck.</summary>
        private const float kBridgeFillSlack = 3f;
        private const float kMinSourceDepth = 1.5f;
        private const int kMaxSourcesPerLake = 3;
        private const float kWaterEps = 0.3f, kRiverBandPad = 40f, kCreekBandPad = 20f;
        private const float kPitFillMargin = 0.05f, kLakeFloorMargin = 0.8f;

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
            float cellArea = kCtrlCell * kCtrlCell;

            float[] hy = DownsampleControlHeights(heights, res, n, f);
            var queue = new Queue<int>();
            SeedSeaAndRiver(hy, n, sea, queue, out bool[] isSea, out float[] riverLevel);

            // Priority flood from the edge and the sea (seeds: sea, river, edge; see FillFlood).
            var filled = new float[n * n];
            var done = new bool[n * n];
            for (int i = 0; i < n * n; i++)
            {
                int x = i % n, z = i / n;
                if (isSea[i])
                {
                    filled[i] = sea;
                    done[i] = true;
                }
                else if (riverLevel[i] > float.MinValue)
                {
                    // The river drains the land around it like the sea does.
                    filled[i] = riverLevel[i];
                    done[i] = true;
                }
                else if (x == 0 || z == 0 || x == n - 1 || z == n - 1)
                {
                    filled[i] = hy[i];
                    done[i] = true;
                }
            }
#if FLOOD_BENCH
            CaptureFill("hydro", hy, filled, done, n);
#endif
            FillFlood(hy, filled, done, n, n);

            var surface = new float[n * n];
            for (int i = 0; i < surface.Length; i++)
            {
                surface[i] = isSea[i] ? sea : riverLevel[i];
            }

            List<Basin> basins = FindHydroBasins(hy, filled, isSea, riverLevel, n, sea, queue, out bool[] comp);
            List<Pool> pools = FindBasinPools(basins, hy, comp, n, queue);
            List<Pool> lakePools = SelectLakePools(pools, cellArea);

            if (DebugRiver && System.Environment.GetEnvironmentVariable("DBG_PT") is string dp)
            {
                LogDebugHydroPoint(dp, basins, pools, hy, filled, riverLevel, n, sea);
            }

            float[] pitFill = FillPitsAndPlaceLakeSources(basins, pools, lakePools, hy, surface, n, sea, cellArea, out int lakes, out int pits);
            ApplyPitFillAndFinalizeHydro(heights, res, f, n, pitFill, hy, surface, lakes, pits);
        }

        private static float[] DownsampleControlHeights(float[] heights, int res, int n, int f)
        {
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
            return hy;
        }

        private void SeedSeaAndRiver(float[] hy, int n, float sea, Queue<int> queue, out bool[] isSea, out float[] riverLevel)
        {
            // Sea: below sea level and connected to the edge.
            isSea = new bool[n * n];
            for (int i = 0; i < n; i++)
            {
                TrySeedSea(hy, isSea, queue, i, 0, n, sea);
                TrySeedSea(hy, isSea, queue, i, n - 1, n, sea);
                TrySeedSea(hy, isSea, queue, 0, i, n, sea);
                TrySeedSea(hy, isSea, queue, n - 1, i, n, sea);
            }
            // The river channel is water even where a road at grade cuts it off from the edge, or the cut-off stretch
            // is filled as a basin. riverLevel holds the flowing river's own level for its channel cells.
            riverLevel = new float[n * n];
            for (int i = 0; i < riverLevel.Length; i++)
            {
                riverLevel[i] = float.MinValue;
            }
            // Cells straddling a bank count as river too. Filled as basins they made a row of steps along both banks.
            m_RiverBand = new bool[n * n];
            if (m_P.m_River)
            {
                // The per-cell probes are independent: run them in parallel into rs, then seed in index order (the queue
                // order is part of the result).
                var rsCell = new float[n * n];
                bool[] band = m_RiverBand;
                Parallel.For(0, n, cz =>
                {
                    float z = -kHalf + (cz + 0.5f) * kCtrlCell;
                    for (int cx = 0; cx < n; cx++)
                    {
                        int i = cz * n + cx;
                        float x = -kHalf + (cx + 0.5f) * kCtrlCell;
                        RiverSample r = SampleRiver(x, z);
                        bool inBand = r.m_Has && r.m_D < r.m_W + kRiverBandPad;
                        float rs = inBand && r.m_D < r.m_W + kCtrlCell ? r.m_Surface : float.NaN;
                        if (float.IsNaN(rs) && m_Creeks != null)
                        {
                            // A tributary's channel is water like the river's; skip the narrow probe if outside the 20 m band.
                            if (!float.IsNaN(CreekSurfaceAt(x, z, kCreekBandPad)))
                            {
                                inBand = true;
                                rs = CreekSurfaceAt(x, z, 0.5f * kCtrlCell);
                            }
                        }
                        band[i] = inBand;
                        rsCell[i] = rs;
                    }
                });
                for (int i = 0; i < n * n; i++)
                {
                    float rs = rsCell[i];
                    if (float.IsNaN(rs))
                    {
                        continue;
                    }
                    if (rs <= kWaterEps)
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
                if (cx > 0 && riverLevel[c - 1] <= sea + kWaterEps) TrySeedSea(hy, isSea, queue, cx - 1, cz, n, sea);
                if (cx < n - 1 && riverLevel[c + 1] <= sea + kWaterEps) TrySeedSea(hy, isSea, queue, cx + 1, cz, n, sea);
                if (cz > 0 && riverLevel[c - n] <= sea + kWaterEps) TrySeedSea(hy, isSea, queue, cx, cz - 1, n, sea);
                if (cz < n - 1 && riverLevel[c + n] <= sea + kWaterEps) TrySeedSea(hy, isSea, queue, cx, cz + 1, n, sea);
            }
        }

        private List<Basin> FindHydroBasins(float[] hy, float[] filled, bool[] isSea, float[] riverLevel, int n, float sea, Queue<int> queue, out bool[] comp)
        {
            // Depression components. Roads and the starting area act as a floor: a basin's water
            // never rises over them, so neither ends up flooded.
            comp = new bool[n * n];
            var basins = new List<Basin>();
            for (int start = 0; start < n * n; start++)
            {
                if (comp[start] || isSea[start] || riverLevel[start] > float.MinValue || filled[start] <= hy[start] + kWaterEps)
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
                        // Beside a road or railway, on its embankment slope: keep the water below the track, not the ground.
                        basin.m_Floor = Math.Min(basin.m_Floor, Math.Max(hy[c], m_GroundT[c] + sea));
                    }
                    if (m_CutFloor[c] < float.MaxValue)
                    {
                        // A railway or road in a cutting: the water must stay below the track, not the ground beside it.
                        basin.m_Floor = Math.Min(basin.m_Floor, m_CutFloor[c] + sea);
                    }
                    // Under a bridge nothing may fill or flood above 5 m below the deck (m_ElevCap is deck - kElevClearance, TerrainFitting.cs,
                    // plus kBridgeFillSlack). Filling the clearance cut buried viaducts.
                    if (m_ElevW[c] > 0.5f)
                    {
                        basin.m_Floor = Math.Min(basin.m_Floor, m_ElevCap[c] + kBridgeFillSlack + sea);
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
                        if (!comp[nb] && !isSea[nb] && riverLevel[nb] == float.MinValue && filled[nb] > hy[nb] + kWaterEps)
                        {
                            comp[nb] = true;
                            queue.Enqueue(nb);
                        }
                    }
                }

                basin.m_LakeLevel = basin.m_Level - kWaterEps;
                if (basin.m_Floor < float.MaxValue)
                {
                    basin.m_LakeLevel = Math.Min(basin.m_LakeLevel, basin.m_Floor - kLakeFloorMargin);
                }
                basins.Add(basin);
            }
            return basins;
        }

        private static List<Pool> FindBasinPools(List<Basin> basins, float[] hy, bool[] comp, int n, Queue<int> queue)
        {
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
            return pools;
        }

        private List<Pool> SelectLakePools(List<Pool> pools, float cellArea)
        {
            // The biggest pools become lakes, up to the style's limit. A bowl the river runs through is always a lake
            // at the river's level, whatever its size: filled, the unfilled strip beside the channel stays deep.
            pools.Sort((a, b) => b.m_Cells.Count.CompareTo(a.m_Cells.Count));
            var lakePools = new List<Pool>();
            int ownLakes = 0;
            foreach (Pool pool in pools)
            {
                LakeKind kind = pool.m_Basin.m_RiverFed ? LakeKind.RiverBowl : LakeKind.Basin;
                if (LakeRules.Admits(kind, m_P, pool.m_Cells.Count * cellArea, pool.m_Basin.m_LakeLevel - pool.m_MinH, ownLakes)
                    && !(pool.m_Basin.m_HeadLakeOnly && pool.m_Cells.Count * cellArea < LakeRules.kHeadLakeOnlyMinArea))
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
            return lakePools;
        }

        private void LogDebugHydroPoint(string dp, List<Basin> basins, List<Pool> pools, float[] hy, float[] filled, float[] riverLevel, int n, float sea)
        {
            string[] xy = dp.Split(' ');
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            if (xy.Length < 2 || !float.TryParse(xy[1], System.Globalization.NumberStyles.Float, ci, out float dy)
                || !float.TryParse(xy[0], System.Globalization.NumberStyles.Float, ci, out float dx))
            {
                Log($"DBG_PT ignored: want 'x z' numbers, got '{dp}'");
                return;
            }
            int ix = Clamp((int)((dx + kHalf) / kCtrlCell), 0, n - 1);
            int iz = Clamp((int)((dy + kHalf) / kCtrlCell), 0, n - 1);
            int dbg = iz * n + ix;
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

        private float[] FillPitsAndPlaceLakeSources(List<Basin> basins, List<Pool> pools, List<Pool> lakePools, float[] hy, float[] surface, int n, float sea, float cellArea, out int lakes, out int pits)
        {
            // Fill the rest: lake-less basins to just under their spill level (or road), leftover pools to the lake level.
            var pitFill = new float[n * n];
            for (int i = 0; i < pitFill.Length; i++)
            {
                pitFill[i] = float.MinValue;
            }
            pits = 0;
            foreach (Basin basin in basins)
            {
                if (basin.m_HasLake)
                {
                    continue;
                }
                float fillTo = basin.m_Level - kPitFillMargin;
                if (basin.m_Floor < float.MaxValue)
                {
                    fillTo = Math.Min(fillTo, basin.m_Floor - kWaterEps);
                }
                if (basin.m_RiverFed)
                {
                    // A river-fed basin has water directly adjacent: fill so the river cannot spill into it.
                    pits++;
                    FillCells(basin.m_Cells, fillTo, hy, pitFill);
                }
                else if (basin.m_MinH < sea + 0.5f)
                {
                    // Leave above-sea dry mountain/inland bowls natural instead of tabletop-filling them;
                    // only raise cells below sea level so the sea cannot flood dry depressions.
                    pits++;
                    FillCells(basin.m_Cells, Math.Min(fillTo, sea + 0.5f), hy, pitFill);
                }
                else
                {
                    continue;
                }
                // A low road or the town's edge in the hollow held the fill under the sea: a dry pit the sea may flood.
                // The ground round them is raised to just over the sea (the roads keep their height).
                float aboveSea = Math.Min(basin.m_Level - kPitFillMargin, sea + 0.5f);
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
            lakes = 0;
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
                // No safe spot for a source: the lake would drain, so leave above-sea terrain natural
                // (only raise below-sea cells to sea + 0.5 m, or fill if river-fed).
                Log($"hydrology: lake of {pool.m_Cells.Count * cellArea / 1e6f:F2} km2 at level {level - sea:F1} m has no safe source spot: left dry");
                foreach (int c in pool.m_Cells)
                {
                    surface[c] = float.MinValue;
                }
                if (pool.m_Basin.m_RiverFed)
                {
                    pits++;
                    FillCells(pool.m_Cells, level, hy, pitFill);
                }
                else if (pool.m_MinH < sea + 0.5f)
                {
                    pits++;
                    FillCells(pool.m_Cells, Math.Min(level, sea + 0.5f), hy, pitFill);
                }
            }
            return pitFill;
        }

        private void ApplyPitFillAndFinalizeHydro(float[] heights, int res, int f, int n, float[] pitFill, float[] hy, float[] surface, int lakes, int pits)
        {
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
                    int i = z * res + x;
                    heights[i] = BlendFillLevel(pitFill, n, x0, z0, tx, tz, heights[i]);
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

        /// <summary>Control cells within 40 m of the main river channel or 20 m of a tributary creek.</summary>
        private bool[] m_RiverBand;

        /// <summary>
        /// Flag dry-below-sea-raise: dry land under sea level that no sea water touches (a hollow the flood did not reach, e.g. cut off
        /// by a road or a rim) is raised to sea + 0.3 m, so the game's sea cannot flood it. Skips the river band and cells within 2 cells
        /// of sea-level water (the detector's own exemptions). Runs after RunHydrology; the 4 x 4 height pixels of a control cell are
        /// raised together, the control grid's mean follows.
        /// </summary>
        private void RaiseDryBelowSea(float[] heights, int res)
        {
            int n = kCtrlRes;
            int f = res / n;
            float sea = m_Req.m_SeaLevel;
            float to = sea + 0.3f;
            var raise = new bool[n * n];
            int cells = 0;
            float lowest = 0f;
            for (int i = 0; i < n * n; i++)
            {
                // Not under a road or railway (its grade was set on this ground) nor the starting area.
                if (m_Surface[i] > m_Hydro[i] || m_RiverBand[i] || m_RoadMask[i] > 0.2f || m_GroundW[i] > 0.3f || m_StartMask[i] > 0.5f)
                {
                    continue;
                }
                int cx = i % n, cz = i / n;
                float low = float.MaxValue;
                for (int dz = 0; dz < f; dz++)
                {
                    int row = (cz * f + dz) * res + cx * f;
                    for (int dx = 0; dx < f; dx++)
                    {
                        low = Math.Min(low, heights[row + dx]);
                    }
                }
                if (low >= sea - 0.2f)
                {
                    continue;
                }
                bool bySea = false;
                for (int dz = -2; dz <= 2 && !bySea; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && z >= 0 && x < n && z < n && Math.Abs(m_Surface[z * n + x] - sea) < 0.3f)
                        {
                            bySea = true;
                            break;
                        }
                    }
                }
                if (bySea)
                {
                    continue;
                }
                raise[i] = true;
                cells++;
                lowest = Math.Min(lowest, low - sea);
            }
            if (cells == 0)
            {
                return;
            }
            for (int i = 0; i < n * n; i++)
            {
                if (!raise[i])
                {
                    continue;
                }
                int cx = i % n, cz = i / n;
                float sum = 0f;
                for (int dz = 0; dz < f; dz++)
                {
                    int row = (cz * f + dz) * res + cx * f;
                    for (int dx = 0; dx < f; dx++)
                    {
                        if (heights[row + dx] < to)
                        {
                            heights[row + dx] = to;
                        }
                        sum += heights[row + dx];
                    }
                }
                m_Hydro[i] = sum / (f * f);
            }
            Log($"hydrology: raised {cells} dry cells under sea level to sea + 0.3 m (lowest {lowest:F1} m; dry-below-sea-raise)");
        }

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

        /// <summary>Bilinear pit-fill blend shared by RunHydrology and RouteLakes.RouteFillAdjust.</summary>
        private static float BlendFillLevel(float[] fillGrid, int n, int x0, int z0, float tx, float tz, float h)
        {
            float wSum = 0f, fSum = 0f;
            for (int k = 0; k < 4; k++)
            {
                int cx = x0 + (k & 1), cz = z0 + (k >> 1);
                float fill = fillGrid[cz * n + cx];
                if (fill > float.MinValue)
                {
                    float w = ((k & 1) == 1 ? tx : 1f - tx) * ((k >> 1) == 1 ? tz : 1f - tz);
                    wSum += w;
                    fSum += w * fill;
                }
            }
            if (wSum > 1e-4f)
            {
                float level = fSum / wSum;
                if (h < level)
                {
                    h += (level - h) * wSum;
                }
            }
            return h;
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
            const float kRetryMinSpacing = 120f;
            const int kMaxAttempts = 12;
            int n = kCtrlRes;
            int placed = 0;
            var nearest = new float[wetCells.Count];
            var nearestTried = new float[wetCells.Count];
            for (int i = 0; i < nearest.Length; i++)
            {
                nearest[i] = float.MaxValue;
                nearestTried[i] = float.MaxValue;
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

            for (int attempt = 0; attempt < kMaxAttempts && placed < kMaxSourcesPerLake; attempt++)
            {
                int c = wetCells[pick];
                int cx = c % n, cz = c / n;
                float safe = SafeRadius(cx, cz, level, hy, surface);
                bool ok = safe >= 40f;
                if (ok)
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
                // its ground, so one on a shallow edge would overfill the lake. If a spot had no safe radius, keep
                // searching away from failed spots rather than abandoning the lake.
                float far = 0f;
                int farIdx = -1;
                for (int i = 0; i < wetCells.Count; i++)
                {
                    int w = wetCells[i];
                    float dx = (w % n - cx) * kCtrlCell;
                    float dz = (w / n - cz) * kCtrlCell;
                    float d = (float)Math.Sqrt(dx * dx + dz * dz);
                    if (d < nearestTried[i])
                    {
                        nearestTried[i] = d;
                    }
                    if (ok && d < nearest[i])
                    {
                        nearest[i] = d;
                    }
                    if (level - hy[w] < kMinSourceDepth || nearestTried[i] < kRetryMinSpacing)
                    {
                        continue;
                    }
                    float metric = placed > 0 ? nearest[i] : nearestTried[i];
                    if ((placed == 0 || nearest[i] >= kSourceSpacing) && metric > far)
                    {
                        far = metric;
                        farIdx = i;
                    }
                }
                if (farIdx < 0)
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
            return NearestWhere(cx, cz, (int)(reach / kCtrlCell) + 1, reach + 10f, i => hy[i] < level && planned[i] <= hy[i]);
        }

        /// <summary>Distance to the closest cell outside this water body that lies below its level.</summary>
        private float SafeRadius(int cx, int cz, float level, float[] hy, float[] surface)
        {
            return NearestWhere(cx, cz, (int)(560f / kCtrlCell), 560f, i => hy[i] < level && Math.Abs(surface[i] - level) > 0.01f);
        }

        /// <summary>The distance (m) from control cell (cx, cz) to the closest cell within `r` cells (a square) for which `test(index)` holds,
        /// or `init` if none is closer. The callers differ in `r` (reach + 1 ring vs a fixed 560 m) and `init`.</summary>
        private float NearestWhere(int cx, int cz, int r, float init, Func<int, bool> test)
        {
            int n = kCtrlRes;
            float best = init;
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
                    if (test(z * n + x))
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
            float spacing = kRiverSourceSpacing;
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
                        foreach (float side in kSides)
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
                if (surface <= 0f && Shape(x, z, lod: true) < -1f)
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
                spacing = Math.Min(kRiverSourceSpacing, 1.5f * radius);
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
                if (!m_Req.Flag(Flags.NoDischargeSources))
                {
                    Lap("hydro-before-discharge");
                    PlaceDischargeSources(first, hy, planned);
                    Lap("discharge-sources");
                }
            }
        }

        /// <summary>Most extra inflow sources along one river (the entry source not counted).</summary>
        private const int kMaxDischargeSources = 11;
        /// <summary>Sum of the extra sources' radius^2 may not pass this many times the entry source's (a source's inflow
        /// grows with its area; one entry source fed the whole river so far).</summary>
        private const float kDischargeBudget = 8f;

        /// <summary>
        /// Discharge grows downstream (catchment, ~A^0.8): rate sources, at the same level as the entry source's (plan
        /// + 0.4 m, 0.3 m near a lake), at each tributary mouth and every 4-5 km where the catchment has grown. Level
        /// sources stay out (a dam's lake must rise); these only sustain the flow the plan writes at load. Radius from
        /// the local width scaled by the catchment gained since the last source (sqrt(dA / A), 30-150 m), the sum of the
        /// radii squared capped at 8x the entry source's. Self-test: the plan is what is written, so the visible river
        /// does not change; only a long river's far end is kept fed.
        /// </summary>
        private void PlaceDischargeSources(int first, float[] hy, float[] planned)
        {
            if (m_TrAcc == null)
            {
                return;
            }
            float sea = m_Req.m_SeaLevel;
            int n = kTraceRes;
            float cellKm2 = kTraceCell * kTraceCell / 1e6f;
            float half = GenRequest.kWorldHalf;
            // Catchment (km2) at each vertex: the biggest trace cell beside it, never shrinking downstream.
            var area = new float[m_RvCount];
            float run = 0f;
            for (int i = 0; i < m_RvCount; i++)
            {
                int cx = (int)Math.Floor((m_RvX[i] + half) / kTraceCell), cz = (int)Math.Floor((m_RvZ[i] + half) / kTraceCell);
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && x < n && z >= 0 && z < n)
                        {
                            run = Math.Max(run, m_TrAcc[z * n + x] * cellKm2);
                        }
                    }
                }
                area[i] = Math.Max(run, cellKm2);
            }
            // Tributary mouths: the river vertex nearest each side stream's end.
            var mouth = new bool[m_RvCount];
            int mouths = 0;
            if (m_Creeks != null)
            {
                foreach (Creek ck in m_Creeks)
                {
                    float ex = ck.X[ck.N - 1], ez = ck.Z[ck.N - 1];
                    int best = -1;
                    float bd = 200f;
                    for (int i = first; i < m_RvCount; i++)
                    {
                        float d = Dist(m_RvX[i], m_RvZ[i], ex, ez);
                        if (d < bd)
                        {
                            bd = d;
                            best = i;
                        }
                    }
                    if (best >= 0 && !mouth[best])
                    {
                        mouth[best] = true;
                        mouths++;
                    }
                }
            }
            float r0 = Math.Max(m_RvW[first], 40f);
            float budget = kDischargeBudget * r0 * r0, used = 0f;
            float lastS = m_RvS[first], lastA = area[first];
            float nearLake = m_RvLakeHead || m_RvIntoLake ? 0.3f : 0.4f;
            int placed = 0, byMouth = 0, bySpacing = 0, capped = 0;
            for (int i = first + 1; i < m_RvCount; i++)
            {
                float surface = m_RvSurf[i];
                if (surface <= 0.3f)
                {
                    break;
                }
                float since = m_RvS[i] - lastS;
                bool isMouth = mouth[i] && since >= 1500f && area[i] >= 1.25f * lastA;
                bool spaced = (since >= 4000f && area[i] >= 1.15f * lastA) || (since >= 5000f && area[i] > lastA);
                if (!isMouth && !spaced)
                {
                    continue;
                }
                float x = m_RvX[i], z = m_RvZ[i];
                int cx = Clamp((int)((x + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                int cz = Clamp((int)((z + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                if (!InMap(x, z, 150f) || hy[cz * kCtrlRes + cx] >= sea + surface - 1f)
                {
                    continue; // outside, or the bed is filled here (road at grade): the next vertex
                }
                float radius = Clamp(m_RvW[i] * (float)Math.Sqrt((area[i] - lastA) / area[i]), 30f, 150f);
                radius = Math.Max(15f, Math.Min(radius, DryBelowRadius(cx, cz, sea + surface - 0.3f, radius, hy, planned) - 10f));
                bool onLake = false;
                foreach (LakeSource l in m_Out.m_Lakes)
                {
                    if (Dist(l.m_X, l.m_Z, x, z) < l.m_Radius + radius)
                    {
                        onLake = true;
                        break;
                    }
                }
                if (onLake)
                {
                    continue;
                }
                if (placed >= kMaxDischargeSources || used + radius * radius > budget)
                {
                    capped++;
                    break;
                }
                used += radius * radius;
                m_Out.m_Lakes.Add(new LakeSource { m_X = x, m_Z = z, m_Level = sea + surface + nearLake, m_Radius = radius });
                placed++;
                if (isMouth)
                {
                    byMouth++;
                }
                else
                {
                    bySpacing++;
                }
                lastS = m_RvS[i];
                lastA = area[i];
            }
            Log($"river: discharge sources {placed} along the flow ({byMouth} at tributary mouths of {mouths}, {bySpacing} by spacing, " +
                $"catchment {area[first]:F1} -> {lastA:F1} km2, radii^2 {used / (r0 * r0):F1} of {kDischargeBudget:F0} x the entry's)" +
                (capped > 0 ? " CAP HIT: further sources left out" : ""));
        }
    }
}
