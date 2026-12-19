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
        private const float kBridgeFillSlack = Cs2Contract.kBridgeFillSlack;
        private const float kMinSourceDepth = 1.5f;
        private const int kMaxSourcesPerLake = 3;
        private const float kWaterEps = 0.3f, kRiverBandPad = 40f, kCreekBandPad = 20f;
        private const float kPitFillMargin = 0.05f, kLakeFloorMargin = 0.8f;

        private float[] m_Hydro;
        private float[] m_Surface;
        private bool[] m_IsSea;
        /// <summary>Stage-A freshwater protection mask (1024×1024, 0..1): 1 on wet river/creek/lake cells plus a ~20 m bank lip.</summary>
        private float[] m_WaterProtect;
        private bool[] m_FreshWet;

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
            m_IsSea = isSea;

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
            // Cells straddling a bank count as river/creek too. Filled as basins they made a row of steps along both banks.
            m_RiverBand = new bool[n * n];
            bool hasCreeks = m_Creeks != null && m_Creeks.Count > 0;
            if (m_P.m_River || hasCreeks)
            {
                // The per-cell probes are independent: run them in parallel into rs, then seed in index order (the queue
                // order is part of the result).
                var rsCell = new float[n * n];
                bool[] band = m_RiverBand;
                bool hasRiver = m_P.m_River;
                Parallel.For(0, n, cz =>
                {
                    float z = -kHalf + (cz + 0.5f) * kCtrlCell;
                    for (int cx = 0; cx < n; cx++)
                    {
                        int i = cz * n + cx;
                        float x = -kHalf + (cx + 0.5f) * kCtrlCell;
                        bool inBand = false;
                        float rs = float.NaN;
                        if (hasRiver)
                        {
                            RiverSample r = SampleRiver(x, z);
                            inBand = r.m_Has && r.m_D < r.m_W + kRiverBandPad;
                            rs = inBand && r.m_D < r.m_W + kCtrlCell ? r.m_Surface : float.NaN;
                        }
                        if (float.IsNaN(rs) && hasCreeks)
                        {
                            // A creek's channel is water like the river's; skip the narrow probe if outside the 20 m band.
                            if (!float.IsNaN(CreekSurfaceAt(x, z, kCreekBandPad)))
                            {
                                inBand = true;
                                rs = CreekSurfaceAt(x, z, kCtrlCell);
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
            // Stage A pure-nature depression components: basins fill cleanly to their natural geological spill level
            // (zero road, rail, bridge, cut, or start-area clamping).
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
                    int cx = c % n, cz = c / n;
                    // The river's head lake or terminal lake is planned river water: a lake whatever the lake setting.
                    float wx = -kHalf + (cx + 0.5f) * kCtrlCell, wz = -kHalf + (cz + 0.5f) * kCtrlCell;
                    if (!basin.m_PlannedRiverLake
                        && ((m_HlMask != null && HeadLakeField(m_HlMask, wx, wz) > 0.25f)
                            || (m_TlMask != null && TerminalField(m_TlMask, wx, wz) > 0.25f)))
                    {
                        basin.m_PlannedRiverLake = true;
                    }
                    if (m_HlMask != null && !basin.m_RiverFed
                        && HeadLakeField(m_HlMask, wx, wz) > 0.5f)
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
            // at the river's level (when >= 10 ha, or when it is a planned head/terminal/creek-coupled lake).
            if (m_Creeks != null && m_Creeks.Count > 0 && pools.Count > 0)
            {
                var poolByCell = new Dictionary<int, Pool>();
                foreach (Pool p in pools)
                {
                    foreach (int c in p.m_Cells)
                    {
                        poolByCell[c] = p;
                    }
                }
                void MarkPoolNear(float wx, float wz)
                {
                    int cx0 = Clamp((int)((wx + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                    int cz0 = Clamp((int)((wz + kHalf) / kCtrlCell), 0, kCtrlRes - 1);
                    for (int dz = -12; dz <= 12; dz++)
                    {
                        int z = cz0 + dz;
                        if (z < 0 || z >= kCtrlRes) continue;
                        for (int dx = -12; dx <= 12; dx++)
                        {
                            int x = cx0 + dx;
                            if (x < 0 || x >= kCtrlRes || dx * dx + dz * dz > 144) continue;
                            if (poolByCell.TryGetValue(z * kCtrlRes + x, out Pool hit))
                            {
                                hit.m_PlannedCreekLake = true;
                            }
                        }
                    }
                }
                foreach (Creek ck in m_Creeks)
                {
                    if (ck.N < 2) continue;
                    if (ck.FromLake)
                    {
                        MarkPoolNear(ck.X[0], ck.Z[0]);
                    }
                    if (ck.Terminus == WaterTerminus.Lake)
                    {
                        MarkPoolNear(ck.X[ck.N - 1], ck.Z[ck.N - 1]);
                    }
                }
            }
            pools.Sort((a, b) => b.m_Cells.Count.CompareTo(a.m_Cells.Count));
            var lakePools = new List<Pool>();
            int ownLakes = 0;
            foreach (Pool pool in pools)
            {
                float area = pool.m_Cells.Count * cellArea;
                float depth = pool.m_Basin.m_LakeLevel - pool.m_MinH;
                bool admit;
                if (pool.m_PlannedCreekLake && area >= 35_000f && depth >= 1.5f)
                {
                    admit = true;
                }
                else if (pool.m_Basin.m_PlannedRiverLake && pool.m_Basin.m_RiverFed)
                {
                    admit = depth >= Math.Min(2f, m_P.m_MinLakeDepth)
                        && !(pool.m_Basin.m_HeadLakeOnly && area < LakeRules.kHeadLakeOnlyMinArea);
                }
                else
                {
                    LakeKind kind = pool.m_Basin.m_RiverFed ? LakeKind.RiverBowl : LakeKind.Basin;
                    admit = LakeRules.Admits(kind, m_P, area, depth, ownLakes)
                        && (!pool.m_Basin.m_RiverFed || m_P.m_MaxLakes > 0 || area >= 160_000f)
                        && !(pool.m_Basin.m_HeadLakeOnly && area < LakeRules.kHeadLakeOnlyMinArea);
                }
                if (admit)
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
                    Log($"DBG   floor set at ({-kHalf + (fc % n + 0.5f) * kCtrlCell:F0},{-kHalf + (fc / n + 0.5f) * kCtrlCell:F0}): ground {hy[fc] - sea:F1}");
                }
                foreach (Pool pl in pools)
                {
                    if (pl.m_Basin == b)
                    {
                        Log($"DBG   pool {pl.m_Cells.Count} cells, lowest {pl.m_MinH - sea:F1}, lake {pl.m_IsLake}");
                    }
                }
            }
            Log($"DBG cell: ground {hy[dbg] - sea:F1}, filled {filled[dbg] - sea:F1}, river {(riverLevel[dbg] > float.MinValue ? riverLevel[dbg] - sea : float.NaN):F1}");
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
                    // A river-fed basin has water directly adjacent: fill slightly above river level (+0.22 m) and feather
                    // onto the natural +0.22 m contour so neither a stubby side trench nor a pancake rim step remains.
                    float bankFill = basin.m_Floor < float.MaxValue
                        ? Math.Min(basin.m_Level + 0.22f, basin.m_Floor - kWaterEps)
                        : basin.m_Level + 0.22f;
                    pits++;
                    FillCells(basin.m_Cells, bankFill, hy, pitFill, allowRiverBand: true);
                    fillTo = bankFill;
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
                float aboveSea = Math.Min(basin.m_Level - kPitFillMargin, sea + 0.5f);
                if (fillTo < sea && aboveSea > fillTo)
                {
                    FillCells(basin.m_Cells, aboveSea, hy, pitFill);
                }
            }
            foreach (Pool pool in pools)
            {
                if (!pool.m_IsLake && pool.m_Basin.m_HasLake)
                {
                    pits++;
                    float pFill = pool.m_Basin.m_RiverFed ? pool.m_Basin.m_Level + 0.22f : pool.m_Basin.m_LakeLevel;
                    FillCells(pool.m_Cells, pFill, hy, pitFill, allowRiverBand: pool.m_Basin.m_RiverFed);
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
                    FillCells(pool.m_Cells, level + 0.22f, hy, pitFill, allowRiverBand: true);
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
            // steps). Inside m_RiverBand, smoothly feather pitFill right up to the bank edge (w + 1..16 m) so filled
            // river-bank pockets leave neither a 40 m bank moat nor any riverbed rise.
            float step = 2f * kHalf / res;
            bool hasRiver = m_P.m_River;
            bool hasCreeks = m_CkGrid != null && m_Creeks != null && m_Creeks.Count > 0;
            Parallel.For(0, res, z =>
            {
                float fz = (z + 0.5f) / f - 0.5f;
                int z0 = Math.Max(0, Math.Min(n - 2, (int)Math.Floor(fz)));
                float tz = Math.Max(0f, Math.Min(1f, fz - z0));
                int cz = z / f;
                float wz = -kHalf + (z + 0.5f) * step;
                for (int x = 0; x < res; x++)
                {
                    int cellIdx = cz * n + x / f;
                    float fx = (x + 0.5f) / f - 0.5f;
                    int x0 = Math.Max(0, Math.Min(n - 2, (int)Math.Floor(fx)));
                    if (m_RiverBand[cellIdx])
                    {
                        if (pitFill[z0 * n + x0] == float.MinValue && pitFill[z0 * n + x0 + 1] == float.MinValue
                            && pitFill[(z0 + 1) * n + x0] == float.MinValue && pitFill[(z0 + 1) * n + x0 + 1] == float.MinValue)
                        {
                            continue;
                        }
                        float txB = Math.Max(0f, Math.Min(1f, fx - x0));
                        int iB = z * res + x;
                        float hOrig = heights[iB];
                        float hFill = BlendFillLevel(pitFill, n, x0, z0, txB, tz, hOrig);
                        if (hFill > hOrig)
                        {
                            float wx = -kHalf + (x + 0.5f) * step;
                            float gate = 1f;
                            if (hasRiver)
                            {
                                RiverSample rv = SampleRiver(wx, wz);
                                if (rv.m_Has)
                                {
                                    gate = Math.Min(gate, SmoothStep(rv.m_W + 1f, rv.m_W + 16f, rv.m_D));
                                }
                            }
                            if (gate > 0f && hasCreeks && !float.IsNaN(CreekSurfaceAt(wx, wz, 16f)))
                            {
                                gate = float.IsNaN(CreekSurfaceAt(wx, wz, 2f)) ? Math.Min(gate, 0.5f) : 0f;
                            }
                            heights[iB] = hOrig + (hFill - hOrig) * gate;
                        }
                        continue;
                    }
                    float tx = Math.Max(0f, Math.Min(1f, fx - x0));
                    int i = z * res + x;
                    heights[i] = BlendFillLevel(pitFill, n, x0, z0, tx, tz, heights[i]);
                }
            });
            for (int c = 0; c < n * n; c++)
            {
                if (!m_RiverBand[c] || pitFill[c] == float.MinValue)
                {
                    continue;
                }
                int cx = c % n, cz = c / n;
                float sum = 0f;
                for (int dz = 0; dz < f; dz++)
                {
                    int row = (cz * f + dz) * res + cx * f;
                    for (int dx = 0; dx < f; dx++)
                    {
                        sum += heights[row + dx];
                    }
                }
                hy[c] = sum / (f * f);
            }

            if (m_P.m_River)
            {
                PlaceRiverSources(hy, surface);
            }
            if (m_Creeks != null && m_Creeks.Count > 0)
            {
                PlaceCreekSources(hy, surface);
            }

            int dry = 0;
            for (int i = 0; i < n * n; i++)
            {
                if (surface[i] <= hy[i])
                {
                    dry++;
                }
            }
            m_Out.m_LandFraction = dry / (float)(n * n);
            m_Out.m_StartAreaLandFraction = 1f;
            Log($"hydrology: {lakes} lakes, {pits} pits filled, land {m_Out.m_LandFraction:P0}");

            m_Hydro = hy;
            m_Surface = surface;
            m_Out.m_HydroResolution = n;
            m_Out.m_WaterSurface = surface;
        }

        private void ComputeStartAreaLandFraction()
        {
            if (m_StartMask == null || m_Surface == null || m_Hydro == null)
            {
                m_Out.m_StartAreaLandFraction = 1f;
                return;
            }
            int startCells = 0, startDry = 0;
            for (int i = 0; i < m_StartMask.Length; i++)
            {
                if (m_StartMask[i] > 0.99f)
                {
                    startCells++;
                    if (m_Surface[i] <= m_Hydro[i])
                    {
                        startDry++;
                    }
                }
            }
            m_Out.m_StartAreaLandFraction = startCells > 0 ? startDry / (float)startCells : 1f;
            Log($"starting area dry fraction: {m_Out.m_StartAreaLandFraction:P0}");
        }

        /// <summary>
        /// Builds the frozen Stage-A freshwater protection mask (1024×1024): exact wet freshwater cells (m_FreshWet,
        /// guaranteed 0.000 m modification by Stage B) plus a tight 1-cell (14 m) soft bank feather (m_WaterProtect)
        /// so dry road/rail approaches 15-25 m from water still grade smoothly without steep steps.
        /// </summary>
        private void BuildWaterProtectMask()
        {
            int n = kCtrlRes;
            var raw = new float[n * n];
            m_FreshWet = new bool[n * n];
            for (int i = 0; i < raw.Length; i++)
            {
                bool wetFresh = m_Surface[i] > m_Hydro[i] - 0.1f && !m_IsSea[i];
                if (wetFresh)
                {
                    raw[i] = 1f;
                    m_FreshWet[i] = true;
                }
            }
            m_WaterProtect = BoxBlur(raw, n, 1);
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] > m_WaterProtect[i])
                {
                    m_WaterProtect[i] = raw[i];
                }
            }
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
                bool roadOrStart = (m_RoadMask != null && m_RoadMask[i] > 0.2f)
                    || (m_GroundW != null && m_GroundW[i] > 0.3f)
                    || (m_StartMask != null && m_StartMask[i] > 0.5f);
                if (m_Surface[i] > m_Hydro[i] || m_RiverBand[i] || roadOrStart)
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

        private void FillCells(List<int> cells, float fillTo, float[] hy, float[] pitFill, bool allowRiverBand = false)
        {
            int n = kCtrlRes;
            Queue<(int cell, int ring)> rimQ = allowRiverBand ? new Queue<(int, int)>() : null;
            HashSet<int> rimSeen = allowRiverBand ? new HashSet<int>(cells) : null;
            foreach (int c in cells)
            {
                if (hy[c] < fillTo && (allowRiverBand || !m_RiverBand[c]))
                {
                    pitFill[c] = Math.Max(pitFill[c], fillTo);
                    if (!allowRiverBand || !m_RiverBand[c])
                    {
                        hy[c] = fillTo;
                    }
                    if (allowRiverBand)
                    {
                        rimQ.Enqueue((c, 0));
                    }
                }
            }
            if (allowRiverBand && rimQ.Count > 0)
            {
                // Expand 2 cells onto straddling rim/bank cells (hy >= fillTo - 0.45 m) so BlendFillLevel has wSum == 1
                // on every < fillTo sub-pixel inside the bowl wall (eliminating the straddling-cell moat ring while
                // BlendFillLevel's h < level check leaves all >= fillTo sub-pixels untouched).
                while (rimQ.Count > 0)
                {
                    (int cur, int ring) = rimQ.Dequeue();
                    if (ring >= 2) continue;
                    int nextRing = ring + 1;
                    int cx = cur % n, cz = cur / n;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + kDx[k], nz = cz + kDz[k];
                        if (nx < 0 || nz < 0 || nx >= n || nz >= n) continue;
                        int nb = nz * n + nx;
                        if (!rimSeen.Add(nb) || hy[nb] < fillTo - 0.45f) continue;
                        float wx = -kHalf + (nx + 0.5f) * kCtrlCell, wz = -kHalf + (nz + 0.5f) * kCtrlCell;
                        RiverSample rv = m_P.m_River ? SampleRiver(wx, wz) : default;
                        if ((rv.m_Has && rv.m_D < rv.m_W + 2f) || !float.IsNaN(CreekSurfaceAt(wx, wz, 2f))) continue;
                        pitFill[nb] = Math.Max(pitFill[nb], fillTo);
                        if (!m_RiverBand[nb] && hy[nb] < fillTo)
                        {
                            hy[nb] = fillTo;
                        }
                        rimQ.Enqueue((nb, nextRing));
                    }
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
            public bool m_PlannedCreekLake;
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
            /// <summary>Explicitly planned river head lake (m_HlMask) or terminal lake (m_TlMask).</summary>
            public bool m_PlannedRiverLake;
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
                Lap("hydro-before-discharge");
                PlaceDischargeSources(first, hy, planned);
                Lap("discharge-sources");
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
