using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        // ------------------------------------------------------------------ control fields

        private void BuildStartFields()
        {
            int n = kCtrlRes;
            var inside = new bool[n * n];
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

            // The starting area keeps its natural altitude (not sunk into a bowl) with the relief flattened round it,
            // and always stays a few metres above the sea.
            double sum = 0;
            int count = 0;
            // Intentional stride-3 subsample for speed (keep as-is for seed stability; E3).
            for (int i = 0; i < inside.Length; i += 3)
            {
                if (inside[i])
                {
                    float sx = -kHalf + (i % n + 0.5f) * kCtrlCell, sz = -kHalf + (i / n + 0.5f) * kCtrlCell;
                    sum += ApplyTrend(sx, sz, Shape(sx, sz, lod: true));
                    count++;
                }
            }
            m_StartLevel = Math.Max(6f, count > 0 ? (float)(sum / count) : 6f);
            Log($"starting area: {count * 3} control cells, level {m_StartLevel:F1} m above sea");
        }

        private const float kStartMinHeight = 6f, kStartKeepRelief = 0.3f;
        // kElevClearance (the deck's drop to m_ElevCap) and kBridgeFillSlack (Hydrology.cs: water may rise this much back above
        // m_ElevCap) are a pair: water under a bridge stays 8 - 3 = 5 m below the deck. Change one, change the other.
        private const float kRoadMaskPad = 30f, kElevClearance = 8f, kElevInner = 20f, kElevOuter = 170f;
        private const float kTunnelDefaultCover = 15f, kTunnelInner = 30f, kTunnelOuter = 230f;
        private const float kCutPad = 20f, kShipLaneInner = 110f, kShipLaneOuter = 360f, kWorldEdgeBlend = 300f;

        private float m_StartLevel = kStartMinHeight;

        private float StartTarget(float h) => Math.Max(kStartMinHeight, m_StartLevel + (h - m_StartLevel) * kStartKeepRelief);

        private void BuildConstraintFields()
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

            const float kReach = 1100f;
            const int kBuckets = 64;
            List<int>[] buckets = BuildConstraintBuckets(kBuckets, _ => kReach, out float bucketSize);

            bool island = m_P.m_Sea == SeaMode.Island;
            Parallel.For(0, n, zi =>
            {
                float z = -kHalf + (zi + 0.5f) * kCtrlCell;
                for (int xi = 0; xi < n; xi++)
                {
                    float x = -kHalf + (xi + 0.5f) * kCtrlCell;
                    List<int> list = buckets[Clamp((int)((z + kHalf) / bucketSize), 0, kBuckets - 1) * kBuckets +
                                             Clamp((int)((x + kHalf) / bucketSize), 0, kBuckets - 1)];
                    if (list == null)
                    {
                        continue;
                    }

                    float natural = float.NaN;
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
                                if (float.IsNaN(natural))
                                {
                                    natural = NaturalCtrlHeight(x, z) + m_Req.m_SeaLevel;
                                }
                                // Over open water (islands) the fill stays a narrow causeway.
                                bool causeway = island && natural < m_Req.m_SeaLevel;
                                float inner = c.m_HalfWidth + (causeway ? 6f : 15f);
                                float diff = Math.Abs(natural - y);
                                // A cut (land above the road) gets wider, gentler sides than a fill: steep cut walls
                                // render as bare rock.
                                float blend = causeway ? Clamp(diff * 1.0f, 40f, 150f)
                                    : natural > y ? Clamp(diff * 6f, 200f, 1000f)
                                    : Clamp(diff * 3.5f, 150f, 800f);
                                float w = 1f - SmoothStep(inner, inner + blend, d);
                                if (w > 0f)
                                {
                                    gMax = Math.Max(gMax, w);
                                    // Inverse-distance weighting: on a road its own height wins, even with another road
                                    // at a different height nearby.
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
                                float w = 1f - SmoothStep(c.m_HalfWidth + kTunnelInner, c.m_HalfWidth + kTunnelOuter, d);
                                if (w > 0f)
                                {
                                    float floor = y + (c.m_Cover > 0f ? c.m_Cover : kTunnelDefaultCover);
                                    if (w > tW || (w == tW && floor > tFloor))
                                    {
                                        tW = w;
                                        tFloor = floor;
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
                            default:
                                // All five kinds are handled above; a kind added later must get its own case here.
                                break;
                        }
                    }

                    int idx = zi * n + xi;
                    if (gSumW > 0f)
                    {
                        m_GroundW[idx] = gMax;
                        m_GroundT[idx] = gSumWT / gSumW - m_Req.m_SeaLevel;
                    }
                    m_RoadMask[idx] = roadMask;
                    m_CutFloor[idx] = cutFloor < float.MaxValue ? cutFloor - m_Req.m_SeaLevel : float.MaxValue;
                    m_ElevW[idx] = eW;
                    m_ElevCap[idx] = eW > 0f ? eCap - m_Req.m_SeaLevel : 0f;
                    m_TunnelW[idx] = tW;
                    m_TunnelFloor[idx] = tW > 0f ? tFloor - m_Req.m_SeaLevel : 0f;
                    m_WaterW[idx] = wW;
                }
            });
        }

        /// <summary>Shape plus start-area and river adjustments, without fitting; used to size blends.</summary>
        private float NaturalCtrlHeight(float x, float z)
        {
            RiverSample river = SampleRiver(x, z);
            float h = TrendBesideRiver(x, z, ShapeWith(x, z, true), river);
            float cx = (x + kHalf) / kCtrlCell - 0.5f;
            float cz = (z + kHalf) / kCtrlCell - 0.5f;
            float s = Bilinear(m_StartMask, cx, cz);
            if (s > 0f)
            {
                h += (StartTarget(h) - h) * s;
            }
            return RavineCarve(x, z, RiverCarve(h, river));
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
                        h = RiverCarve(TrendBesideRiver(x, z, ShapeWith(x, z, true, true, b.L), river), river) + sea;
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
            if (m_Req.m_BackdropWaterResolution > 0)
            {
                BuildBackdropWater(m_Req.m_BackdropWaterResolution);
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
            if (m_P.m_River)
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
                        // Half a cell wider than the channel, so even a narrow river is a line of cells.
                        float rs = RiverSurfaceAt(x, z, 0.5f * cell);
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
