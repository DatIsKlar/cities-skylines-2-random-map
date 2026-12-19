using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // ------------------------------------------------------------------ control fields

        /// <summary>
        /// Builds the starting-tile footprint mask (1 inside the chosen starting tiles, fading out over 450 m) so
        /// railways, power lines, and procedural boulders stay out of town. Does NOT flatten or alter terrain height.
        /// </summary>
        private void BuildStartMask()
        {
            int n = kCtrlRes;
            var inside = new bool[n * n];
            int count = 0;
            foreach (float[] poly in m_Req.m_StartAreas)
            {
                float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
                for (int i = 0; i < poly.Length; i += 2)
                {
                    minX = Math.Min(minX, poly[i]);
                    maxX = Math.Max(maxX, poly[i]);
                    minZ = Math.Min(minZ, poly[i + 1]);
                    maxZ = Math.Max(maxZ, poly[i + 1]);
                }
                int x0 = Math.Max(0, (int)((minX + kHalf) / kCtrlCell) - 1);
                int x1 = Math.Min(n - 1, (int)((maxX + kHalf) / kCtrlCell) + 1);
                int z0 = Math.Max(0, (int)((minZ + kHalf) / kCtrlCell) - 1);
                int z1 = Math.Min(n - 1, (int)((maxZ + kHalf) / kCtrlCell) + 1);
                for (int zi = z0; zi <= z1; zi++)
                {
                    float z = -kHalf + (zi + 0.5f) * kCtrlCell;
                    for (int xi = x0; xi <= x1; xi++)
                    {
                        float x = -kHalf + (xi + 0.5f) * kCtrlCell;
                        if (PointInPolygon(poly, x, z))
                        {
                            if (!inside[zi * n + xi]) count++;
                            inside[zi * n + xi] = true;
                        }
                    }
                }
            }

            float[] startDist = ChamferDistance(inside, n, kCtrlCell);
            m_StartMask = new float[n * n];
            for (int i = 0; i < m_StartMask.Length; i++)
            {
                m_StartMask[i] = 1f - SmoothStep(0f, 450f, startDist[i]);
            }
            Log($"starting area mask: {count} control cells (natural ground preserved)");
        }

        private const float kRoadMaskPad = 30f, kElevClearance = Cs2Contract.kElevClearance, kElevInner = 16f, kElevOuter = 90f;
        private const float kTunnelSeaInner = 30f, kTunnelSeaOuter = 160f;
        private const float kCutPad = 20f, kShipLaneInner = 110f, kShipLaneOuter = 360f, kWorldEdgeBlend = 300f;

        /// <summary>
        /// Stage B localized, water-masked civil earthworks: builds corridor fields around planned constraints
        /// (with ZERO terrain lifting over land tunnels) and stamps them directly onto finished Stage-A heights only
        /// in touched corridors, keeping all Stage-A freshwater bodies protected.
        /// </summary>
        private void ApplyCivilEarthworks(float[] heights, int res)
        {
            int n = kCtrlRes;
            m_GroundW = new float[n * n];
            m_GroundT = new float[n * n];
            m_ElevW = new float[n * n];
            m_ElevCap = new float[n * n];
            m_TunnelW = new float[n * n];
            m_TunnelFloor = new float[n * n];
            m_WaterW = new float[n * n];
            m_RoadMask = new float[n * n];
            m_CutFloor = new float[n * n];
            for (int i = 0; i < m_CutFloor.Length; i++)
            {
                m_CutFloor[i] = float.MaxValue;
            }

            List<Constraint> segs = m_Req.m_Constraints;
            if (segs.Count == 0)
            {
                return;
            }

            const float kReach = 450f;
            const int kBuckets = 64;
            List<int>[] buckets = BuildConstraintBuckets(kBuckets, _ => kReach, out float bucketSize);
            var activeRow = new bool[n];
            var activeCell = new bool[n * n];

            bool island = m_P.m_Sea == SeaMode.Island;
            float sea = m_Req.m_SeaLevel;
            Parallel.For(0, n, zi =>
            {
                float z = -kHalf + (zi + 0.5f) * kCtrlCell;
                bool rowTouched = false;
                for (int xi = 0; xi < n; xi++)
                {
                    float x = -kHalf + (xi + 0.5f) * kCtrlCell;
                    List<int> list = buckets[Clamp((int)((z + kHalf) / bucketSize), 0, kBuckets - 1) * kBuckets +
                                             Clamp((int)((x + kHalf) / bucketSize), 0, kBuckets - 1)];
                    if (list == null)
                    {
                        continue;
                    }

                    int idx = zi * n + xi;
                    float natural = m_Hydro[idx];
                    float gMax = 0f, gSumW = 0f, gSumWT = 0f, roadMask = 0f;
                    float eW = 0f, eCap = 0f, tW = 0f, tFloor = 0f, wW = 0f, cutFloor = float.MaxValue;
                    for (int k = 0; k < list.Count; k++)
                    {
                        Constraint c = segs[list[k]];
                        float d = SegmentDistance(c, x, z, out float t);
                        if (d > kReach)
                        {
                            continue;
                        }
                        float y = c.m_Y0 + (c.m_Y1 - c.m_Y0) * t;
                        switch (c.m_Kind)
                        {
                            case ConstraintKind.Ground:
                            {
                                if (d < c.m_HalfWidth + kRoadMaskPad)
                                {
                                    roadMask = 1f;
                                }
                                bool causeway = island && natural < sea;
                                float inner = c.m_HalfWidth + 6f;
                                // Size the blend skirt from the centerline cut/fill offset rather than pixel height so an
                                // at-grade track on a steep mountainside never snowballs into a 160 m wide side-hill shelf.
                                float px = c.m_X0 + (c.m_X1 - c.m_X0) * t;
                                float pz = c.m_Z0 + (c.m_Z1 - c.m_Z0) * t;
                                float centerNat = NaturalCtrlHeight(px, pz) + sea;
                                float centerDiff = Math.Abs(centerNat - y);
                                float blend = causeway ? Clamp(Math.Abs(natural - y) * 1.0f, 35f, 140f)
                                    : centerNat > y ? Clamp(centerDiff * 4.5f, 30f, 115f)
                                    : Clamp(centerDiff * 4.2f, 28f, 120f);
                                float w = 1f - SmoothStep(inner, inner + blend, d);
                                if (w > 0f)
                                {
                                    gMax = Math.Max(gMax, w);
                                    float dd = Math.Max(0f, d - c.m_HalfWidth) + 10f;
                                    float wi = w * w / (dd * dd);
                                    gSumW += wi;
                                    gSumWT += wi * y;
                                }
                                break;
                            }
                            case ConstraintKind.Elevated:
                            {
                                float w = 1f - SmoothStep(c.m_HalfWidth + kElevInner, c.m_HalfWidth + kElevOuter, d);
                                if (w > 0f)
                                {
                                    float cap = y - kElevClearance;
                                    if (w > eW || (w == eW && cap < eCap))
                                    {
                                        eW = w;
                                        eCap = cap;
                                    }
                                }
                                break;
                            }
                            case ConstraintKind.Tunnel:
                            {
                                // Stage A terrain is already finished and eroded: land tunnels (c.m_Cover == 0) NEVER
                                // lift mountain roofs. Only undersea/shore island tunnels (c.m_Cover > 0) keep seabed cover.
                                if (c.m_Cover > 0f)
                                {
                                    float w = 1f - SmoothStep(c.m_HalfWidth + kTunnelSeaInner, c.m_HalfWidth + kTunnelSeaOuter, d);
                                    if (w > 0f)
                                    {
                                        float floor = y + c.m_Cover;
                                        // Over open sea, seabed cover over an undersea tunnel may NEVER rise above sea - 1.5 m
                                        // (prevents artificial coastal peninsulas even beneath tall island cliffs).
                                        if (natural < sea - 1.5f)
                                        {
                                            floor = Math.Min(floor, sea - 1.5f);
                                        }
                                        if (w > tW || (w == tW && floor > tFloor))
                                        {
                                            tW = w;
                                            tFloor = floor;
                                        }
                                    }
                                }
                                break;
                            }
                            case ConstraintKind.Cut:
                            {
                                if (d < c.m_HalfWidth + kCutPad)
                                {
                                    cutFloor = Math.Min(cutFloor, y);
                                }
                                break;
                            }
                            case ConstraintKind.Water:
                            {
                                float w = 1f - SmoothStep(kShipLaneInner, kShipLaneOuter, d);
                                wW = Math.Max(wW, w);
                                break;
                            }
                        }
                    }

                    if (gSumW > 0f)
                    {
                        m_GroundW[idx] = gMax;
                        m_GroundT[idx] = gSumWT / gSumW - sea;
                    }
                    m_RoadMask[idx] = roadMask;
                    m_CutFloor[idx] = cutFloor < float.MaxValue ? cutFloor - sea : float.MaxValue;
                    m_ElevW[idx] = eW;
                    m_ElevCap[idx] = eW > 0f ? eCap - sea : 0f;
                    m_TunnelW[idx] = tW;
                    m_TunnelFloor[idx] = tW > 0f ? tFloor - sea : 0f;
                    m_WaterW[idx] = wW;
                    if (gMax > 0f || eW > 0f || tW > 0f || wW > 0f)
                    {
                        activeCell[idx] = true;
                        rowTouched = true;
                    }
                }
                if (rowTouched)
                {
                    activeRow[zi] = true;
                }
            });

            // Stamp localized earthworks directly onto heights[] only in active corridor rows/cells.
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;
            float step = 2f * kHalf / res;
            int touchedPx = 0;
            Parallel.For(0, res, zi =>
            {
                float z = -kHalf + (zi + 0.5f) * step;
                float cz = (z + kHalf) / kCtrlCell - 0.5f;
                int rz = Clamp((int)Math.Floor(cz), 0, n - 1);
                int rz1 = Math.Min(n - 1, rz + 1);
                if (!activeRow[rz] && !activeRow[rz1])
                {
                    return;
                }
                int row = zi * res;
                int localTouched = 0;
                for (int xi = 0; xi < res; xi++)
                {
                    float x = -kHalf + (xi + 0.5f) * step;
                    float cx = (x + kHalf) / kCtrlCell - 0.5f;
                    int rx = Clamp((int)Math.Floor(cx), 0, n - 1);
                    int rx1 = Math.Min(n - 1, rx + 1);
                    if (!activeCell[rz * n + rx] && !activeCell[rz * n + rx1]
                        && !activeCell[rz1 * n + rx] && !activeCell[rz1 * n + rx1])
                    {
                        continue;
                    }

                    // Exact Stage-B freshwater invariant: pixels inside any Stage-A wet freshwater control cell are never modified.
                    int ownCz = Clamp((int)((z + kHalf) / kCtrlCell), 0, n - 1);
                    int ownCx = Clamp((int)((x + kHalf) / kCtrlCell), 0, n - 1);
                    if (m_FreshWet != null && m_FreshWet[ownCz * n + ownCx])
                    {
                        continue;
                    }

                    float hNat = heights[row + xi] - sea;
                    float h = hNat;
                    float onRoad = Bilinear(m_RoadMask, cx, cz);
                    float wp = m_WaterProtect != null ? Bilinear(m_WaterProtect, cx, cz) : 0f;

                    float gw = Bilinear(m_GroundW, cx, cz);
                    if (gw > 0f)
                    {
                        float t = BilinearMasked(m_GroundT, m_GroundW, cx, cz);
                        float nextH = h + (t - h) * gw;
                        // Hard Stage-B freshwater invariant: corridor earthworks neither fill channels/lakes nor cut
                        // through protective riverbanks.
                        if (wp > 0f)
                        {
                            nextH = hNat + (nextH - hNat) * (1f - wp);
                        }
                        h = nextH;
                    }
                    float tw = Bilinear(m_TunnelW, cx, cz) * (1f - onRoad);
                    if (tw > 0f)
                    {
                        float floor = BilinearMasked(m_TunnelFloor, m_TunnelW, cx, cz);
                        if (h < floor)
                        {
                            h += (floor - h) * tw * (1f - wp);
                        }
                    }
                    float ew = Bilinear(m_ElevW, cx, cz) * (1f - onRoad);
                    if (ew > 0f)
                    {
                        float cap = BilinearMasked(m_ElevCap, m_ElevW, cx, cz);
                        if (h > cap)
                        {
                            h += (cap - h) * ew * (1f - wp);
                        }
                    }
                    float ww = Bilinear(m_WaterW, cx, cz) * (1f - onRoad);
                    if (ww > 0f && h > kWaterCap)
                    {
                        h += (kWaterCap - h) * ww;
                    }
                    if (h != hNat)
                    {
                        float absH = h + sea;
                        heights[row + xi] = absH < lo ? lo : (absH > hi ? hi : absH);
                        localTouched++;
                    }
                }
                if (localTouched > 0)
                {
                    System.Threading.Interlocked.Add(ref touchedPx, localTouched);
                }
            });

            // Sync m_Hydro on modified corridor control cells so Resources, Forests & SurfaceDetail see final ground.
            int f = res / n;
            Parallel.For(0, n, cz =>
            {
                if (!activeRow[cz]) return;
                int rowC = cz * n;
                for (int cx = 0; cx < n; cx++)
                {
                    if (!activeCell[rowC + cx]) continue;
                    float sum = 0f;
                    for (int dz = 0; dz < f; dz++)
                    {
                        int rRow = (cz * f + dz) * res + cx * f;
                        for (int dx = 0; dx < f; dx++)
                        {
                            sum += heights[rRow + dx];
                        }
                    }
                    m_Hydro[rowC + cx] = sum / (f * f);
                    // Ship-lane dredging below sea level extends open sea water cleanly into the dredged channel.
                    if (m_WaterW[rowC + cx] > 0.01f && m_Hydro[rowC + cx] < sea)
                    {
                        m_Surface[rowC + cx] = sea;
                        m_IsSea[rowC + cx] = true;
                    }
                }
            });
            Log($"civil earthworks: stamped {touchedPx / (float)(res * res):P1} of playable pixels ({segs.Count} constraint segments)");
        }

        /// <summary>Finished Stage-A natural ground (metres above sea) from the frozen 1024 hydrology control grid.</summary>
        private float NaturalCtrlHeight(float x, float z)
        {
            if (m_Hydro != null)
            {
                float cx = (x + kHalf) / kCtrlCell - 0.5f;
                float cz = (z + kHalf) / kCtrlCell - 0.5f;
                return Bilinear(m_Hydro, cx, cz) - m_Req.m_SeaLevel;
            }
            return NaturalCarvedHeight(x, z);
        }

        // ------------------------------------------------------------------ world map

        private void BuildWorld(float[] heights, int res)
        {
            if (!m_Req.Flag(Flags.NoWorldBackdrop))
            {
                BuildWorldUpgraded(heights, res);
                return;
            }
            int wres = m_Req.m_WorldResolution;
            var world = new float[wres * wres];
            float wstep = 2f * GenRequest.kWorldHalf / wres;
            float sea = m_Req.m_SeaLevel;
            float lo = m_Req.m_MinHeight + 0.5f;
            float hi = m_Req.m_MaxHeight - 0.5f;

            // World pixels inside the playable square copy the playable result, so both maps agree.
            float ratio = (float)res / (2f * kHalf);
            // The layer cache again, over the world at 56 m with the world map's octaves; nodes well inside the
            // playable square are skipped (they copy the playable heights).
            const float wcell = 2f * GenRequest.kWorldHalf / kLNodes;
            BuildLayers(-GenRequest.kWorldHalf, wcell, lod: true, skipInside: kHalf - 3f * wcell);
            using var buffers = new System.Threading.ThreadLocal<LayerBuffers>(() => new LayerBuffers());
            ParallelRows("world map", wres, zi =>
            {
                LayerBuffers b = buffers.Value;
                float z = -GenRequest.kWorldHalf + (zi + 0.5f) * wstep;
                LayerRow(-GenRequest.kWorldHalf, wcell, z, b.Row);
                for (int xi = 0; xi < wres; xi++)
                {
                    float x = -GenRequest.kWorldHalf + (xi + 0.5f) * wstep;
                    float h;
                    if (Math.Abs(x) < kHalf && Math.Abs(z) < kHalf)
                    {
                        h = AverageBlock(heights, res, (x - wstep * 0.5f + kHalf) * ratio, (z - wstep * 0.5f + kHalf) * ratio, wstep * ratio);
                    }
                    else
                    {
                        RiverSample river = SampleRiver(x, z);
                        LayerPixel(b.Row, -GenRequest.kWorldHalf, wcell, x, b.L);
                        h = RiverCarve(ShapeWith(x, z, true, true, b.L), river) + sea;
                        h = h < lo ? lo : (h > hi ? hi : h);
                        // The ring runs a reduced cascade (no erosion, fitting, creeks), so its ground stepped against the
                        // playable edge: ease from the edge's own height out to the ring's over kWorldEdgeBlend.
                        float outside = Math.Max(Math.Abs(x) - kHalf, Math.Abs(z) - kHalf);
                        if (outside < kWorldEdgeBlend)
                        {
                            float ex = Math.Max(-kHalf + wstep, Math.Min(kHalf - wstep, x));
                            float ez = Math.Max(-kHalf + wstep, Math.Min(kHalf - wstep, z));
                            float edge = AverageBlock(heights, res, (ex - wstep * 0.5f + kHalf) * ratio, (ez - wstep * 0.5f + kHalf) * ratio, wstep * ratio);
                            h = edge + (h - edge) * SmoothStep(0f, kWorldEdgeBlend, Math.Max(0f, outside));
                        }
                    }
                    world[zi * wres + xi] = h;
                }
            });
            m_Out.m_WorldResolution = wres;
            m_Out.m_WorldHeights = world;
            BuildBackdropRiverSources();
            if (m_Req.m_BackdropWaterResolution > 0)
            {
                BuildBackdropWater(m_Req.m_BackdropWaterResolution);
            }
        }

        /// <summary>
        /// Places water sources along flowing river stretches outside the playable square (±7168 m) so CS2's
        /// simulated backdrop water (SourceStepBackdrop on 56 m cells) stays continuously filled instead of draining
        /// dry at the border. Playable SourceStep ignores sources outside ±7168 m.
        /// </summary>
        private void BuildBackdropRiverSources()
        {
            m_Out.m_BackdropSources.Clear();
            bool hasRiver = m_P.m_River && m_RvCount >= 2;
            bool hasCreeks = m_Creeks != null && m_Creeks.Count > 0;
            if (!hasRiver && !hasCreeks)
            {
                return;
            }
            float sea = m_Req.m_SeaLevel;
            const float kMarginOut = 280f;
            const float kOuterLimit = GenRequest.kWorldHalf - 600f;
            const float kStepDist = 1100f;
            if (hasRiver)
            {
                float run = kStepDist;
                for (int i = 0; i < m_RvCount; i++)
                {
                    if (i > 0)
                    {
                        run += m_RvS[i] - m_RvS[i - 1];
                    }
                    float x = m_RvX[i], z = m_RvZ[i];
                    float ax = Math.Abs(x), az = Math.Abs(z);
                    bool outsidePlayable = ax > kHalf + kMarginOut || az > kHalf + kMarginOut;
                    bool insideWorld = ax < kOuterLimit && az < kOuterLimit;
                    if (!outsidePlayable || !insideWorld || m_RvSurf[i] <= 0.3f)
                    {
                        // Reset run when re-entering playable area so the first point outside an exit gets a source quickly.
                        if (!outsidePlayable) run = kStepDist;
                        continue;
                    }
                    if (run < kStepDist)
                    {
                        continue;
                    }
                    run = 0f;
                    float radius = Clamp(Math.Max(m_RvW[i] * 1.15f, 80f), 80f, 170f);
                    m_Out.m_BackdropSources.Add(new LakeSource
                    {
                        m_X = x,
                        m_Z = z,
                        m_Level = sea + m_RvSurf[i] + 0.5f,
                        m_Radius = radius,
                    });
                }
            }
            AddBackdropCreekSources(kMarginOut, kOuterLimit, kStepDist);
            if (m_Out.m_BackdropSources.Count > 0)
            {
                Log($"water outside the map: {m_Out.m_BackdropSources.Count} backdrop water source(s)");
            }
        }

        /// <summary>
        /// The river beyond the map edge, for the game's coarse water layer outside the map: without it an inflowing
        /// river starts at the border in a dry bed. (Below the mouth the sea fills it anyway.)
        /// </summary>
        private void BuildBackdropWater(int bres)
        {
            var water = new float[bres * bres];
            float cell = 2f * GenRequest.kWorldHalf / bres;
            float sea = m_Req.m_SeaLevel;
            int wet = 0;
            for (int i = 0; i < water.Length; i++)
            {
                water[i] = float.MinValue;
            }
            bool hasRiver = m_P.m_River;
            bool hasCreeks = m_Creeks != null && m_Creeks.Count > 0;
            if (hasRiver || hasCreeks)
            {
                Parallel.For(0, bres, zi =>
                {
                    float z = -GenRequest.kWorldHalf + (zi + 0.5f) * cell;
                    for (int xi = 0; xi < bres; xi++)
                    {
                        float x = -GenRequest.kWorldHalf + (xi + 0.5f) * cell;
                        if (Math.Abs(x) < kHalf - cell && Math.Abs(z) < kHalf - cell)
                        {
                            continue;
                        }
                        // Half a cell wider than the channel, so even a narrow stream is a line of cells.
                        float rs = hasRiver ? RiverSurfaceAt(x, z, 0.5f * cell) : float.NaN;
                        if (float.IsNaN(rs) && hasCreeks)
                        {
                            rs = CreekBackdropSurfaceAt(x, z, 0.5f * cell);
                        }
                        if (!float.IsNaN(rs) && rs > 0.3f)
                        {
                            water[zi * bres + xi] = sea + rs;
                        }
                    }
                });
                foreach (float w in water)
                {
                    if (w > float.MinValue)
                    {
                        wet++;
                    }
                }
            }
            m_Out.m_BackdropWaterResolution = bres;
            m_Out.m_BackdropWater = water;
            Log($"river outside the map: {wet} water cells of {cell:F0} m");
        }

        private static float AverageBlock(float[] heights, int res, float fx, float fz, float size)
        {
            int x0 = Clamp((int)fx, 0, res - 1);
            int z0 = Clamp((int)fz, 0, res - 1);
            int s = Math.Max(1, (int)size);
            float sum = 0f;
            int count = 0;
            for (int z = z0; z < Math.Min(res, z0 + s); z++)
            {
                for (int x = x0; x < Math.Min(res, x0 + s); x++)
                {
                    sum += heights[z * res + x];
                    count++;
                }
            }
            return sum / count;
        }
    }
}
