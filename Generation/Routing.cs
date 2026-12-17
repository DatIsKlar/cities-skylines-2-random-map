using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public enum PlannedKind
    {
        Road,
        Rail,
        Ship,
        Power,
    }

    /// <summary>One of the mod's own connections: a polyline with absolute heights, built by the game layer.</summary>
    public sealed class PlannedNet
    {
        public PlannedKind m_Kind;
        public readonly List<float> m_X = new List<float>();
        public readonly List<float> m_Z = new List<float>();
        /// <summary>Absolute height of the net at each point.</summary>
        public readonly List<float> m_Y = new List<float>();
        /// <summary>Absolute height of the natural ground before route-filled and road fitting (diagnostics).</summary>
        public readonly List<float> m_NaturalGround = new List<float>();
        /// <summary>Height above the natural ground the route was planned on (bridge > 0, tunnel or cut &lt; 0).</summary>
        public readonly List<float> m_Elevation = new List<float>();
        /// <summary>Per point: 0 ground, 1 bridge, -1 tunnel or cut (the game layer reads it with the final ground).</summary>
        public readonly List<sbyte> m_Mode = new List<sbyte>();
        /// <summary>Per point: under the sea (island tunnel), where the seabed is raised over the tunnel.</summary>
        public readonly List<bool> m_UnderSea = new List<bool>();
        /// <summary>Per point: an end of a piece that crosses a river, so always a bridge point.</summary>
        public readonly List<bool> m_OverRiver = new List<bool>();
        /// <summary>
        /// Per point: an end of a piece made a covered tunnel (terrain kept over it), set with the constraints.
        /// </summary>
        public bool[] m_Covered;

        public int Count => m_X.Count;
    }

    /// <summary>
    /// Plans the mod's own outside connections on the natural terrain, then hands them to the fitting as constraints.
    /// Dijkstra on a 256 grid (56 m cells) with per-kind slope and water costs, then corner-cutting, resampling and
    /// a grade-limited height profile.
    /// </summary>
    public sealed partial class TerrainGenerator
    {
        private const int kRouteRes = 256;
        private const float kRouteCell = 2f * kHalf / kRouteRes;
        /// <summary>Ships need at least this much water below sea level (both for the lane search and the cost).</summary>
        private const float kShipDeepWater = -14f;

        private float[] m_RouteH;

        /// <summary>Route cells in a river channel (water to cross on a bridge even above sea level).</summary>
        private bool[] m_RouteRiver;

        /// <summary>
        /// Route cells within 300 m of a river bank. Roads and railways pay to be there, so they cross the river
        /// instead of running along it (an avenue on the bank filled the channel).
        /// </summary>
        private bool[] m_RouteRiverNear;

        /// <summary>
        /// Route cells in a closed natural hollow at least 2 m deep: future lakes. A line across one holds the lake
        /// below it, so a railway through a basin could all but empty it.
        /// </summary>
        private bool[] m_RouteLake;

        /// <summary>
        /// Dry route cells within two cells (~110 m) of the sea or a lake. Railways pay to be there, or they run along
        /// the shore half on viaducts.
        /// </summary>
        private bool[] m_RouteShore;

        /// <summary>
        /// Route cells in a closed hollow at least 0.3 m deep: where any lake, even a shallow edge, may be.
        /// </summary>
        private bool[] m_RouteWet;

        /// <summary>
        /// Route heights smoothed over ~200 m (sea floor as sea level): the lie of the land a railway follows. The
        /// railway judges grade on it and pays separately for leftover bumps (cuts, fills, bridges, tunnels) and for
        /// steep ground across its way.
        /// </summary>
        private float[] m_RouteHs;

        // Routing flags read once per generation in PlanConnections.
        private bool m_FRailValley, m_FRailTunnelCross, m_FRoadTunnelCross, m_FPillarFallback, m_FRouteLakes, m_FRouteFilled;
        private bool m_FRouteWaterAvoid, m_FRoadBridgeCost, m_FRailBridgeLimit, m_FRoutePolish;

        private void PlanConnections()
        {
            int n = kRouteRes;
            m_FRailValley = !m_Req.Flag(Flags.NoRailValleyCost);
            m_FRailTunnelCross = !m_Req.Flag(Flags.NoRailTunnelCross);
            m_FRoadTunnelCross = !m_Req.Flag(Flags.NoRoadTunnelCross);
            m_FPillarFallback = !m_Req.Flag(Flags.NoPillarFallback);
            m_FRouteLakes = !m_Req.Flag(Flags.NoRouteLakes);
            m_FRouteFilled = !m_Req.Flag(Flags.NoRouteFilled);
            m_FRouteWaterAvoid = !m_Req.Flag(Flags.NoRouteWaterAvoid);
            m_FRoadBridgeCost = !m_Req.Flag(Flags.NoRoadBridgeCost);
            m_FRailBridgeLimit = !m_Req.Flag(Flags.NoRailBridgeLimit);
            m_FRoutePolish = !m_Req.Flag(Flags.NoRoutePolish);
            m_RouteFillLvl = null;
            m_RouteLakeLvl = null;
            m_RouteH = new float[n * n];
            m_RouteRiver = new bool[n * n];
            m_RouteRiverNear = new bool[n * n];
            System.Threading.Tasks.Parallel.For(0, n, z =>
            {
                for (int x = 0; x < n; x++)
                {
                    float wx = -kHalf + (x + 0.5f) * kRouteCell, wz = -kHalf + (z + 0.5f) * kRouteCell;
                    m_RouteH[z * n + x] = NaturalCtrlHeight(wx, wz);
                    m_RouteRiver[z * n + x] = !float.IsNaN(RiverSurfaceAt(wx, wz, 30f));
                    m_RouteRiverNear[z * n + x] = !m_RouteRiver[z * n + x] && !float.IsNaN(RiverSurfaceAt(wx, wz, 300f));
                }
            });

            // Opt-in lake prediction / filled planning ground (Generation/RouteLakes.cs); before the smoothing so it sees the filled ground.
            bool[] predictedLake = m_FRouteLakes || m_FRouteFilled || m_FRouteWaterAvoid ? PredictRouteLakes(m_FRouteFilled) : null;
            m_RouteHs = SmoothedRouteHeights();
            float[] routeFilled = FloodRouteHeights();
            m_RouteLake = RouteHollowsFrom(routeFilled, 2f);
            m_RouteWet = RouteHollowsFrom(routeFilled, 0.3f);
            ApplyLakeMasks(predictedLake);
            m_RouteShore = FindShore(m_RouteWet);

            StyleParams p = m_P;
            int start = Cell(m_SiteX, m_SiteZ);
            bool island = p.m_Sea == SeaMode.Island;

            // Road: an avenue from the start to a land edge, or on an island to the coast and on in a tunnel.
            PlannedNet road = island ? PlanIslandRoad(start) : PlanAvenue(start);
            if (road != null)
            {
                m_Out.m_Planned.Add(road);
                Occupy(road);
            }

            if (!island && m_Req.m_WantRail)
            {
                PlannedNet rail = PlanRail(road);
                if (rail != null)
                {
                    LiftOverCrossings(rail, road);
                    m_Out.m_Planned.Add(rail);
                    Occupy(rail);
                }
            }
            if (m_Req.m_WantShip)
            {
                PlannedNet ship = PlanShipLane(start);
                if (ship != null)
                {
                    m_Out.m_Planned.Add(ship);
                }
            }
            if (!island && m_Req.m_WantPower)
            {
                // Start 200 m beside the avenue's end, so the first pylon does not stand on the road.
                int powerStart = start;
                if (road != null && road.Count > 2)
                {
                    float dx = road.m_X[2] - road.m_X[0], dz = road.m_Z[2] - road.m_Z[0];
                    float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                    powerStart = Cell(road.m_X[0] - dz / l * 200f, road.m_Z[0] + dx / l * 200f);
                }
                PlannedNet power = PlanRoute(PlannedKind.Power, powerStart, road != null ? EdgeSideOf(road) : -1, out _);
                if (power != null)
                {
                    KeepPylonsOffNets(power);
                    m_Out.m_Planned.Add(power);
                }
            }

            foreach (PlannedNet net in m_Out.m_Planned)
            {
                AddConstraints(net);
                Log($"planned {net.m_Kind}: {net.Count} points, {Length(net) / 1000f:F1} km, ends at ({net.m_X[net.Count - 1]:F0},{net.m_Z[net.Count - 1]:F0})" +
                    $", bridge points {CountMode(net, 1)}, tunnel points {CountMode(net, -1)}");
            }
        }

        // ------------------------------------------------------------------ search

        private int Cell(float x, float z)
        {
            int cx = Clamp((int)((x + kHalf) / kRouteCell), 0, kRouteRes - 1);
            int cz = Clamp((int)((z + kHalf) / kRouteCell), 0, kRouteRes - 1);
            return cz * kRouteRes + cx;
        }

        /// <summary>When set, Road steps cannot enter water (island roads stay on the island until the tunnel).</summary>
        private bool m_LandOnly;

        /// <summary>Route cells taken by nets planned so far: later routes may cross them but not run along them.</summary>
        private bool[] m_Occupied;

        /// <summary>While planning the railway's second half: the first half's corridor, not to be followed back.</summary>
        private bool[] m_Avoid;

        /// <summary>Cost of a step from a to b, or +inf if the kind cannot go there.</summary>
        private const float kRouteWaterH = 0.5f;
        private const float kCoastEdgeWeight = 3f;
        private const float kMaxWaterRun = 1500f;
        private const float kRailMaxGrade = 0.025f, kRoadMaxGrade = 0.06f;
        private const float kStepOccupied = 25f, kStepAvoid = 60f, kStepStart = 15f;
        private const float kStepLake = 20f, kStepShore = 8f, kStepRailWater = 30f, kStepRoadWater = 20f;
        // The same surcharges under route-water-avoid.
        private const float kWaRailBank = 14f, kWaRailLake = 95f, kWaOtherLake = 65f, kWaRailShore = 28f, kWaRailWater = 110f, kWaRoadWater = 55f;
        // Smoothing window (m) of a rail / road profile; the real profile and MeasureRoute share them.
        private const float kRailWindow = 350f, kRoadWindow = 180f;
        // PlanToEdge scoring: the profile cost counts twice, and long water runs and rail bridges are penalised beyond a free allowance.
        private const float kEdgeProfileWeight = 2f, kEdgeWaterFree = 260f, kEdgeWaterPenalty = 160f;
        private const float kEdgeBridgeFracFree = 0.30f, kEdgeBridgeFracPenalty = 60000f, kEdgeBridgeHeightFree = 48f, kEdgeBridgeHeightPenalty = 600f;
        // A second rail half costing more than this per metre (about half tunnel) is dropped.
        private const float kMaxSecondStructure = 3f;

        private float StepCost(PlannedKind kind, int a, int b, float dist)
        {
            float ha = m_RouteH[a], hb = m_RouteH[b];
            bool water = hb < kRouteWaterH || m_RouteRiver[b];
            float g = Math.Abs(hb - ha) / dist;
            float extra = 0f;
            if (m_Occupied != null && m_Occupied[b])
            {
                extra += dist * kStepOccupied;
            }
            if (m_Avoid != null && m_Avoid[b])
            {
                extra += dist * kStepAvoid;
            }
            if (kind != PlannedKind.Road && m_StartMask[CtrlIndexOfRouteCell(b)] > 0.5f)
            {
                extra += dist * kStepStart;
            }
            if (m_RouteRiverNear[b] && kind != PlannedKind.Ship)
            {
                float rnCost = kind == PlannedKind.Power ? 2f : (m_FRouteWaterAvoid && kind == PlannedKind.Rail ? kWaRailBank : 4f);
                extra += dist * rnCost;
            }
            if (m_RouteLake[b] && kind != PlannedKind.Ship)
            {
                // Like water: a line through a future lake ends up on a long bridge or under it.
                float lakeCost = m_FRouteWaterAvoid ? (kind == PlannedKind.Rail ? kWaRailLake : kWaOtherLake) : kStepLake;
                extra += dist * lakeCost;
            }
            if (m_RouteShore[b] && kind == PlannedKind.Rail)
            {
                extra += dist * (m_FRouteWaterAvoid ? kWaRailShore : kStepShore);
            }
            switch (kind)
            {
                case PlannedKind.Ship:
                    if (hb > kShipDeepWater)
                    {
                        return float.PositiveInfinity;
                    }
                    // Prefer deep water away from the shore.
                    return dist * (1f + 20f / Math.Max(1f, -hb)) + extra;
                case PlannedKind.Power:
                    if (water)
                    {
                        return float.PositiveInfinity;
                    }
                    return dist * (1f + (g / 0.2f) * (g / 0.2f)) + extra;
                case PlannedKind.Rail:
                {
                    // Grade on the lie of the land, not cell to cell: otherwise every gully counts as a climb, and
                    // the line winds along whatever is locally flat, mostly on bridges and in tunnels.
                    float gs = Math.Abs(m_RouteHs[b] - m_RouteHs[a]) / dist;
                    float bump = Math.Abs(m_RouteH[b] - m_RouteHs[b]);
                    float across = CrossSlope(a, b);
                    float bumpTerm = Math.Min(6f, 0.02f * bump * bump);
                    if (m_FRailValley && bump > 4f)
                    {
                        // A bump over 4 m is a bridge or tunnel in the profile, so match OptimalProfile's bridge cost.
                        bumpTerm = Math.Max(bumpTerm, Math.Min(kRvRailCap, kRvRailScale * BridgeCostPerMetre(bump)));
                    }
                    float cs = dist * (1f + 4f * (gs / kRailMaxGrade) * (gs / kRailMaxGrade) + bumpTerm
                                       + Math.Min(6f, 25f * Math.Max(0f, across - 0.1f) * Math.Max(0f, across - 0.1f))) + extra;
                    float rwCost = m_FRouteWaterAvoid ? kWaRailWater : kStepRailWater;
                    return water ? cs + dist * rwCost : cs;
                }
                case PlannedKind.Road:
                default:
                {
                    if (water && m_LandOnly)
                    {
                        return float.PositiveInfinity;
                    }
                    float c = dist * (1f + 3f * (g / 0.05f) * (g / 0.05f)) + extra;
                    if (m_LandShape != null)
                    {
                        // Under stream-power land shaping, narrow cut gorges are bumps under the smoothed land; a road
                        // pays for them like a railway so it crosses at shallow, narrow points.
                        float bump = Math.Abs(m_RouteH[b] - m_RouteHs[b]);
                        c += dist * Math.Min(kLsRoadBumpCap, kLsRoadBumpK * bump * bump);
                    }
                    else if (m_FRoadBridgeCost)
                    {
                        // Deep chasm penalty (> 12 m below smoothed land) steers avenues around 60-100 m gorges without
                        // pushing them off gentle valleys.
                        float chasm = m_RouteHs[b] - m_RouteH[b];
                        if (chasm > 12f)
                        {
                            float ex = chasm - 12f;
                            c += dist * Math.Min(22f, 0.05f * ex * ex);
                        }
                    }
                    float rdWaterCost = m_FRouteWaterAvoid ? kWaRoadWater : kStepRoadWater;
                    return water ? c + dist * rdWaterCost : c;
                }
            }
        }

        private const float kLsRoadBumpK = 0.05f, kLsRoadBumpCap = 40f;

        // Rail valley-cost caps/scale (reports/closed/Rail routing items 2+6 2026-12-10.md). A road valley-bump term
        // made road bridges taller, so roads do not apply it.
        private const float kRvRailCap = 40f, kRvRailScale = 1f;
        // Extra bridge cost kRtcK * (e - kRtcFrom)^2 per metre above kRtcFrom.
        private const float kRtcFrom = 10f, kRtcK = 0.02f;

        /// <summary>The profile's cost per metre of a viaduct b m over the ground (OptimalProfile's Cost), for b over 4 m.</summary>
        private static float BridgeCostPerMetre(float b) => 4f + 0.05f * b + 0.002f * b * b;

        /// <summary>Per-metre cost of a railway bridge e m (> 4) above ground under rail-bridge-limit: steeper than a plain bridge above kRtcFrom and 35 m.</summary>
        private static float RailBridgeLimitCost(float e)
        {
            float bc = 5.5f + 0.09f * e + 0.0035f * e * e;
            if (e > kRtcFrom) bc += 0.035f * (e - kRtcFrom) * (e - kRtcFrom);
            if (e > 35f) bc += 0.06f * (e - 35f) * (e - 35f);
            return bc;
        }

        /// <summary>Per-metre cost of a bridge e m (> kRtcFrom) above ground under rail/road tunnel-cross: extra squared cost so tunnels win lower down.</summary>
        private float TunnelCrossBridgeCost(float e, bool railProfile)
        {
            float bc = BridgeCostPerMetre(e) + kRtcK * (e - kRtcFrom) * (e - kRtcFrom);
            if (!railProfile && m_FRoadBridgeCost && e > 28f)
            {
                bc += 0.05f * (e - 28f) * (e - 28f);
            }
            return bc;
        }

        private float[] SmoothedRouteHeights()
        {
            int n = kRouteRes;
            var h = new float[n * n];
            var tmp = new float[n * n];
            for (int i = 0; i < n * n; i++)
            {
                h[i] = Math.Max(0f, m_RouteH[i]);
            }
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlur(h, tmp, n, 2, true);
                BoxBlur(tmp, h, n, 2, false);
            }
            return h;
        }

        /// <summary>Slope of the smoothed land across the step from a to b, at b.</summary>
        private float CrossSlope(int a, int b)
        {
            int n = kRouteRes;
            int bx = b % n, bz = b / n;
            int x0 = Math.Max(0, bx - 1), x1 = Math.Min(n - 1, bx + 1), z0 = Math.Max(0, bz - 1), z1 = Math.Min(n - 1, bz + 1);
            float gx = (m_RouteHs[bz * n + x1] - m_RouteHs[bz * n + x0]) / ((x1 - x0) * kRouteCell);
            float gz = (m_RouteHs[z1 * n + bx] - m_RouteHs[z0 * n + bx]) / ((z1 - z0) * kRouteCell);
            float dx = bx - a % n, dz = bz - a / n;
            float l = (float)Math.Sqrt(dx * dx + dz * dz);
            return Math.Abs(-gx * dz + gz * dx) / l;
        }

        /// <summary>Dry, non-river cells within two cells of the sea or a hollow (see m_RouteShore).</summary>
        private bool[] FindShore(bool[] hollow)
        {
            int n = kRouteRes;
            var shore = new bool[n * n];
            for (int i = 0; i < n * n; i++)
            {
                if (m_RouteH[i] >= 0.5f && !hollow[i])
                {
                    continue;
                }
                int cx = i % n, cz = i / n;
                for (int dz = -2; dz <= 2; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x < 0 || z < 0 || x >= n || z >= n)
                        {
                            continue;
                        }
                        int c = z * n + x;
                        if (m_RouteH[c] >= 0.5f && !m_RouteRiver[c] && !m_RouteLake[c])
                        {
                            shore[c] = true;
                        }
                    }
                }
            }
            return shore;
        }

        /// <summary>
        /// Priority flood of the route grid from the edge, the sea and the river: spill-filled height per cell (RTE-U2).
        /// </summary>
        private float[] FloodRouteHeights()
        {
            int n = kRouteRes;
            var filled = new float[n * n];
            var done = new bool[n * n];
            var heap = new MinHeap(n * 8);
            for (int i = 0; i < n * n; i++)
            {
                int x = i % n, z = i / n;
                if (x == 0 || z == 0 || x == n - 1 || z == n - 1 || m_RouteH[i] < 0f || m_RouteRiver[i])
                {
                    filled[i] = m_RouteH[i];
                    done[i] = true;
                    heap.Push(m_RouteH[i], i);
                }
            }
            ExpandRouteFlood(heap, filled, done);
            return filled;
        }

        /// <summary>Priority-flood expansion loop over m_RouteH shared by FloodRouteHeights and PredictRouteLakes (RTE-U2).</summary>
        private void ExpandRouteFlood(MinHeap heap, float[] filled, bool[] done)
        {
            int n = kRouteRes;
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
                    filled[nb] = Math.Max(m_RouteH[nb], level);
                    heap.Push(filled[nb], nb);
                }
            }
        }

        private bool[] RouteHollowsFrom(float[] filled, float minDepth)
        {
            var hollow = new bool[filled.Length];
            for (int i = 0; i < filled.Length; i++)
            {
                hollow[i] = filled[i] - m_RouteH[i] >= minDepth;
            }
            return hollow;
        }

        private static int CtrlIndexOfRouteCell(int c)
        {
            int f = kCtrlRes / kRouteRes;
            return (c / kRouteRes * f + f / 2) * kCtrlRes + c % kRouteRes * f + f / 2;
        }

        /// <summary>Marks the route cells within ~110 m of a planned net as taken.</summary>
        private void Occupy(PlannedNet net)
        {
            int n = kRouteRes;
            if (m_Occupied == null)
            {
                m_Occupied = new bool[n * n];
            }
            for (int i = 0; i < net.Count; i++)
            {
                int c = Cell(net.m_X[i], net.m_Z[i]);
                int cx = c % n, cz = c / n;
                for (int dz = -2; dz <= 2; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && z >= 0 && x < n && z < n)
                        {
                            m_Occupied[z * n + x] = true;
                        }
                    }
                }
            }
        }

        /// <summary>Which side an edge cell is on: 0 west, 1 east, 2 south, 3 north, -1 not an edge.</summary>
        private static int Side(int c)
        {
            int n = kRouteRes, x = c % n, z = c / n;
            if (x == 0) return 0;
            if (x == n - 1) return 1;
            if (z == 0) return 2;
            if (z == n - 1) return 3;
            return -1;
        }

        private static int EdgeSideOf(PlannedNet net)
        {
            float x = net.m_X[net.Count - 1], z = net.m_Z[net.Count - 1];
            if (Math.Abs(x) >= Math.Abs(z)) return x < 0 ? 0 : 1;
            return z < 0 ? 2 : 3;
        }

        /// <summary>The avenue: from the town, at ground level, to the edge it costs least to build to.</summary>
        private PlannedNet PlanAvenue(int start)
        {
            List<int> cells = PlanToEdge(PlannedKind.Road, start, null, true, out _, out _);
            if (cells == null)
            {
                Log("no route for Road");
                return null;
            }
            int noAnchor = -1;
            RemoveLoops(cells, ref noAnchor);
            return BuildNet(PlannedKind.Road, cells, toEdge: true, startAtGrade: true);
        }

        /// <summary>Adds the predicted lakes and the head / terminal lakes to the hollows, then clears the starting tiles (the hydrology fills them).</summary>
        private void ApplyLakeMasks(bool[] predictedLake)
        {
            int n = kRouteRes;
            if (predictedLake != null)
            {
                for (int i = 0; i < n * n; i++)
                {
                    if (predictedLake[i])
                    {
                        m_RouteLake[i] = true;
                        m_RouteWet[i] = true;
                    }
                }
            }
            if (m_HlMask != null || m_TlMask != null)
            {
                // The head lake: everything under its set water level, not only the deep hollow (a road across its
                // shallow end held it down).
                for (int i = 0; i < n * n; i++)
                {
                    float wx = -kHalf + (i % n + 0.5f) * kRouteCell, wz = -kHalf + (i / n + 0.5f) * kRouteCell;
                    if (InHeadLake(wx, wz, m_RouteH[i]) || InTerminalLake(wx, wz, m_RouteH[i]))
                    {
                        m_RouteLake[i] = true;
                        m_RouteWet[i] = true;
                    }
                }
            }
            // No lake forms on the starting tiles (the hydrology fills them), so they do not count as hollows.
            for (int i = 0; i < n * n; i++)
            {
                if (m_StartMask[CtrlIndexOfRouteCell(i)] > 0.5f)
                {
                    m_RouteLake[i] = false;
                    m_RouteWet[i] = false;
                    if (m_RouteLakeLvl != null)
                    {
                        m_RouteLakeLvl[i] = float.MinValue;
                    }
                }
            }
        }

        /// <summary>Cheapest route from source to any usable edge cell (optionally not on avoidSide).</summary>
        private PlannedNet PlanRoute(PlannedKind kind, int source, int avoidSide, out int edgeCell)
        {
            List<int> cells = PlanRouteCells(kind, source, avoidSide < 0 ? null : (Func<int, bool>)(c => Side(c) != avoidSide), out edgeCell);
            if (cells == null)
            {
                return null;
            }
            int noAnchor = -1;
            RemoveLoops(cells, ref noAnchor);
            return BuildNet(kind, cells, toEdge: true);
        }

        /// <summary>Cheapest route from source to an edge cell, one that passes preferred if any can be reached.</summary>
        private List<int> PlanRouteCells(PlannedKind kind, int source, Func<int, bool> preferred, out int edgeCell)
        {
            int edge = -1;
            List<int> cells = WithScratch(sc => PlanRouteCells(kind, source, preferred, sc, out edge));
            edgeCell = edge;
            return cells;
        }

        /// <summary>Runs f with a rented scratch set and gives it back afterwards.</summary>
        private T WithScratch<T>(Func<RouteScratch, T> f)
        {
            RouteScratch sc = RentScratch();
            try
            {
                return f(sc);
            }
            finally
            {
                ReturnScratch(sc);
            }
        }

        private List<int> PlanRouteCells(PlannedKind kind, int source, Func<int, bool> preferred, RouteScratch sc, out int edgeCell)
        {
            int n = kRouteRes;
#if FLOOD_BENCH
            CaptureRoute(kind, source, 1, preferred);
#endif
            // Ends once the cheapest usable preferred edge is settled (no preferred edge reachable = the whole grid, for the
            // avoid-side fallback below). The scan below then sees tentative costs on unsettled cells: all above best, never chosen.
            Search(kind, source, sc, EdgeCostsFor(kind), new RouteStop(this, RouteStop.Mode.FirstEdge, kind, preferred));
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            edgeCell = -1;
            float best = float.PositiveInfinity, bestAvoid = float.PositiveInfinity;
            int bestAvoidCell = -1;
            for (int i = 0; i < n * n; i++)
            {
                int side = Side(i);
                if (side < 0 || float.IsPositiveInfinity(cost[i]))
                {
                    continue;
                }
                if (!EdgeUsable(kind, i))
                {
                    continue;
                }
                if (preferred != null && !preferred(i))
                {
                    if (cost[i] < bestAvoid)
                    {
                        bestAvoid = cost[i];
                        bestAvoidCell = i;
                    }
                    continue;
                }
                if (cost[i] < best)
                {
                    best = cost[i];
                    edgeCell = i;
                }
            }
            if (edgeCell < 0)
            {
                edgeCell = bestAvoidCell;
            }
            if (edgeCell < 0)
            {
                Log($"no route for {kind}");
                return null;
            }
            return Backtrack(parent, edgeCell);
        }

        /// <summary>Whether an edge cell may take this kind's outside connection.</summary>
        private bool EdgeUsable(PlannedKind kind, int i)
        {
            if (kind != PlannedKind.Ship && (m_RouteH[i] < 1f || NearWet(i, 2)))
            {
                // Not out over water: an edge beside a future lake or the river put the connection in it (the edge cell
                // itself drains, so it never counts as a hollow).
                return false;
            }
            // A railway not out through the avenue's gap (both left at the same point, the rail piers on the road).
            return kind != PlannedKind.Rail || !NearOccupied(i, 4);
        }

        /// <summary>
        /// A railway half (from the via point) or the avenue (from the town) to the map edge. Of up to six cheapest
        /// reachable edges (1 km apart), the one whose line costs least to build wins: search cost plus twice
        /// OptimalProfile's, reaching the edge (and for the avenue leaving the town) at ground level. The cheapest
        /// search path alone could lead over a pass to an edge hundreds of metres up, all in tunnel.
        /// structure: the chosen profile's cost per metre (infinite if no edge is reachable at ground level).
        /// </summary>
        private List<int> PlanToEdge(PlannedKind kind, int source, Func<int, bool> preferred, bool startAtGrade, out int edgeCell, out float structure)
            => PlanToEdge(kind, source, preferred, startAtGrade, out edgeCell, out structure, out _);

        private List<int> PlanToEdge(PlannedKind kind, int source, Func<int, bool> preferred, bool startAtGrade, out int edgeCell, out float structure,
            out float score, float[] edgeCosts = null, List<string> logBuffer = null)
        {
            int edge = -1;
            float st = float.PositiveInfinity, sco = float.PositiveInfinity;
            List<int> cells = WithScratch(sc => PlanToEdge(kind, source, preferred, startAtGrade, out edge, out st, out sco, edgeCosts, logBuffer, sc));
            edgeCell = edge;
            structure = st;
            score = sco;
            return cells;
        }

        private List<int> PlanToEdge(PlannedKind kind, int source, Func<int, bool> preferred, bool startAtGrade, out int edgeCell, out float structure,
            out float score, float[] edgeCosts, List<string> logBuffer, RouteScratch sc)
        {
            int n = kRouteRes;
            float grade = kind == PlannedKind.Rail ? kRailMaxGrade : kRoadMaxGrade;
#if FLOOD_BENCH
            CaptureRoute(kind, source, 2, preferred);
#endif
            // Settles cells until the six picks (the cheapest usable preferred edges, 1 km apart) are final; cost[] and parent[] are
            // valid for settled cells only, which is all the picks and their paths use.
            var stop = new RouteStop(this, RouteStop.Mode.GreedyEdges, kind, preferred);
            Search(kind, source, sc, edgeCosts ?? EdgeCostsFor(kind), stop);
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            List<int> picked = stop.m_Picked;
            edgeCell = -1;
            structure = float.PositiveInfinity;
            score = float.PositiveInfinity;
            if (picked.Count == 0)
            {
                return null;
            }
            float bestScore = float.PositiveInfinity;
            int tooMuchWater = 0;
            foreach (int e in picked)
            {
                List<int> cells = Backtrack(parent, e);
                float waterRun = LongestWaterRun(cells);
                if (waterRun > kMaxWaterRun)
                {
                    // Not across a bay on a 5 km bridge.
                    tooMuchWater++;
                    continue;
                }
                var xs = new List<float>(cells.Count);
                var zs = new List<float>(cells.Count);
                foreach (int c in cells)
                {
                    xs.Add(-kHalf + (c % n + 0.5f) * kRouteCell);
                    zs.Add(-kHalf + (c / n + 0.5f) * kRouteCell);
                }
                if (xs.Count < 2)
                {
                    continue;
                }
                SnapToEdge(xs, zs, xs.Count - 1, Side(e));
                var along = new float[xs.Count];
                for (int i = 1; i < xs.Count; i++)
                {
                    along[i] = along[i - 1] + Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                }
                float[] py = OptimalProfile(xs, zs, along, grade, 50f, startAtGrade, true, out float pc);
                float total = cost[e] + kEdgeProfileWeight * pc;
                if (m_FRouteWaterAvoid && waterRun > kEdgeWaterFree)
                {
                    total += (waterRun - kEdgeWaterFree) * kEdgeWaterPenalty;
                }
                if (m_FRailBridgeLimit && kind == PlannedKind.Rail && !float.IsPositiveInfinity(pc))
                {
                    float brLen = 0f, maxBr = 0f;
                    for (int i = 0; i < xs.Count; i++)
                    {
                        float eH = py[i] - PlanGround(xs[i], zs[i]);
                        if (eH > kModeBridgeElev)
                        {
                            float segL = (i > 0 ? 0.5f * (along[i] - along[i - 1]) : 0f) + (i + 1 < xs.Count ? 0.5f * (along[i + 1] - along[i]) : 0f);
                            brLen += segL;
                            if (eH > maxBr) maxBr = eH;
                        }
                    }
                    float brFrac = brLen / Math.Max(1f, along[along.Length - 1]);
                    if (brFrac > kEdgeBridgeFracFree) total += (brFrac - kEdgeBridgeFracFree) * kEdgeBridgeFracPenalty;
                    if (maxBr > kEdgeBridgeHeightFree) total += (maxBr - kEdgeBridgeHeightFree) * kEdgeBridgeHeightPenalty;
                }
                if (total < bestScore)
                {
                    bestScore = total;
                    edgeCell = e;
                    structure = pc / Math.Max(1f, along[along.Length - 1]);
                }
            }
            if (edgeCell < 0)
            {
                // None reaches its edge at ground level: the cheapest, for the caller to judge.
                string line = tooMuchWater == picked.Count
                    ? "route to edge: every candidate crosses too much water; using the cheapest anyway"
                    : "route to edge: no candidate reached its edge at ground level; using the cheapest anyway";
                if (logBuffer != null)
                {
                    logBuffer.Add(line);
                }
                else
                {
                    Log(line);
                }
                edgeCell = picked[0];
            }
            score = bestScore;
            return Backtrack(parent, edgeCell);
        }

        /// <summary>A cell test for Near; a struct so the scan below is specialised per test, with no delegate call per cell.</summary>
        private interface ICellTest
        {
            bool Test(int c);
        }

        private readonly struct WetTest : ICellTest
        {
            private readonly float[] m_H;
            private readonly bool[] m_River, m_Wet;

            public WetTest(float[] h, bool[] river, bool[] wet)
            {
                m_H = h;
                m_River = river;
                m_Wet = wet;
            }

            public bool Test(int c) => m_H[c] < 0.5f || m_River[c] || m_Wet[c];
        }

        private readonly struct OccupiedTest : ICellTest
        {
            private readonly bool[] m_Occupied;

            public OccupiedTest(bool[] occupied) => m_Occupied = occupied;

            public bool Test(int c) => m_Occupied[c];
        }

        /// <summary>Whether test holds for any cell within r cells of the given one.</summary>
        private static bool Near<T>(int cell, int r, T test) where T : struct, ICellTest
        {
            int n = kRouteRes, cx = cell % n, cz = cell / n;
            for (int z = Math.Max(0, cz - r); z <= Math.Min(n - 1, cz + r); z++)
            {
                for (int x = Math.Max(0, cx - r); x <= Math.Min(n - 1, cx + r); x++)
                {
                    if (test.Test(z * n + x))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Whether the river, a hollow (future lake) or the sea lies within r cells.</summary>
        private bool NearWet(int cell, int r) => Near(cell, r, new WetTest(m_RouteH, m_RouteRiver, m_RouteWet));

        /// <summary>Whether an occupied cell (a road planned before) lies within r cells.</summary>
        private bool NearOccupied(int cell, int r) => m_Occupied != null && Near(cell, r, new OccupiedTest(m_Occupied));

        private static List<int> Backtrack(int[] parent, int end)
        {
            var cells = new List<int>();
            for (int c = end; c >= 0; c = parent[c])
            {
                cells.Add(c);
            }
            cells.Reverse();
            return cells;
        }

        /// <summary>Railway: edge to edge, through a point beside the start (not through the town site).</summary>
        private PlannedNet PlanRail(PlannedNet road)
        {
            int n = kRouteRes;
            // Beside the start, across from where the avenue leaves.
            float ax = 1f, az = 0f;
            if (road != null && road.Count > 4)
            {
                ax = road.m_X[4] - road.m_X[0];
                az = road.m_Z[4] - road.m_Z[0];
                float l = (float)Math.Sqrt(ax * ax + az * az);
                if (l > 1f)
                {
                    ax /= l;
                    az /= l;
                }
            }
            // The station point: of a few candidates, the one whose first half to an edge costs least to build.
            int via = -1, edgeA = -1;
            float firstStructure = float.PositiveInfinity, firstScore = float.PositiveInfinity;
            List<int> first = null;
            // All candidates see the same read-only route state (m_Avoid unset, m_Occupied unchanged), so they share one
            // edge-cost array and run in parallel; per-candidate logs are flushed in candidate order for deterministic output.
            float[] railEdgeCosts = ComputeEdgeCosts(PlannedKind.Rail);
            List<int> candidates = ViaCandidates(ax, az);
            int nc = candidates.Count;
            var halves = new List<int>[nc];
            var halfEdge = new int[nc];
            var halfStructure = new float[nc];
            var halfScore = new float[nc];
            var halfLog = new List<string>[nc];
            System.Threading.Tasks.Parallel.For(0, nc, i =>
            {
                halfLog[i] = new List<string>();
                halves[i] = PlanToEdge(PlannedKind.Rail, candidates[i], null, true, out halfEdge[i], out halfStructure[i], out halfScore[i],
                    railEdgeCosts, halfLog[i]);
            });
            for (int i = 0; i < nc; i++)
            {
                foreach (string line in halfLog[i])
                {
                    Log(line);
                }
                if (halves[i] != null && halfScore[i] < firstScore)
                {
                    first = halves[i];
                    via = candidates[i];
                    edgeA = halfEdge[i];
                    firstStructure = halfStructure[i];
                    firstScore = halfScore[i];
                }
            }
            if (first == null || float.IsPositiveInfinity(firstStructure))
            {
                // Every way out climbs faster than a railway can.
                Log("no railway: no map edge can be reached at ground level from beside the town");
                return null;
            }
            // The other half leaves the via point the opposite way (at least 120 degrees from the first half's end),
            // or both halves can head the same way and meet in a hairpin.
            float vx = via % n, vz = via / n;
            float dax = edgeA % n - vx, daz = edgeA / n - vz;
            float la = Math.Max(1f, (float)Math.Sqrt(dax * dax + daz * daz));
            float Cos(int c)
            {
                float dx = c % n - vx, dz = c / n - vz;
                float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                return (dx * dax + dz * daz) / (l * la);
            }
            List<int> second;
            float secondStructure;
            m_Avoid = BuildRailAvoidMask(n, via, first);
            try
            {
                second = PlanToEdge(PlannedKind.Rail, via, c => Cos(c) <= -0.5f, true, out _, out secondStructure);
            }
            finally
            {
                m_Avoid = null;
            }
            float secondWater = second == null ? 0f : LongestWaterRun(second);
            // No reasonable way out on the other side: the line ends at the town.
            if (second == null || secondWater > kMaxWaterRun || secondStructure > kMaxSecondStructure)
            {
                if (secondWater > kMaxWaterRun)
                {
                    Log($"railway: no second outside connection, the way out the other side crosses {secondWater:F0} m of water");
                }
                else if (second != null && secondStructure > kMaxSecondStructure)
                {
                    Log(float.IsPositiveInfinity(secondStructure)
                        ? "railway: no second outside connection, no edge on the other side can be reached at ground level"
                        : $"railway: no second outside connection, the way out the other side would be mostly bridges and tunnels ({secondStructure:F1} per metre)");
                }
                return BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
            }
            // Edge A -> via -> edge B as one line, so the turn at the via point is a proper curve.
            var cells = new List<int>(first.Count + second.Count);
            for (int i = first.Count - 1; i >= 0; i--)
            {
                cells.Add(first[i]);
            }
            int viaIndex = cells.Count - 1;
            for (int i = 1; i < second.Count; i++)
            {
                cells.Add(second[i]);
            }
            int removed = RemoveLoops(cells, ref viaIndex);
            if (removed > 20)
            {
                // The second half retraced the first for over a kilometre before turning off, leaving a tight U-turn:
                // there is no way out on the other side.
                Log($"railway: no second outside connection, the way out the other side retraces the first for {removed} cells");
                return BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
            }
            if (removed > 0)
            {
                Log($"railway: cut out {removed} cells where the line came back to itself");
            }
            PlannedNet both = BuildNet(PlannedKind.Rail, cells, toEdge: true, fromEdge: true, anchor: viaIndex, crossing: road);
            if (m_FRoutePolish && both != null)
            {
                RailBridgeStats(both, out float brShare, out float maxBr);
                if (maxBr > 48f || brShare > 0.35f)
                {
                    PlannedNet one = BuildNet(PlannedKind.Rail, first, toEdge: true, startAtGrade: true, crossing: road);
                    if (one != null)
                    {
                        RailBridgeStats(one, out float oneShare, out float oneMaxBr);
                        bool oneCleaner = (maxBr > 48f && oneMaxBr < maxBr - 4f) || (brShare > 0.35f && oneShare < brShare - 0.05f);
                        if (oneCleaner)
                        {
                            Log($"railway: dropped second half (2-sided bridge {brShare * 100f:F0}% / {maxBr:F0} m vs 1-sided {oneShare * 100f:F0}% / {oneMaxBr:F0} m)");
                            return one;
                        }
                    }
                }
            }
            return both;
        }

        private static void RailBridgeStats(PlannedNet net, out float bridgeShare, out float maxBridge)
        {
            float total = 0f, br = 0f;
            maxBridge = 0f;
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float seg = Dist(net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1]);
                total += seg;
                if (net.m_Mode[i] == 1 || net.m_Mode[i + 1] == 1)
                {
                    br += seg;
                }
            }
            for (int i = 0; i < net.Count; i++)
            {
                if (net.m_Mode[i] == 1 && net.m_Elevation[i] > maxBridge)
                {
                    maxBridge = net.m_Elevation[i];
                }
            }
            bridgeShare = br / Math.Max(1f, total);
        }

        private static bool[] BuildRailAvoidMask(int n, int via, List<int> first)
        {
            // Keep the second half from leaving on the first half's side (tight U-turn) or retracing it beyond 400 m.
            var avoid = new bool[n * n];
            int vxi = via % n, vzi = via / n;
            int lead = first[first.Count - 1];
            foreach (int c in first)
            {
                if (Math.Max(Math.Abs(c % n - vxi), Math.Abs(c / n - vzi)) * kRouteCell >= 600f)
                {
                    lead = c;
                    break;
                }
            }
            float lx = lead % n - vxi, lz = lead / n - vzi;
            float ll = Math.Max(1f, (float)Math.Sqrt(lx * lx + lz * lz));
            int reach = (int)(700f / kRouteCell);
            for (int z = Math.Max(0, vzi - reach); z <= Math.Min(n - 1, vzi + reach); z++)
            {
                for (int x = Math.Max(0, vxi - reach); x <= Math.Min(n - 1, vxi + reach); x++)
                {
                    float dx = x - vxi, dz = z - vzi;
                    float dl = (float)Math.Sqrt(dx * dx + dz * dz);
                    if (dl >= 2f && dl <= reach && (dx * lx + dz * lz) / (dl * ll) > 0.3f)
                    {
                        avoid[z * n + x] = true;
                    }
                }
            }
            foreach (int c in first)
            {
                int cx = c % n, cz = c / n;
                if (Math.Max(Math.Abs(cx - vxi), Math.Abs(cz - vzi)) * kRouteCell < 400f)
                {
                    continue;
                }
                for (int dz = -3; dz <= 3; dz++)
                {
                    for (int dx = -3; dx <= 3; dx++)
                    {
                        int x = cx + dx, z = cz + dz;
                        if (x >= 0 && z >= 0 && x < n && z < n)
                        {
                            avoid[z * n + x] = true;
                        }
                    }
                }
            }
            return avoid;
        }

        /// <summary>The longest run of sea cells along a path, in metres (hollows are not counted: in the mountains
        /// most are filled, not lakes).</summary>
        private float LongestWaterRun(List<int> cells)
        {
            int n = kRouteRes;
            float run = 0f, worst = 0f;
            for (int i = 1; i < cells.Count; i++)
            {
                int c = cells[i];
                bool isWater = m_RouteH[c] < 0.5f || (m_FRouteWaterAvoid && (m_RouteRiver[c] || m_RouteLake[c]));
                if (isWater)
                {
                    int p = cells[i - 1];
                    run += (p % n != c % n && p / n != c / n ? kDiag3 : 1f) * kRouteCell;
                    worst = Math.Max(worst, run);
                }
                else
                {
                    run = 0f;
                }
            }
            return worst;
        }

        /// <summary>
        /// Candidate railway station points beside the town (PlanRail keeps the cheapest line): the old spot 600 m out
        /// square to the avenue, plus the best spot (near town height, gentle, dry, off the avenue's way out) on a ring
        /// 300-900 m outside the starting tiles, in each of three directions.
        /// </summary>
        private List<int> ViaCandidates(float ax, float az)
        {
            int n = kRouteRes;
            var list = new List<int>();
            int fixedSpot = Cell(m_SiteX - az * (m_SiteR + 600f), m_SiteZ + ax * (m_SiteR + 600f));
            if (m_RouteH[fixedSpot] < 1f)
            {
                // Prefer the dry side; when both are wet, the less shallow one.
                int otherSpot = Cell(m_SiteX + az * (m_SiteR + 600f), m_SiteZ - ax * (m_SiteR + 600f));
                if (m_RouteH[otherSpot] > m_RouteH[fixedSpot])
                {
                    fixedSpot = otherSpot;
                }
                Log($"via candidates: station spot under water; kept the less wet side (ground {m_RouteH[fixedSpot]:F1} m)");
            }
            list.Add(fixedSpot);
            int start = Cell(m_SiteX, m_SiteZ);
            float townH = m_RouteHs[start];
            // Best spot per 120 degree sector.
            var best = new int[] { -1, -1, -1 };
            var bestScore = new float[] { float.MaxValue, float.MaxValue, float.MaxValue };
            for (int a = 0; a < 24; a++)
            {
                float ang = a * (float)Math.PI / 12f;
                float dx = (float)Math.Cos(ang), dz = (float)Math.Sin(ang);
                float along = dx * ax + dz * az;
                if (along > 0.5f)
                {
                    continue;
                }
                int sector = a / 8;
                for (float off = m_SiteR + 300f; off <= m_SiteR + 900f; off += 150f)
                {
                    float x = m_SiteX + dx * off, z = m_SiteZ + dz * off;
                    if (Math.Abs(x) > kHalf - 2f * kRouteCell || Math.Abs(z) > kHalf - 2f * kRouteCell)
                    {
                        continue;
                    }
                    int c = Cell(x, z);
                    if (m_RouteH[c] < 1f || NearWet(c, 1))
                    {
                        continue;
                    }
                    int cx = c % n, cz = c / n;
                    float sx = (m_RouteHs[cz * n + Math.Min(n - 1, cx + 1)] - m_RouteHs[cz * n + Math.Max(0, cx - 1)]) / (2f * kRouteCell);
                    float sz = (m_RouteHs[Math.Min(n - 1, cz + 1) * n + cx] - m_RouteHs[Math.Max(0, cz - 1) * n + cx]) / (2f * kRouteCell);
                    float slope = (float)Math.Sqrt(sx * sx + sz * sz);
                    // Metres of height difference, slope in %, a little for heading the avenue's way and for distance.
                    float score = Math.Abs(m_RouteHs[c] - townH) + 2f * slope * 100f + 10f * (along + 1f) + off / 100f;
                    if (score < bestScore[sector])
                    {
                        bestScore[sector] = score;
                        best[sector] = c;
                    }
                }
            }
            foreach (int c in best)
            {
                if (c >= 0 && !list.Contains(c))
                {
                    list.Add(c);
                }
            }
            return list;
        }

        /// <summary>Ship lane: deep water from the edge to a spot off the coast nearest the start.</summary>
        private PlannedNet PlanShipLane(int start)
        {
            int n = kRouteRes;
            int sx = start % n, sz = start / n;
            int target = -1;
            float bestD = float.MaxValue;
            for (int i = 0; i < n * n; i++)
            {
                if (m_RouteH[i] > kShipDeepWater)
                {
                    continue;
                }
                float dx = i % n - sx, dz = i / n - sz;
                float d = dx * dx + dz * dz;
                if (d < bestD)
                {
                    bestD = d;
                    target = i;
                }
            }
            if (target < 0 || Math.Sqrt(bestD) * kRouteCell > 6000f)
            {
                Log("no ship lane: no deep water near the start");
                return null;
            }
            return PlanRoute(PlannedKind.Ship, target, -1, out _);
        }

        /// <summary>Island: avenue to the coast nearest a map edge, then a tunnel under the sea to that edge.</summary>
        private PlannedNet PlanIslandRoad(int start)
        {
            return WithScratch(sc => PlanIslandRoad(start, sc));
        }

        private PlannedNet PlanIslandRoad(int start, RouteScratch sc)
        {
            int n = kRouteRes;
            // Road search, but only over land.
            m_LandOnly = true;
            try
            {
#if FLOOD_BENCH
                CaptureRoute(PlannedKind.Road, start, 3, null);
#endif
                Search(PlannedKind.Road, start, sc, EdgeCostsFor(PlannedKind.Road), new RouteStop(this, RouteStop.Mode.Coast, PlannedKind.Road, null));
            }
            finally
            {
                m_LandOnly = false;
            }
            float[] cost = sc.m_Cost;
            int[] parent = sc.m_Parent;
            int portal = -1;
            float best = float.PositiveInfinity;
            for (int i = 0; i < n * n; i++)
            {
                if (float.IsPositiveInfinity(cost[i]) || !IsCoastCell(i, out float toEdge))
                {
                    continue;
                }
                float score = cost[i] + kCoastEdgeWeight * toEdge;
                if (score < best)
                {
                    best = score;
                    portal = i;
                }
            }
            if (portal < 0)
            {
                Log("no island road: no coast reachable");
                return null;
            }
            List<int> land = Backtrack(parent, portal);
            int portalIdx = land.Count - 1;
            // Straight on under the sea to the nearest edge.
            int px = portal % n, pz = portal / n;
            int dW = px, dE = n - 1 - px, dS = pz, dN = n - 1 - pz;
            int m = Math.Min(Math.Min(dW, dE), Math.Min(dS, dN));
            int stepX = m == dW ? -1 : m == dE ? 1 : 0;
            int stepZ = stepX != 0 ? 0 : (m == dS ? -1 : 1);
            int cx = px, cz = pz;
            while (cx > 0 && cz > 0 && cx < n - 1 && cz < n - 1)
            {
                cx += stepX;
                cz += stepZ;
                land.Add(cz * n + cx);
            }
            return BuildNet(PlannedKind.Road, land, toEdge: true, tunnelFromCell: portalIdx);
        }
    }
}
